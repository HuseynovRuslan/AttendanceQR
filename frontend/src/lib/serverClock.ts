/**
 * The latest server time this phone has seen — SEC-003.
 *
 * Every answer from the API carries a Date header (the server's clock, to the second). The newest one is kept here, and
 * an offline scan takes the value as it stood at the tap (QueuedScan.lastServerTimeUtc). A scan whose phone time is
 * earlier than a server time the phone had ALREADY seen was taken on a clock that had been moved back — the server marks
 * it (OfflineScanFlags.ClockBehindServer). It never refuses it: the mark is for the admin, not a gate.
 *
 * Only ever moves forward: an answer replayed from a cache carries an old Date, and an older value says nothing new.
 * Kept in localStorage so it survives the app being closed between the last online answer and the offline tap.
 */

const KEY = 'attendanceqr.lastServerTime'

/** Remember the Date header of an API answer, if it is newer than what is kept. Silent on anything unreadable. */
export function noteServerDate(header: string | null | undefined): void {
  if (!header) return
  const ms = Date.parse(header)
  if (!Number.isFinite(ms)) return
  try {
    const kept = Date.parse(localStorage.getItem(KEY) ?? '')
    if (Number.isFinite(kept) && kept >= ms) return
    localStorage.setItem(KEY, new Date(ms).toISOString())
  } catch {
    /* private window or full storage: the scan simply goes without it */
  }
}

/** The latest server time seen, as an ISO string — undefined when the phone has never had one. */
export function lastServerTime(): string | undefined {
  try {
    const kept = localStorage.getItem(KEY)
    return kept && Number.isFinite(Date.parse(kept)) ? kept : undefined
  } catch {
    return undefined
  }
}
