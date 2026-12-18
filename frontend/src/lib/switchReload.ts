// The end of an account switch (AuthContext.switchProfile): the new token goes in and the app reloads — held back while
// a scan or a site visit is still on its way (lib/chunkLoad holdReloads: ScanPage and SiteVisitPage hold it).
import { RELOADS_RELEASED, reloadsHeld } from './chunkLoad'

/**
 * The longest a switch waits for a scan under way: a pure safety net, above the slowest path a scan or a visit can
 * take (position, the queue first, a 20 s send, the phone's own save; a site visit's send alone may take 30 s).
 */
const SWITCH_WAIT_MAX_MS = 60_000

/** The switch that is waiting; the last account picked wins. `applied`: its token is already in (see `leaving`). */
let pending: { target: string; apply: () => void; applied: boolean } | null = null

/**
 * Is a switch waiting? Then the app is under its cover and nothing new may start — not a scan, not a visit (ScanPage,
 * SiteVisitPage): either would be the leaving person's, made by whoever holds the phone now.
 */
export function switchPending(): boolean {
  return pending !== null
}

/**
 * Another tab has already written the new token. Don't write it back, even after a slow send:
 * the person may have switched again. Re-read the destination once all in-memory work is safe.
 * Replace the old screen so Back cannot restart its scanner. No timer forces this refresh.
 */
export function watchAccountChanges(destination: () => string | null): () => void {
  let leaving = false
  function check() {
    window.removeEventListener(RELOADS_RELEASED, check)
    if (leaving || switchPending()) return
    const target = destination()
    if (!target) return
    if (reloadsHeld()) {
      window.addEventListener(RELOADS_RELEASED, check)
      return
    }
    leaving = true
    window.location.replace(target)
  }
  window.addEventListener('storage', check)
  window.addEventListener('pageshow', check)
  return () => {
    window.removeEventListener('storage', check)
    window.removeEventListener('pageshow', check)
    window.removeEventListener(RELOADS_RELEASED, check)
  }
}

/**
 * Finish a switch: `apply` puts the new token in, then the app reloads into `target` — but not while a scan of the
 * person leaving is still on its way. The scan screen can be closed while it sends (and a site visit is held the same
 * way), and until the scan is answered (or kept on the phone after its 20 s) its selfie and position exist only in
 * memory: a reload then would throw them away, and with them a check-in somebody is paid on. So both wait for it
 * (lib/chunkLoad, the same hold an app update waits for).
 *
 * While it waits, nothing has changed yet: the token, the screens and everything they read are still the person
 * leaving's, so no part of the app can act for one person with the other's data. The caller blocks the screen for that
 * time (returns true), so nobody starts anything new either. A scan that never ends cannot hold it past a minute.
 */
export function finishSwitch(target: string, apply: () => void): boolean {
  if (!reloadsHeld()) {
    apply()
    window.location.assign(target)
    return false
  }
  const waiting = pending !== null
  pending = { target, apply, applied: false }
  if (waiting) return true
  // The page goes away before the scan has ended — pulled to refresh, the app closed: the scan in memory is lost with it
  // whatever we do, so the pick at least must not be. Its token goes in now, and the app comes back as the person who
  // picked it, not as the one who left (whose next scan would otherwise be recorded under the wrong name).
  const leaving = () => {
    if (pending && !pending.applied) {
      pending.applied = true
      pending.apply()
    }
  }
  const go = () => {
    window.removeEventListener(RELOADS_RELEASED, go)
    window.removeEventListener('pagehide', leaving)
    window.clearTimeout(timer)
    const next = pending
    pending = null
    if (!next) return
    if (!next.applied) next.apply()
    window.location.assign(next.target)
  }
  const timer = window.setTimeout(go, SWITCH_WAIT_MAX_MS)
  window.addEventListener(RELOADS_RELEASED, go)
  window.addEventListener('pagehide', leaving)
  return true
}
