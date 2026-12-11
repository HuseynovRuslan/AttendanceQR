// A tiny IndexedDB queue for scans made with no connection. Each item is one check-in/out tap that
// couldn't reach the server; the sync drainer (offlineSync.ts) replays them when the app is online.
// Kept dependency-free and separate from the device-id store so neither can corrupt the other.

const DB_NAME = 'qrlog-offline'
const STORE = 'scans'
/**
 * Where a scan goes when it leaves the queue — sent, ignored, refused or too old. NEVER deleted: the
 * owner's rule (2026-09-18) is that an offline scan is never lost, and the phone is the one place that
 * still holds the tap, the time, the position and the selfie when somebody asks «I scanned — where is
 * my day?». It used to be thrown away at 18 hours: ninety scans by forty-two people in one month.
 */
const ARCHIVE = 'archive'
const VERSION = 2

/**
 * How long the SERVER still accepts a queued scan — its OfflineTrustWindowHours, thirty days. Past it
 * the scan is not replayed (the server would refuse it) but it is not deleted either: it moves to the
 * archive with the verdict, and the employee and the admin are told.
 */
export const MAX_QUEUED_AGE_MS = 30 * 24 * 60 * 60 * 1000

/** One queued scan — everything the /api/attendance/scan call needs, captured at tap time. */
export interface QueuedScan {
  clientScanId: string
  qrToken: string
  deviceFingerprint: string
  latitude: number
  longitude: number
  photoBase64?: string
  /**
   * Why a selfie the scan wanted is not there (the camera's answer — «denied», «timeout», …). The server keeps it on a
   * check-out where the company has the exit face check («çıxış selfisi»), so a manager reads why, never a blank; it
   * ignores it everywhere else. Absent when there is a photo, when none was wanted, and on everything queued before.
   */
  photoMissingReason?: string
  /** The phone's clock (ISO) when the scan was taken — the server uses this as the record time. */
  clientTimestampUtc: string
  /**
   * SEC-003: the latest server time the phone had seen BEFORE the tap (serverClock.ts). A scan timed earlier than that was
   * taken on a clock moved back; the server marks it for the admin, never refuses it. Absent when the phone had never
   * reached the server, and on everything queued before this field existed.
   */
  lastServerTimeUtc?: string
  queuedAtMs: number
  /**
   * WHOSE scan this is, from the JWT at tap time. The queue lives on the device, not in the session,
   * so without this a shared site phone replays whatever is queued under whoever happens to be signed
   * in next: employee A's scan becomes B's check-in, with A's selfie filed under B and face-matched
   * against B's reference. Undefined only for items queued before this field existed.
   */
  employeeId?: string
  /**
   * The employee answered «bəli, çıxıram» before this was queued. A check-out within two hours of
   * arriving is otherwise read by the server as a «did it work?» retry and changes nothing — see
   * EarlyCheckOutRules on the server. Absent on everything queued before the question existed.
   */
  confirmEarlyCheckOut?: boolean
  /**
   * «Elastik qrafik»: the employee's answer to «finishing the session you started at …?» — "close" or "new" — when the
   * server asked it before this scan was queued. Without it the replay is asked again, an offline replay cannot be
   * answered, and the server refuses it (ConfirmLongSession): the scan was archived as refused (audit P1-B). Absent on
   * a scan that was never asked, and on everything queued before this field existed — those replay as they always did.
   */
  longSession?: 'close' | 'new'
  /**
   * How many times the server failed on this scan (answered 500 — an exception of ours, not a refusal), and when it
   * first did. Absent until the first such answer. See isPoisoned.
   */
  serverErrors?: number
  firstServerErrorAtMs?: number
  /** The phone's ± metres for the position, and whether the Android app saw a mock-location app (P1-3, P1-6). */
  accuracy?: number
  mockLocation?: boolean
}

/** A queued scan the server keeps failing on is set aside only after this many failures… */
export const SERVER_ERROR_TRIES = 3
/** …spread over at least this long — a bug fixed by the next deploy should still let it through. */
export const SERVER_ERROR_PATIENCE_MS = 60 * 60 * 1000

/**
 * Has the server failed on this scan often enough, for long enough, that it should stop holding the person's later
 * scans? Audit 03.12.2026, P1-1: one scan the server could not take held the whole queue — every profile's on a crew
 * phone — until it expired thirty days later. A pure rule on purpose, so it can be tested without a browser.
 */
export function isPoisoned(item: QueuedScan, nowMs: number): boolean {
  return (item.serverErrors ?? 0) >= SERVER_ERROR_TRIES
    && item.firstServerErrorAtMs !== undefined
    && nowMs - item.firstServerErrorAtMs >= SERVER_ERROR_PATIENCE_MS
}

/**
 * Statuses that mean the SERVER is temporarily unreachable — a deploy window, a crashed backend
 * behind a live proxy, an overloaded gateway — not that the scan was judged and refused. These are
 * the "your tap must not be lost" cases: the scan goes to the queue exactly as if the network had
 * dropped, and the replay is safe because every tap carries an idempotency id from the start.
 *
 * Deliberately NOT 500: a deterministic server bug answers 500 to the same payload every time, so
 * queueing it would retry a scan that can never succeed and hide the bug behind a green card. And
 * never any 4xx — those are real answers (wrong device, outside the fence, session expired), and
 * treating them as outages would replay scans the server has already refused for a reason.
 *
 * A pure rule on purpose, so it can be tested without a browser.
 */
export function isServerUnavailable(status: number): boolean {
  return status === 502 || status === 503 || status === 504
}

/** Fired on the window whenever the queue changes, so any badge can refresh its count. */
export const QUEUE_CHANGED = 'qrlog:queue-changed'

function notifyChanged() {
  if (typeof window !== 'undefined') window.dispatchEvent(new Event(QUEUE_CHANGED))
}

/**
 * How long opening the database may take. It answers in milliseconds; an engine that never answers at all — WebKit
 * 14.1's first open after launch, an upgrade blocked by a connection nobody closes — held whatever waited on it for
 * good, and on the scan path that is «Yoxlanılır…» with nothing saved (audit P2-g). Past this the open is refused, and
 * every caller already takes a refusal as «no queue» or «could not save».
 */
export const OPEN_DB_MS = 10_000

function openDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, VERSION)
    let late = false
    const timer = setTimeout(() => {
      late = true
      reject(new DOMException('The offline queue did not open in time.', 'TimeoutError'))
    }, OPEN_DB_MS)
    req.onupgradeneeded = () => {
      if (!req.result.objectStoreNames.contains(STORE)) {
        req.result.createObjectStore(STORE, { keyPath: 'clientScanId' })
      }
      if (!req.result.objectStoreNames.contains(ARCHIVE)) {
        req.result.createObjectStore(ARCHIVE, { keyPath: 'clientScanId' })
      }
    }
    req.onsuccess = () => {
      clearTimeout(timer)
      // Opened after its caller gave up: nothing is written through it, and it is not left open.
      if (late) req.result.close()
      else resolve(req.result)
    }
    req.onerror = () => {
      clearTimeout(timer)
      reject(req.error)
    }
  })
}

/**
 * A write that the engine aborts — a QuotaExceededError at commit on a full phone — fires `abort`, never `complete`
 * and not always `error`: listened for, or the write's promise waits for good (audit P2-g).
 */
function aborted(tx: IDBTransaction, reject: (reason: unknown) => void): void {
  tx.onabort = () => reject(tx.error ?? new DOMException('The transaction was aborted.', 'AbortError'))
}

/**
 * The database, for SAVING a tap: an open that timed out is asked for once more (Faza 1.1). The tap is in memory only,
 * and the alternative is the red «Şəbəkə xətası» card — an engine whose first open after launch hung (OPEN_DB_MS)
 * usually answers the next one.
 */
async function openDbToSave(): Promise<IDBDatabase> {
  try {
    return await openDb()
  } catch (err) {
    if ((err as { name?: unknown } | null)?.name !== 'TimeoutError') throw err
    return openDb()
  }
}

export async function enqueueScan(item: QueuedScan): Promise<void> {
  const db = await openDbToSave()
  await new Promise<void>((resolve, reject) => {
    const tx = db.transaction(STORE, 'readwrite')
    tx.objectStore(STORE).put(item)
    tx.oncomplete = () => resolve()
    tx.onerror = () => reject(tx.error)
    aborted(tx, reject)
  })
  db.close()
  notifyChanged()
}

/**
 * May THIS employee replay this queued scan? Their own, plus any legacy item queued before employeeId
 * existed. Legacy items are still sent rather than dropped — the overwhelmingly common case is the
 * same person on their own phone, and dropping would cost them the attendance record this queue
 * exists to protect. That window closes on its own: nothing new is written without an owner, and
 * anything left is cleared by the age rule below.
 *
 * A pure rule on purpose, so it can be tested without a browser — the cost of getting it wrong is
 * one person's attendance recorded against another person's name.
 */
export function mayReplay(item: QueuedScan, employeeId: string | null): boolean {
  return item.employeeId === undefined || item.employeeId === employeeId
}

/**
 * Past this age the phone's clock is no longer trusted by the server, so replaying would write the
 * WRONG DAY rather than a late one. See MAX_QUEUED_AGE_MS.
 */
export function isTooOldToReplay(item: QueuedScan, nowMs: number): boolean {
  return nowMs - item.queuedAtMs > MAX_QUEUED_AGE_MS
}

/** The queued scans this employee may replay, oldest first. */
export async function scansFor(employeeId: string | null): Promise<QueuedScan[]> {
  const all = await allScans()
  return all.filter((s) => mayReplay(s, employeeId))
}

export async function allScans(): Promise<QueuedScan[]> {
  const db = await openDb()
  const items = await new Promise<QueuedScan[]>((resolve, reject) => {
    const req = db.transaction(STORE, 'readonly').objectStore(STORE).getAll()
    req.onsuccess = () => resolve(req.result as QueuedScan[])
    req.onerror = () => reject(req.error)
  })
  db.close()
  // Oldest first — replay in the order the taps happened.
  return items.sort((a, b) => a.queuedAtMs - b.queuedAtMs)
}

/**
 * Deletes a queued scan outright. Nothing in the app calls this any more — a scan leaves the queue
 * through settleScan, into the archive. Kept only so an older caller fails loudly in review rather
 * than silently losing a tap; do not use it for anything a person scanned.
 * @deprecated use settleScan
 */
export async function removeScan(clientScanId: string): Promise<void> {
  const db = await openDb()
  await new Promise<void>((resolve, reject) => {
    const tx = db.transaction(STORE, 'readwrite')
    tx.objectStore(STORE).delete(clientScanId)
    tx.oncomplete = () => resolve()
    tx.onerror = () => reject(tx.error)
    aborted(tx, reject)
  })
  db.close()
  notifyChanged()
}

/**
 * Count one server failure against a queued scan and return the scan as it now stands — null when it is no longer
 * queued. Written back in place: it stays queued and first in line. Read and written in one transaction, so a scan
 * another pass has just settled is not put back. No QUEUE_CHANGED: nothing anybody shows has changed.
 */
export async function noteServerError(item: QueuedScan, nowMs: number): Promise<QueuedScan | null> {
  const db = await openDb()
  const noted = await new Promise<QueuedScan | null>((resolve, reject) => {
    const tx = db.transaction(STORE, 'readwrite')
    const store = tx.objectStore(STORE)
    let result: QueuedScan | null = null
    const req = store.get(item.clientScanId)
    req.onsuccess = () => {
      const current = req.result as QueuedScan | undefined
      if (!current) return
      result = {
        ...current,
        serverErrors: (current.serverErrors ?? 0) + 1,
        firstServerErrorAtMs: current.firstServerErrorAtMs ?? nowMs,
      }
      store.put(result)
    }
    tx.oncomplete = () => resolve(result)
    tx.onerror = () => reject(tx.error)
    aborted(tx, reject)
  })
  db.close()
  return noted
}

/** How a scan left the queue. */
export type ScanOutcome =
  /**
   * The server recorded it — on this send, or on an earlier one whose answer never reached the phone (AlreadyRecorded:
   * the same clientScanId was already in its ledger). `action` says as what, when the server says.
   */
  | { outcome: 'sent'; action?: 'CheckIn' | 'CheckOut' }
  /** The day already had what this scan would have recorded, or the server took it as a retry that changes nothing (`code` says which). */
  | { outcome: 'ignored'; code?: string }
  /** The server refused it — `code` is its reason. Kept with the selfie: it is the employee's evidence. */
  | { outcome: 'rejected'; code?: string }
  /**
   * The server could not decide what the scan meant and KEPT it as it came for a person to decide (08.12.2026, the owner's
   * rule: no real scan is lost in silence). It has the scan, the selfie included — nothing is waiting on the phone, and
   * nothing is lost. `code` is the answer an older phone would have read, `reason` the server's why.
   */
  | { outcome: 'kept'; code?: string; reason?: string }
  /** Older than the server accepts, or left by an account no longer on this phone. */
  | { outcome: 'expired' }

/** A scan that has left the queue, kept on the phone for good. */
export type ArchivedScan = QueuedScan & ScanOutcome & { settledAtMs: number }

/**
 * Take a scan out of the queue — into the archive, never into the bin. One transaction, so a scan is
 * always in exactly one of the two. A sent one drops its selfie (the server has it; the phone's space
 * is better kept for the ones that were refused, where the photo is the proof).
 */
export async function settleScan(item: QueuedScan, result: ScanOutcome): Promise<void> {
  const db = await openDb()
  const kept: ArchivedScan = { ...item, ...result, settledAtMs: Date.now() }
  if (result.outcome === 'sent' || result.outcome === 'ignored' || result.outcome === 'kept') delete kept.photoBase64
  await new Promise<void>((resolve, reject) => {
    const tx = db.transaction([STORE, ARCHIVE], 'readwrite')
    tx.objectStore(ARCHIVE).put(kept)
    tx.objectStore(STORE).delete(item.clientScanId)
    tx.oncomplete = () => resolve()
    tx.onerror = () => reject(tx.error)
    aborted(tx, reject)
  })
  db.close()
  notifyChanged()
}

/**
 * Scans on this phone that belong to NO account it can still speak for — a profile removed from the phone, an account
 * signed out after its PIN changed, a stamp that could not be read («unknown»). Nobody can send them until that person
 * signs in here again, and the drain archives them as expired after thirty days. Listed so they are never lost in silence
 * (08.12.2026, the owner's rule): the holder of the phone is shown them — counts and times, never another person's
 * account — and can tell a manager. `waiting`: still in the queue; `lost`: archived as expired in the last thirty days.
 */
export async function orphanedScans(
  isKnown: (employeeId: string) => boolean, nowMs: number,
): Promise<{ waiting: QueuedScan[]; lost: ArchivedScan[] }> {
  const orphan = (s: QueuedScan) => s.employeeId !== undefined && !isKnown(s.employeeId)
  const db = await openDb()
  const archived = await new Promise<ArchivedScan[]>((resolve, reject) => {
    const req = db.transaction(ARCHIVE, 'readonly').objectStore(ARCHIVE).getAll()
    req.onsuccess = () => resolve(req.result as ArchivedScan[])
    req.onerror = () => reject(req.error)
  })
  db.close()
  const waiting = (await allScans()).filter(orphan)
  const lost = archived.filter((s) => s.outcome === 'expired' && orphan(s) && nowMs - s.settledAtMs < MAX_QUEUED_AGE_MS)
  return { waiting, lost }
}

/** This employee's archived scans, newest first — what the «Oflayn skanlarım» list shows. */
export async function archivedScans(employeeId: string | null): Promise<ArchivedScan[]> {
  const db = await openDb()
  const items = await new Promise<ArchivedScan[]>((resolve, reject) => {
    const req = db.transaction(ARCHIVE, 'readonly').objectStore(ARCHIVE).getAll()
    req.onsuccess = () => resolve(req.result as ArchivedScan[])
    req.onerror = () => reject(req.error)
  })
  db.close()
  return items
    .filter((s) => mayReplay(s, employeeId))
    .sort((a, b) => (a.clientTimestampUtc < b.clientTimestampUtc ? 1 : -1))
}

export async function scanCount(): Promise<number> {
  try {
    const db = await openDb()
    const n = await new Promise<number>((resolve, reject) => {
      const req = db.transaction(STORE, 'readonly').objectStore(STORE).count()
      req.onsuccess = () => resolve(req.result)
      req.onerror = () => reject(req.error)
    })
    db.close()
    return n
  } catch {
    return 0
  }
}
