import { useEffect, useRef, useState } from 'react'
import { getGroupOverview, getHqPhoto, type GroupOverview, type HqPhoto } from '../../api/hq'
import { PhotoCompareModal } from '../../components/PhotoCompareModal'
import { SiteMap } from './SiteMap'
import 'leaflet/dist/leaflet.css'
import './hq.css'
import { COMPANY_TZ } from '../../lib/format'
import { clearToken, getImpersonation, exitImpersonation } from '../../api/client'
import { CompanyDrawer } from './CompanyDrawer'
import { NotStartedDrawer } from './NotStartedDrawer'
import { BranchesDrawer } from './BranchesDrawer'
import { PersonDrawer } from './PersonDrawer'
import { fmt, timeOf } from './format'

/**
 * The Baku clock, isolated in its own component ON PURPOSE.
 *
 * It ticks every second, and a second's tick used to re-render the entire board with it. That was
 * free while the feed held fourteen rows. It stopped being free the day the feed became the whole
 * day's register: at ~750 events that is thousands of nodes reconciled every second, next to a
 * Leaflet map and an SVG trend — the board went from live to sluggish, and on a phone it locked up.
 *
 * A component that owns its own state re-renders only itself. The clock is the only thing on this
 * screen that changes every second, so it is the only thing that should redraw every second.
 */
function BakuClock() {
  const [now, setNow] = useState(() => new Date())
  useEffect(() => {
    const t = setInterval(() => setNow(new Date()), 1000)
    return () => clearInterval(t)
  }, [])
  return (
    <span className="hq-clock hq-num">
      {now.toLocaleTimeString('az-AZ', { hour: '2-digit', minute: '2-digit', second: '2-digit', timeZone: COMPANY_TZ })}
    </span>
  )
}

/** Refresh cadence. Fast enough that a figure visibly moves while someone watches, slow enough that
 *  the board is not hammering the API all day on a wall screen. */
const REFRESH_MS = 20_000

/**
 * Feed rows put in the DOM at once.
 *
 * The payload carries the whole day — the director asked for everyone, and «everyone» is right: a
 * board that shows the last fourteen events cannot answer "did Elnur come in". But everyone in the
 * DOM is a different thing from everyone in the data. At ~750 events, rendering them all made the
 * board sluggish and locked it up on a phone.
 *
 * So the data stays whole and the SCREEN is windowed: the newest rows, a box to search the rest by
 * name, company or site, and a button for more. Searching is also the better answer to "find one
 * person" than a list of 750 rows they would have to scroll.
 */
const FEED_PAGE = 60

/** One accent per company, assigned in creation order. Colours rather than logos: there are no logo
 *  files, and three flat accents stay legible from the back of a room where crests do not. */
const ACCENTS = ['#7CB342', '#38BDF8', '#F59E0B', '#A78BFA', '#F472B6']

/** Counts from the previous value to the new one. The movement is the point: it is what tells a
 *  viewer the number is live rather than a screenshot. */
function useCountUp(target: number, duration = 900): number {
  const [value, setValue] = useState(target)
  const fromRef = useRef(target)

  useEffect(() => {
    if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) {
      fromRef.current = target
      setValue(target)
      return
    }
    const from = fromRef.current
    const start = performance.now()
    let raf = 0
    const tick = (now: number) => {
      const t = Math.min(1, (now - start) / duration)
      const eased = 1 - Math.pow(1 - t, 3)
      setValue(from + (target - from) * eased)
      if (t < 1) raf = requestAnimationFrame(tick)
      else fromRef.current = target
    }
    raf = requestAnimationFrame(tick)
    return () => cancelAnimationFrame(raf)
  }, [target, duration])

  return value
}

/** Weekday names, index 0 = Sunday, as JS getDay() returns them. */
const DAY_AZ = ['B', 'B.e', 'Ç.a', 'Ç', 'C.a', 'C', 'Ş']
const MONTH_AZ = ['Yan', 'Fev', 'Mar', 'Apr', 'May', 'İyn', 'İyl', 'Avq', 'Sen', 'Okt', 'Noy', 'Dek']

/**
 * Read a 'YYYY-MM-DD' as a calendar date, not as an instant.
 *
 * `new Date('2026-09-04')` is parsed as UTC midnight and then read back in local time, so west of
 * Greenwich it is the 3rd. These are company calendar days — the string means the day it spells.
 */
function calendarDay(iso: string): Date {
  const [y, m, d] = iso.split('-').map(Number)
  return new Date(y, m - 1, d)
}

/**
 * Fourteen days of group attendance.
 *
 * Hand-drawn rather than pulled from a chart library: this needs a few lines of SVG, and a
 * dependency would have to be styled back down to this anyway.
 *
 * It was a bare green line — no scale, no dates, nothing to hover. A director could see that
 * something dipped and had no way to learn which day or by how much, which makes the dip a worry
 * rather than a fact. Now it carries a scale on the left, the day under each point, and the number
 * on hover.
 *
 * ONE DELIBERATE DEPARTURE from the obvious: only SUNDAY is shaded, not Saturday.
 * At these companies Saturday is a working day — the branches' WorkDaysMask is 126, which is
 * Monday-to-Saturday — so shading it as "weekend" would explain a dip that is not there and hide the
 * absence of one that is. And the tooltip says «bazar günü», a fact about the calendar, rather than
 * «istirahət günü», a claim about a roster that varies by branch and by person.
 */
function TrendArea({ points }: { points: { date: string; present: number }[] }) {
  const [hover, setHover] = useState<number | null>(null)

  const W = 800
  const H = 220
  const PAD_L = 44
  const PAD_R = 20
  const PAD_T = 18
  const PAD_B = 40

  if (points.length < 2) return <p style={{ color: 'var(--fg-faint)', fontSize: 13 }}>Məlumat toplanır…</p>

  const max = Math.max(1, ...points.map((p) => p.present))
  const plotH = H - PAD_T - PAD_B
  const stepX = (W - PAD_L - PAD_R) / (points.length - 1)
  const y = (v: number) => PAD_T + plotH - (v / max) * plotH
  const coords = points.map((p, i) => [PAD_L + i * stepX, y(p.present)] as const)

  // Catmull-Rom style smoothing: a straight polyline reads as jagged noise at this size, and a
  // curve makes the shape of the fortnight legible at a glance.
  const line = coords.reduce((d, [x, py], i, all) => {
    if (i === 0) return `M ${x} ${py}`
    const [px, ppy] = all[i - 1]
    const cx = (px + x) / 2
    return `${d} C ${cx} ${ppy}, ${cx} ${py}, ${x} ${py}`
  }, '')

  const last = coords[coords.length - 1]
  const hoveredCoord = hover !== null ? coords[hover] : null
  const hoveredPoint = hover !== null ? points[hover] : null

  // A scale in round numbers. Without one the line has a shape and no size — «bir az düşüb» is not
  // something anyone can act on.
  const ticks = [0, 0.25, 0.5, 0.75, 1].map((f) => ({ v: Math.round(max * f), y: y(max * f) }))

  return (
    <div className="hq-trend" onMouseLeave={() => setHover(null)}>
      <svg
        viewBox={`0 0 ${W} ${H}`}
        className="hq-trend-svg"
        onMouseMove={(e) => {
          const box = e.currentTarget.getBoundingClientRect()
          const x = ((e.clientX - box.left) / box.width) * W - PAD_L
          const i = Math.round(x / stepX)
          setHover(i >= 0 && i < points.length ? i : null)
        }}
      >
        <defs>
          <linearGradient id="hq-fill" x1="0" y1="0" x2="0" y2="1">
            <stop offset="0%" stopColor="#7CB342" stopOpacity="0.42" />
            <stop offset="100%" stopColor="#7CB342" stopOpacity="0" />
          </linearGradient>
        </defs>

        {/* Sundays, so a dip that is simply the rest day is not read as a problem. */}
        {points.map((p, i) => (
          calendarDay(p.date).getDay() === 0 ? (
            <rect
              key={`s-${p.date}`}
              x={PAD_L + i * stepX - stepX / 2}
              y={PAD_T}
              width={stepX}
              height={plotH}
              fill="rgba(255,255,255,0.03)"
            />
          ) : null
        ))}

        {ticks.map((t) => (
          <g key={t.v}>
            <line x1={PAD_L} x2={W - PAD_R} y1={t.y} y2={t.y} stroke="rgba(255,255,255,0.06)" strokeWidth={1} />
            <text x={PAD_L - 8} y={t.y + 3.5} textAnchor="end" fill="rgba(238,242,249,0.32)" fontSize={10} className="hq-num">
              {t.v}
            </text>
          </g>
        ))}

        <path d={`${line} L ${last[0]} ${PAD_T + plotH} L ${coords[0][0]} ${PAD_T + plotH} Z`} fill="url(#hq-fill)" />
        <path d={line} fill="none" stroke="#7CB342" strokeWidth={2.5} strokeLinecap="round" />

        {/* The day under each point. Every other one on a narrow chart: fourteen labels at this width
            overlap into a smear, and the shape is what the axis is for. */}
        {points.map((p, i) => {
          const d = calendarDay(p.date)
          const isToday = i === points.length - 1
          if (!isToday && i % 2 !== 0) return null
          return (
            <text
              key={`x-${p.date}`}
              x={PAD_L + i * stepX}
              y={H - 12}
              textAnchor="middle"
              fill={isToday ? '#EEF2F9' : 'rgba(238,242,249,0.42)'}
              fontSize={isToday ? 10.5 : 9.5}
              fontWeight={isToday ? 800 : 600}
              className="hq-num"
            >
              {isToday ? 'bu gün' : `${d.getDate()} ${DAY_AZ[d.getDay()]}`}
            </text>
          )
        })}

        {/* Only today's point is marked — the rest is context, this is where the eye should land. */}
        <circle cx={last[0]} cy={last[1]} r={5} fill="#7CB342" />
        <circle cx={last[0]} cy={last[1]} r={11} fill="#7CB342" opacity={0.22} />

        {hoveredCoord && (
          <g>
            <line
              x1={hoveredCoord[0]} x2={hoveredCoord[0]} y1={PAD_T} y2={PAD_T + plotH}
              stroke="rgba(255,255,255,0.3)" strokeWidth={1.5} strokeDasharray="4 3"
            />
            <circle cx={hoveredCoord[0]} cy={hoveredCoord[1]} r={6} fill="#fff" stroke="#7CB342" strokeWidth={3} />
          </g>
        )}
      </svg>

      {hoveredPoint && hoveredCoord && (
        <div
          className="hq-trend-tip"
          style={{ left: `${(hoveredCoord[0] / W) * 100}%`, top: `${(hoveredCoord[1] / H) * 100}%` }}
        >
          <div className="hq-tip-day">
            {calendarDay(hoveredPoint.date).getDate()} {MONTH_AZ[calendarDay(hoveredPoint.date).getMonth()]}
            {' · '}{DAY_AZ[calendarDay(hoveredPoint.date).getDay()]}
          </div>
          <div className="hq-tip-n"><b>{fmt.format(hoveredPoint.present)}</b> nəfər gəlib</div>
          {calendarDay(hoveredPoint.date).getDay() === 0 && <div className="hq-tip-sun">bazar günü</div>}
        </div>
      )}
    </div>
  )
}

/**
 * Every company in the group on one live screen.
 *
 * Built to be shown, not worked in: the tenant panels answer "how is my company doing today", this
 * answers "how much is actually running on this system". Restricted to the super-admin allowlist,
 * because it is the only screen where the three companies appear together.
 */
/**
 * @param embedded — mounted as the operator console's İcmal rather than standing alone at /hq.
 *   The console already carries the QRLog lockup in its sidebar and the page name in its topbar, so
 *   the board drops its own brand plate there and keeps only what the shell does NOT say: the live
 *   dot, the Baku clock and the fullscreen button.
 */
export function GroupBoardPage({ embedded = false }: { embedded?: boolean } = {}) {
  const [data, setData] = useState<GroupOverview | null>(null)
  const [denied, setDenied] = useState(false)
  const [failed, setFailed] = useState<number | null>(null)
  const [feedQuery, setFeedQuery] = useState('')
  const [feedShown, setFeedShown] = useState(FEED_PAGE)
  /**
   * Which of the summary tiles is open, if any.
   *
   * Only two of the four are pressable, deliberately. A tile that looks pressable and then merely
   * scrolls the page a little teaches the reader that nothing on this board responds — which costs
   * the company cards, where a press does something real. «Şirkət» would only point at the cards
   * directly below it, and a percentage has nowhere at all to go, so both stay plain.
   */
  const [tile, setTile] = useState<'notStarted' | 'branches' | null>(null)
  /** The feed row being looked at — whose day, and in whose company's colour. */
  const [person, setPerson] = useState<{ id: string; accent: string } | null>(null)
  const [photo, setPhoto] = useState<HqPhoto | null>(null)
  const [photoRecordId, setPhotoRecordId] = useState<string | null>(null)
  const [photoBusy, setPhotoBusy] = useState<string | null>(null)

  /** Open the selfie behind one check-in. The URL is minted per press and expires — the object in
   *  storage stays private, and nothing is fetched merely by the button existing. */
  async function openPhoto(recordId: string) {
    setPhotoBusy(recordId)
    const { status, data } = await getHqPhoto(recordId)
    setPhotoBusy(null)
    if (status === 200 && data && 'title' in data) { setPhoto(data); setPhotoRecordId(recordId) }
  }
  const newestRef = useRef<string | null>(null)
  const [isFullscreen, setIsFullscreen] = useState(false)
  // The OPEN company's id, not a copy of its row. The board refreshes every 20 seconds; holding a
  // snapshot would freeze the panel's numbers the moment it opened — on a live board, the one place
  // someone is looking closely would be the one place the figures stopped moving. Resolved against
  // the current payload on every render instead, so the panel counts up with the board behind it.
  const [selectedId, setSelectedId] = useState<string | null>(null)

  // A demo should not begin with someone hunting for F11 — and fullscreen also takes the address bar
  // away, which otherwise shows one company's subdomain above a screen about all three.
  function toggleFullscreen() {
    if (document.fullscreenElement) void document.exitFullscreen()
    else void document.documentElement.requestFullscreen?.()
  }

  useEffect(() => {
    const onChange = () => setIsFullscreen(!!document.fullscreenElement)
    document.addEventListener('fullscreenchange', onChange)
    return () => document.removeEventListener('fullscreenchange', onChange)
  }, [])

  useEffect(() => {
    let alive = true
    async function load() {
      const { status, data } = await getGroupOverview()
      if (!alive) return
      if (status === 403) { setDenied(true); return }
      if (status === 200 && data && 'totals' in data) { setData(data); setFailed(null); return }
      // ANY other answer — 401 on an expired token, a network drop, a 500 — used to fall through to
      // nothing, and the board sat on «Yüklənir…» forever. A spinner that never resolves is the
      // worst of the three outcomes: the reader cannot tell a slow morning from a broken session,
      // and there is nothing on the screen to act on. Only say it once the board has NEVER loaded;
      // a live board that has data already should keep showing it through a blip.
      if (!data || !('totals' in data)) setFailed(status)
    }
    void load()
    const poll = setInterval(() => void load(), REFRESH_MS)
    return () => { alive = false; clearInterval(poll) }
  }, [])

  const totals = data?.totals
  const onDuty = Math.round(useCountUp(totals?.onDuty ?? 0))
  const employees = Math.round(useCountUp(totals?.employees ?? 0))
  const present = Math.round(useCountUp(totals?.present ?? 0))
  const scans = Math.round(useCountUp(totals?.totalScans ?? 0))

  if (denied) {
    // A 403 here has two very different causes, and telling them apart is the difference between a
    // dead end and a working screen. Someone genuinely not on the allowlist needs the sentence. But
    // an operator who is INSIDE a company session is refused for a different reason — the token is a
    // tenant token, not their own — and until this branch existed the board simply told them they
    // were not allowed on their own board, with no way back. That is exactly what happened to the
    // group head at 09:56 today.
    const inside = getImpersonation()
    if (inside) {
      return (
        <div className="hq-gate">
          <p><b>{inside.tenantName}</b> şirkətinin seansındasınız — qrup lövhəsi bu seansda açılmır.</p>
          <button
            type="button"
            className="hq-gate-btn"
            onClick={() => { exitImpersonation(); window.location.reload() }}
          >
            Seansdan çıx və lövhəyə qayıt
          </button>
        </div>
      )
    }
    // An operator's ordinary sign-in (a company subdomain, the app) no longer opens the board's data (SEC-005): only a
    // session from the operator panel does. Say where that is rather than only «not for you».
    return (
      <div className="hq-gate">
        <p>Bu səhifəyə giriş yalnız qrup administratoru üçündür.</p>
        <p>
          Qrup lövhəsi operator panelində açılır:{' '}
          <a href="https://admin.qrlog.az" style={{ color: 'inherit', textDecoration: 'underline' }}>admin.qrlog.az</a>
        </p>
      </div>
    )
  }
  if (!data || !totals) {
    if (failed !== null) {
      // 401 is its own thing: the token expired (a view session's token is short-lived), and the one
      // action that fixes it is signing in again — not waiting, not reloading.
      const expired = failed === 401
      return (
        <div className="hq-gate">
          <p>
            {expired
              ? 'Seansın vaxtı bitib — məlumat gəlmir.'
              : `Məlumat gəlmədi (${failed || 'şəbəkə'}).`}
          </p>
          <button
            type="button"
            className="hq-gate-btn"
            onClick={() => {
              if (expired) { exitImpersonation(); clearToken() }
              window.location.href = expired ? '/login' : '/hq'
            }}
          >
            {expired ? 'Yenidən giriş et' : 'Yenidən yüklə'}
          </button>
        </div>
      )
    }
    return <div className="hq-gate">Yüklənir…</div>
  }

  // The key of the most recent event, so only a genuinely new arrival animates.
  const topKey = data.feed[0] ? `${data.feed[0].fullName}-${data.feed[0].atUtc}` : null
  const isFresh = topKey !== null && topKey !== newestRef.current
  newestRef.current = topKey

  const accentOf = (i: number) => ACCENTS[i % ACCENTS.length]
  // -1 when nothing is open OR the open company has gone from the payload. `sites` carry the same
  // index (companyIndex), so this is also what keeps the panel's branch list correct.
  const selectedIndex = selectedId ? data.companies.findIndex((c) => c.id === selectedId) : -1

  // Searched over the WHOLE day, not over the rows that happen to be on screen — otherwise the box
  // would only search what the reader could already see, which is no help at all.
  const q = feedQuery.trim().toLocaleLowerCase('az-AZ')
  const feed = q
    ? data.feed.filter((f) =>
        f.fullName.toLocaleLowerCase('az-AZ').includes(q) ||
        f.company.toLocaleLowerCase('az-AZ').includes(q) ||
        f.location.toLocaleLowerCase('az-AZ').includes(q))
    : data.feed

  // This week against the one before it, straight out of the fortnight already on screen. Directors
  // read the arrow first and decide from it whether the number is worth reading.
  const half = Math.floor(data.trend.length / 2)
  const mean = (xs: { present: number }[]) => (xs.length ? xs.reduce((a, b) => a + b.present, 0) / xs.length : 0)
  const prevWeek = mean(data.trend.slice(0, half))
  const thisWeek = mean(data.trend.slice(half))
  const deltaPct = prevWeek === 0 ? 0 : Math.round(((thisWeek - prevWeek) / prevWeek) * 100)

  // Everyone the system can see: total staff minus those who have never once opened the app. This is
  // attendancePct's denominator, and it has to be ON SCREEN next to the percentage. It was not, and
  // the board contradicted itself in the only way a director would certainly notice: the header said
  // «656 işçi», the hero said «224 gəlib», and between them sat «68%» — while 224/656 is 34%. The
  // percentage was right and the reader had no way to know why.
  const observed = totals.employees - totals.notStarted
  const emptySites = data.sites.filter((s) => s.onDuty === 0).length
  // Faces the audit could not match or could not find, among today's arrivals. Counted per PERSON,
  // not per row: a check-in and its check-out are two rows about one photograph.
  const suspectToday = new Set(
    data.feed
      .filter((f) => f.kind === 'in' && (f.faceMatchStatus === 'Mismatch' || f.faceMatchStatus === 'NoFace'))
      .map((f) => f.employeeId),
  ).size

  const hero = totals.onDuty > 0
    ? {
        label: 'İndi iş başında',
        value: onDuty,
        // Three facts, three chips. It used to be one sentence — «Bu gün 200 / 337 nəfər işə gəlib —
        // 59% — 320 nəfər tətbiqi hələ açmayıb» — which is the same information and unreadable at
        // the distance this board is actually read from: one run-on line under a 48px number, with
        // the three numbers in it competing rather than separating.
        chips: [
          { tone: 'ok' as const, text: `${fmt.format(totals.present)} / ${fmt.format(observed)} gəlib` },
          { tone: 'info' as const, text: `${totals.attendancePct}% davamiyyət` },
          ...(totals.notStarted > 0
            ? [{ tone: 'warn' as const, text: `${fmt.format(totals.notStarted)} tətbiqi açmayıb` }]
            : []),
        ],
      }
    : totals.present > 0
      ? {
          label: 'Bu gün işə gəldi',
          value: present,
          chips: [
            { tone: 'ok' as const, text: `${fmt.format(totals.present)} / ${fmt.format(observed)} gəlib` },
            { tone: 'info' as const, text: `${totals.attendancePct}% davamiyyət` },
            { tone: 'muted' as const, text: 'iş günü tamamlanıb' },
          ],
        }
      : {
          label: 'Sistemdə qeydiyyatda',
          value: employees,
          chips: [
            { tone: 'muted' as const, text: `${totals.companies} şirkət · ${totals.locations} filial` },
            { tone: 'muted' as const, text: 'bu gün hələ skan olmayıb' },
          ],
        }

  return (
    <div className={embedded ? 'hq hq-embedded' : 'hq'}>
      <div className="hq-inner">
        <header className="hq-head hq-reveal hq-d1">
          <div className="hq-brand">
            {/* The real lockup, on a white plate: the mark is dark navy and would vanish into a dark
                board. With the brand carrying the name, the title beside it no longer has to shout —
                it states what the screen is and hands the emphasis back to the logo. */}
            {!embedded && <>
              <img className="hq-logo" src="/brand/qrlog-logo-sm.png" alt="QRLog" />
              <span className="hq-rule" aria-hidden="true" />
            </>}
            <div>
              <div className="hq-title">Qrup idarəetmə paneli</div>
              <div className="hq-sub">
                {totals.companies} şirkət · {totals.locations} filial · {fmt.format(totals.employees)} işçi
              </div>
            </div>
          </div>
          <div style={{ display: 'flex', alignItems: 'center' }}>
            <span className="hq-live"><i />CANLI</span>
            <BakuClock />
            <button
              type="button"
              className="hq-fs"
              onClick={toggleFullscreen}
              title={isFullscreen ? 'Tam ekrandan çıx' : 'Tam ekran'}
              aria-label={isFullscreen ? 'Tam ekrandan çıx' : 'Tam ekran'}
            >
              <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round">
                {isFullscreen
                  ? <><path d="M9 3v6H3" /><path d="M15 21v-6h6" /></>
                  : <><path d="M3 9V3h6" /><path d="M21 15v6h-6" /></>}
              </svg>
            </button>
          </div>
        </header>

        {/* The one number worth putting on a wall. Which number that IS depends on the hour: after
            the last shift ends "İndi iş başında" is honestly zero, and a board whose headline figure
            is a huge 0 reads as broken to anyone who doesn't know the shift pattern — which is
            exactly who this screen gets shown to. It falls back to the largest true statement
            available instead. */}
        <section className="hq-hero hq-reveal hq-d2">
          <div>
            <div className="hq-hero-label">{hero.label}</div>
            <div className="hq-hero-value hq-num">
              {fmt.format(hero.value)}<span className="hq-hero-unit">nəfər</span>
            </div>
            <div className="hq-hero-chips">
              {hero.chips.map((c) => (
                <span key={c.text} className={`hq-chip is-${c.tone}`}>
                  {c.tone === 'ok' ? '✓' : c.tone === 'warn' ? '⚠️' : ''} {c.text}
                </span>
              ))}
            </div>
          </div>
          <div className="hq-stats">
            {/* Opens WHO has not started — the board's largest number and, until it did, the one with
                nowhere to look. The tile shows the total; the count that matters is underneath it. */}
            <button
              type="button"
              className="hq-stat is-pressable"
              onClick={() => setTile('notStarted')}
              aria-haspopup="dialog"
              title="Tətbiqi açmayanların siyahısı"
            >
              <div className="v hq-num">{fmt.format(employees)}</div>
              <div className="l">Ümumi işçi</div>
              {totals.notStarted > 0 && (
                <div className="hq-stat-sub">{fmt.format(totals.notStarted)} açmayıb →</div>
              )}
            </button>
            <div className="hq-stat">
              <div className="v hq-num">{totals.companies}</div>
              <div className="l">Şirkət</div>
            </div>
            {/* The map shows where the branches are; it cannot show which are EMPTY — a site with
                nobody on it draws the smallest marker there is. This list puts those first. */}
            <button
              type="button"
              className="hq-stat is-pressable"
              onClick={() => setTile('branches')}
              aria-haspopup="dialog"
              title="Filiallar üzrə canlı vəziyyət"
            >
              <div className="v hq-num">{totals.locations}</div>
              <div className="l">Filial</div>
              {emptySites > 0 && <div className="hq-stat-sub">{fmt.format(emptySites)} boş →</div>}
            </button>
            <div className="hq-stat">
              <div className="v hq-num">{totals.attendancePct}%</div>
              <div className="l">Bugünkü davamiyyət</div>
            </div>
          </div>
        </section>

        <section className="hq-companies hq-reveal hq-d3">
          {data.companies.map((c, i) => (
            // A button, not an article: the card IS the way into that company. The group head reads
            // the totals here and taps the one that needs a closer look, which opens that company's
            // panel over the board (CompanyDrawer) — the board itself is never left, and the full
            // admin panel stays one further, deliberate click away inside it.
            <button
              type="button"
              className={`hq-co${selectedId === c.id ? ' is-active' : ''}`}
              key={c.id}
              style={{ ['--accent' as string]: accentOf(i) }}
              onClick={() => setSelectedId(c.id)}
              title={`${c.name} — ətraflı`}
              aria-haspopup="dialog"
            >
              <div className="hq-co-name">{c.name}</div>
              <div className="hq-co-meta">
                {c.locations} filial · {fmt.format(c.employees)} işçi
                {c.notStarted > 0 && <> · <span className="hq-co-idle">{fmt.format(c.notStarted)} aktivləşdirməyib</span></>}
              </div>
              <div className="hq-co-row">
                {/* Out of the people who have actually started using the app, not out of everyone on
                    the payroll — the same denominator as the percentage beside it. Labelled «aktiv»
                    because the line above says «80 işçi» and an unexplained 67 underneath reads as
                    an error rather than as a different, narrower question. */}
                <div className="hq-co-big hq-num">
                  {fmt.format(c.onDuty)}<small>/ {fmt.format(c.employees - c.notStarted)} aktiv</small>
                </div>
                <div className="hq-co-pct hq-num">{c.attendancePct}%</div>
              </div>
              <div className="hq-bar">
                <i style={{ width: `${Math.min(100, c.attendancePct)}%` }} />
              </div>
              <div className="hq-co-go" aria-hidden="true">↗</div>
            </button>
          ))}
        </section>

        <section className="hq-grid hq-reveal hq-d4">
          {/* The map leads, not the chart: a director recognises their own sites in a second, and
              "our people are at these places right now" is the thing a table cannot say. */}
          <div className="hq-panel">
            <div className="hq-panel-title">
              Filiallar · hazırda iş gedən nöqtələr
            </div>
            <SiteMap sites={data.sites} companies={data.companies} accentOf={accentOf} />
          </div>

          {/* The feed is what makes the screen read as live: rows arrive while you are looking at it. */}
          <div className="hq-panel">
            <div className="hq-panel-head">
              <div className="hq-panel-title">Canlı hərəkət <small>· bu gün</small></div>
              <span className="hq-panel-count hq-num">{fmt.format(data.feed.length)}</span>
            </div>
            <input
              className="hq-feed-search"
              type="search"
              value={feedQuery}
              onChange={(e) => { setFeedQuery(e.target.value); setFeedShown(FEED_PAGE) }}
              placeholder="Ad, şirkət və ya filial üzrə axtar…"
              aria-label="Canlı hərəkətdə axtar"
            />
            <div className="hq-feed">
              {data.feed.length === 0 && (
                <p style={{ color: 'var(--fg-faint)', fontSize: 13 }}>Bu gün hələ skan olmayıb.</p>
              )}
              {data.feed.length > 0 && feed.length === 0 && (
                <p style={{ color: 'var(--fg-faint)', fontSize: 13 }}>«{feedQuery}» üzrə nəticə yoxdur.</p>
              )}
              {feed.slice(0, feedShown).map((f, i) => {
                // By id: two tenants may share a display name, and the accent is how a reader tells
                // the companies apart on this board.
                const companyIndex = data.companies.findIndex((c) => c.id === f.companyId)
                return (
                  /* Pressable, because for a «səyyar» row the place column cannot be trusted: it is
                     free text the worker typed, and it has already become four spellings of one
                     thing. The press opens where they ACTUALLY were. */
                  <button
                    type="button"
                    className={`hq-feed-row${i === 0 && isFresh ? ' is-new' : ''}`}
                    key={`${f.fullName}-${f.atUtc}-${f.kind}`}
                    onClick={() => setPerson({
                      id: f.employeeId,
                      accent: accentOf(companyIndex < 0 ? 0 : companyIndex),
                    })}
                    aria-haspopup="dialog"
                    title={`${f.fullName} — harada olub`}
                  >
                    <span className="hq-feed-time hq-num">{timeOf(f.atUtc)}</span>
                    <span className="hq-feed-who">
                      <span className="hq-feed-name">{f.fullName}</span>
                    {f.hasPhoto && f.recordId && (
                      // A <span role="button"> rather than a <button>: this row IS a button, and a
                      // button inside a button is invalid HTML that browsers silently unnest —
                      // which would put the camera outside the row it belongs to.
                      <span
                        role="button"
                        tabIndex={0}
                        className="hq-feed-cam"
                        title="Giriş şəklini gör"
                        onClick={(e) => { e.stopPropagation(); void openPhoto(f.recordId!) }}
                        onKeyDown={(e) => {
                          if (e.key !== 'Enter' && e.key !== ' ') return
                          e.preventDefault(); e.stopPropagation(); void openPhoto(f.recordId!)
                        }}
                      >
                        {photoBusy === f.recordId ? '…' : '📷'}
                      </span>
                    )}
                    </span>
                    {/* Company and flag share one cell so the coloured tags line up down the list
                        whatever the names beside them do. */}
                    <span className="hq-feed-tags">
                    <span
                      className="hq-feed-co"
                      style={{
                        color: accentOf(companyIndex < 0 ? 0 : companyIndex),
                        background: `${accentOf(companyIndex < 0 ? 0 : companyIndex)}1f`,
                      }}
                    >
                      {f.company}
                    </span>
                    {/* A field visit is an arrival like any other — it just happened at a site with
                        no poster, on GPS and a selfie. Tagged rather than hidden: without the 📍 a
                        director reading the feed cannot tell the two apart, and the whole «səyyar»
                        route was invisible on this board until now. */}
                    {/* A face the system could not match, stated WITHOUT anyone having to press
                        anything. On a board read across five companies, the only flag that gets
                        noticed is the one already on the screen. */}
                    {(f.faceMatchStatus === 'Mismatch' || f.faceMatchStatus === 'NoFace') && f.kind === 'in' && (
                      <span className="hq-feed-flag" title={
                        f.faceMatchStatus === 'NoFace'
                          ? 'Şəkildə üz tapılmadı'
                          : `Üz uyğun gəlmədi${f.faceMatchScore != null ? ` (${f.faceMatchScore})` : ''}`}>
                        ⚠️ {f.faceMatchStatus === 'NoFace' ? 'üzsüz' : 'şübhəli'}
                      </span>
                    )}
                    </span>
                    <span className={`hq-feed-kind ${f.kind.endsWith('in') ? 'hq-in' : 'hq-out'}`}>
                      {f.kind.startsWith('field') ? '📍 ' : ''}{f.kind.endsWith('in') ? 'GİRİŞ' : 'ÇIXIŞ'}
                    </span>
                  </button>
                )
              })}
              {feed.length > feedShown && (
                <button
                  type="button"
                  className="hq-feed-more"
                  onClick={() => setFeedShown((n) => n + FEED_PAGE)}
                >
                  daha {fmt.format(Math.min(FEED_PAGE, feed.length - feedShown))} göstər
                  <small> · {fmt.format(feed.length - feedShown)} qalıb</small>
                </button>
              )}
            </div>
          </div>
        </section>

        <section className="hq-panel hq-reveal hq-d5">
          <div className="hq-panel-title">
            Son 14 gün · qrup üzrə davamiyyət
            <span className={`hq-delta ${deltaPct > 0 ? '' : deltaPct < 0 ? 'down' : 'flat'}`}>
              {deltaPct > 0 ? '▲' : deltaPct < 0 ? '▼' : '■'} {Math.abs(deltaPct)}%
              <span style={{ fontWeight: 600, opacity: 0.75 }}>keçən həftəyə görə</span>
            </span>
          </div>
          <TrendArea points={data.trend} />
        </section>

        {/* The figures say the system is used; this says what is being used. Without it a director
            sees a chart, not a product. */}
        {/* What the system DID, not what it has.
            These were six feature names — «QR ilə giriş», «Üz yoxlaması» — which say nothing a
            brochure would not. Every one of them now carries a figure from this same payload, so the
            row states what actually happened rather than what is installed. Nothing here is typed in:
            a number nobody can trace is worse than no number, and «1 şübhəli» would be a lie by
            tomorrow morning. */}
        <section className="hq-caps hq-reveal hq-d6">
          <span className="hq-cap"><i /><b>{fmt.format(totals.totalScans)}</b> giriş qeydə alınıb</span>
          <span className="hq-cap"><i /><b>{totals.locations}</b> filialda GPS nəzarəti</span>
          {/* Only when there IS one. A permanent «0 şübhəli» trains the eye to skip the row, and this
              is the one item on it worth looking at. */}
          {suspectToday > 0 ? (
            <span className="hq-cap is-warn">
              <i />Üz yoxlaması — bu gün <b>{suspectToday}</b> şübhəli
            </span>
          ) : (
            <span className="hq-cap"><i />Üz yoxlaması — bu gün təmiz</span>
          )}
          <span className="hq-cap"><i />Oflayn skan aktivdir</span>
          <span className="hq-cap"><i /><b>{fmt.format(totals.employees - totals.notStarted)}</b> işçi sistemi işlədir</span>
          <span className="hq-cap"><i />Avtomatik tabel</span>
        </section>

        <footer className="hq-foot">
          {/* Uptime is only worth saying once it is long. On a young system "15 gündür işləyir" reads
              as "brand new" — the opposite of the reliability it was meant to claim — so below a
              couple of months the line simply doesn't make the claim. */}
          <span>
            {totals.daysLive >= 60 && (
              <>
                <b className="hq-num" style={{ color: 'var(--fg)' }}>{fmt.format(totals.daysLive)}</b> gündür
                fasiləsiz işləyir ·{' '}
              </>
            )}
            <b className="hq-num" style={{ color: 'var(--fg)' }}>{fmt.format(scans)}</b> giriş qeydə alınıb
            {' · '}<b className="hq-num" style={{ color: 'var(--fg)' }}>{fmt.format(totals.employees)}</b> işçi
          </span>
          <span>Hər {REFRESH_MS / 1000} saniyədə avtomatik yenilənir</span>
        </footer>
      </div>

      {/* The company detail comes to the board rather than the board being left behind. Resolved
          fresh each render: if the open company disappears from the payload (suspended, deleted),
          the panel closes itself instead of showing numbers for something no longer there. */}
      {tile === 'notStarted' && (
        <NotStartedDrawer accent={ACCENTS[0]} onClose={() => setTile(null)} />
      )}
      {tile === 'branches' && (
        <BranchesDrawer
          sites={data.sites}
          companies={data.companies}
          accentOf={accentOf}
          onClose={() => setTile(null)}
        />
      )}
      {photo && (
        <PhotoCompareModal
          title={photo.title}
          referenceUrl={photo.referenceUrl}
          checkInUrl={photo.checkInUrl}
          checkInTakenAtUtc={photo.checkInTakenAtUtc}
          faceMatchStatus={photo.faceMatchStatus}
          faceMatchScore={photo.faceMatchScore}
          recordId={photoRecordId}
          // Deliberately NOT actionable from the group board. The void endpoint is a tenant-scoped
          // admin action (LocationScopeRules), and the operator holds an operator token here — the
          // server would refuse it, so an enabled button would be a lie. From this board the way to
          // act is the company's own panel, which is one press away on its card.
          canAct={false}
          onClose={() => { setPhoto(null); setPhotoRecordId(null) }}
        />
      )}
      {person && (
        <PersonDrawer employeeId={person.id} accent={person.accent} onClose={() => setPerson(null)} />
      )}
      {selectedIndex >= 0 && (
        <CompanyDrawer
          company={data.companies[selectedIndex]}
          companyIndex={selectedIndex}
          accent={accentOf(selectedIndex)}
          sites={data.sites}
          feed={data.feed}
          onClose={() => setSelectedId(null)}
        />
      )}
    </div>
  )
}
