// Drains the offline scan queue (offlineQueue.ts) back to the server. Called when the app loads and
// whenever the connection returns. Each item carries the client id it was first sent with, so the
// server de-duplicates replays — a scan is never double-recorded even if this runs twice.
//
// Two rules this file exists to keep:
//   • Every scan is replayed AS THE PERSON WHO MADE IT, never as whoever is signed in. The queue
//     lives on the device, so on a crew phone — where thirty workers take turns at one handset — the
//     naive drain files A's scan, and A's selfie, under B. Each item carries its owner and each is
//     sent with that owner's own saved token.
//   • A queued scan never disappears in silence. If it cannot be replayed honestly, the employee is
//     told and the admin sees it on the Problems screen — because the person tapped the button, saw
//     a green card, and would otherwise just be marked absent.
import { apiRequest, getToken } from '../api/client'
import { decodeJwt } from './jwt'
import { listProfiles } from './profiles'
import { reportFailure } from './scanFailures'
import { addReject } from './offlineRejects'
import { isPermanentQueuedReject } from './scanReject'
import {
  allScans, settleScan, scansFor, isTooOldToReplay, isServerUnavailable, noteServerError, isPoisoned, QUEUE_CHANGED,
  type QueuedScan,
} from './offlineQueue'
import { flushFailures } from './scanFailures'
import { rememberCheckOut } from './todayCache'

/**
 * The drain under way, if one is. One at a time — and a promise rather than a flag, so a live scan can wait for the
 * drain that is already sending its own earlier taps instead of overtaking it (sendOwnQueueFirst).
 */
let running: Promise<void> | null = null

/**
 * A queued scan's request may take this long. Without a deadline one hung connection held the drain — and every drain
 * after it, which only join the one under way — until the browser itself gave up, minutes later.
 *
 * A minute, not the live scan's 20 s (Faza 1.1): nobody stands waiting on the drain, and a selfie on a slow line in an
 * old WebView (Chrome < 103 streams no upload) can take longer than 20 s to go up — cut off at 20 s it never got
 * through at all, however often it was tried. The live scan keeps its 20 s: a person is waiting on that one.
 */
export const DRAIN_REQUEST_MS = 60_000

/**
 * A scan the server has answered for, which the phone could not then take out of its queue — the archive write was
 * aborted, as a full phone aborts one. It stayed queued and was sent again, selfie and all, by every drain: once a
 * minute. The answer will not change, so it is not sent again for a while — longer each time (Faza 1.1). In memory: the
 * next opening of the app tries once more.
 */
const unsettled = new Map<string, { failures: number; untilMs: number }>()
/** The first pause after a failed archive write, doubled after each one, up to SETTLE_BACKOFF_MAX_MS. */
export const SETTLE_BACKOFF_MS = 5 * 60_000
const SETTLE_BACKOFF_MAX_MS = 60 * 60_000

/** Tests only: forget the pauses. */
export function resetSettleBackoff(): void {
  unsettled.clear()
}

/**
 * Take a scan the server has answered for out of the queue. False when the phone could not write that down: the scan
 * stays queued, and the drain leaves it alone for a while (unsettled).
 */
async function settleAnswered(item: QueuedScan, result: Parameters<typeof settleScan>[1]): Promise<boolean> {
  try {
    await settleScan(item, result)
    unsettled.delete(item.clientScanId)
    return true
  } catch {
    const failures = (unsettled.get(item.clientScanId)?.failures ?? 0) + 1
    const pause = Math.min(SETTLE_BACKOFF_MS * 2 ** (failures - 1), SETTLE_BACKOFF_MAX_MS)
    unsettled.set(item.clientScanId, { failures, untilMs: Date.now() + pause })
    return false
  }
}

/** One account this device can speak for, and the token to speak with. */
interface Identity {
  employeeId: string | null
  /**
   * Undefined for the ACTIVE session — it goes through the ordinary path, so a 401 there correctly
   * ends the session of the person holding the phone. A saved profile carries its own token instead,
   * and its 401 is contained to that profile.
   */
  token?: string
}

/**
 * Everyone whose queued scans this device may send: the signed-in employee first, then every other
 * saved profile. Order matters only in that the holder's own scans go first, which is the queue most
 * likely to be watched.
 */
function identities(activeToken: string): Identity[] {
  const me = decodeJwt(activeToken)?.sub ?? null
  const out: Identity[] = [{ employeeId: me }]
  for (const p of listProfiles()) if (p.employeeId !== me) out.push({ employeeId: p.employeeId, token: p.token })
  return out
}

function toBody(item: QueuedScan) {
  return {
    qrToken: item.qrToken,
    deviceFingerprint: item.deviceFingerprint,
    latitude: item.latitude,
    longitude: item.longitude,
    ...(item.photoBase64 ? { photoBase64: item.photoBase64 } : {}),
    ...(!item.photoBase64 && item.photoMissingReason ? { photoMissingReason: item.photoMissingReason } : {}),
    clientScanId: item.clientScanId,
    clientTimestampUtc: item.clientTimestampUtc,
    offline: true,
    // SEC-003: the phone's clock now, as it sends — a clock still wrong at sync time made the scan's time too — and the
    // server time it had seen before the tap. Both only mark a scan for the admin; neither can refuse one.
    clientSentAtUtc: new Date().toISOString(),
    ...(item.lastServerTimeUtc ? { lastServerTimeUtc: item.lastServerTimeUtc } : {}),
    ...(item.confirmEarlyCheckOut ? { confirmEarlyCheckOut: true } : {}),
    // The answer the employee gave online before the scan was queued — the replay cannot ask again.
    ...(item.longSession ? { longSession: item.longSession } : {}),
    ...(item.accuracy !== undefined ? { accuracy: item.accuracy } : {}),
    ...(item.mockLocation !== undefined ? { mockLocation: item.mockLocation } : {}),
  }
}

/**
 * A definitive 4xx that means the attendance is ALREADY RECORDED, not lost. An offline batch produces
 * these routinely — two morning scans arrive together and the second is refused because the first
 * already closed the shift. Reporting them would raise a red "your day was lost" banner and a
 * BLOCKING row on the Problems screen for an ordinary, harmless outcome, and admins who see that a
 * few times stop trusting the colour that actually matters.
 */
const ALREADY_RECORDED = new Set([
  'AlreadyCompleted', 'DuplicateCheckIn', 'TooSoonToCheckOut',
  // A tap soon after arriving that nobody confirmed as leaving: the server kept the check-in and
  // ignored the retry, which is the outcome the person wanted. Their day is open for the real exit.
  'ConfirmEarlyCheckOut',
  // «Elastik qrafik»: a retry right after a check-out. The check-out stands; nothing was lost.
  'TooSoonAfterCheckOut',
])

/**
 * Is the server well as a whole? Asked only after it failed on one queued scan, to tell «this scan» from «everything»:
 * /health runs a query, so a database that is down answers 503 here and the scan is not counted against itself.
 */
async function serverAnswers(): Promise<boolean> {
  try {
    const { status } = await apiRequest('/health', { auth: false, timeoutMs: 5_000 })
    return status === 200
  } catch {
    return false
  }
}

/**
 * As what the server recorded a scan it took: its own action — or, for «AlreadyRecorded», the recordedAction a server
 * may add. AlreadyRecorded is the scan whose answer was lost: the live send reached the server, the phone saw only a
 * dropped line or a timeout and queued it under the same clientScanId, and the replay finds it in the ledger. It was
 * recorded — archived as sent, never refused and never queued again; with no recordedAction it is simply «sent».
 */
function recordedAs(data: unknown): 'CheckIn' | 'CheckOut' | undefined {
  if (!data || typeof data !== 'object') return undefined
  const { action, recordedAction } = data as { action?: unknown; recordedAction?: unknown }
  const as = action === 'AlreadyRecorded' ? recordedAction : action
  return as === 'CheckIn' || as === 'CheckOut' ? as : undefined
}

/**
 * The check-out the server recorded for a queued scan, written into the rows the phone keeps (lib/todayCache): by the
 * record and its arrival when the answer says them, else by the time an «AlreadyRecorded» answer gives.
 */
function keepCheckOut(employeeId: string | null, data: unknown): void {
  const said = (data && typeof data === 'object' ? data : {}) as {
    recordId?: string; checkInAtUtc?: string; checkOutAtUtc?: string; recordedAtUtc?: string
  }
  rememberCheckOut(employeeId, {
    recordId: said.recordId, checkInAtUtc: said.checkInAtUtc, checkOutAtUtc: said.checkOutAtUtc ?? said.recordedAtUtc,
  })
}

/**
 * The server KEPT the scan for a person instead of writing it (08.12.2026, the owner's rule: no real scan is lost in
 * silence) — `kept: true` beside the answer an older phone reads («AlreadyCompleted», «OutOfOrder», …), or the ledger's
 * «AlreadyRecorded» for a scan it kept on an earlier send. Null for every other answer.
 */
export function keptBy(data: unknown): { code?: string; reason?: string } | null {
  if (!data || typeof data !== 'object') return null
  const d = data as { kept?: unknown; error?: unknown; keptReason?: unknown; action?: unknown; recordedAction?: unknown }
  if (d.kept === true)
    return {
      ...(typeof d.error === 'string' ? { code: d.error } : {}),
      ...(typeof d.keptReason === 'string' ? { reason: d.keptReason } : {}),
    }
  if (d.action === 'AlreadyRecorded' && d.recordedAction === 'KeptForReview') return { code: 'AlreadyRecorded' }
  return null
}

/** The server's error code, when the body carries one. */
function errorCode(data: unknown): string | undefined {
  return data && typeof data === 'object' && 'error' in data && typeof data.error === 'string'
    ? data.error
    : undefined
}

/**
 * Replays every queued scan this device can still speak for — the signed-in employee's, and every
 * saved profile's. Safe to call repeatedly: a call while a drain is under way returns that drain.
 */
export function syncOfflineScans(): Promise<void> {
  if (running) return running
  if (typeof navigator !== 'undefined' && navigator.onLine === false) return Promise.resolve()
  // A signed-in session is still the precondition: with nobody signed in there is no active account
  // to bound the pass, and replaying saved profiles from a logged-out phone would be a background
  // job nobody asked for.
  const token = getToken()
  if (!token) return Promise.resolve()

  const drain = drainAll(token).finally(() => {
    if (running === drain) running = null
  })
  running = drain
  return drain
}

async function drainAll(token: string): Promise<void> {
  const who = identities(token)
  const known = new Set(who.map((i) => i.employeeId))

  // Every stale item belonging to somebody this device can NO LONGER speak for — a profile that was
  // removed, or a scan left behind by a previous holder of the phone — leaves the queue for the
  // archive, where it stays. Not reported: the report would be attributed to whoever is signed in
  // now, which is the very misattribution this file exists to prevent.
  const now = Date.now()
  for (const item of await allScans()) {
    if (isTooOldToReplay(item, now) && item.employeeId !== undefined && !known.has(item.employeeId))
      await settleScan(item, { outcome: 'expired' })
  }

  for (const identity of who) if (!(await drainFor(identity))) break
}

/**
 * Before a live scan goes out: this person's own queued scans go first, so the server hears the taps in the order
 * they were made.
 *
 * Audit 03.12.2026, P0-2. A tap at 07:55 with no signal waits in the queue; at 08:10 the signal is back and the
 * person taps again. Sent at once, the 08:10 tap became the arrival — late — and when the queue drained, the 07:55
 * one reached a day that had already begun after it. It was filed as «already recorded» and its selfie deleted. The
 * server now refuses such a scan by name («OutOfOrder»), so it is no longer lost in silence; this makes it not happen.
 *
 * Never a wall in front of the scan: it waits at most `budgetMs`, starts at most one drain of its own, and stops
 * waiting when that drain could not send them (no line, the server unwell). Waiting on a queue that cannot move would
 * let one stuck scan hold up every scan after it — then the live scan goes as it always did, and the server's
 * «OutOfOrder» keeps the late one in sight.
 */
export async function sendOwnQueueFirst(employeeId: string | null, budgetMs: number): Promise<void> {
  const deadline = Date.now() + budgetMs
  let started = false
  for (;;) {
    const left = deadline - Date.now()
    if (left <= 0) return
    // The read of the queue is inside the budget too: an IndexedDB that takes its ten seconds to open (OPEN_DB_MS) held
    // the live scan for all of them, past the budget meant to bound it.
    const mine = await within(scansFor(employeeId).catch(() => [] as QueuedScan[]), left)
    if (mine === null || mine.length === 0) return
    let drain = running
    if (!drain) {
      // Our own drain has been and gone and they are still here: the line or the server. Another one now would only
      // say so again.
      if (started) return
      started = true
      drain = syncOfflineScans()
      if (!running) return // it could not even start: no line, or nobody signed in
    }
    // A drain sends the signed-in person's scans first (identities), so the queue moving is the moment to look again.
    await Promise.race([drain.catch(() => {}), queueMoved(left)])
  }
}

/** `work`'s answer, or null once `ms` have passed without one. */
function within<T>(work: Promise<T>, ms: number): Promise<T | null> {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(null), ms)
    void work.then((value) => {
      clearTimeout(timer)
      resolve(value)
    })
  })
}

/** Resolves when the queue next changes, or after `ms`. */
function queueMoved(ms: number): Promise<void> {
  return new Promise((resolve) => {
    const done = () => {
      window.removeEventListener(QUEUE_CHANGED, done)
      window.clearTimeout(timer)
      resolve()
    }
    const timer = window.setTimeout(done, ms)
    window.addEventListener(QUEUE_CHANGED, done)
  })
}

/**
 * Replays one account's queued scans. Returns false when the drain should stop entirely — the network
 * dropped or the server is unwell, so trying the next account would only burn battery on a phone that
 * has just come back from a day in a pocket.
 *
 * A 401 or 403 returns TRUE: those are states of one ACCOUNT (its PIN was reset, it is still on a
 * temporary PIN), and the other twenty-nine people on a crew phone have nothing to do with it.
 */
async function drainFor({ employeeId: me, token }: Identity): Promise<boolean> {
  const as = token ? { token } : {}
  // Which account a failure report should be filed under. Undefined for the active session — the
  // report then goes the ordinary way, as the signed-in employee — and the profile's own id when we
  // are draining somebody else's queue, so scanFailures can send it with THEIR token.
  const reportAs = token ? me ?? undefined : undefined

  for (const item of await scansFor(me)) {
    // Answered already, and the phone could not write the answer down: left alone for a while (unsettled). The server
    // has its answer, so the scans after it do not wait behind it.
    const pause = unsettled.get(item.clientScanId)
    if (pause && Date.now() < pause.untilMs) continue

    // Older than the server accepts (thirty days): it would only be refused. It leaves the queue for
    // the archive — never the bin — and loudly: the employee sees a banner and the admin gets a
    // Problems row, which is what makes a manual correction possible.
    if (isTooOldToReplay(item, Date.now())) {
      // Settled FIRST: if the report threw, "reported but still queued" would report it again on
      // every drain, and the throw would escape and abandon the remaining items.
      if (!(await settleAnswered(item, { outcome: 'expired' }))) continue
      reportFailure('OfflineExpired', undefined, item.clientTimestampUtc, reportAs)
      addReject({ kind: 'OfflineExpired', scanAtIso: item.clientTimestampUtc, atMs: Date.now(), employeeId: me })
      continue
    }

    try {
      const { status, data } = await apiRequest('/api/attendance/scan', {
        method: 'POST', body: toBody(item), timeoutMs: DRAIN_REQUEST_MS, ...as,
      })

      // The server is unwell — a deploy window, an overloaded gateway. Stop the whole pass; nothing
      // is dropped and the heartbeat tries again shortly.
      if (isServerUnavailable(status)) return false

      // The server FAILED on this scan: an exception of ours, which it now answers readably (ServerErrors) instead of
      // looking like no network. This used to stop the whole pass like an outage, and a scan the server can never take
      // then held the queue — every profile's on a crew phone — for the thirty days until it expired (audit
      // 03.12.2026, P1-1). Now:
      //   • the whole pass stops only if the server is unwell as a whole — its /health touches the database, and a
      //     scan is never counted against itself for an outage;
      //   • otherwise only THIS person's queue waits behind it — their taps still reach the server in the order they
      //     were made — and the others on the phone go on;
      //   • it is retried as usual, and set aside once it has failed SERVER_ERROR_TRIES times over at least an hour:
      //     archived with its selfie, reported, the employee told — so the day can be entered by hand.
      if (status >= 500) {
        if (!(await serverAnswers())) return false
        const noted = await noteServerError(item, Date.now())
        if (!noted) continue
        if (!isPoisoned(noted, Date.now())) return true
        if (!(await settleAnswered(noted, { outcome: 'rejected', code: 'ServerError' }))) continue
        reportFailure('OfflineServerError', undefined, item.clientTimestampUtc, reportAs)
        addReject({ kind: 'OfflineRejected', code: 'ServerError', scanAtIso: item.clientTimestampUtc, atMs: Date.now(), employeeId: me })
        continue
      }

      const code = errorCode(data)

      // Two 403s must not be kept, and for the same reason: nothing about resending can change the
      // answer. A device-permission 403 is about the PHONE ("you may not use this shared handset"),
      // and an OutsideRadius 403 is about WHERE THE TAP WAS TAKEN — the position is frozen in the
      // payload, so the retry is byte-for-byte the request just refused. Keeping either let the
      // 60-second heartbeat resend one tap for hours (75 times on a device code, 132 on a geofence
      // one) while the worker's screen still said "göndərilməyi gözləyir". Drop and tell them.
      if (isPermanentQueuedReject(status, code)) {
        if (!(await settleAnswered(item, { outcome: 'rejected', code }))) continue
        reportFailure('OfflineRejected', undefined, item.clientTimestampUtc, reportAs)
        addReject({ kind: 'OfflineRejected', code, scanAtIso: item.clientTimestampUtc, atMs: Date.now(), employeeId: me })
        continue
      }

      // Every OTHER 401/403 is a state of one ACCOUNT, not of the scan and not of the server: its PIN
      // was reset, or it is still on a temporary PIN and refused everything but the "set your PIN"
      // endpoint. Its queue keeps — a scan must never be thrown away for a condition that clears the
      // moment somebody picks a PIN — and the other accounts on this phone still get their turn.
      if (status === 401 || status === 403) return true

      // Kept by the server for a person (KeptScan): it has the scan and its selfie, and it is on the admin's «Problemlər»
      // — neither lost nor refused, so no failure report and no red banner. Asked before the «already recorded» set below:
      // the answer beside `kept` is the one an older phone files there.
      const kept = keptBy(data)
      if (kept) {
        await settleAnswered(item, { outcome: 'kept', ...kept })
        continue
      }

      // Recorded — or a definitive 4xx (AlreadyCompleted, …) that no retry can change. Either way it
      // leaves the queue for the archive, with the verdict. A refusal is NOT silent: the employee was
      // shown a card when they tapped; without this they are simply absent that day and nobody knows.
      if (status < 400) {
        const recorded = recordedAs(data)
        // A check-out delivered closes the row the phone kept for that stretch: read on as open, a night the drain had
        // ended was offered «Çıxış et» with no selfie, and the server recorded an arrival with no photo (review,
        // SHOULD-FIX A). Whether or not the archive write below succeeds — the server has it either way.
        if (recorded === 'CheckOut') keepCheckOut(me, data)
        await settleAnswered(item, { outcome: 'sent', action: recorded })
      } else if (ALREADY_RECORDED.has(code ?? '')) {
        await settleAnswered(item, { outcome: 'ignored', code })
      } else {
        if (!(await settleAnswered(item, { outcome: 'rejected', code }))) continue
        reportFailure('OfflineRejected', undefined, item.clientTimestampUtc, reportAs)
        addReject({ kind: 'OfflineRejected', code, scanAtIso: item.clientTimestampUtc, atMs: Date.now(), employeeId: me })
      }
    } catch {
      // Network dropped mid-drain — stop everything; the rest stays queued for the next attempt.
      return false
    }
  }
  return true
}

/** Wire the app so the queue drains on load and whenever the connection returns. Idempotent. */
export function startOfflineSync(): () => void {
  const run = () => {
    void syncOfflineScans()
    // The drain is now a PRODUCER of failure reports, so flush any that could not be sent.
    void flushFailures()
  }
  run()
  window.addEventListener('online', run)
  // 'online' never fires on a one-bar link where navigator.onLine stayed true the whole time, and
  // it never fires when the app is simply reopened. Coming back to the foreground is the moment a
  // phone that has been in a pocket all morning actually has signal again.
  document.addEventListener('visibilitychange', onVisible)
  // And NEITHER of those fires when the network was fine all along but the SERVER was down — a scan
  // queued during a deploy window, with the app left open on the result card, would wait for a
  // signal that never comes. A slow heartbeat is the recovery path for exactly that case; with an
  // empty queue it is a couple of local IndexedDB reads and no network, so idling costs nothing.
  const heartbeat = window.setInterval(run, 60_000)
  return () => {
    window.removeEventListener('online', run)
    document.removeEventListener('visibilitychange', onVisible)
    window.clearInterval(heartbeat)
  }

  function onVisible() {
    if (document.visibilityState === 'visible') run()
  }
}
