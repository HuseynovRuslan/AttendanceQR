import { lazy, type ComponentType } from 'react'
import { mayReloadOnce } from './staleBundle'

/**
 * Dynamic imports that survive a weak line and a deploy (Faza 1.1, N3).
 *
 * «TypeError: Importing a module script failed» — five times in one morning on iOS 18 Safari, on the build of main
 * faba17c: four as an unhandled rejection on /scan, one as a render error on /field. No stack: it is Safari's whole
 * message for a module file that did not load. Two ways lead there:
 *   - a weak line: the file is not on the phone yet (the service worker has not kept it), and its one fetch fails;
 *   - a deploy: a page still running the old build asks for a file by an old name, and the server no longer has it.
 * The first is cured by asking again a moment later; the second only by loading the new build. So: every import on the
 * employee path is tried again twice, shortly, and one that still will not load reloads the page — once per build and
 * tab (sessionStorage), so a reload that lands on the same copy cannot spin, and never while a scan is under way,
 * whose selfie and position exist only in memory. A scan already kept on the phone is in IndexedDB and survives it.
 */

/** The pauses before each new attempt: two retries, short — a person is waiting on the screen. */
export const IMPORT_RETRY_MS: readonly number[] = [400, 1500]

/** One reload for a file that will not load, per build and tab — the scanner's and the routes' alike. */
const RELOAD_KEY = 'attendanceqr.chunkReload'

/**
 * Did a module FILE fail to load — rather than the code inside it throw? Each engine says it its own way: Safari
 * «Importing a module script failed.», Chrome «Failed to fetch dynamically imported module: …», Firefox «error loading
 * dynamically imported module», Vite «Unable to preload CSS for …».
 */
export function isChunkLoadError(err: unknown): boolean {
  const name = (err as { name?: unknown } | null)?.name
  const message = String((err as { message?: unknown } | null)?.message ?? err ?? '').toLowerCase()
  return name === 'ChunkLoadError'
    || message.includes('importing a module script failed')
    || message.includes('dynamically imported module')
    || message.includes('unable to preload css')
}

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms))

/** `load`, tried again after each pause in `delays` while what fails is the file itself. Anything else is thrown at once. */
export async function importWithRetry<T>(load: () => Promise<T>, delays: readonly number[] = IMPORT_RETRY_MS): Promise<T> {
  for (let attempt = 0; ; attempt++) {
    try {
      return await load()
    } catch (err) {
      if (!isChunkLoadError(err) || attempt >= delays.length) throw err
      await sleep(delays[attempt]!)
    }
  }
}

/** Scans under way: while any is, the page is not reloaded. */
let scansUnderWay = 0

/** Fired on the window when the last scan under way ends: a reload that waited for it may go now. */
export const RELOADS_RELEASED = 'qrlog:reloads-released'

/**
 * A scan has begun — between its poster and its answer, its selfie and position live only in memory. Returns the
 * release; calling it more than once releases once.
 */
export function holdReloads(): () => void {
  scansUnderWay++
  let released = false
  return () => {
    if (released) return
    released = true
    scansUnderWay--
    if (scansUnderWay === 0 && typeof window !== 'undefined') window.dispatchEvent(new Event(RELOADS_RELEASED))
  }
}

/**
 * Would a reload now cut a scan off? «Bağla» does not cancel a scan past its poster (owner's decision, 04.12.2026): it
 * goes on in the background, from whatever screen is showing.
 */
export function reloadsHeld(): boolean {
  return scansUnderWay > 0
}

let reloadPage: () => void = () => window.location.reload()

/** Reload the page now. The callers decide whether they may (reloadsHeld, mayReloadOnce). */
export function reloadPageNow(): void {
  reloadPage()
}

/** Tests only: what a reload does. */
export function setReloadForTests(reload: (() => void) | null): void {
  reloadPage = reload ?? (() => window.location.reload())
}

/**
 * Reload into a build whose files load — at most once per build and tab, and never during a scan. True when the reload
 * has begun: the caller then shows nothing more (the page is going).
 */
export function reloadOnceForChunks(storage?: Storage): boolean {
  if (scansUnderWay > 0) return false
  // Not with no connection: a reload then fetches no newer build, and where the service worker does not answer for the
  // page — the Android app's WebView is not confirmed to let it — it lands on the browser's error page instead of the
  // app's own way out («Səhifəni yenilə», or the scanner's help). Kept for when the line is back.
  if (typeof navigator !== 'undefined' && navigator.onLine === false) return false
  const build = typeof __BUILD_ID__ === 'string' ? __BUILD_ID__ : 'dev'
  if (!mayReloadOnce(RELOAD_KEY, build, storage)) return false
  reloadPage()
  return true
}

/**
 * React.lazy for a route, made to survive: its file is asked for again twice, and one that still will not load reloads
 * the page once. Until the reload lands the route stays on its quiet fallback — never the error screen. A second
 * failure in the same build and tab is the error it is (ErrorBoundary: «Səhifəni yenilə»).
 */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export function lazyRoute<T extends ComponentType<any>>(load: () => Promise<{ default: T }>) {
  return lazy(() => importWithRetry(load).catch((err: unknown) => {
    if (isChunkLoadError(err) && reloadOnceForChunks()) return new Promise<{ default: T }>(() => {})
    throw err
  }))
}

/**
 * Vite's own report that a file of a lazy chunk did not load (`vite:preloadError`). It comes on the FIRST failure, before
 * any retry, so for a script it decides nothing: the importer above tries again, then reloads. A stylesheet is
 * different — Vite marks it as seen whether or not it loaded, so a retry would draw the screen without it. That one
 * reloads at once (and the import is let through meanwhile, rather than thrown at the error screen).
 */
export function startChunkRecovery(): () => void {
  const onPreloadError = (event: Event) => {
    const err = (event as Event & { payload?: unknown }).payload
    const message = String((err as { message?: unknown } | null)?.message ?? err ?? '').toLowerCase()
    if (message.includes('unable to preload css') && reloadOnceForChunks()) event.preventDefault()
  }
  window.addEventListener('vite:preloadError', onPreloadError)
  return () => window.removeEventListener('vite:preloadError', onPreloadError)
}
