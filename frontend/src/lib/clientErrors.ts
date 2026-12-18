/**
 * Errors the app ran into on people's phones, sent to the server.
 *
 * Audit 03.12.2026, P1-5: «Donma və çökmə — yoxdur. ErrorBoundary, window.onerror, unhandledrejection … yoxdur». A
 * screen that threw left a white page, and the only report was a phone call. Anonymous, like the scan numbers (owner's
 * answer, 04.12.2026): the message, the top of the stack, the screen's path — never its query string — the build and
 * the kind of phone. Only while somebody is signed in (the server files a row under its company, and a call without a
 * token would bounce the screen to the login), at most a few per page load, each message once.
 */
import { apiRequest, getToken } from '../api/client'
import { platform } from './geo'
import { isIosApp, isNativeApp } from './host'
import { phoneFacts } from './lite'

const MAX_PER_LOAD = 5
let sent = 0
const seen = new Set<string>()

/** The network failing is not the app failing: a dropped line is what the offline queue is for. */
const NOT_OURS = [
  /^Script error\.?$/i,
  /Failed to fetch|Load failed|NetworkError when attempting to fetch|network error/i,
  /ResizeObserver loop/i,
]

export function reportClientError(error: unknown, where?: string): void {
  try {
    if (sent >= MAX_PER_LOAD || !getToken()) return
    // By name, not by class: a DOMException is not an Error in every engine.
    const name = (error as { name?: unknown } | null)?.name
    if (name === 'AbortError' || name === 'TimeoutError') return
    const err = error instanceof Error ? error : null
    const message = (err ? `${err.name}: ${err.message}` : String(error ?? '')).trim().slice(0, 300)
    if (!message || seen.has(message) || NOT_OURS.some((p) => p.test(message))) return
    seen.add(message)
    sent++
    const stack = err?.stack?.split('\n').slice(0, 8).join('\n').slice(0, 2000)
    const path = `${typeof location !== 'undefined' ? location.pathname : ''}${where ? ` [${where}]` : ''}`.slice(0, 100)
    void phoneFacts()
      .then((facts) => apiRequest('/api/telemetry/error', {
        method: 'POST',
        timeoutMs: 10_000,
        body: {
          build: typeof __BUILD_ID__ === 'string' ? __BUILD_ID__ : 'dev',
          // The iPhone app and the Android app are told apart: both are "native", and an error that only
          // one of them has must not be filed under the other.
          platform: isIosApp() ? 'ios-app' : isNativeApp() ? 'android-app' : platform(),
          ...facts,
          message,
          ...(stack ? { stack } : {}),
          path,
        },
      }))
      .catch(() => { /* unsent: the error was real, the report is best-effort */ })
  } catch {
    /* the reporter must never be the next error */
  }
}

/** Listen for what nobody caught. Once, from main.tsx; returns the way to stop (tests). */
export function startClientErrorReports(): () => void {
  const onError = (e: ErrorEvent) => reportClientError(e.error ?? e.message)
  const onRejection = (e: PromiseRejectionEvent) => reportClientError(e.reason, 'promise')
  window.addEventListener('error', onError)
  window.addEventListener('unhandledrejection', onRejection)
  return () => {
    window.removeEventListener('error', onError)
    window.removeEventListener('unhandledrejection', onRejection)
  }
}

/** Tests only: forget what was sent. */
export function resetClientErrorReports(): void {
  sent = 0
  seen.clear()
}
