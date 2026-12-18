// A scan that never became a record — the camera wouldn't open, GPS refused, or the request never
// reached the server — is invisible to the admin unless the phone says so. reportFailure sends it
// now; if the phone is offline (the very reason it often fails), it is kept and flushed on the next
// connection, so "I couldn't check out" shows up on the Problems screen instead of only as a phone call.
//
// Every report belongs to the person whose scan failed, fixed the moment it is raised — never to whoever
// happens to be signed in when it is finally sent. On a crew phone that is often somebody else: a report
// raised for A and flushed after the phone moved on to B used to land on B's Problems row.
import { reportScanFailure } from '../api/attendance'
import { activeEmployeeId } from '../api/client'
import { withQueueLock } from './queueLock'

const KEY = 'attendanceqr.pendingFailures'
interface Pending {
  reason: string
  accuracy?: number
  /** When the scan was taken, for an offline report sent days later — the lost DAY. */
  scanAtUtc?: string
  /**
   * WHOSE failure this is — stamped when the report is raised: the caller's own idea of the owner, or the
   * active session at that moment. Sent only ever as this person (RequestOptions.asOwner).
   *
   * Absent on a report kept by an older version of the app, which left the active session's own reports
   * unstamped, and on one raised with nobody signed in. Nobody can say whose those are, so they are HELD:
   * kept on the phone, never sent (see flushFailures). Like every report here they count towards the last-20 limit
   * (writeQueue), so newer reports push the oldest out.
   */
  employeeId?: string
}

function readQueue(): Pending[] {
  try {
    const raw = localStorage.getItem(KEY)
    return raw ? (JSON.parse(raw) as Pending[]) : []
  } catch {
    return []
  }
}

function writeQueue(q: Pending[]): void {
  // Keep the last 20 only — one stuck phone shouldn't grow this without bound.
  try {
    localStorage.setItem(KEY, JSON.stringify(q.slice(-20)))
  } catch {
    /* private mode — best effort */
  }
}

/**
 * Report a client-side scan failure. Fire-and-forget; kept for a later try on a network error, a non-2xx, or when
 * the phone no longer holds a token for the owner.
 *
 * `employeeId`: whose scan failed. Omitted, it is the active session at THIS moment — read now, synchronously, not
 * when the request finally leaves (the platform tags are awaited first, and the account can change meanwhile).
 */
export function reportFailure(reason: string, accuracy?: number, scanAtUtc?: string, employeeId?: string): void {
  const owner = employeeId ?? activeEmployeeId() ?? undefined
  // apiRequest RESOLVES for every HTTP status — it only rejects on a transport failure or a
  // non-JSON body. So a 401 mid-drain, a 403 or a 500 used to lose the report entirely while this
  // .catch never ran. Queue on any non-2xx as well.
  const keep = () => writeQueue([...readQueue(), { reason, accuracy, scanAtUtc, employeeId: owner }])
  // Nobody to send it as: held on the phone (flushFailures), never sent in whoever signs in next's name.
  if (!owner) {
    keep()
    return
  }
  reportScanFailure(reason, accuracy, scanAtUtc, owner)
    .then((r) => {
      if (r.status < 200 || r.status >= 300) keep()
    })
    // A throw is the line — or no token for the owner on this phone (OwnerUnavailableError). Either way: kept.
    .catch(keep)
}

/** The flush under way, if one is — a second call joins it rather than sending the same reports twice. */
let flushing: Promise<void> | null = null

/** Send anything queued while offline. Call on app/scan-screen load; keeps whatever still won't send. */
export function flushFailures(): Promise<void> {
  flushing ??= withQueueLock('failures', flushOnce).finally(() => {
    flushing = null
  })
  return flushing
}

async function flushOnce(): Promise<void> {
  const q = readQueue()
  if (q.length === 0) return
  const remaining: Pending[] = []
  for (const p of q) {
    // Ownerless — kept by an older version of the app, or raised with nobody signed in. HELD: never sent,
    // because sending it would file it under whoever is signed in now. Not dropped here; only the last-20 limit of
    // writeQueue can push it out, as it can any report.
    if (!p.employeeId) {
      remaining.push(p)
      continue
    }
    try {
      // As its owner only. If the phone no longer holds their token — signed out, profile removed — this throws
      // before anything is sent, and the report is kept for when they are back. It used to be dropped here.
      const res = await reportScanFailure(p.reason, p.accuracy, p.scanAtUtc, p.employeeId)
      // The endpoint answers 202 Accepted, not 200. Testing for 200 kept every report in this queue
      // FOREVER, re-sent on every scan-screen open — and once past the 5-minute dedupe each one minted
      // a fresh blocking Problems row for an incident that had already been recorded.
      if (res.status < 200 || res.status >= 300) remaining.push(p) // transient — try again next time
    } catch {
      remaining.push(p) // still offline, or nobody here can send it as its owner
    }
  }
  // A report raised while this flush was on its way was written into the queue meanwhile; writing only what is left
  // of the old list would lose it.
  writeQueue([...remaining, ...addedSince(q, readQueue())])
}

/** The entries of `now` that were not in `before` — counted, so two identical reports stay two. */
function addedSince(before: Pending[], now: Pending[]): Pending[] {
  const seen = new Map<string, number>()
  for (const p of before) {
    const key = JSON.stringify(p)
    seen.set(key, (seen.get(key) ?? 0) + 1)
  }
  return now.filter((p) => {
    const key = JSON.stringify(p)
    const left = seen.get(key) ?? 0
    if (left === 0) return true
    seen.set(key, left - 1)
    return false
  })
}
