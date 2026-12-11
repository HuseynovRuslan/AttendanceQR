import type { AttendanceRecord } from '../api/attendance'
import { COMPANY_TZ } from './format'
import { DOUBLE_TAP_MS, EARLY_CHECKOUT_CONFIRM_MS } from './earlyCheckOut'

// Attendance-domain helpers. The time/date formatters that used to live here moved to lib/format.ts,
// where someone looking for a time formatter can actually find them.

/**
 * Today's date AS THE COMPANY COUNTS IT, not as UTC does.
 *
 * `attendanceDate` is stamped in company time by the backend, so a date derived from `toISOString()`
 * disagrees with it for the four hours after midnight in Baku (UTC+4): at 01:00 the phone would look
 * up yesterday's row and find the open night shift sitting where today's should be. Nobody noticed
 * because day-shift staff are asleep then — the people awake at that hour are exactly the night
 * workers this file now has to get right.
 */
// The two company-time formatters, built once and kept: they run for every row and every queued tap now, and a
// formatter costs far more to build than to use.
let dateFormat: Intl.DateTimeFormat | null = null
let hourFormat: Intl.DateTimeFormat | null = null

export function companyDate(now: Date = new Date()): string {
  // en-CA formats as YYYY-MM-DD, which is the shape the API uses.
  dateFormat ??= new Intl.DateTimeFormat('en-CA', { timeZone: COMPANY_TZ })
  return dateFormat.format(now)
}

export function todayStr(): string {
  return companyDate()
}

/**
 * The first day of the company's month, "yyyy-MM-01" — `offsetMonths` months before or after the one `now` is in. The
 * phone's own calendar put «Bu ay» on the last day of the previous month from 00:00 to 04:00 on the 1st on every
 * phone set to UTC, and on any other phone not on Baku time for longer.
 */
export function companyMonthStart(now: Date = new Date(), offsetMonths = 0): string {
  const [year, month] = companyDate(now).split('-').map(Number)
  return new Date(Date.UTC(year!, month! - 1 + offsetMonths, 1)).toISOString().slice(0, 10)
}

/** The hour 0–23 in company time. Same clock the server checks its noon pivot against. */
function companyHour(now: Date): number {
  hourFormat ??= new Intl.DateTimeFormat('en-GB', { timeZone: COMPANY_TZ, hour: 'numeric', hour12: false })
  const parts = hourFormat.formatToParts(now)
  // Some engines render midnight as "24"; the modulo makes both spellings mean the same hour.
  return Number(parts.find((p) => p.type === 'hour')?.value ?? '0') % 24
}

/** The company day of an instant — null when the time cannot be read. */
function dayOf(iso: string): string | null {
  const at = Date.parse(iso)
  return Number.isFinite(at) ? companyDate(new Date(at)) : null
}

/** The calendar day before a "yyyy-MM-dd" date — text in, text out, no timezone involved. */
export function dayBefore(dateStr: string): string {
  const d = new Date(`${dateStr}T12:00:00Z`)
  d.setUTCDate(d.getUTCDate() - 1)
  return d.toISOString().slice(0, 10)
}

export function firstName(fullName: string | null | undefined): string {
  return fullName ? fullName.trim().split(/\s+/)[0] : ''
}

export function initials(fullName: string | null | undefined): string {
  if (!fullName) return '?'
  const p = fullName.trim().split(/\s+/)
  return ((p[0]?.[0] ?? '') + (p[1]?.[0] ?? '')).toUpperCase() || '?'
}

export type TodayState =
  /** `pending` — the step was taken on this phone and is still waiting to reach the server.
   *  `again` — not a fresh day: part of it is already worked and the next scan opens another stretch.
   *  'field' after a field visit, 'second' for a split shift's second window.
   *  `unknown` — no signal and nothing remembered: whether they are checked in is not known, and the
   *  card must say that rather than «Hələ giriş etməmisiniz» (see lib/todayCache). */
  | { kind: 'none'; again?: 'field' | 'second'; unknown?: 'offline' | 'server' }
  | { kind: 'in'; checkIn: string; pending?: boolean }
  /** `night` — the stretch finished is LAST night's, closed by a tap on the phone: it says nothing of today. */
  | { kind: 'done'; checkIn: string; checkOut: string; pending?: boolean; night?: boolean }

/**
 * Where today stands, for the home card.
 *
 * Reported from the field, and it cost people their afternoon: a driver sent out at 08:00 on a
 * «səyyar» visit came back to the centre at noon and found no «Giriş et» at all. Two ways led there.
 * A day with only a field visit comes back as a synthesized row (`isFieldDay`) carrying the visit's
 * times, and this read it as a finished poster day. And a poster check-in the field visit closed
 * really is closed — but the server reopens exactly that day at the next scan, while this had already
 * said «tamamlandı» and hidden the button. In a month, not one reopen happened.
 *
 * So: field-day rows never finish the day; a day holding two stretches is read by its open one, else
 * its latest; and whether a closed day takes another scan is the SERVER's answer (`latest`, from
 * /me/today — `mayScanAgain`). Without that answer (`latest === undefined`, the request failed) the
 * one case we can see for ourselves still counts: a single stretch closed by a field visit.
 */
export function todayState(records: AttendanceRecord[], latest?: AttendanceRecord | null): TodayState {
  const day = todayStr()
  const fieldDay = records.some((r) => r.attendanceDate === day && r.isFieldDay)
  const blocks = records.filter((r) => r.attendanceDate === day && !r.isFieldDay && r.checkInAtUtc)
  // Last night's stretch carried over by /me/today is not today's: it is read as last night (dayRules).
  const rows = latest?.attendanceDate === day && latest.checkInAtUtc && !latest.carriedOver ? [latest, ...blocks] : blocks

  const open = rows.find((r) => !r.checkOutAtUtc)
  if (open) return { kind: 'in', checkIn: open.checkInAtUtc! }

  const last = [...rows].sort((a, b) => (a.checkInAtUtc! < b.checkInAtUtc! ? 1 : -1))[0]
  if (!last) return fieldDay ? { kind: 'none', again: 'field' } : { kind: 'none' }

  const mayScanAgain = latest === undefined
    ? last.closedByFieldVisit === true && blocks.length < 2
    : latest?.mayScanAgain === true
  if (mayScanAgain) return { kind: 'none', again: last.closedByFieldVisit ? 'field' : 'second' }

  return { kind: 'done', checkIn: last.checkInAtUtc!, checkOut: last.checkOutAtUtc! }
}

/** Just enough of a queued scan to place it in the day. */
export interface PendingScan {
  /** The phone's clock when the scan was taken — the time the server will record it at. */
  clientTimestampUtc: string
  /** When it was put in the queue: after the live send that got no answer, so no earlier than that send ended. */
  queuedAtMs?: number
  /** The employee answered «bəli, çıxıram» before it was queued (see lib/earlyCheckOut). */
  confirmEarlyCheckOut?: boolean
  /** «Elastik qrafik»: the answer to «finishing the session you started at …?», given before it was queued. */
  longSession?: 'close' | 'new'
}

/** Last night's stretch, still open as of some moment. */
export interface Night {
  kind: 'night'
  checkIn: string
  /** «Elastik qrafik»: a session, which a scan past twelve hours closes only with the person's answer. */
  flexible?: boolean
  /** Its arrival is a scan still on this phone — the server has not heard of the night yet (SF-3). */
  pending?: boolean
}

/** Last night's stretch as it stands at a given moment — null when there is none a scan then would close. */
export type NightAt = (at: Date) => Night | null

/**
 * Will the server take this queued tap as the way OUT of a stretch that began at `checkIn`? Its own two
 * rules, so the phone can say what the server will do: nothing inside the double-tap window, and within
 * two hours of arriving only with a «bəli» (EarlyCheckOutRules).
 */
function leaves(checkIn: string, tap: PendingScan): boolean {
  const gap = Date.parse(tap.clientTimestampUtc) - Date.parse(checkIn)
  return gap >= DOUBLE_TAP_MS && (gap >= EARLY_CHECKOUT_CONFIRM_MS || tap.confirmEarlyCheckOut === true)
}

const HOUR_MS = 3_600_000

/**
 * What the server will do with a queued tap against the stretch open since `checkIn`:
 *  - 'out' — the tap closes it;
 *  - 'new' — «Elastik qrafik» only: the stretch is left open as a forgotten check-out, and the tap opens a new session;
 *  - null — nothing: a double tap, an early tap with no «bəli», a long session nobody answered about.
 *
 * A fixed shift is closed by any later tap the two rules of `leaves` allow. A flexible session past twelve hours is
 * not: the server asks «close or new?» (FlexibleScanRules), an offline replay cannot be asked, and it is refused
 * (ConfirmLongSession) unless the answer was given before the tap was queued. A guard in at 18:00 who taps out with
 * no signal at 08:00 used to read «🌙 Gecə növbəsi · çıxış telefonda gözləyir» while the replay was being refused and
 * the night stayed open; and with «new» the card called the night finished where the server opens a new session.
 *
 * `earlierDay`: the session was opened on an earlier company day than the tap's. Only then can «new» open another
 * session — on the same day the server refuses it (ForgottenCheckOutToday), and past sixteen hours it opens one
 * without asking.
 */
function tapEffect(checkIn: string, tap: PendingScan, session: { flexible: boolean; earlierDay: boolean }): 'out' | 'new' | null {
  const gap = Date.parse(tap.clientTimestampUtc) - Date.parse(checkIn)
  if (session.flexible && gap > FLEXIBLE_CONFIRM_AFTER_HOURS * HOUR_MS) {
    if (session.earlierDay && gap > FLEXIBLE_MAX_SESSION_HOURS * HOUR_MS) return 'new'
    if (tap.longSession === 'close') return 'out'
    if (tap.longSession === 'new') return session.earlierDay ? 'new' : null
    return null
  }
  return leaves(checkIn, tap) ? 'out' : null
}

/**
 * Before this hour a scan belongs to the night that is ending: after a night's exit a second morning tap is that exit
 * again, refused (the server's NightScanRules.MorningBefore and IsRepeatOfThisMorningsExit).
 */
const NIGHT_MORNING_BEFORE = 12

/**
 * Taps, one after another, as the server will take them, from where the day stands.
 *
 * A fixed shift's day ends at its first exit: a further tap is refused (AlreadyCompleted). «Elastik qrafik» goes on —
 * five minutes after an exit (TooSoonAfterCheckOut until then) a tap opens the next session, as many times a day as the
 * person comes and goes (FlexibleScanRules). Reading stopped at the first exit, and the day of somebody at work again
 * since 13:00 read as finished at 12:00 (Faza 1.1 review, BLOCKER). A tap that opens a new session after a forgotten
 * check-out (tapEffect 'new') leaves the old one open and becomes the stretch later taps are read against.
 *
 * One fixed-shift day goes on too, by the server's own rule: a night worker's day whose stretches all began in the
 * morning and are closed takes tonight's arrival (`opensNight`, asked at the TAP's own moment, outside the exit's
 * five-minute cool-off — NightScanRules.MayOpenNightAfterMorningBlocks and the scan path's two conditions beside it).
 * Asked only of the day's final state, the morning's 17:51 exit and tonight's 18:10 arrival queued together read
 * «Giriş et» at 21:00: the tap that invited went out as another arrival, the server closed the night at 21:00 with it,
 * and the next morning's exit opened a stray day (08.12.2026, round 2 — the independent review's last look).
 */
function readDay(
  start: TodayState,
  taps: PendingScan[],
  flexible: boolean,
  today: string,
  opensNight?: PendingRules['opensNight'],
): TodayState {
  let day = start
  let earlierDay = day.kind === 'in' && (dayOf(day.checkIn) ?? today) < today
  for (const tap of taps) {
    if (day.kind === 'none') {
      day = { kind: 'in', checkIn: tap.clientTimestampUtc, pending: true }
      earlierDay = false
    } else if (day.kind === 'in') {
      // A tap before the arrival is the arrival itself, still queued behind a reply that came some other way.
      if (tap.clientTimestampUtc <= day.checkIn) continue
      const effect = tapEffect(day.checkIn, tap, { flexible, earlierDay })
      if (effect === 'out') {
        day = { kind: 'done', checkIn: day.checkIn, checkOut: tap.clientTimestampUtc, pending: true }
      } else if (effect === 'new') {
        day = { kind: 'in', checkIn: tap.clientTimestampUtc, pending: true }
        earlierDay = false
      }
    } else if (Date.parse(tap.clientTimestampUtc) - Date.parse(day.checkOut) >= DOUBLE_TAP_MS
      && (flexible || (!day.night && opensNight?.(day, new Date(tap.clientTimestampUtc)) === true))) {
      day = { kind: 'in', checkIn: tap.clientTimestampUtc, pending: true }
      earlierDay = false
    }
  }
  return day
}

/**
 * Is this tap, after last night's exit at `exitAt`, the start of something new today? «Elastik qrafik»: five minutes
 * on, the next session. A fixed night: only after noon — a morning tap is the same exit again, and the server refuses it.
 */
function beginsAfterNight(exitAt: string, tap: PendingScan, flexible: boolean): boolean {
  if (flexible) return Date.parse(tap.clientTimestampUtc) - Date.parse(exitAt) >= DOUBLE_TAP_MS
  return companyHour(new Date(tap.clientTimestampUtc)) >= NIGHT_MORNING_BEFORE
}

/**
 * Does a stretch finished by a tap still on the phone leave the day open for another scan NOW? (review, BLOCKER)
 *  - «Elastik qrafik»: always. The next session may begin at any time — the server's own answer for a flexible day
 *    (/me/today's mayScanAgain).
 *  - last night's stretch (`night`), on a fixed shift: once it is past noon. Before that a second tap is the same
 *    morning's exit and the server refuses it; after it, it is the next arrival — the night worker's own, for tonight.
 *  - a fixed shift's own day: no. A third tap is refused (AlreadyCompleted).
 * The «done» a queued exit produces was the screens' last word on today, for the whole day: a night worker who tapped
 * out at 02:00 with no signal found no checklist, no camera and no button at 21:00.
 */
export function openAfterQueuedExit(day: TodayState, flexible: boolean, now: Date = new Date()): boolean {
  if (day.kind !== 'done' || !day.pending) return false
  if (flexible) return true
  return day.night === true && companyHour(now) >= NIGHT_MORNING_BEFORE
}

/** How long before a shift its arrival is taken — the server's SplitShiftRules.EarlyToleranceHours, in minutes. */
const EARLY_TOLERANCE_MIN = 2 * 60

/** Minutes since midnight in company time. */
function companyMinutes(now: Date): number {
  minuteFormat ??= new Intl.DateTimeFormat('en-GB', { timeZone: COMPANY_TZ, hour: 'numeric', minute: 'numeric', hour12: false })
  const parts = minuteFormat.formatToParts(now)
  const hour = Number(parts.find((p) => p.type === 'hour')?.value ?? '0') % 24
  return hour * 60 + Number(parts.find((p) => p.type === 'minute')?.value ?? '0')
}
let minuteFormat: Intl.DateTimeFormat | null = null

/** "HH:mm" or "HH:mm:ss" as minutes since midnight; NaN when it is not one. */
function hmMinutes(hm: string): number {
  const [h, m] = hm.split(':').map(Number)
  return h! * 60 + (m ?? 0)
}

/**
 * The server's NightScanRules.MayOpenNightAfterMorningBlocks, read on the phone (08.12.2026, round 2 — the independent
 * review's re-check): a night worker's day whose stretches all BEGAN before noon and are all closed takes tonight's
 * arrival from the shift's early tolerance on (two hours before it, never before noon). /me/today says so when it is
 * asked — but its answer holds for the moment it was given: heard at 13:00, or replaced by the phone's own close of the
 * 17:51 exit, it read «finished» at 18:10 with no signal, the camera stayed shut and tonight was never scanned, not even
 * into the queue. Read with the person's own hours (the profile's): where today's plan says otherwise the server judges
 * the scan anyway — and keeps it for a person when it cannot open a stretch — so a wrong guess here costs a scan kept,
 * never a scan lost.
 */
export function nightMayOpenNow(facts: DayFacts | null, now: Date = new Date()): boolean {
  if (!facts?.shiftStart || !facts.shiftEnd || facts.isFlexible) return false
  // "HH:mm" compares correctly as text — the server's own test: End < Start is a night.
  if (!(facts.shiftEnd < facts.shiftStart)) return false
  const start = hmMinutes(facts.shiftStart)
  if (!Number.isFinite(start) || start < NIGHT_MORNING_BEFORE * 60) return false
  const nowMin = companyMinutes(now)
  if (nowMin < NIGHT_MORNING_BEFORE * 60 || nowMin < start - EARLY_TOLERANCE_MIN) return false
  const today = companyDate(now)
  const rows = facts.records.filter((r) => r.attendanceDate === today && !r.isFieldDay && r.checkInAtUtc)
  return rows.length > 0
    && rows.every((r) => !!r.checkOutAtUtc && companyHour(new Date(r.checkInAtUtc!)) < NIGHT_MORNING_BEFORE)
}

/**
 * nightMayOpenNow for a stretch finished ON THE PHONE — its exit still waiting in the queue (round 2, the review's last
 * look): read with that stretch closed at the queued exit, as the server will hold it once the queue is sent. Offline all
 * day, the morning's 17:51 exit kept on the phone left «Çıxış telefonda saxlanılıb» at 18:10 with no way to scan tonight's
 * arrival; the server takes the two in order — 17:51 closes the morning, 18:10 opens the night. Never last night's stretch
 * (`night`): that one is openAfterQueuedExit's.
 */
export function nightMayOpenAfterExit(facts: DayFacts | null, day: TodayState, now: Date = new Date()): boolean {
  if (!facts || day.kind !== 'done' || day.night) return false
  const date = companyDate(new Date(day.checkIn))
  const finished = { attendanceDate: date, checkInAtUtc: day.checkIn, checkOutAtUtc: day.checkOut } as AttendanceRecord
  const others = facts.records.filter((r) => !(r.attendanceDate === date && r.checkInAtUtc === day.checkIn))
  return nightMayOpenNow({ ...facts, records: [...others, finished] }, now)
}

/** How queued taps are read — the facts beyond today's own state that decide what the server will make of them. */
export interface PendingRules {
  /** Last night's stretch as of a moment (nightShiftState / flexibleSessionState asked about that moment). Without
   *  it a queued tap is only ever read against today. */
  nightAt?: NightAt
  /** «Elastik qrafik»: a session past twelve hours is closed only with the person's answer (tapEffect). */
  flexible?: boolean
  /** Every check-in and check-out the server holds that the phone knows of — see heardAlready. */
  recorded?: readonly string[]
  /** A fixed shift's day, finished: does a tap at `at` open tonight's stretch? (nightMayOpenAfterExit — readDay asks it
   *  per tap.) Without it a fixed shift's day ends at its first exit. */
  opensNight?: (finished: TodayState, at: Date) => boolean
}

/** A phone's clock may run a little ahead of the server's. */
const CLOCK_SKEW_MS = 5_000

/**
 * Is this queued tap no new step, because of a scan the server already holds?
 *
 * Above all the case it was written for (Faza 1.1, SF-4): the live send reached the server and was recorded, the answer
 * was lost on the way back, and the phone kept the tap under the same id. The replay will be answered «AlreadyRecorded».
 * Read as a new step, a check-out at 17:00 on a day that takes another stretch («Elastik qrafik», a split shift —
 * /me/today's mayScanAgain) became a NEW arrival: «İşdəsiniz · Giriş 17:00 · 📴 · Çıxış et».
 *
 * The window is the server's own: within five minutes either side of a scan it has recorded, a replay is never a new
 * step — after a check-in it is TooSoonToCheckOut, after a check-out AlreadyCompleted or TooSoonAfterCheckOut (an
 * absolute difference), and before an open stretch OutOfOrder. So the two clocks may disagree by minutes, and the lost
 * answer is still recognised (review, NIT 2) — the server stamps a live scan by ITS clock, the phone the tap by its own,
 * and no offset between them is known here. It reaches further, to the moment the tap was queued, when that is later:
 * a question asked first («çıxırsınız?») can hold the send for longer, and nothing is recorded after the tap was queued.
 */
function heardAlready(tap: PendingScan, recorded: readonly number[]): boolean {
  if (recorded.length === 0) return false
  const at = Date.parse(tap.clientTimestampUtc)
  const until = Math.max(at + DOUBLE_TAP_MS, (tap.queuedAtMs ?? -Infinity) + CLOCK_SKEW_MS)
  return recorded.some((t) => t >= at - DOUBLE_TAP_MS && t <= until)
}

/**
 * The day as the EMPLOYEE experienced it, not as the server has heard about it.
 *
 * Reported from the field, and it is not cosmetic. A scan taken with no signal is saved on the phone
 * and sent later, but the home screen was built only from what the server knows — so after an offline
 * check-in it still read "Giriş et · Hələ giriş etməmisiniz". People concluded the scan had not
 * worked and scanned again.
 *
 * That second tap is the real damage. It is a separate scan with its own idempotency id, so both
 * eventually reach the server, and once they are more than the check-out interval apart the second
 * one is not a duplicate — it is a CHECK-OUT. Somebody who scanned twice at 08:50 and 09:05 because
 * the screen would not admit the first one has their working day closed at nine in the morning, and
 * is paid for fifteen minutes.
 *
 * It also stopped the app auto-opening the scanner on launch (that is gated on `kind === 'none'`),
 * which was pushing them toward exactly that second tap.
 *
 * Deliberately conservative: the queue only ever moves the day FORWARD by one step, and never all the
 * way to finished on its own. Two queued scans still read as "at work", because whether the second
 * one becomes a check-out depends on a server rule about how long after the first it was — and
 * guessing "done" would tell someone their day is closed when it may not be. Guessing "at work" only
 * ever costs an extra scan the server will decline.
 */
export function withPendingScans(
  state: TodayState,
  pending: PendingScan[],
  today: string = todayStr(),
  rules: PendingRules = {},
): TodayState {
  return readPending(state, pending, today, rules).day
}

/**
 * Does a tap still on the phone close last night's stretch? The server has that night open until the tap reaches it,
 * so «çıxış etməyi unutmusunuz» must wait — whatever today has gone on to since (Faza 1.1, SF-2 and review BLOCKER).
 */
export function closesLastNight(
  state: TodayState,
  pending: PendingScan[],
  today: string = todayStr(),
  rules: PendingRules = {},
): boolean {
  return readPending(state, pending, today, rules).nightClosed
}

function readPending(
  state: TodayState,
  pending: PendingScan[],
  today: string,
  rules: PendingRules,
): { day: TodayState; nightClosed: boolean } {
  const unchanged = { day: state, nightClosed: false }
  const recorded = (rules.recorded ?? []).map((iso) => Date.parse(iso)).filter(Number.isFinite)
  const taps = pending
    // The tap's day as the COMPANY counts it — the day the server files an arrival under. Its UTC date is still the day
    // before for every tap between 00:00 and 04:00 in Baku, so a night worker's offline arrival dropped out of this
    // view and the card said «Hələ giriş etməmisiniz» to somebody who had just scanned (audit P1-C). A time that
    // cannot be read belongs to no day.
    .filter((p) => {
      const at = Date.parse(p.clientTimestampUtc)
      return Number.isFinite(at) && companyDate(new Date(at)) === today
    })
    // A tap the server already holds, its answer lost on the way back, is no new step (SF-4).
    .filter((p) => !heardAlready(p, recorded))
    .sort((a, b) => (a.clientTimestampUtc < b.clientTimestampUtc ? -1 : 1))
  if (taps.length === 0) return unchanged
  const flexible = rules.flexible === true

  // A night worker's way OUT. Before noon the server files a scan as the check-out of LAST night's stretch while that
  // stretch is open and today has no row of its own (nightShiftState, flexibleSessionState), and it judges an offline
  // scan at the moment it was taken — so that moment is the one asked about here. Read against today alone, a 02:00
  // exit became «İşdəsiniz · Giriş 02:00» with «Çıxış et» under it, and the second tap that invited is one the server
  // books as a new arrival (Faza 1, audit P1-C: night shifts 00:00–04:00).
  if (state.kind === 'none' && rules.nightAt) {
    const night = rules.nightAt(new Date(taps[0]!.clientTimestampUtc))
    if (night) {
      const session = { flexible: flexible || night.flexible === true, earlierDay: true }
      // Only a tap the server will take as leaving it — not a double tap, an early one only with its «bəli», a long
      // flexible session only with its answer. A tap that opens a new session instead (an answer «new») leaves the
      // night open and begins today.
      for (let i = 0; i < taps.length; i++) {
        const tap = taps[i]!
        if (tap.clientTimestampUtc <= night.checkIn) continue
        const effect = tapEffect(night.checkIn, tap, session)
        if (effect === 'new')
          return { day: readDay({ kind: 'in', checkIn: tap.clientTimestampUtc, pending: true }, taps.slice(i + 1), session.flexible, today, rules.opensNight), nightClosed: false }
        if (effect !== 'out') continue
        // Last night is finished on the phone. What came after it is today's: tonight's arrival, the next session —
        // never swallowed by the exit (review, BLOCKER).
        const after = taps.slice(i + 1).filter((t) => beginsAfterNight(tap.clientTimestampUtc, t, session.flexible))
        const closed: TodayState = { kind: 'done', checkIn: night.checkIn, checkOut: tap.clientTimestampUtc, pending: true, night: true }
        return { day: after.length ? readDay({ kind: 'none' }, after, session.flexible, today, rules.opensNight) : closed, nightClosed: true }
      }
      // Nothing the server will take: the night stays as it is, and so does its card.
      return unchanged
    }
  }

  // Nothing known about today — no signal, and nothing remembered. Only last night could be read, above: anything else
  // a queued tap could be a check-in or a check-out, and this is exactly the moment not to guess.
  if (state.kind === 'none' && state.unknown) return unchanged

  // A day with nothing on it begins with its first queued tap; an open one ends with the tap the server will take as
  // its way out, by its own rules. It used to stop at one step: a check-in AND a check-out both queued still read
  // «İşdəsiniz · Çıxış et», and the person who had just checked out was invited to do it again.
  return { day: readDay(state, taps, flexible, today, rules.opensNight), nightClosed: false }
}


/**
 * A night shift that began yesterday evening and has not been closed yet.
 *
 * The home screen only ever looked at TODAY's row. For a night worker there is no such row at six in
 * the morning — their shift is still yesterday's — so the screen said «Giriş et · Hələ giriş
 * etməmisiniz» to somebody who had been at work for ten hours and was about to leave. The backend
 * was already right: a scan before noon on an overnight shift closes yesterday
 * (`AttendanceController`, the `IsOvernightOn(today-1) && hour < 12` branch). Only the words were
 * wrong, and the words are what decides whether the person taps.
 *
 * That mattered more than a wrong label usually does. Told they had not checked in, a night worker
 * reasonably does nothing — and the shift stays open, which is scored as zero hours for the night
 * they actually worked.
 *
 * The three conditions are the SERVER's, copied deliberately rather than approximated, so the card
 * never promises a check-out the scan will not perform:
 *   1. the shift really is overnight (it ends before it starts),
 *   2. it is before noon in COMPANY time — the same pivot the server uses,
 *   3. today has no row yet, and yesterday's is open.
 *
 * @param now  Injected so this is testable and so a phone left on the wrong timezone cannot change
 *             the answer — every comparison is made in company time.
 */
export function nightShiftState(
  records: readonly AttendanceRecord[],
  shiftStart: string | null | undefined,
  shiftEnd: string | null | undefined,
  now: Date = new Date(),
): { kind: 'night'; checkIn: string } | null {
  if (!shiftStart || !shiftEnd) return null
  // "HH:mm" compares correctly as text, and this is the same test the server makes: End < Start.
  if (!(shiftEnd < shiftStart)) return null
  if (companyHour(now) >= 12) return null

  const today = companyDate(now)
  if (records.some((r) => r.attendanceDate === today && r.checkInAtUtc)) return null

  const last = records.find((r) => r.attendanceDate === dayBefore(today))
  if (!last?.checkInAtUtc || last.checkOutAtUtc) return null
  return { kind: 'night', checkIn: last.checkInAtUtc }
}

/**
 * The longest a flexible session may run and still be closed by a scan on a LATER day — the server's
 * FlexibleScanRules.MaxSessionHours, copied deliberately so the card never promises a check-out the scan will not
 * perform.
 */
export const FLEXIBLE_MAX_SESSION_HOURS = 16

/**
 * Up to this a scan closes an open flexible session without asking; past it the server asks «close or new?» — the
 * server's FlexibleScanRules.ConfirmAfterHours.
 */
export const FLEXIBLE_CONFIRM_AFTER_HOURS = 12

/**
 * «Elastik qrafik»: last night's session still running this morning. The same job nightShiftState does for a night
 * shift, for somebody who has no shift at all: in at 22:00, at 02:00 there is no row for today, and without this the
 * card would say «Giriş et · Hələ giriş etməmisiniz» to a person at work. The server's rule, not an approximation:
 * today has no row, yesterday's is open, and it was opened at most 16 hours ago.
 */
export function flexibleSessionState(
  records: readonly AttendanceRecord[],
  now: Date = new Date(),
): { kind: 'night'; checkIn: string } | null {
  const today = companyDate(now)
  if (records.some((r) => r.attendanceDate === today && r.checkInAtUtc)) return null
  const last = records.find((r) => r.attendanceDate === dayBefore(today))
  if (!last?.checkInAtUtc || last.checkOutAtUtc) return null
  const openFor = now.getTime() - new Date(last.checkInAtUtc).getTime()
  if (openFor < 0 || openFor > FLEXIBLE_MAX_SESSION_HOURS * 3600_000) return null
  return { kind: 'night', checkIn: last.checkInAtUtc }
}

/** What the phone knows of a person's days — from the server just now, or kept on the phone (lib/todayCache). */
export interface DayFacts {
  shiftStart?: string | null
  shiftEnd?: string | null
  /** «Elastik qrafik». */
  isFlexible?: boolean
  /** Rows the server sent: the history, and /me/today's answer. Last night's open one is what matters here. */
  records: readonly AttendanceRecord[]
  /**
   * The server has answered about today — /me/today, just now or kept from earlier today. Its word on «now» stands: an
   * open night is one it carries over (`carriedOver`), and its «nothing today» (204) means no row today and no night to
   * carry. Rows the phone KEPT are then not read into now (review, SHOULD-FIX A).
   */
  answered?: boolean
  /** `records` are what the phone kept (lib/todayCache), not what the server has just sent: they go stale — an exit the
   *  drain sent later, an answer «AlreadyRecorded», an admin's edit. */
  kept?: boolean
}

/**
 * How last night and the queued taps are read, from what the phone knows of the person's days.
 *
 * One builder, for the home card and the scan screen alike, so the two can never tell one person two things (Faza 1.1,
 * SF-2). Each used to build its own: Home from the profile and the history it had just loaded — nothing at all when
 * there was no signal, which is exactly when exits are queued — and the scan screen none. A 02:00 exit kept on the
 * phone then read «İşdəsiniz · Giriş 02:00 · Çıxış et» on Home, and «Giriş: 02:00 (📴 telefonda) — hələ çıxış
 * etməmisiniz» on the scan screen; on «Elastik» the second tap that invited opens a new session on the server.
 */
export function dayRules(
  facts: DayFacts | null,
  queued: readonly PendingScan[] = [],
): PendingRules & { nightAt: NightAt; nightNow: (now?: Date) => Night | null; opensNight: NonNullable<PendingRules['opensNight']> } {
  const flexible = facts?.isFlexible === true
  // The server's own word that last night is still open (/me/today, carriedOver — N2). It knows the night's real shift,
  // a cover included, where the profile's hours are only the person's own.
  const carried = facts?.records.find((r) => r.carriedOver === true && r.checkInAtUtc && !r.checkOutAtUtc)
  const fromCarried = (at: Date): Night | null => {
    if (!facts || !carried?.checkInAtUtc || !carriedHolds(carried, facts.records, flexible, at)) return null
    return flexible ? { kind: 'night', checkIn: carried.checkInAtUtc, flexible: true } : { kind: 'night', checkIn: carried.checkInAtUtc }
  }
  const fromRows = (at: Date): Night | null => {
    if (!facts) return null
    const night = flexible ? flexibleSessionState(facts.records, at) : nightShiftState(facts.records, facts.shiftStart, facts.shiftEnd, at)
    return night && flexible ? { ...night, flexible: true } : night
  }
  // As of a queued tap's moment: whatever the phone knows of that night — the server's word, the rows, a queued arrival.
  const nightAt: NightAt = (at) => {
    if (!facts) return null
    return fromCarried(at) ?? fromRows(at) ?? queuedNight(facts, queued, flexible, at)
  }
  // Now: once the server has answered about today, kept rows say nothing of now — only the server's own word and the
  // phone's queue do. A night the drain has since closed read on as open: «🌙 Gecə növbəsi · Çıxış et», no selfie, and
  // the server recorded a CHECK-IN with no arrival photo (review, SHOULD-FIX A).
  const nightNow = (now: Date = new Date()): Night | null => {
    if (!facts) return null
    return fromCarried(now)
      ?? (facts.answered && facts.kept ? null : fromRows(now))
      ?? queuedNight(facts, queued, flexible, now)
  }
  // What the server holds, for telling a queued tap it already has (SF-4). A field day's times are a field visit's.
  const recorded = (facts?.records ?? [])
    .filter((r) => !r.isFieldDay)
    .flatMap((r) => [r.checkInAtUtc, r.checkOutAtUtc])
    .filter((iso): iso is string => !!iso)
  // Tonight's arrival after a morning finished on the phone — asked of each queued tap at its own moment (readDay).
  const opensNight = (finished: TodayState, at: Date): boolean => nightMayOpenAfterExit(facts, finished, at)
  return { nightAt, nightNow, flexible, recorded, opensNight }
}

/**
 * Last night's ARRIVAL, still on this phone (Faza 1.1, SF-3). Shift 22:00–06:00: the 22:00 arrival was taken with no
 * signal, and the app is opened with one at 02:30. Home's requests answer before the drain has sent the arrival, so the
 * server knows no night, and the tap was dropped as yesterday's: «Bu gün · Giriş et · Hələ giriş etməmisiniz», and the
 * scanner opened by itself. The tap made there is sent after the arrival — and closes the night at 02:30.
 *
 * For an overnight shift before noon, or a flexible session within its sixteen hours: yesterday's queued taps that are
 * later than everything the server holds are read as that day — and if they leave a stretch open, that is last night.
 * A fixed shift's afternoon only: a morning tap of yesterday belongs to the night before it.
 */
function queuedNight(facts: DayFacts, queued: readonly PendingScan[], flexible: boolean, at: Date): Night | null {
  const overnight = !!facts.shiftStart && !!facts.shiftEnd && facts.shiftEnd < facts.shiftStart
  if (queued.length === 0 || (!flexible && (!overnight || companyHour(at) >= 12))) return null
  const today = companyDate(at)
  const yesterday = dayBefore(today)
  // The server's own rows decide where it has any: today's, or an open stretch of yesterday's.
  if (facts.records.some((r) => r.checkInAtUtc && (r.attendanceDate === today || (r.attendanceDate === yesterday && !r.checkOutAtUtc))))
    return null
  const heard = facts.records.reduce((latest, r) => Math.max(
    latest, Date.parse(r.checkInAtUtc ?? '') || -Infinity, Date.parse(r.checkOutAtUtc ?? '') || -Infinity), -Infinity)
  const taps = queued.filter((p) => {
    const t = Date.parse(p.clientTimestampUtc)
    return Number.isFinite(t) && t > heard && t <= at.getTime() && companyDate(new Date(t)) === yesterday
      && (flexible || companyHour(new Date(t)) >= 12)
  })
  if (taps.length === 0) return null
  const evening = withPendingScans({ kind: 'none' }, taps, yesterday, { flexible })
  if (evening.kind !== 'in') return null
  if (flexible && at.getTime() - Date.parse(evening.checkIn) > FLEXIBLE_MAX_SESSION_HOURS * HOUR_MS) return null
  return { kind: 'night', checkIn: evening.checkIn, pending: true, ...(flexible ? { flexible: true } : {}) }
}

/**
 * Does a stretch the server carried over still close with a scan at `at`? The server's rule for carrying it, asked
 * again — because the phone may be reading an answer it kept hours ago: it is the previous company day's, today has no
 * row of its own, and the scan would close it — before noon for a fixed shift, within sixteen hours for a flexible one.
 */
function carriedHolds(row: AttendanceRecord, records: readonly AttendanceRecord[], flexible: boolean, at: Date): boolean {
  const today = companyDate(at)
  if (row.attendanceDate !== dayBefore(today)) return false
  if (records.some((r) => r.attendanceDate === today && r.checkInAtUtc && !r.carriedOver)) return false
  const openFor = at.getTime() - Date.parse(row.checkInAtUtc!)
  if (!(openFor >= 0)) return false
  return flexible ? openFor <= FLEXIBLE_MAX_SESSION_HOURS * HOUR_MS : companyHour(at) < 12
}
