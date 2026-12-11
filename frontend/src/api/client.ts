import { noteServerDate } from '../lib/serverClock'

export const API_BASE_URL = import.meta.env.VITE_API_URL ?? 'http://localhost:5103'
const TOKEN_KEY = 'attendanceqr.jwt'

// --- JWT storage -----------------------------------------------------------

export function getToken(): string | null {
  return localStorage.getItem(TOKEN_KEY)
}

export function setToken(token: string): void {
  localStorage.setItem(TOKEN_KEY, token)
}

export function clearToken(): void {
  localStorage.removeItem(TOKEN_KEY)
  // Ending a session must never strand the impersonation backup — that stash (IMPERSONATION_BACKUP_KEY)
  // holds the operator's OWN long-lived, cross-tenant super-admin token. Every caller of clearToken()
  // (logout, the 401 handler) means "this session is over"; if they cleared only the active token, an
  // operator who logged out mid-impersonation — or whose 60-min impersonation token simply expired —
  // would leave their super-admin JWT sitting in plaintext localStorage for the next person on a shared
  // support machine. exitImpersonation() reads the backup BEFORE this runs, so its restore is unaffected.
  localStorage.removeItem(IMPERSONATION_BACKUP_KEY)
  localStorage.removeItem(IMPERSONATION_INFO_KEY)
}

// --- Super-admin impersonation --------------------------------------------
// While impersonating a tenant admin for support, the operator's OWN token is stashed here and the
// active token is swapped for the short-lived impersonation one. "Exit" restores the stash. A global
// banner reads getImpersonation() so the operator can never forget they are inside someone else's
// account. Kept in localStorage (not memory) so a reload — which the token swap forces — keeps it.
const IMPERSONATION_BACKUP_KEY = 'attendanceqr.jwt.super'
const IMPERSONATION_INFO_KEY = 'attendanceqr.impersonation'
// Where the session was started from, so leaving it puts the operator back where they were rather
// than somewhere that used to be the only possibility. It WAS only ever started from the operator
// console's companies list, so "exit" hard-coded /tenants — then a company card on the group board
// at app.qrlog.az started one too, and on that host /tenants is not a route at all: exiting would
// have dropped the group head onto nothing. Recorded rather than assumed.
const IMPERSONATION_RETURN_KEY = 'attendanceqr.impersonation.from'

export interface ImpersonationInfo {
  tenantName: string
  adminName: string
  /**
   * A read-only «baxış» session rather than a support impersonation.
   *
   * The two look identical to the token machinery and are worlds apart to the person holding it. A
   * support session ACTS AS that admin — the borrowed name is the important fact and the banner must
   * shout it. A view session cannot change anything (ViewOnlyBoundary refuses every write), and the
   * seat it borrows is an implementation detail: the server picks the company's oldest non-operator
   * admin, so the group head — an admin of that very company — was told he was «baxırsınız as» one
   * of its other admins, a colleague he has nothing to do with. Naming a stranger for a session that
   * changes nothing is confusing, and it makes the loud support banner cry wolf.
   */
  readOnly?: boolean
}

/** Begin impersonating: stash the operator's own token, switch to the impersonation token. */
export function startImpersonation(token: string, info: ImpersonationInfo): void {
  const current = getToken()
  if (current) localStorage.setItem(IMPERSONATION_BACKUP_KEY, current)
  localStorage.setItem(IMPERSONATION_INFO_KEY, JSON.stringify(info))
  localStorage.setItem(IMPERSONATION_RETURN_KEY, window.location.pathname)
  setToken(token)
}

/** The path the session was started from — where "Çıx" should land. */
export function impersonationReturnPath(): string {
  return localStorage.getItem(IMPERSONATION_RETURN_KEY) || '/tenants'
}

/** The banner info while impersonating, or null when not. Requires BOTH the stash and the info, so a
 *  half-cleared state never shows a stuck banner over a real session. */
export function getImpersonation(): ImpersonationInfo | null {
  const raw = localStorage.getItem(IMPERSONATION_INFO_KEY)
  if (!raw || !localStorage.getItem(IMPERSONATION_BACKUP_KEY)) return null
  try {
    return JSON.parse(raw) as ImpersonationInfo
  } catch {
    return null
  }
}

/** Stop impersonating: restore the operator's own token. */
export function exitImpersonation(): void {
  const backup = localStorage.getItem(IMPERSONATION_BACKUP_KEY)
  localStorage.removeItem(IMPERSONATION_BACKUP_KEY)
  localStorage.removeItem(IMPERSONATION_INFO_KEY)
  localStorage.removeItem(IMPERSONATION_RETURN_KEY)
  if (backup) setToken(backup)
  else clearToken()
}

// --- 401 handling ----------------------------------------------------------
// AuthContext registers a handler so an expired/invalid token bounces to /login.

let onUnauthorized: (() => void) | null = null

export function setUnauthorizedHandler(handler: () => void): void {
  onUnauthorized = handler
}

// --- request ---------------------------------------------------------------

export interface ApiResponse<T> {
  status: number
  data: T
  /** The API's own time for this request, from its Server-Timing header — undefined where it sent none. */
  serverMs?: number
}

/** «app;dur=12.3» → 12.3. The API's Server-Timing (ServerTiming.cs); undefined for anything else. */
export function serverTimingMs(header: string | null | undefined): number | undefined {
  const match = header ? /(?:^|,)\s*app;(?:[^,]*;)?\s*dur=([\d.]+)/.exec(header) : null
  const ms = match ? Number(match[1]) : NaN
  return Number.isFinite(ms) ? ms : undefined
}

interface RequestOptions {
  method?: string
  body?: unknown
  /** Attach the JWT (default true). Login/activate pass false so their 401 doesn't redirect. */
  auth?: boolean
  /**
   * Abort the request after this many ms; the fetch then THROWS (a TimeoutError), which callers see
   * exactly like a dropped network. Set only where hanging is worse than failing — the scan uses it
   * so a wedged connection sends the tap to the offline queue instead of a spinner that never ends.
   * Kept on every engine (see requestSignal), and reading the answer's body is under the same deadline.
   */
  timeoutMs?: number
  /**
   * Speak as SOMEBODY ELSE on this device, using their saved profile's JWT instead of the active
   * session's. Set by exactly one caller: the offline drain, which has to replay each queued scan
   * under the account that made it. A crew phone can come back from a day with no signal holding
   * thirty people's taps, and draining only the profile that happens to be active would leave the
   * other twenty-nine queued until somebody switched to each of them in turn.
   *
   * A 401 on such a request is that PROFILE's problem — its PIN was changed, its token retired — and
   * must never end the session of the person actually holding the phone, so the bounce below is
   * suppressed whenever this is set.
   */
  token?: string
  /** Extra request headers — the approval requests' Idempotency-Key, for one. */
  headers?: Record<string, string>
  /**
   * Lets the caller stop the request — the operator console's «Yükləməni dayandır». An aborted request
   * THROWS an AbortError, exactly like a timeout. With `timeoutMs` too, whichever comes first ends it.
   */
  signal?: AbortSignal
}

/**
 * The signal a request goes out with — the caller's own, a deadline, or both — and `done`, which lets go of a deadline
 * kept by hand once the request has settled.
 *
 * `AbortSignal.timeout` came with Chrome 103 and `AbortSignal.any` with 116. On an older Android WebView — phones that
 * are never updated — `timeoutMs` set no deadline at all: the scan's 20 s request on a wedged connection held
 * «Yoxlanılır…» for good, and the tap never reached the offline queue that exists for exactly that (audit P2-g). And a
 * caller's own signal was dropped whenever a deadline was asked for. Where the engine lacks either, an AbortController
 * and a timer do the same.
 */
function requestSignal(
  timeoutMs: number | undefined,
  caller: AbortSignal | undefined,
): { signal?: AbortSignal; done: () => void } {
  if (timeoutMs === undefined) return { signal: caller, done: () => {} }
  const native = typeof AbortSignal !== 'undefined' && typeof AbortSignal.timeout === 'function'
  if (native && !caller) return { signal: AbortSignal.timeout(timeoutMs), done: () => {} }
  if (native && typeof AbortSignal.any === 'function' && caller) {
    return { signal: AbortSignal.any([caller, AbortSignal.timeout(timeoutMs)]), done: () => {} }
  }
  const controller = new AbortController()
  const timer = setTimeout(() => controller.abort(new DOMException('The request timed out.', 'TimeoutError')), timeoutMs)
  const follow = () => controller.abort(caller?.reason)
  if (caller?.aborted) follow()
  else caller?.addEventListener('abort', follow, { once: true })
  return {
    signal: controller.signal,
    done: () => {
      clearTimeout(timer)
      caller?.removeEventListener('abort', follow)
    },
  }
}

/**
 * `work`, or the signal's reason the moment it aborts — whichever comes first. A fetch rejects by itself when its
 * signal aborts; this keeps the promise to the caller where one would not (a patched or bridged fetch), so a deadline
 * is a deadline on any engine.
 */
function orAborted<T>(work: Promise<T>, signal: AbortSignal | undefined): Promise<T> {
  if (!signal) return work
  return new Promise<T>((resolve, reject) => {
    const stop = () => reject(signal.reason ?? new DOMException('The operation was aborted.', 'AbortError'))
    signal.addEventListener('abort', stop, { once: true })
    if (signal.aborted) stop()
    void work.then(resolve, reject).finally(() => signal.removeEventListener('abort', stop))
  })
}

export async function apiRequest<T = unknown>(
  path: string,
  options: RequestOptions = {},
): Promise<ApiResponse<T>> {
  const { method = 'GET', body, auth = true, timeoutMs, token: asToken, headers: extra, signal } = options

  const headers: Record<string, string> = { 'Content-Type': 'application/json', ...extra }
  if (auth) {
    const token = asToken ?? getToken()
    if (token) headers.Authorization = `Bearer ${token}`
  }

  const deadline = requestSignal(timeoutMs, signal)
  let res: Response
  let text: string
  try {
    res = await orAborted(fetch(`${API_BASE_URL}${path}`, {
      method,
      headers,
      body: body !== undefined ? JSON.stringify(body) : undefined,
      signal: deadline.signal,
    }), deadline.signal)

    // Only bounce to login for authenticated calls — a 401 from login itself means bad credentials —
    // and never for a call deliberately made as another saved profile (see RequestOptions.token).
    if (res.status === 401 && auth && asToken === undefined) {
      // The operator console's own session lasts hours now (SEC-005): when it runs out, the sign-in screen says so
      // rather than appearing for no reason.
      if (onOperatorHost() && getToken() && !getImpersonation()) noteOperatorSessionEnded()
      clearToken()
      onUnauthorized?.()
    }

    // Under the same deadline: headers that arrive and a body that never does must not hold the caller either.
    text = await orAborted(res.text(), deadline.signal)
  } finally {
    deadline.done()
  }
  const data = text ? JSON.parse(text) : null

  if (auth && asToken === undefined && impersonationLost(res.status, data)) {
    const info = getImpersonation()
    // Read before exiting — exitImpersonation clears it.
    const back = impersonationReturnPath()
    try {
      sessionStorage.setItem(ENDED_SESSION_KEY, info?.readOnly ? 'view' : 'support')
    } catch {
      /* private window: the screen simply shows without the sentence */
    }
    // Exactly what the banner's «Çıx» does: the operator's own token back, a full reload, and the
    // screen the session was started from.
    exitImpersonation()
    window.location.href = back
  }

  // Optional chaining: test doubles of fetch often answer without headers at all.
  const serverMs = serverTimingMs(res.headers?.get?.('Server-Timing'))
  // SEC-003: the server's clock, for the offline queue (see serverClock.ts). The API exposes Date to this origin.
  noteServerDate(res.headers?.get?.('Date'))
  return { status: res.status, data: data as T, ...(serverMs !== undefined ? { serverMs } : {}) }
}

// --- A support or view session that ran out ------------------------------------
// Those tokens ran out after an hour until c098fa1; this stays as the net for one the server cannot read.
// (An operator taken off the allowlist is a 401 instead — see the backend's ImpersonationAllowlist.)
// When one expires the server cannot say which company the
// request belongs to — the company is read from the token, and an expired token is not read — so it
// refuses with 400 TenantUnresolved before authentication gets the chance to say 401, and the 401
// bounce above never ran. On 03.10.2026 the attendance board sat under a support banner saying
// «Məlumat yüklənmədi» for nearly two hours after the session had ended, with nothing to say so.
//
// Recognised ONLY while impersonating. An employee's or an admin's own session is never touched here:
// their tokens do not expire, a TenantUnresolved on one of them means something else entirely, and
// signing people out is the one thing this product does not do.
//
// The session ends the way the banner's «Çıx» ends it: the operator's own token is restored and they
// land back where they started, with one sentence saying why. It first shipped ending in a full
// sign-out — the stashed operator token cleared as a 401 clears it — and on 03.10.2026 the owner chose
// the way back instead: signing in again after every hour of support is the cost, and what it bought
// was protection for a session that is left open on the operator's machine anyway whenever they are
// not impersonating. If their own token is no longer good either, the next request is a 401 and the
// ordinary bounce to the login screen takes over.

const ENDED_SESSION_KEY = 'attendanceqr.sessionEnded'

function impersonationLost(status: number, data: unknown): boolean {
  return status === 400
    && (data as { error?: unknown } | null)?.error === 'TenantUnresolved'
    && getImpersonation() !== null
}

/** The sentence to show once a support or view session has run out — or null. Only reads; whoever shows
 *  it calls forgetEndedSessionNotice. */
export function endedSessionNotice(): string | null {
  let kind: string | null = null
  try {
    kind = sessionStorage.getItem(ENDED_SESSION_KEY)
  } catch {
    return null
  }
  // True on every screen it can land on — the operator's own panel, or the login screen when their own
  // session had run out as well — so it says what happened and nothing about where they are.
  if (kind === 'support') return 'Dəstək rejiminin vaxtı bitdi.'
  if (kind === 'view') return 'Baxış sessiyasının vaxtı bitdi.'
  if (kind === 'operator') return 'Operator sessiyasının vaxtı bitdi — yenidən daxil olun.'
  return null
}

/** The operator console's host — lib/host's isOperatorHost, repeated rather than imported so this module keeps no
 *  dependency on the app's other modules. */
function onOperatorHost(): boolean {
  return typeof location !== 'undefined' && location.hostname.split('.')[0].toLowerCase() === 'admin'
}

/** The operator console's session is over — run out, or one from before the console had sessions of its own (SEC-005).
 *  The operator sign-in screen says so, once. */
export function noteOperatorSessionEnded(): void {
  try {
    sessionStorage.setItem(ENDED_SESSION_KEY, 'operator')
  } catch {
    /* private window: the sign-in screen simply shows without the sentence */
  }
}

/** Said once: a later visit to the login screen has nothing to explain. Kept apart from reading it so
 *  a render that runs twice (React's development checks do) cannot lose the sentence on the way. */
export function forgetEndedSessionNotice(): void {
  try {
    sessionStorage.removeItem(ENDED_SESSION_KEY)
  } catch {
    /* nothing to forget */
  }
}
