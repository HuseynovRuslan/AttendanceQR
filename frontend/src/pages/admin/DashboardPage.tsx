import { useEffect, useMemo, useState, type ReactNode } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import {
  getAdminLocations, getDashboard, getPendingDeviceChanges, getProblems, getToday,
  type AdminLocation, type DashboardReport, type DayAttendanceRow,
} from '../../api/admin'
import { getOpenRecords } from '../../api/attendance'
import { asAnswer } from '../../lib/asAnswer'
import { usePolling } from '../../lib/usePolling'
import { DashboardMap, type DashSite, type DashPerson } from './DashboardMap'
import { DateRangePicker } from '../../components/DateRangePicker'
import { CountUp, LiveClock } from '../../components/LiveNumbers'
import { EmployeeLink } from '../../components/EmployeeLink'
import { IconAlert, IconBuilding, IconCheck, IconClock, IconMapPin, IconPhone, IconUserX, IconX } from '../../components/icons'
import { faceIsFlagged } from '../../components/FaceFlagBadge'
import { bucketOf, countToday, type TodayBucket } from './todayCounts'
import { fmtTime } from '../../lib/format'
import { DAY_TONE, type DayTone } from './dayTones'
import { matchesSearch } from '../../lib/searchFold'
import { HrStatsSection } from './HrStatsSection'

/**
 * The admin's live "today" board, dressed as the group panel a director reacted to — but in white,
 * Apple-plain rather than the dark glass, because this lives inside the admin app next to white cards.
 *
 * It is one company, so the group board's per-company cards give way to what actually matters here:
 * a big live "on duty right now" number, the day's buckets as tappable pills, the company's sites on
 * a map sized by who is standing at each, a live activity feed, and a selectable-period attendance
 * sparkline. The old trend/weekday charts and the period-ratio card were removed on purpose — they
 * restated the same numbers a third time and nobody read them.
 */

type Bucket = 'total' | 'in' | 'done' | 'absent' | 'pending' | 'onboarding' | 'sick' | 'vacation' | 'unpaid' | 'permission' | 'rest' | 'dayOff' | 'flexNoScan' | 'trip'

const BUCKET_LABEL: Record<Bucket, string> = {
  total: 'Ümumi işçi', in: 'İşdə', done: 'Tamamlayıb', absent: 'Qayıb', pending: 'Gözlənilir', onboarding: 'Aktivləşdirməyib',
  sick: 'Xəstəlik', vacation: 'Məzuniyyət', unpaid: 'Ödənişsiz', permission: 'İcazə',
  rest: 'İstirahət (təyin edilmiş)', dayOff: 'Həftəlik istirahət', flexNoScan: 'Sərbəst qrafik, giriş yoxdur',
  trip: 'Ezamiyyət',
}

/**
 * This panel's pill names, mapped onto the board's buckets. Only a translation of names — the RULE
 * itself lives in todayCounts.ts and is asked for, never restated here.
 *
 * It used to be restated, twice: once in this function and once in the counting loop below. The two
 * copies drifted on the case that matters most. A «Sahədə» row was counted as «Tamamlayıb» whatever
 * the visit was doing, while this function matched it to no bucket at all — so on 02.10, with 54
 * people still standing on sites, the panel announced them as finished, said 54 fewer were at work
 * than the board did, and opening the «Tamamlayıb 55» pill listed one person. todayCounts.ts closes
 * a field day only when the worker has left the SITE; that is the rule, and it has the tests.
 *
 * Typed as a total Record so the compiler refuses a pill with no bucket, or a bucket name that does
 * not exist. A bucket with no PILL is the remaining gap, and dashboardBuckets.test.ts covers it.
 */
export const PILL_BUCKET: Record<Exclude<Bucket, 'total'>, TodayBucket> = {
  in: 'incomplete', done: 'present', absent: 'absent', pending: 'pending', onboarding: 'onboarding',
  sick: 'sick', vacation: 'onLeave', unpaid: 'unpaid', permission: 'permission',
  rest: 'rest', dayOff: 'dayOff', flexNoScan: 'flexNoScan', trip: 'trip',
}

function rowInBucket(r: DayAttendanceRow, bucket: Bucket): boolean {
  return bucket === 'total' || bucketOf(r) === PILL_BUCKET[bucket]
}

const isoDay = (d: Date) => {
  const p = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}`
}
const todayIso = () => isoDay(new Date())
const daysAgoIso = (n: number) => isoDay(new Date(Date.now() - n * 86_400_000))

/** A minimal area sparkline over the daily attendance figures — the group board's trend, distilled
 *  to one white card. No axes or grid; the shape is the whole point. */
function Sparkline({ points }: { points: number[] }) {
  if (points.length < 2) return <div className="lux-spark-empty">Kifayət qədər məlumat yoxdur</div>
  const w = 600, h = 90, pad = 6
  const max = Math.max(1, ...points)
  const step = (w - pad * 2) / (points.length - 1)
  const x = (i: number) => pad + i * step
  const y = (v: number) => h - pad - (v / max) * (h - pad * 2)
  const line = points.map((v, i) => `${i === 0 ? 'M' : 'L'}${x(i).toFixed(1)},${y(v).toFixed(1)}`).join(' ')
  const area = `${line} L${x(points.length - 1).toFixed(1)},${h} L${x(0).toFixed(1)},${h} Z`
  return (
    <svg className="lux-spark" viewBox={`0 0 ${w} ${h}`} preserveAspectRatio="none" aria-hidden="true">
      <defs>
        <linearGradient id="luxfill" x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor="var(--leaf)" stopOpacity="0.28" />
          <stop offset="100%" stopColor="var(--leaf)" stopOpacity="0" />
        </linearGradient>
      </defs>
      <path d={area} fill="url(#luxfill)" />
      {/* The picture is stretched to the card. The line keeps its thickness, and the dot (a line of no length with a round
          end) stays round: as a circle it came out an egg. */}
      <path d={line} fill="none" stroke="var(--leaf-d)" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round" vectorEffect="non-scaling-stroke" />
      <path d={`M${x(points.length - 1).toFixed(1)},${y(points[points.length - 1]).toFixed(1)}h0`} stroke="var(--leaf-d)" strokeWidth="8" strokeLinecap="round" vectorEffect="non-scaling-stroke" />
    </svg>
  )
}

/**
 * The day's attendance rate as an arc.
 *
 * It was «54%» set in the corner as plain text — the same weight as the hero figure beside it, so two
 * numbers competed for the one glance this card gets, and neither won. A ring is read before it is
 * read: the arc says «about half» while the eye is still arriving, and the digits confirm it.
 *
 * Pure presentation — the number is handed in, nothing is fetched, nothing is computed here beyond the
 * geometry.
 */
function RateRing({ pct }: { pct: number }) {
  const safe = Math.max(0, Math.min(100, Math.round(pct)))
  // Drawn empty first and given its value a frame later, so the CSS transition on .lux-ring-arc fills
  // the arc — one render of this ring rather than one render of the whole panel per frame.
  const [drawn, setDrawn] = useState(0)
  useEffect(() => {
    const r = requestAnimationFrame(() => setDrawn(safe))
    return () => cancelAnimationFrame(r)
  }, [safe])
  const R = 26
  const C = 2 * Math.PI * R
  // Below half the day is going badly and the ring should say so without anyone reading the label.
  const stroke = safe >= 75 ? 'var(--ok-t)' : safe >= 50 ? '#3B82F6' : 'var(--clay)'

  return (
    <span className="lux-ring" role="img" aria-label={`Bugünkü iştirak ${safe}%`}>
      <svg width="64" height="64" viewBox="0 0 64 64">
        <circle cx="32" cy="32" r={R} fill="none" stroke="rgba(0,0,0,0.06)" strokeWidth="6" />
        <circle
          cx="32" cy="32" r={R} fill="none" stroke={stroke} strokeWidth="6" strokeLinecap="round"
          strokeDasharray={C}
          strokeDashoffset={C * (1 - drawn / 100)}
          transform="rotate(-90 32 32)"
          className="lux-ring-arc"
        />
      </svg>
      <b className="lux-ring-n"><CountUp value={safe} suffix="%" /></b>
    </span>
  )
}

export function DashboardPage() {
  const navigate = useNavigate()
  // Everything the panel shows for today comes from here; `rows` below is this, narrowed to the
  // branch in view.
  const [allRows, setAllRows] = useState<DayAttendanceRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [openBucket, setOpenBucket] = useState<Bucket | null>(null)
  const [actions, setActions] = useState({ open: 0, devices: 0, problems: 0, outsideRadius: 0 })
  const [locations, setLocations] = useState<AdminLocation[]>([])
  // '' = the whole company. With one branch this was a question nobody had; with six, "how many are
  // at work" has six different answers and the panel was only ever giving the sum.
  const [filterLoc, setFilterLoc] = useState('')
  // Which branch the MAP is framed on — framing only, never filtering: the numbers on this page are
  // governed by filterLoc above, and a second control that quietly changed them would be a trap.
  const [mapFocus, setMapFocus] = useState<string | null>(null)
  // The activity list is the whole day and scrolls; on a busy morning that is 300 rows, and «where is
  // Rəşad» is answered by typing four letters rather than by scrolling.
  const [feedQuery, setFeedQuery] = useState('')

  useEffect(() => {
    asAnswer(getAdminLocations()).then(({ status, data }) => {
      if (status === 200 && Array.isArray(data)) setLocations(data)
    })
  }, [])

  usePolling(async () => {
    const [today, open, devices, problems] = await Promise.all([
      asAnswer(getToday()),
      asAnswer(getOpenRecords()),
      asAnswer(getPendingDeviceChanges()),
      asAnswer(getProblems(todayIso(), todayIso())),
    ])
    if (today.status === 200 && Array.isArray(today.data)) {
      setAllRows(today.data)
      setError(null)
    } else if (today.status === 403) setError('İcazəniz yoxdur')
    else setError('Məlumat yüklənmədi')
    // A number that did not come keeps its last value: 0 would say that nothing waits.
    setActions((last) => ({
      open: Array.isArray(open.data) ? open.data.length : last.open,
      devices: Array.isArray(devices.data) ? devices.data.length : last.devices,
      problems: problems.data && 'rejectedCount' in problems.data ? problems.data.rejectedCount : last.problems,
      // The breakdown, not just the total: «two people stood outside the fence» is a different job
      // from «two people were refused», and the attention list is read as a to-do.
      outsideRadius: problems.data && 'summary' in problems.data
        ? (problems.data.summary.find((s) => s.reason === 'OutsideRadius')?.count ?? 0)
        : last.outsideRadius,
    }))
  }, 30_000)

  // One filter, applied once. Every tile, the rate, the hero number, the activity feed and the map
  // all read `rows`, so narrowing it here is the whole feature — and there is no second place that
  // can be forgotten when a tile is added next month.
  const rows = useMemo(
    () => (filterLoc ? allRows.filter((r) => r.locationId === filterLoc) : allRows),
    [allRows, filterLoc],
  )

  const activity = useMemo(() => {
    const ev: { id: string; empId: string; name: string; loc: string; type: 'in' | 'out'; visitId?: string | null; at: string }[] = []
    for (const r of rows) {
      if (r.checkInAtUtc) ev.push({ id: r.employeeId + 'i', empId: r.employeeId, name: r.employeeName, loc: r.locationName, type: 'in', at: r.checkInAtUtc })
      if (r.checkOutAtUtc) ev.push({ id: r.employeeId + 'o', empId: r.employeeId, name: r.employeeName, loc: r.locationName, type: 'out', at: r.checkOutAtUtc })
      // Səyyar ziyarət — posteri olmayan sahəyə GPS + selfi ilə giriş. Lentdə görünmürdü: işçi bütün
      // günü sahədə işləyirdi, «canlı hərəkət» isə onu heç vaxt göstərmirdi.
      // Vaxt eyni olanda təkrarlamırıq — sahə çıxışı bəzən günün öz qeydini bağlayır
      // (ClosedByFieldVisit), onda hadisə artıq yuxarıda əlavə olunub.
      if (r.fieldCheckInAtUtc && r.fieldCheckInAtUtc !== r.checkInAtUtc)
        ev.push({ id: r.employeeId + 'fi', empId: r.employeeId, name: r.employeeName, loc: r.locationName, type: 'in', visitId: r.fieldVisitId, at: r.fieldCheckInAtUtc })
      if (r.fieldCheckOutAtUtc && r.fieldCheckOutAtUtc !== r.checkOutAtUtc)
        ev.push({ id: r.employeeId + 'fo', empId: r.employeeId, name: r.employeeName, loc: r.locationName, type: 'out', visitId: r.fieldVisitId, at: r.fieldCheckOutAtUtc })
    }
    // The whole day, newest first — the panel scrolls (see .lux-feed), so every check-in and
    // check-out of today is here, not just the last handful. The cap is only a DOM backstop.
    return ev.sort((a, b) => (a.at < b.at ? 1 : -1)).slice(0, 500)
  }, [rows])

  // Counted by the SAME function the board counts with, for the same reason PILL_BUCKET is a map
  // rather than a rule: this was a second implementation, and it drifted. See todayCounts.ts.
  const counts = useMemo(() => countToday(rows), [rows])
  const total = rows.length
  const onLeaveTotal = counts.sick + counts.onLeave + counts.unpaid + counts.trip
  // Aktivləşdirməmişlər bu gün gözlənilənlərə DAXİL DEYİL — telefonları hələ paylanmayıb, iştirak
  // faizinin məxrəcində olmaları faizi mənasız edərdi.
  // «Gözlənilir» is not expected YET (PendingRule): counting it as expected-but-absent made the morning
  // rate read low for every shift that starts later in the day — the server's trend already agrees.
  // «Elastik qrafik» with no scan: nobody was due, so they are not in the rate's denominator either.
  const notExpected = counts.dayOff + counts.flexNoScan + onLeaveTotal + counts.permission + counts.onboarding + counts.pending
  const expected = total - notExpected
  const attended = counts.present + counts.incomplete
  const overallRate = expected ? Math.round((attended / expected) * 100) : 0

  /**
   * What needs a person today — the same queues the action strip listed, said in sentences.
   *
   * Only the non-empty ones appear. A permanent row reading «0 radius pozuntusu» is a line the reader
   * learns to skip, and then skips on the morning it says 14.
   *
   * There is no «N nəfər gecikir» row, which the design asked for. This product has no lateness
   * figure and is not growing one: every employee has their own hours, so a single «gecikmə» count
   * compares people against a clock they were never on. The first row answers the same morning
   * question with a number this company does keep — who has not come at all.
   */
  const faceFlagged = rows.filter((r) => faceIsFlagged(r.faceMatchStatus)).length
  const silentSites = useMemo(() => {
    if (filterLoc) return []
    const seen = new Map<string, { name: string; any: boolean }>()
    for (const r of rows) {
      const hit = seen.get(r.locationId)
      const scanned = !!(r.checkInAtUtc ?? r.fieldCheckInAtUtc)
      if (hit) hit.any = hit.any || scanned
      else seen.set(r.locationId, { name: r.locationName, any: scanned })
    }
    return [...seen.values()].filter((s) => !s.any).map((s) => s.name)
  }, [rows, filterLoc])

  const attention = ([
    {
      key: 'absent', n: counts.absent, tint: 'clay', Icon: IconUserX, to: '/admin/today?status=absent',
      title: `${counts.absent} nəfər bu gün gəlməyib`,
      detail: 'Lövhədə səbəb yazmaq və ya qayıbı geri almaq olar',
    },
    {
      key: 'face', n: faceFlagged, tint: 'clay', Icon: IconAlert, to: '/admin/today',
      title: `${faceFlagged} üz uyğunsuzluğu var`,
      detail: 'Giriş şəkli referansla uyuşmayan skanlar — yoxlanmalıdır',
    },
    {
      key: 'radius', n: actions.outsideRadius, tint: 'amber', Icon: IconMapPin, to: '/admin/problems',
      title: `${actions.outsideRadius} radius pozuntusu`,
      detail: 'İş yerindən kənarda qeydə alınan skanlar rədd edilib',
    },
    {
      key: 'open', n: actions.open, tint: 'amber', Icon: IconClock, to: '/admin/open-records',
      title: `${actions.open} gün çıxışsız qalıb`,
      detail: 'Bağlanmayan gün sıfır saat sayılır — bağlamaq lazımdır',
    },
    {
      key: 'devices', n: actions.devices, tint: 'blue', Icon: IconPhone, to: '/admin/device-changes',
      title: `${actions.devices} cihaz təsdiqi gözləyir`,
      detail: 'Telefonunu dəyişən işçi təsdiq olunana qədər skan edə bilmir',
    },
    {
      key: 'silent', n: silentSites.length, tint: 'slate', Icon: IconBuilding, to: '/admin/today',
      title: `${silentSites.length} filial bu gün skan görməyib`,
      detail: silentSites.slice(0, 3).join(', ') + (silentSites.length > 3 ? ' və b.' : ''),
    },
  ]).filter((a) => a.n > 0)

  /**
   * The branch that turned out best and worst today.
   *
   * Only branches with somebody EXPECTED are compared: a site whose whole crew is on its day off
   * would otherwise come out at 0% and be named the worst in the company every Sunday.
   */
  const perf = useMemo(() => {
    const by = new Map<string, { id: string; name: string; expected: number; onDuty: number; absent: number }>()
    for (const r of allRows) {
      const notDue = r.status === 'DayOff' || r.status === 'OnLeave' || r.status === 'Permission'
        || r.status === 'Onboarding' || r.status === 'Pending'
      const hit = by.get(r.locationId) ?? { id: r.locationId, name: r.locationName, expected: 0, onDuty: 0, absent: 0 }
      if (!notDue) {
        hit.expected++
        if (r.status === 'Absent') hit.absent++; else hit.onDuty++
      }
      by.set(r.locationId, hit)
    }
    const scored = [...by.values()]
      .filter((b) => b.expected >= 3)
      .map((b) => ({ ...b, pct: Math.round((b.onDuty / b.expected) * 100) }))
      .sort((a, b) => b.pct - a.pct || b.expected - a.expected)
    if (scored.length < 2) return null
    return { best: scored[0], worst: scored[scored.length - 1] }
  }, [allRows])

  // On duty RIGHT NOW = checked in and not yet out. The hero number.
  const onDutyNow = counts.incomplete

  // Sites for the map: each location joined with how many of its people are on duty now.
  const sites = useMemo<DashSite[]>(() => {
    return locations
      .filter((l) => l.isActive && Number.isFinite(l.latitude) && Number.isFinite(l.longitude))
      .filter((l) => !filterLoc || l.id === filterLoc)
      .map((l) => {
        const mine = rows.filter((r) => r.locationId === l.id)
        return {
          id: l.id,
          name: l.name,
          lat: l.latitude,
          lng: l.longitude,
          radiusMeters: l.radiusMeters,
          onDuty: mine.filter((r) => r.status === 'Incomplete').length,
          staff: mine.length,
        }
      })
  }, [locations, rows, filterLoc])

  // Individual people, plotted where they actually scanned in (green = on duty, blue = left). Only
  // those whose check-in position is known; the rest fall back to the site marker inside the map.
  const people = useMemo<DashPerson[]>(() => {
    const office = rows
      .filter((r) => r.checkInLatitude != null && r.checkInLongitude != null)
      .map((r) => ({
        id: r.employeeId,
        name: r.employeeName,
        lat: r.checkInLatitude as number,
        lng: r.checkInLongitude as number,
        onDuty: r.status === 'Incomplete',
        siteName: r.locationName,
      }))
    // Field/mobile workers ([[field-visit-mobile-attendance]]) — plotted where they field-checked-in
    // (no office scan). Green while still on site (no field check-out yet), blue once they've left.
    const field = rows
      .filter((r) => r.checkInLatitude == null && r.fieldCheckInLatitude != null && r.fieldCheckInLongitude != null)
      .map((r) => ({
        id: r.employeeId,
        name: r.employeeName,
        lat: r.fieldCheckInLatitude as number,
        lng: r.fieldCheckInLongitude as number,
        onDuty: !r.fieldCheckOutAtUtc,
        siteName: 'Sahə ziyarəti',
      }))
    return [...office, ...field]
  }, [rows])

  // --- period sparkline -------------------------------------------------------
  // Two presets people actually ask for — 14 gün / 1 ay — plus "Əl ilə" for any other window.
  const [mode, setMode] = useState<'14' | 'month' | 'manual'>('14')
  const [manual, setManual] = useState<{ from: string; to: string }>({ from: daysAgoIso(13), to: todayIso() })
  const [report, setReport] = useState<DashboardReport | null>(null)

  const range = mode === '14'
    ? { from: daysAgoIso(13), to: todayIso() }
    : mode === 'month'
      ? { from: daysAgoIso(29), to: todayIso() }
      : manual

  useEffect(() => {
    // An answer that comes after another period or branch was chosen is not the one asked for.
    let live = true
    // The endpoint has always taken a locationId — the panel simply never sent one.
    void asAnswer(getDashboard(range.from, range.to, filterLoc || undefined)).then(({ status, data }) => {
      if (live && status === 200 && data && 'trend' in data) setReport(data)
    })
    return () => { live = false }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mode, manual.from, manual.to, filterLoc])

  const spark = useMemo(() => (report?.trend ?? []).map((t) => t.attendanceRate), [report])
  // Direction of travel: the second half of the window against the first. A rising second half is ▲.
  const delta = useMemo(() => {
    if (spark.length < 4) return 0
    const mid = Math.floor(spark.length / 2)
    const a = spark.slice(0, mid).reduce((s, v) => s + v, 0)
    const b = spark.slice(mid).reduce((s, v) => s + v, 0)
    if (a === 0) return b > 0 ? 100 : 0
    return Math.round(((b - a) / a) * 100)
  }, [spark])

  const bucketRows = openBucket ? rows.filter((r) => rowInBucket(r, openBucket)).sort((a, b) => a.employeeName.localeCompare(b.employeeName)) : []
  const openPill = (b: Bucket) => setOpenBucket((cur) => (cur === b ? null : b))

  // Name or branch, folded — the same match the rest of the product uses for Azerbaijani text.
  const shownActivity = useMemo(() => {
    return activity.filter((e) => matchesSearch(feedQuery, e.name, e.loc))
  }, [activity, feedQuery])

  // The board hangs on a wall in Baku; it shows Baku's time whatever the machine driving it thinks.

  return (
    <div className="lux">
      {/* Header — title, live pill, clock. */}
      <header className="lux-head lux-rise lux-d1">
        <div>
          <div className="lux-title">İdarəetmə paneli</div>
          <div className="lux-sub">
            {filterLoc
              ? `${locations.find((l) => l.id === filterLoc)?.name ?? 'Filial'} · canlı davamiyyət`
              : 'Bütün filiallar · canlı davamiyyət'}
          </div>
        </div>
        <div className="lux-head-r">
          {/* Sits with the clock rather than above the tiles: it changes what every number on the
              page means, so it belongs where the page says what it is showing. */}
          {locations.length > 1 && (
            <select
              className="inp"
              value={filterLoc}
              onChange={(e) => setFilterLoc(e.target.value)}
              aria-label="Filial"
            >
              <option value="">Bütün filiallar</option>
              {locations.filter((l) => l.isActive).map((l) => (
                <option key={l.id} value={l.id}>{l.name}</option>
              ))}
            </select>
          )}
          <span className="lux-live"><i />CANLI</span>
          {/* Its own component: the seconds tick re-renders a timestamp, not the panel (components/LiveNumbers). */}
          <LiveClock className="lux-clock" />
        </div>
      </header>

      {error && <div className="fb fb-err" style={{ marginBottom: 14 }}><IconX /><span>{error}</span></div>}

      {/* Hero — the big "on duty now" number + a compact stat strip. */}
      <section className="lux-hero lux-rise lux-d2">
        <div className="lux-hero-main">
          <div className="lux-hero-label">İndi iş başında</div>
          <div className="lux-hero-num"><CountUp value={onDutyNow} /><span className="lux-hero-unit">nəfər</span></div>
          <div className="lux-hero-note"><CountUp value={total} /> <span data-words="işçidən indi">işçidən</span> <CountUp value={onDutyNow} /> nəfər hazırda işdədir</div>
        </div>
        {/* One number leads; the day's rate is the SHAPE beside it. As bare text in the corner it was
            a second figure competing with the first — as a ring it is read before it is read, and the
            arc says «about half» before anyone parses «54%». */}
        <div className="lux-hero-rate">
          <RateRing pct={overallRate} />
          <span className="lux-hero-rate-l">bugünkü iştirak</span>
        </div>
      </section>

      {/* Buckets as tappable pills. Order per request: Ümumi işçi first (leftmost), Tamamlayıb last
          (rightmost); the day's live states sit between. Leave/permission/rest appear only when > 0. */}
      <section className="lux-pills lux-rise lux-d3">
        <Pill tone="slate" n={<CountUp value={total} />} label="Ümumi işçi" active={openBucket === 'total'} onClick={() => openPill('total')} />
        <Pill tone={DAY_TONE.atWork} n={<CountUp value={onDutyNow} />} label="İşdə" active={openBucket === 'in'} onClick={() => openPill('in')} />
        <Pill tone={DAY_TONE.absent} n={<CountUp value={counts.absent} />} label="Qayıb" active={openBucket === 'absent'} onClick={() => openPill('absent')} />
        {counts.pending > 0 && <Pill tone={DAY_TONE.pending} n={counts.pending} label="Gözlənilir" active={openBucket === 'pending'} onClick={() => openPill('pending')} />}
        {counts.onboarding > 0 && <Pill tone={DAY_TONE.onboarding} n={counts.onboarding} label="Aktivləşdirməyib" active={openBucket === 'onboarding'} onClick={() => openPill('onboarding')} />}
        {counts.sick > 0 && <Pill tone={DAY_TONE.sick} n={counts.sick} label="Xəstəlik" active={openBucket === 'sick'} onClick={() => openPill('sick')} />}
        {counts.onLeave > 0 && <Pill tone={DAY_TONE.vacation} n={counts.onLeave} label="Məzuniyyət" active={openBucket === 'vacation'} onClick={() => openPill('vacation')} />}
        {counts.unpaid > 0 && <Pill tone={DAY_TONE.unpaid} n={counts.unpaid} label="Ödənişsiz" active={openBucket === 'unpaid'} onClick={() => openPill('unpaid')} />}
        {counts.permission > 0 && <Pill tone={DAY_TONE.permission} n={counts.permission} label="İcazə" active={openBucket === 'permission'} onClick={() => openPill('permission')} />}
        {counts.trip > 0 && <Pill tone={DAY_TONE.trip} n={counts.trip} label="Ezamiyyət" active={openBucket === 'trip'} onClick={() => openPill('trip')} />}
        {/* The one somebody DECIDED, first and only when there is one — that is what a manager files
            the record to be able to see. The roster's own day off follows it, and says so. */}
        {counts.rest > 0 && <Pill tone={DAY_TONE.rest} n={counts.rest} label="İstirahət (təyin edilmiş)" active={openBucket === 'rest'} onClick={() => openPill('rest')} />}
        {counts.dayOff > 0 && <Pill tone={DAY_TONE.dayOff} n={counts.dayOff} label="Həftəlik istirahət" active={openBucket === 'dayOff'} onClick={() => openPill('dayOff')} />}
        {counts.flexNoScan > 0 && <Pill tone={DAY_TONE.flexNoScan} n={counts.flexNoScan} label="Sərbəst qrafik, giriş yoxdur" active={openBucket === 'flexNoScan'} onClick={() => openPill('flexNoScan')} />}
        <Pill tone={DAY_TONE.done} n={<CountUp value={counts.present} />} label="Tamamlayıb" active={openBucket === 'done'} onClick={() => openPill('done')} />
      </section>

      {/* Tapping a pill opens the matching employee list right here. */}
      {openBucket && (
        <div className="card lux-list lux-rise">
          <div className="lux-list-head">
            <b>{BUCKET_LABEL[openBucket]}</b>
            <span className="muted">{bucketRows.length} nəfər</span>
            <button className="btn btn-sm" onClick={() => setOpenBucket(null)} aria-label="Bağla"><IconX /></button>
          </div>
          {bucketRows.length === 0 ? (
            <div className="muted" style={{ padding: '10px 16px' }}>Siyahı boşdur.</div>
          ) : (
            <div className="lux-list-body">
              {bucketRows.map((r) => (
                <div className="lux-list-row" key={r.employeeId}>
                  <span className="lux-list-nm"><EmployeeLink id={r.employeeId} name={r.employeeName} /></span>
                  <span className="muted lux-list-loc">{r.locationName}</span>
                  <span className="mono lux-list-t">
                    {r.checkInAtUtc ? fmtTime(r.checkInAtUtc) : '—'}
                    {r.checkOutAtUtc ? ` – ${fmtTime(r.checkOutAtUtc)}` : ''}
                  </span>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {/* Map + live feed, side by side. */}
      <section className="lux-grid lux-rise lux-d4">
        <div className="card lux-panel">
          <div className="lux-panel-h">
            <span>Filiallar</span>
            {/* Framing, not filtering: the page's own branch filter (up beside the clock) decides what
                the numbers COUNT, and a second control that looked like it did the same thing would
                be the duplication this screen has just been cleared of. This one only flies the map —
                with twenty-two sites, finding one by eye is the actual difficulty. */}
            {sites.length > 1 ? (
              <select
                className="inp lux-map-jump"
                value=""
                onChange={(e) => { setMapFocus(e.target.value || null); e.currentTarget.value = '' }}
                aria-label="Xəritədə filiala yaxınlaş"
              >
                <option value="">Filiala yaxınlaş…</option>
                {sites.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
              </select>
            ) : (
              <span className="muted">nöqtənin böyüklüyü — hazırda işdə olanların sayı</span>
            )}
          </div>
          {sites.length > 0 || people.length > 0 ? (
            <DashboardMap sites={sites} people={people} focusSiteId={mapFocus} />
          ) : (
            <div className="muted" style={{ padding: 24 }}>Koordinatı olan aktiv filial yoxdur.</div>
          )}
        </div>

        <div className="card lux-panel">
          <div className="lux-panel-h">
            <span>Son fəaliyyət</span>
            {activity.length > 0 && (
              <span className="lux-feed-tools">
                <input
                  className="inp lux-feed-find"
                  type="search"
                  value={feedQuery}
                  onChange={(e) => setFeedQuery(e.target.value)}
                  placeholder="Ad axtar…"
                  aria-label="Fəaliyyətdə axtar"
                />
                <span className="muted">{shownActivity.length} hərəkət</span>
              </span>
            )}
          </div>
          {activity.length === 0 ? (
            <div className="muted" style={{ padding: '10px 16px' }}>Bu gün hələ hərəkət yoxdur</div>
          ) : shownActivity.length === 0 ? (
            // A search that matches nothing must SAY so. Without this the panel simply emptied, which
            // reads as "there was no activity today" — the opposite of what the filter just did.
            <div className="muted" style={{ padding: '10px 16px' }}>
              «{feedQuery}» üzrə nəticə yoxdur
            </div>
          ) : (
            <div className="lux-feed">
              {shownActivity.map((e, i) => (
                <div key={e.id} className={`lux-feed-row${i === 0 ? ' is-new' : ''}`}>
                  <span className="lux-feed-dot" style={{ background: e.type === 'in' ? 'var(--ok-t)' : 'var(--blue)' }} />
                  <span className="lux-feed-nm"><EmployeeLink id={e.empId} name={e.name} /></span>
                  <span className="muted lux-feed-a">
                    {e.visitId ? '📍 ' : ''}{e.type === 'in' ? 'giriş' : 'çıxış'} ·{' '}
                    {/* An ərazi row is a way IN, not a label: one click opens that visit — where it
                        was, how far from the target, the selfies, the checklist. The visit is where
                        the answer to "was he really there" lives, and it was two screens away. */}
                    {e.visitId
                      ? <Link className="lux-feed-link" to={`/admin/field-visits?v=${e.visitId}`} title="Ərazi ziyarətini aç">ərazi</Link>
                      : e.loc}
                  </span>
                  <span className="mono lux-feed-t">{fmtTime(e.at)}</span>
                </div>
              ))}
            </div>
          )}
        </div>
      </section>

      {/* Attendance sparkline with a selectable window. */}
      <section className="card lux-panel lux-trend lux-rise lux-d5" style={{ marginBottom: 16 }}>
        <div className="lux-panel-h">
          <span>Davamiyyət faizi</span>
          <div className="lux-spanpick">
            <button className={`lux-chip${mode === '14' ? ' active' : ''}`} onClick={() => setMode('14')}>14 gün</button>
            <button className={`lux-chip${mode === 'month' ? ' active' : ''}`} onClick={() => setMode('month')}>1 ay</button>
            <button className={`lux-chip${mode === 'manual' ? ' active' : ''}`} onClick={() => setMode('manual')}>Əl ilə</button>
          </div>
        </div>
        {mode === 'manual' && (
          <div style={{ padding: '0 18px 6px' }}>
            <DateRangePicker
              from={manual.from}
              to={manual.to}
              onApply={(f, t) => setManual({ from: f, to: t })}
            />
          </div>
        )}
        <div className="lux-spark-row">
          <div className="lux-spark-delta">
            <span className={delta > 0 ? 'up' : delta < 0 ? 'down' : 'flat'}>
              {delta > 0 ? '▲' : delta < 0 ? '▼' : '■'} {Math.abs(delta)}%
            </span>
            <span className="muted">{mode === 'month' ? 'son ay' : mode === '14' ? 'son 14 gün' : 'seçilmiş aralıq'}</span>
          </div>
          <Sparkline points={spark} />
        </div>
      </section>

      {/* Attention + branch performance, side by side.

          Only the first and the last two rows follow the branch filter: they are counted from `rows`.
          The middle ones come from endpoints that do not carry a branch at all — the problems report
          returns totals, and the device queue has no location on it — so rather than filter one and
          silently leave two company-wide next to a branch name, the panel says which it is. A wrong
          count under a filter is worse than an honest unfiltered one. */}
      <section className="lux-bottom lux-rise lux-d5">
        <div className="card dash-attn">
          <div className="dash-attn-h">
            <div>
              <div className="dash-attn-t">Diqqət tələb edir</div>
              <div className="dash-attn-s">
                Gəlməyənlər, üz uyğunsuzluğu, radius pozuntusu və skan görməyən filiallar
                {filterLoc && ' · bəziləri bütün filiallar üzrə'}
              </div>
            </div>
            <span className={`dash-pri ${attention.length === 0 ? 'ok' : 'hot'}`}>
              {attention.length === 0 ? 'Təmiz' : `${attention.length} məsələ`}
            </span>
          </div>
          <div className="dash-attn-l">
            {attention.map((a) => (
              <button key={a.key} className="dash-attn-i" onClick={() => navigate(a.to)}>
                <span className={`dash-attn-ic att-t-${a.tint}`}><a.Icon /></span>
                <span className="dash-attn-tx">
                  <span className="dash-attn-n">{a.title}</span>
                  <span className="dash-attn-d">{a.detail}</span>
                </span>
                <span className={`dash-attn-b att-t-${a.tint}`}>Bax</span>
              </button>
            ))}
            {attention.length === 0 && (
              <div className="dash-attn-ok">
                <IconCheck />
                <span>Bu gün diqqət tələb edən heç nə yoxdur.</span>
              </div>
            )}
          </div>
        </div>

        {/* Best and worst branch by TURNOUT — not by lateness. This product has no lateness figure
            and will not grow one: every employee has their own hours, so a single «gecikmə» number
            across branches compares people against clocks they were never on. The second column is
            Qayıb, which is the same question answered with a number this company actually keeps. */}
        <div className="card dash-perf">
          <div className="dash-attn-h">
            <div>
              <div className="dash-attn-t">Filial performansı</div>
              <div className="dash-attn-s">İştirak faizi və qayıb sayı ilə ən yaxşı və ən zəif filiallar</div>
            </div>
            <span className="dash-pri calm">Ən yaxşı / ən zəif</span>
          </div>
          {perf
            ? (
              <div className="dash-perf-c">
                {([
                  { ...perf.best, kind: 'best' as const, label: 'Ən yaxşı', note: 'ən yaxşı nəticə' },
                  { ...perf.worst, kind: 'worst' as const, label: 'Ən zəif', note: 'ən zəif nəticə' },
                ]).map((b) => (
                  <button
                    key={b.kind}
                    className="dash-perf-i"
                    onClick={() => setFilterLoc(b.id)}
                    title={`${b.name} filialına keç`}
                  >
                    <span className="dash-perf-h">
                      <span className="dash-perf-k">
                        <i className={b.kind === 'best' ? 'ok' : 'bad'} />{b.label}
                      </span>
                      <span className={`dash-pri ${b.kind === 'best' ? 'ok' : 'hot'}`}>{b.pct}%</span>
                    </span>
                    <span className="dash-perf-nm">{b.name}</span>
                    <span className="dash-perf-m">
                      <span>
                        <span className="dash-perf-ml">İştirak faizi</span>
                        <span className="dash-perf-mv">{b.pct}%</span>
                      </span>
                      <span>
                        <span className="dash-perf-ml">Qayıb</span>
                        <span className="dash-perf-mv">{b.absent}</span>
                      </span>
                    </span>
                    <span className={`dash-perf-f ${b.kind === 'best' ? 'ok' : 'bad'}`}>
                      {b.onDuty} işdə · {b.note}
                    </span>
                  </button>
                ))}
              </div>
            )
            : (
              <div className="dash-attn-ok">
                <span>Müqayisə üçün ən azı iki filialda işçi olmalıdır.</span>
              </div>
            )}
        </div>
      </section>

      {/* Leadership statistics — its own period, branch filter and data source (/api/reports/hr-stats). */}
      <HrStatsSection />
    </div>
  )
}

function Pill({ tone, n, label, active, onClick }:
  { tone: DayTone; n: ReactNode; label: string; active?: boolean; onClick?: () => void }) {
  return (
    <button className={`lux-pill ${tone}${active ? ' active' : ''}${onClick ? '' : ' static'}`} onClick={onClick} disabled={!onClick}>
      <span className="lux-pill-n">{n}</span>
      <span className="lux-pill-l">{label}</span>
    </button>
  )
}
