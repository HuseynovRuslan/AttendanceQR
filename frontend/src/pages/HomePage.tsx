import { useEffect, useMemo, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { getMyAttendance, getMyProfile, getMySummary, getMyToday, todayAnswered, whyUnreachable, type AttendanceRecord, type MyProfile } from '../api/attendance'
import { rememberQrless } from '../lib/qrless'
import { getMyFieldVisits, type MyFieldVisit } from '../api/fieldVisits'
import { activeEmployeeId } from '../api/client'
import { useAuth } from '../auth/AuthContext'
import { EmptyCard, HistoryRow, SkeletonList } from '../components/employeeBits'
import { InstallHint, installNudgeActive } from '../components/InstallHint'
import { AnnouncementBanner } from '../components/AnnouncementBanner'
import { OfflineRejectBanner } from '../components/OfflineRejectBanner'
import { LeftScanNotice } from '../components/LeftScanNotice'
import { readRejectsFor, REJECTS_CHANGED } from '../lib/offlineRejects'
import { LEFT_SCAN_CHANGED, leftScanFor } from '../lib/leftScan'
import { FieldVisitCards } from '../components/FieldVisitCards'
import { AwardCard } from '../components/AwardCard'
import { PushEnablePrompt } from '../components/PushEnablePrompt'
import { MissedCheckoutBanner } from '../components/MissedCheckoutBanner'
import { closesLastNight, companyDate, companyMonthStart, dayRules, firstName, initials, openAfterQueuedExit, todayState, todayStr, withPendingScans, type DayFacts, type Night, type TodayState } from '../lib/att'
import { QUEUE_CHANGED, scansFor, type QueuedScan } from '../lib/offlineQueue'
import { fmtDuration, fmtTime } from '../lib/format'
import { knownDayFacts, knownToday, rememberRecords, rememberShift, rememberToday } from '../lib/todayCache'
import { IconQr } from '../components/icons'
import { PhotoWarningGate } from '../components/PhotoWarningGate'
import { PresenceCheckCard } from '../components/PresenceCheckCard'

export function HomePage() {
  const navigate = useNavigate()
  const { employeeId } = useAuth()
  const [profile, setProfile] = useState<MyProfile | null>(null)
  const [records, setRecords] = useState<AttendanceRecord[]>([])
  // The history came from the server on this load — otherwise last night is read from what the phone kept.
  const [recordsHeard, setRecordsHeard] = useState(false)
  const [month, setMonth] = useState<{ workDays: number; hours: number } | null>(null)
  const [fieldVisits, setFieldVisits] = useState<MyFieldVisit[]>([])
  const [loading, setLoading] = useState(true)
  // /me/today — the server's own word on today, including whether a closed day takes another scan.
  // undefined = not heard (request failed or offline); todayState then falls back to what it can see.
  const [latest, setLatest] = useState<AttendanceRecord | null | undefined>(undefined)
  // No connection on the last load. The day then comes from what the server said last (`asOf`, when
  // it said it) — or, with nothing remembered, is shown as unknown. Never as «not checked in»: that is
  // what made people who had checked in at 07:38 scan again, and the second scan closed their day.
  const [offline, setOffline] = useState<false | 'offline' | 'server'>(false)
  const [asOf, setAsOf] = useState<number | null>(null)
  // The hero waits for the day to load instead of showing «Giriş et» and swapping it out a moment
  // later — people switching tabs saw the button come and go and could barely tap it. But never for
  // long: past this the card appears with whatever is known, because a scan is never blocked.
  const [slow, setSlow] = useState(false)
  useEffect(() => {
    if (!loading) return
    setSlow(false)
    const t = window.setTimeout(() => setSlow(true), 2500)
    return () => window.clearTimeout(t)
  }, [loading])
  // Show at most ONE nudge (install OR notifications), so the home isn't a stack of asks. Seeded
  // synchronously to avoid a first-render flash; InstallHint keeps it in sync if dismissed mid-session.
  const [installShown, setInstallShown] = useState(() => installNudgeActive())

  useEffect(() => {
    void load()
  }, [])

  async function load() {
    setLoading(true)
    // False once the phone has moved on to another account while the day was being read (stillShowing).
    let shown = true
    try {
      shown = await loadAll()
      if (shown) {
        setOffline(false)
        setAsOf(null)
      }
    } catch {
      // A request THREW — no connection (HTTP errors come back as statuses, not throws).
      shown = stillShowing(employeeId)
      if (!shown) return
      const known = knownToday(employeeId)
      setOffline(whyUnreachable())
      setLatest(known ? known.record : undefined)
      setAsOf(known ? known.atMs : null)
    } finally {
      // Always: a thrown request used to leave the whole screen on its skeleton for good.
      //
      // Except after an account switch: then the screen stays on its skeleton for the moment until the switch's
      // reload. Ending the load with none of the previous account's answers taken in would read as «no check-in yet»
      // — and on the first open of a session that sends whoever holds the phone to the scanner.
      if (shown) setLoading(false)
    }
  }

  /** Reads the day and everything around it. False when the screen took none of it in (stillShowing). */
  async function loadAll(): Promise<boolean> {
    // The month-to-date summary: the company's month, as `to` is the company's day — the phone's own calendar started
    // the month on the previous one's last day on a phone not set to Baku time.
    const from = companyMonthStart()
    const to = todayStr()
    // Field visits ride along in the same load so the auto-scan gate below knows about them before it
    // fires — but a field-endpoint failure must never break the whole home, hence the .catch fallback.
    // WHOSE screen this is, fixed before anything is asked. What comes back is kept on the phone under this person's
    // name, so it must be theirs: each request goes asOwner (api/client) — with their own token even if the phone has
    // switched accounts meanwhile — and never with whoever is active by the time it leaves.
    const owner = employeeId
    const [p, a, s, f, t] = await Promise.all([
      getMyProfile(undefined, { asOwner: owner }),
      getMyAttendance({ asOwner: owner }),
      getMySummary(from, to),
      getMyFieldVisits().catch(() => ({ status: 0, data: [] as MyFieldVisit[] })),
      getMyToday({ asOwner: owner }).catch(() => ({ status: 0, data: undefined })),
    ])
    // Kept under the owner's name either way: every answer above that is kept went as them.
    if (p.status === 200 && p.data && 'fullName' in p.data) {
      // The scan screen needs the branch fact even with no signal — kept on the phone, per person.
      rememberQrless(owner, p.data.qrlessCheckIn === true)
      // And the hours, for the night card with no signal (SF-2).
      rememberShift(owner, p.data)
    }
    // The phone moved on to another account while these were on their way — in the instant between a switch's new
    // token and the reload that follows it, or after a sign-out and another sign-in.
    // The answers are the owner's and are kept as theirs (above, and in heardHistory/heardToday), but this screen is
    // no longer the one the person holding the phone is looking at: nothing on it changes.
    const shown = stillShowing(owner)
    if (shown) {
      setFieldVisits(f.status === 200 && Array.isArray(f.data) ? f.data : [])
      if (p.status === 200 && p.data && 'fullName' in p.data) setProfile(p.data)
    }
    heardHistory(owner, a, shown)
    heardToday(owner, t, shown)
    // Personal month-to-date — /summary is role-scoped, so take the caller's OWN row (the only row for
    // a plain employee), same as StatsPage does.
    if (shown && s.status === 200 && s.data && 'rows' in s.data) {
      const mine = s.data.rows.find((r) => r.employeeId === owner)
      if (mine) setMonth({ workDays: mine.workDays, hours: Math.round(mine.totalWorkedHours) })
    }
    return shown
  }

  /**
   * Is this screen still the one the person holding the phone is looking at? False only when ANOTHER account is signed
   * in now — the instant between a switch's new token and the reload that follows it (AuthContext.switchProfile,
   * lib/switchReload): an answer for the previous account that arrives then must not change what is on screen.
   * (Signed out, this screen is gone.)
   */
  function stillShowing(owner: string | null): boolean {
    const active = activeEmployeeId()
    return owner === null || active === null || active === owner
  }

  /** The history from the server: shown, and its last two days kept on the phone for a load with no signal (SF-2). */
  function heardHistory(owner: string | null, a: { status: number; data: unknown }, shown: boolean) {
    if (a.status !== 200 || !Array.isArray(a.data)) return
    const rows = a.data as AttendanceRecord[]
    rememberRecords(owner, rows, 'all')
    if (!shown) return
    setRecords([...rows].sort((x, y) => (x.attendanceDate < y.attendanceDate ? 1 : -1)))
    setRecordsHeard(true)
  }

  /** /me/today's answer — after the history, so the newer word is the one kept. */
  function heardToday(owner: string | null, t: { status: number; data?: AttendanceRecord | null }, shown: boolean) {
    if (shown) setLatest(todayAnswered(t.status) ? (t.data ?? null) : undefined)
    if (!todayAnswered(t.status)) return
    rememberToday(owner, t.data ?? null)
    if (t.data) rememberRecords(owner, [t.data], 'merge')
  }

  // Re-fetch after a check-in/out on the field card — no page-wide loading flip. The day comes too:
  // a field check-out closes the poster check-in, and the card below has to say what that means now
  // (another scan at the centre), not what it meant before the tap.
  async function reloadFieldVisits() {
    // As in loadAll: asked as this screen's owner, kept as theirs, shown only while they are still the one signed in.
    const owner = employeeId
    const [r, a, t] = await Promise.all([
      getMyFieldVisits().catch(() => ({ status: 0, data: [] as MyFieldVisit[] })),
      getMyAttendance({ asOwner: owner }).catch(() => ({ status: 0, data: [] as AttendanceRecord[] })),
      getMyToday({ asOwner: owner }).catch(() => ({ status: 0, data: undefined })),
    ])
    const shown = stillShowing(owner)
    if (shown && r.status === 200 && Array.isArray(r.data)) setFieldVisits(r.data)
    heardHistory(owner, a, shown)
    heardToday(owner, t, shown)
  }

  // A scan whose screen was closed before its card came up (lib/leftScan) lands while this screen is showing. Once it
  // has, the day is read again — the same quiet reload as after a field tap — or the card below would still say
  // what it said before the scan arrived.
  useEffect(() => {
    const landed = () => { if (leftScanFor(employeeId)?.card) void reloadFieldVisits() }
    window.addEventListener(LEFT_SCAN_CHANGED, landed)
    return () => window.removeEventListener(LEFT_SCAN_CHANGED, landed)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [employeeId])

  /**
   * Scans still sitting on this phone, waiting for a signal.
   *
   * The day below is built from these as well as from the server, because a card that only knows
   * what the server knows told people their offline check-in had not happened — and they scanned
   * again, which the server later reads as a check-out. See withPendingScans.
   */
  // Null until the phone's queue has been read once: until then nobody knows whether a scan is waiting (SF-3).
  const [queued, setQueued] = useState<QueuedScan[] | null>(null)
  useEffect(() => {
    let alive = true
    // What the screen was last built from, to tell when a scan has LEFT the queue.
    let shown: QueuedScan[] | null = null
    let latestRead = 0
    const refresh = () => {
      const read = ++latestRead
      // A queue that cannot be read is shown as empty, as it always was — not left unread for good.
      void scansFor(employeeId).catch(() => [] as QueuedScan[]).then(async (q) => {
        if (!alive || read !== latestRead) return
        // A scan left the queue — the drain sent it, or the server settled it otherwise. The day is read again, and
        // only then is the queue shown without it (audit 03.12.2026, P1-2). The day used to stay as it was: the
        // pending arrival dropped out of the card and the card said «Hələ giriş etməmisiniz», on the first open of a
        // session the very state that sends a person straight back to the poster.
        const left = shown !== null && shown.some((s) => !q.some((x) => x.clientScanId === s.clientScanId))
        if (left) await reloadFieldVisits()
        if (!alive || read !== latestRead) return
        shown = q
        setQueued(q)
      })
    }
    refresh()
    window.addEventListener(QUEUE_CHANGED, refresh)
    // The drain runs on reconnect, and the queue emptying has to reach this screen too.
    window.addEventListener('online', refresh)
    return () => {
      alive = false
      window.removeEventListener(QUEUE_CHANGED, refresh)
      window.removeEventListener('online', refresh)
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [employeeId])

  // A night worker's shift lives on YESTERDAY's row until noon. Without this the screen tells someone
  // who has been at work since eight in the evening that they have not checked in — see nightShiftState.
  // «Elastik qrafik» has no shift to read that from; its session rule says it instead (see flexibleSessionState).
  // Asked as of a moment: now for the card, and the moment a queued tap was taken for that tap (withPendingScans).
  // From the server's word when it answered; with no signal, from what the phone kept of it (SF-2) — that is exactly
  // when exits are queued, and the scan screen reads the same facts the same way (dayRules).
  const kept = useMemo(() => knownDayFacts(employeeId), [employeeId, loading])
  const facts: DayFacts = {
    shiftStart: profile ? profile.shiftStart : kept?.shiftStart,
    shiftEnd: profile ? profile.shiftEnd : kept?.shiftEnd,
    isFlexible: profile ? profile.isFlexible : kept?.isFlexible,
    records: [...(recordsHeard ? records : kept?.records ?? []), ...(latest ? [latest] : [])],
    // /me/today answered (now, or earlier today and remembered): its word on «now» stands over rows the phone kept.
    answered: latest !== undefined,
    kept: !recordsHeard,
  }
  const rules = dayRules(facts, queued ?? [])
  // Offline with nothing remembered: unknown — and the queue is read into it only as last night's way out. Anything
  // else a queued tap could be a check-in or a check-out, and this is exactly the moment not to guess.
  const base: TodayState = offline && latest === undefined ? { kind: 'none', unknown: offline } : todayState(records, latest)
  const read = withPendingScans(base, queued ?? [], todayStr(), rules)
  // A stretch finished on the phone, where the server would take the next scan — «Elastik» any time, last night's after
  // noon — is shown as a day open for it, with the exit still waiting said on the card. It was a finished card with no
  // button, for the rest of the day (review, BLOCKER).
  const openAfterExit = openAfterQueuedExit(read, rules.flexible === true)
  const today: TodayState = openAfterExit && read.kind === 'done'
    ? { kind: 'none', ...(read.night ? {} : { again: 'second' as const }), ...(base.kind === 'none' && base.unknown ? { unknown: base.unknown } : {}) }
    : read
  const lastOut = openAfterExit && read.kind === 'done' ? read.checkOut : undefined
  const again = today.kind === 'none' ? (today.again ?? (today.unknown ? 'unknown' : undefined)) : undefined
  // Last night finished by an exit still on the phone: the server has it open until the exit is sent — no night card
  // asking for that exit again, and no «çıxış etməyi unutmusunuz» over «çıxış telefonda gözləyir» (SF-2).
  const nightClosedOnPhone = closesLastNight(base, queued ?? [], todayStr(), rules)
  const night = nightClosedOnPhone ? null : rules.nightNow()
  const recent = records.slice(0, 3)
  // A worker with an open/assigned field visit has no QR poster to scan — don't bounce them to /scan.
  const hasActionableField = fieldVisits.some((v) => v.status === 'Assigned' || v.status === 'CheckedIn')

  // One tap fewer: on the first open of a session, if the employee hasn't checked in yet, jump
  // straight to the scanner. Once per session (a sessionStorage flag) so returning to Home to read
  // their hours doesn't bounce them back out — and never when they've already checked in.
  // Kept in state, not read inline in the effect below: the drain that writes a reject runs in
  // parallel with load(), so whichever finishes first would otherwise decide whether the employee
  // ever sees the warning.
  const [hasRejects, setHasRejects] = useState(() => readRejectsFor(employeeId).length > 0)
  useEffect(() => {
    const refresh = () => setHasRejects(readRejectsFor(employeeId).length > 0)
    refresh()
    window.addEventListener(REJECTS_CHANGED, refresh)
    return () => window.removeEventListener(REJECTS_CHANGED, refresh)
  }, [employeeId])

  // How many scans wait on the phone; -1 until the queue has been read.
  const waiting = queued === null ? -1 : queued.length
  useEffect(() => {
    // Nor for a day already partly worked — back from the field, they came to read the card.
    if (loading || today.kind !== 'none' || again || hasActionableField) return
    // Nor while a scan waits on the phone, or before the phone has looked (SF-3). Whatever the card can make of it, the
    // server has not heard it yet: last night's arrival kept from 22:00 read as «Hələ giriş etməmisiniz» at 02:30, and
    // the tap made at the scanner this opened closed the night at 02:30.
    if (waiting !== 0) return
    // A dropped offline scan produces exactly this state — no check-in today — and jumping straight
    // to the scanner would bury the banner that explains why. Let them read it first.
    if (hasRejects) return
    // Nor straight after the scan screen was closed with a scan under way: that scan is landing now, and the
    // notice above says how it ended. Sending them back to the poster is how a second scan happens.
    if (leftScanFor(employeeId)) return
    if (sessionStorage.getItem('attendanceqr.autoScan')) return
    sessionStorage.setItem('attendanceqr.autoScan', '1')
    navigate('/scan')
  }, [loading, today.kind, again, hasActionableField, hasRejects, navigate, employeeId, waiting])

  // Today is the employee's birthday? Compare day + month (any year) in the device's local date.
  const isBirthday = (() => {
    if (!profile?.birthDate) return false
    const parts = profile.birthDate.split('-')
    if (parts.length !== 3) return false
    const now = new Date()
    return now.getMonth() + 1 === Number(parts[1]) && now.getDate() === Number(parts[2])
  })()

  return (
    <div className="flex flex-col gap-4">
      {/* No floating assistant button here (owner's call, 2026-11-14). The whole check-in card is one
          button, and anything floating over this screen lands on it at some scroll position: the
          labelled pill covered «Skan üçün toxunun», and even a 48 px icon kept a corner of the card
          that opened the chat instead of the scanner. The assistant itself is unchanged — Profil →
          «Süni intellekt köməkçisi» — and the "meet the assistant" dialog stays gone (2026-08-24). */}
      {/* Before everything, and over everything: it is the only thing on this screen somebody else
          wrote to this person by hand, and the only one that has to be acknowledged. */}
      <PhotoWarningGate />
      <InstallHint onShown={setInstallShown} />
      {/* The scan they have just made, when they closed its screen before its card came up. */}
      <LeftScanNotice />
      {/* First, because it is the only thing here that costs the employee a day's pay if unread. */}
      <OfflineRejectBanner />
      {/* A «where are you» question a manager asked for — renders nothing for everybody else. Above the
          announcements: it is the only thing here with a clock on it. */}
      <PresenceCheckCard />
      <AnnouncementBanner />
      {/* Ayın işçisi modulu deaktivdir — mükafat kartı da gizlidir. */}
      {false && <AwardCard />}

      {/* Their own count, not just an auditor's list. Someone who can see the number climbing fixes
          the habit themselves, well before it has to become a conversation with a manager. */}
      {(profile?.unverifiedCheckIns ?? 0) > 0 && (
        <div className="rounded-3xl border border-amber-200 bg-amber-50 p-4">
          <div className="font-bold text-amber-900">
            ⚠️ Bu ay {profile?.unverifiedCheckIns} girişinizin şəkli təsdiqlənməyib
          </div>
          <p className="mt-1 text-sm text-amber-800">
            Giriş şəklində üzünüz görünmür. Növbəti dəfə telefonu üzünüzə tutub çəkin.
          </p>
        </div>
      )}
      <div className="flex items-center gap-4 rounded-3xl border border-slate-100 bg-white p-5 shadow-sm">
        <div className="flex h-14 w-14 shrink-0 items-center justify-center rounded-full bg-blue-100 text-xl font-bold text-blue-700">
          {initials(profile?.fullName)}
        </div>
        <div className="min-w-0">
          <div className="truncate text-xl font-bold">Salam, {firstName(profile?.fullName) || '…'} 👋</div>
          <div className="truncate text-sm text-slate-500">{profile?.locationName ?? profile?.email ?? ''}</div>
          {/* Their own hours, right where they open the app — so they know when to come and when to
              leave without asking. Only shown when a shift actually resolves for them. */}
          {profile?.shiftStart && profile?.shiftEnd && (
            <div className="mt-1 text-base font-semibold text-blue-700">
              🕐 Növbəniz: {profile.shiftStart}–{profile.shiftEnd}
            </div>
          )}
          {/* «Elastik qrafik»: no hours to print — the person may come and go at any time. */}
          {profile?.isFlexible && (
            <div className="mt-1 text-base font-semibold text-blue-700">
              🕐 Növbəniz: Sərbəst iş qrafiki — istənilən saatda
            </div>
          )}
        </div>
      </div>

      {/* Month-to-date, at a glance — their own numbers, no tap required, and a way into the full
          breakdown. Passive: it informs, it doesn't ask for anything. */}
      {month && (
        <button
          onClick={() => navigate('/stats')}
          className="flex items-center justify-between rounded-3xl border border-slate-100 bg-white p-4 text-left shadow-sm transition active:scale-[0.99]"
        >
          <div className="flex items-center gap-3">
            <span className="text-2xl">📊</span>
            <div>
              <div className="text-sm font-semibold text-slate-400">Bu ay</div>
              <div className="mt-0.5 text-lg font-bold">
                {month.workDays} gün · {month.hours} saat
              </div>
            </div>
          </div>
          <span className="text-sm font-semibold text-blue-600">Ətraflı ›</span>
        </button>
      )}

      {isBirthday && (
        <div className="rounded-3xl border border-pink-200 bg-gradient-to-r from-pink-50 to-amber-50 p-5 text-center shadow-sm">
          <div className="text-5xl">🎂</div>
          <div className="mt-1 text-xl font-extrabold text-pink-700">
            Ad günün mübarək, {firstName(profile?.fullName)}!
          </div>
          <div className="mt-1 text-sm text-slate-600">Bütün komanda səni təbrik edir 🎉</div>
        </div>
      )}

      {/* Second place the reminder can be switched on — self-hides once it is. Suppressed while the
          install nudge is up, so the home never stacks two asks at once. */}
      {!installShown && <PushEnablePrompt />}

      {/* Not while the night shift is still running: the "open day" the banner would complain about
          IS the shift they are standing in, and telling them they forgot to check out of it — above a
          card asking them to check out of it — is the screen arguing with itself. */}
      {!night && !nightClosedOnPhone && <MissedCheckoutBanner />}

      {/* Only for a worker who actually has field work today — renders nothing for everyone else. */}
      <FieldVisitCards visits={fieldVisits} onChanged={reloadFieldVisits} canFieldCheckIn={profile?.canFieldCheckIn} />

      {loading && !slow ? (
        <div className="h-44 animate-pulse rounded-3xl bg-slate-100" />
      ) : (
        // The hours the night was read by — the profile's, or with no signal what the phone kept of them.
        <ScanHero today={today} night={night} lastOut={lastOut} shiftEnd={facts.shiftEnd} qrless={profile?.qrlessCheckIn} flexible={facts.isFlexible} asOf={asOf} why={offline || undefined} onScan={() => navigate('/scan')} />
      )}

      <div>
        <div className="mb-2 flex items-center justify-between px-1">
          <h2 className="font-bold">Son davamiyyət</h2>
          <button onClick={() => navigate('/stats')} className="text-sm font-semibold text-blue-600">
            Hamısına bax
          </button>
        </div>
        {loading ? (
          <SkeletonList />
        ) : recent.length === 0 ? (
          <EmptyCard text={offline === 'offline' ? '📴 İnternet yoxdur — tarixçə yüklənmədi' : offline ? 'Server cavab vermir — tarixçə yüklənmədi' : 'Hələ qeyd yoxdur'} />
        ) : (
          <div className="flex flex-col gap-2">
            {recent.map((r) => (
              <HistoryRow key={r.recordId === '00000000-0000-0000-0000-000000000000' ? r.attendanceDate : r.recordId} r={r} />
            ))}
          </div>
        )}
      </div>
    </div>
  )
}

/** When a still-open check-in is "overdue" — the shift is over and they haven't checked out. The
 *  expected end is the first occurrence of the shift-end time AFTER check-in, so an overnight shift
 *  (ends next morning) is handled too; a 30-min grace avoids nagging someone leaving on time. As a
 *  shift-agnostic backstop, anything still open past 13 hours is overdue whatever the hours say. */
function isOverdue(checkInIso: string, shiftEnd?: string | null): boolean {
  const checkIn = new Date(checkInIso)
  const hoursOpen = (Date.now() - checkIn.getTime()) / 3_600_000
  if (hoursOpen > 13) return true
  if (!shiftEnd) return false
  const [h, m] = shiftEnd.split(':').map(Number)
  if (!Number.isFinite(h) || !Number.isFinite(m)) return false
  const end = new Date(checkIn)
  end.setHours(h, m, 0, 0)
  if (end.getTime() <= checkIn.getTime()) end.setDate(end.getDate() + 1) // overnight
  return Date.now() > end.getTime() + 30 * 60_000
}

/** The day's primary action AND its status, in one hero — the scan lives here now that it's out of the
 *  bottom bar. Context-aware: green "Giriş et" before check-in, blue "Çıxış et" while at work (red and
 *  insistent once the shift is over — a forgotten check-out reads as zero hours), a calm summary once
 *  the day is done. The whole card is the tap target. */
function ScanHero({ today, night, lastOut, shiftEnd, qrless, flexible, asOf, why, onScan }: {
  today: TodayState
  night: Night | null
  /** The exit that finished the last stretch, still on the phone — said on a card that is open for the next one. */
  lastOut?: string
  shiftEnd?: string | null
  /** No poster at this branch — the same tap, but the words must not say "scan". */
  qrless?: boolean
  /** «Elastik qrafik»: another scan opens a new session, not «the second part of the shift». */
  flexible?: boolean
  /** The day came from the phone's memory, not the server — when the server last said it. */
  asOf?: number | null
  /** Why the server could not be asked — no signal on the phone, or the server itself. */
  why?: 'offline' | 'server'
  onScan: () => void
}) {
  const heroBtn = 'relative w-full overflow-hidden rounded-3xl p-6 text-left text-white shadow-lg transition active:scale-[.99]'
  // The call to action, in the branch's own terms: at a poster it is a scan; without one it is a
  // selfie and a position, and saying "skan" there sends somebody looking for a code that does not exist.
  const cta = (scanWord: string, qrlessWord: string) =>
    qrless ? <>📍 {qrlessWord}</> : <><IconQr className="h-5 w-5" /> {scanWord}</>

  // Checked first: for these ten hours the person IS at work, and the row that says so is yesterday's.
  // Only ever set when the server would in fact treat the next scan as that night's check-out.
  if (night && today.kind === 'none') {
    const over = isOverdue(night.checkIn, shiftEnd)
    return (
      <button
        onClick={onScan}
        className={`${heroBtn} ${over ? 'bg-gradient-to-br from-red-500 to-red-700 shadow-red-600/25' : 'bg-gradient-to-br from-indigo-600 to-violet-700 shadow-indigo-600/25'}`}
      >
        <IconQr className="pointer-events-none absolute -right-3 -top-3 h-24 w-24 opacity-15" />
        <div className="text-xs font-bold uppercase tracking-wider opacity-85">
          🌙 Gecə növbəsi{over ? ' · bitib' : ''}
        </div>
        <div className="mt-1 text-3xl font-extrabold">Çıxış et</div>
        <div className="mt-1 text-sm opacity-90">
          Dünən {flexible ? '' : 'axşam '}{fmtTime(night.checkIn)}-də giriş etmisiniz
          {over ? ' · çıxışı unutmayın!' : shiftEnd ? ` · Növbə bitir ${shiftEnd}` : ''}
        </div>
        {/* The arrival itself is still on the phone (SF-3): the admin's board does not have this night yet. */}
        {night.pending && (
          <div className="mt-2 inline-flex items-center gap-1.5 rounded-lg bg-white/20 px-2.5 py-1 text-xs font-bold">
            📴 Göndərilməyi gözləyir
          </div>
        )}
        <span className="mt-4 inline-flex items-center gap-2 rounded-xl bg-white/20 px-4 py-2.5 text-base font-bold">
          {cta('Çıxış üçün skan et', 'Çıxış üçün toxunun')}
        </span>
      </button>
    )
  }

  // Said on every card that was built from memory: how old it is, and why.
  const staleLine = asOf != null && (
    <div className="mt-2 inline-flex items-center gap-1.5 rounded-lg bg-white/20 px-2.5 py-1 text-xs font-bold">
      📴 {why === 'offline' ? 'İnternet yoxdur' : 'Server cavab vermir'} · {fmtTime(new Date(asOf).toISOString())} məlumatı
    </div>
  )
  // The last exit is still on the phone: the card is open for the next scan, and honest that the admin's board does not
  // have that exit yet.
  const lastOutLine = lastOut && (
    <div className="mt-2 inline-flex items-center gap-1.5 rounded-lg bg-white/20 px-2.5 py-1 text-xs font-bold">
      📴 Çıxış {fmtTime(lastOut)} · göndərilməyi gözləyir
    </div>
  )

  // No signal and nothing remembered. The one card that must not pretend to know the day.
  if (today.kind === 'none' && today.unknown) {
    return (
      <button onClick={onScan} className={`${heroBtn} bg-gradient-to-br from-slate-600 to-slate-800 shadow-slate-600/25`}>
        <IconQr className="pointer-events-none absolute -right-3 -top-3 h-24 w-24 opacity-15" />
        <div className="text-xs font-bold uppercase tracking-wider opacity-85">
          Bu gün · 📴 {today.unknown === 'offline' ? 'internet yoxdur' : 'server cavab vermir'}
        </div>
        <div className="mt-1 text-3xl font-extrabold">Skan et</div>
        <div className="mt-1 text-sm opacity-90">
          Bugünkü qeydiniz yüklənmədi. Skan etsəniz, telefonda saxlanılacaq və sonra göndəriləcək.
        </div>
        {lastOutLine}
        <span className="mt-4 inline-flex items-center gap-2 rounded-xl bg-white/20 px-4 py-2.5 text-base font-bold">
          {cta('Skan üçün toxunun', 'Toxunun')}
        </span>
      </button>
    )
  }

  if (today.kind === 'none') {
    return (
      <button onClick={onScan} className={`${heroBtn} bg-gradient-to-br from-green-500 to-emerald-600 shadow-green-600/25`}>
        <IconQr className="pointer-events-none absolute -right-3 -top-3 h-24 w-24 opacity-15" />
        <div className="text-xs font-bold uppercase tracking-wider opacity-85">Bu gün</div>
        <div className="mt-1 text-3xl font-extrabold">Giriş et</div>
        <div className="mt-1 text-sm opacity-90">
          {today.again === 'field'
            ? 'Səyyar işdən qayıtmısınızsa, burada giriş edin'
            : today.again === 'second'
              ? flexible ? 'Yenidən işə başlayırsınızsa, giriş edin' : 'Növbənin ikinci hissəsi üçün giriş edin'
              : 'Hələ giriş etməmisiniz'}
        </div>
        {lastOutLine}
        {staleLine}
        <span className="mt-4 inline-flex items-center gap-2 rounded-xl bg-white/20 px-4 py-2.5 text-base font-bold">
          {cta('Skan üçün toxunun', 'Üz və GPS ilə giriş')}
        </span>
      </button>
    )
  }

  if (today.kind === 'in') {
    const overdue = isOverdue(today.checkIn, shiftEnd)
    return (
      <button
        onClick={onScan}
        className={`${heroBtn} ${overdue ? 'bg-gradient-to-br from-red-500 to-red-700 shadow-red-600/25' : 'bg-gradient-to-br from-blue-600 to-indigo-600 shadow-blue-600/25'}`}
      >
        <IconQr className="pointer-events-none absolute -right-3 -top-3 h-24 w-24 opacity-15" />
        <div className="text-xs font-bold uppercase tracking-wider opacity-85">{overdue ? 'Növbəniz bitib' : 'İşdəsiniz'}</div>
        <div className="mt-1 text-3xl font-extrabold">Çıxış et</div>
        <div className="mt-1 text-sm opacity-90">
          Giriş {fmtTime(today.checkIn)}
          {overdue ? ' · çıxışı unutmayın!' : shiftEnd ? ` · Növbə bitir ${shiftEnd}` : ''}
        </div>
        {/* Honest about where the record is. The card must not look identical to a synced day — the
            admin's board will not show this person yet, and the employee should not be surprised. */}
        {today.pending && (
          <div className="mt-2 inline-flex items-center gap-1.5 rounded-lg bg-white/20 px-2.5 py-1 text-xs font-bold">
            📴 Göndərilməyi gözləyir
          </div>
        )}
        {staleLine}
        <span className="mt-4 inline-flex items-center gap-2 rounded-xl bg-white/20 px-4 py-2.5 text-base font-bold">
          {cta('Çıxış üçün skan et', 'Çıxış üçün toxunun')}
        </span>
      </button>
    )
  }

  return (
    <div className="rounded-3xl border border-blue-200 bg-blue-50 p-6">
      {/* A check-out still on the phone is not a finished day on the server yet: no tick for it (P0-3). */}
      <div className="text-xs font-bold uppercase tracking-wider text-slate-500">
        {/* Last night's shift closed by a tap still on the phone (withPendingScans) began on an earlier day. */}
        {today.night || companyDate(new Date(today.checkIn)) < todayStr() ? '🌙 Gecə növbəsi' : 'Bu gün'} · {today.pending ? 'çıxış telefonda gözləyir' : 'tamamlandı ✓'}
      </div>
      <div className="mt-1 text-2xl font-extrabold">
        {fmtTime(today.checkIn)} – {fmtTime(today.checkOut)}
      </div>
      <div className="mt-1 text-sm text-slate-600">{fmtDuration(today.checkIn, today.checkOut)} işlədiniz.</div>
      {today.pending && (
        <div className="mt-2 inline-flex items-center gap-1.5 rounded-lg bg-slate-200 px-2.5 py-1 text-xs font-bold text-slate-600">
          📴 Göndərilməyi gözləyir
        </div>
      )}
      {asOf != null && (
        <div className="mt-2 inline-flex items-center gap-1.5 rounded-lg bg-slate-200 px-2.5 py-1 text-xs font-bold text-slate-600">
          📴 {why === 'offline' ? 'İnternet yoxdur' : 'Server cavab vermir'} · {fmtTime(new Date(asOf).toISOString())} məlumatı
        </div>
      )}
    </div>
  )
}
