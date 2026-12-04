/**
 * The QR camera's whole life, owned in one place.
 *
 * «Skan ekranı açılır, amma kamera görüntüsü gəlmir — bağlayıb yenidən açanda düzəlir.» The scan page
 * used to hold the camera as a ref, a boolean lock and three DOM lookups by id, and four things were
 * nobody's job:
 *
 *  1. THE PHONE TAKES THE CAMERA BACK. Lock the screen, switch apps, take a call — the stream ends and
 *     nothing listened: the dead <video> stayed on screen, black, under «QR kodu kameraya tutun», with
 *     no error and no retry. Opening the screen again was the only cure, because a new page asks for a
 *     new stream. Now the camera is released when the page is hidden and asked for again when it is
 *     back, and a stream that ends or goes silent while the page is visible is restarted.
 *
 *  2. «READY» MEANT «videoWidth > 0». html5-qrcode freezes its <video> to the reader's width in pixels
 *     at the moment the stream arrives. A reader that is not laid out yet gives `width: 0px` — frames
 *     flowing, nothing on screen, decoder sized 0×0 — and the old check called that a working camera.
 *     Ready now means: frames, playing, a live track, AND a box on screen. The attach waits for the
 *     reader to be on screen first.
 *
 *  3. A START COULD NOT BE CALLED OFF. A stop that arrived while the browser was still being asked left
 *     a live stream nobody held (camera busy for the selfie, indicator on until a reload), and a request
 *     the browser never answered kept the "starting" lock forever, so every retry was a silent no-op.
 *     Every request now belongs to a session; a session that is no longer wanted is torn down the
 *     moment its request answers, however late.
 *
 *  4. NO CLOCK, NO RECORD. A request that never answers now becomes «slow» after a bounded wait, with a
 *     way to try again, and every step is logged (lib/cameraLog).
 *
 * ONE REQUEST AT A TIME. While the browser has not answered, another request is never made on our own
 * initiative. In the Android app a second permission request overwrites the first one's answer slot
 * (Capacitor's BridgeWebChromeClient keeps a single `permissionListener`): the first request is then
 * never answered at all, and an answer delivered twice crashes the app. So a silent request is waited
 * on, not repeated: whatever wants the camera next — a retry by the page, the app coming back from the
 * background with the permission dialog still up — takes over THAT request. Only the person can ask
 * again (`start(…, { fresh: true })`), and they cannot tap a button under a system dialog.
 *
 * Automatic retries are for a start that FAILED — the camera said busy, or opened and showed nothing —
 * and are bounded (MAX_AUTO_RETRIES). After that the page shows CameraHelp, whose button asks again.
 *
 * Nothing here knows about attendance. A check-in is never blocked by this file: it only decides
 * whether the poster camera is showing, and says so.
 */
import type { CameraFailKind } from '../components/CameraHelp'
import type { CameraLogEvent } from './cameraLog'

/** The part of html5-qrcode this file uses — narrow, so a test can stand in for it. */
export interface QrScanner {
  start(
    camera: MediaTrackConstraints,
    config: { fps: number; qrbox: { width: number; height: number }; disableFlip?: boolean },
    onDecoded: (text: string) => void,
    onError: undefined,
  ): Promise<unknown>
  stop(): Promise<void>
  clear(): void
  getRunningTrackCapabilities(): MediaTrackCapabilities
  applyVideoConstraints(constraints: MediaTrackConstraints): Promise<void>
}
export type QrScannerCtor = new (elementId: string, config: { verbose: boolean }) => QrScanner

/** Why the camera is not showing: the browser refused, it opened black, it opened off-screen, or a
 *  running stream was taken away more often than it could be brought back. */
export type CameraFailCause = 'error' | 'black' | 'surface' | 'lost'

export type CameraState =
  | { status: 'idle' }
  | { status: 'starting'; attempt: number }
  /** The browser was asked and has not answered. Still waiting on that same request. */
  | { status: 'slow' }
  | { status: 'live' }
  | { status: 'failed'; kind: CameraFailKind; cause: CameraFailCause }

export interface ScanCameraOptions {
  /** The element the camera is drawn into. Looked up when needed, never held. */
  readerId: string
  load: () => Promise<{ Html5Qrcode: QrScannerCtor }>
  classify: (err: unknown) => CameraFailKind
  /** Every change, including the ones nobody asked for (back from the background, a lost stream). */
  onState: (state: CameraState) => void
  log?: (event: CameraLogEvent, detail?: Record<string, unknown>) => void
  maxAutoRetries?: number
  startTimeoutMs?: number
  frameTimeoutMs?: number
  retryDelayMs?: number
}

/** «Maksimum 1–2 dəfə»: one start and at most two more on our own, then the person decides. */
export const MAX_AUTO_RETRIES = 2
/** How long a request may go unanswered before the page stops saying nothing. A permission prompt is
 *  the ordinary reason, and it stays answerable after this — see the header. */
export const START_TIMEOUT_MS = 10_000
/** How long an opened camera gets to put a picture on the screen. */
export const FRAME_TIMEOUT_MS = 3_500
const RETRY_DELAY_MS = 400
/** The reader is given this long to be laid out once the page is visible. */
const READER_WAIT_MS = 2_000
/** A muted track is a camera delivering nothing; shorter interruptions heal by themselves. */
const MUTE_GRACE_MS = 3_000
/** html5-qrcode's stop() resolves from inside a loop over tracks — with none, never. Bounded. */
const STOP_TIMEOUT_MS = 1_500
/** A camera that ran this long before it was lost has earned a fresh set of recoveries. */
const STABLE_MS = 15_000
const POLL_MS = 100

/** The failures worth asking again for by ourselves: busy (very often a stream the phone has not
 *  finished releasing — the selfie camera, a moment ago) and the one the browser did not name. A
 *  refusal, a missing camera, an insecure page and a scanner that would not download are answers. */
const RETRYABLE: ReadonlySet<CameraFailKind> = new Set<CameraFailKind>(['inuse', 'unknown'])

/**
 * What the scanner is started with — a NEW object every time. html5-qrcode keeps `qrbox` by reference
 * and writes the viewfinder's width back into it when the video starts playing; one shared object,
 * shrunk once by a video that was not on screen, would hand every later camera a 0 px scan box — a
 * picture that never reads the poster, on every open, until the app is reloaded.
 *
 * `disableFlip`: html5-qrcode decodes every frame it fails on a second time, mirrored, in case the code was printed
 * back to front. Ours are not — the posters and the kiosk screen show them the right way round — so that second pass
 * was half of the CPU spent while the poster is still being aimed at, ten times a second, on the phones that have
 * least of it (audit 03.12.2026, P2-4). A mirrored print would no longer read; none is in use.
 */
function scanConfig() {
  return { fps: 10, qrbox: { width: 250, height: 250 }, disableFlip: true }
}

interface Session {
  scanner: QrScanner
  /** This session's own element inside the reader. html5-qrcode finds its pieces by fixed ids and
   *  empties whatever it is given, so two sessions never share one. */
  box: HTMLElement
  starting: Promise<unknown>
  askedAt: number
  answered: boolean
  /** The run that is waiting for this request, or null when nobody is: then it is torn down the
   *  moment it answers — unless something that wants the camera has taken it over by then. */
  owner: number | null
  liveAt: number
  track: MediaStreamTrack | null
  off: Array<() => void>
  /** Set once it is being torn down — the teardown, so it can be awaited and never runs twice. */
  gone: Promise<void> | null
}

interface Failure { kind: CameraFailKind; cause: CameraFailCause; retryable: boolean }

const IDLE: CameraState = { status: 'idle' }

function delay(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms))
}

function pageHidden(): boolean {
  return typeof document !== 'undefined' && document.visibilityState === 'hidden'
}

/**
 * What the browser says about the camera permission — 'granted', 'prompt', 'denied' — or null where
 * it will not say (Firefox, older Safari; an Android WebView answers for itself, not for the app).
 * Only ever written to the log: it is what tells a request nobody has answered because a prompt is
 * on screen ('prompt') from one that has simply gone nowhere ('granted'). Nothing is decided by it.
 */
async function cameraPermission(): Promise<string | null> {
  try {
    const status = await navigator.permissions.query({ name: 'camera' as PermissionName })
    return status.state
  } catch {
    return null
  }
}

/** Stop every track under `root` — attached to the document or not. A live track is the camera
 *  itself: it is what keeps the indicator on and the selfie camera from opening. */
function stopTracks(root: ParentNode): void {
  root.querySelectorAll('video').forEach((video) => {
    try {
      ((video as HTMLVideoElement).srcObject as MediaStream | null)?.getTracks().forEach((t) => t.stop())
    } catch {
      /* already gone */
    }
  })
}

/** What is actually there — the facts «ready» is decided from, and what a timeout writes down. */
function look(box: HTMLElement) {
  const video = box.querySelector('video') as HTMLVideoElement | null
  const stream = (video?.srcObject ?? null) as MediaStream | null
  const track = stream?.getVideoTracks?.()[0] ?? null
  return {
    video,
    track,
    frames: !!video && video.videoWidth > 0,
    playing: !!video && !video.paused,
    onScreen: !!video && video.clientWidth > 0 && video.clientHeight > 0,
    // No track to ask is not evidence of a dead one.
    trackLive: !track || track.readyState === 'live',
    facts: {
      video: !!video,
      videoWidth: video?.videoWidth ?? 0,
      videoHeight: video?.videoHeight ?? 0,
      boxWidth: video?.clientWidth ?? 0,
      boxHeight: video?.clientHeight ?? 0,
      paused: video?.paused ?? null,
      track: track?.readyState ?? null,
      muted: track?.muted ?? null,
    },
  }
}

export class ScanCamera {
  private readonly opts: ScanCameraOptions
  private readonly maxAutoRetries: number
  private readonly startTimeoutMs: number
  private readonly frameTimeoutMs: number
  private readonly retryDelayMs: number

  private state: CameraState = IDLE
  /** The page wants the camera on screen. Set by start(), cleared by stop() — not by a failure, and
   *  not by the page going to the background. */
  private wanted = false
  /** Bumped by everything that changes what should be happening. Work begun under an older number
   *  finds out at its next step and cleans up after itself. */
  private token = 0
  /** The token of the run that is queued or working, if it is still the current one. */
  private active: number | null = null
  private waiters: Array<() => void> = []
  /** Work that is waiting for the page to come back in front of somebody. */
  private shownWaiters: Array<() => void> = []
  private settle: ((state: CameraState) => void) | null = null
  /** Camera operations, one after another. */
  private chain: Promise<unknown> = Promise.resolve()
  private live: Session | null = null
  /** The browser has been asked and has not answered — ours until it does. */
  private pending: Session | null = null
  private handler: (text: string) => void = () => {}
  /** The run the person asked for by hand — the one run allowed a second request over a silent one. */
  private freshFor: number | null = null
  private recoveries = 0
  /** The last answer to «may this page use the camera» — for the log, see cameraPermission. */
  private permission: string | null = null
  private boxSeq = 0
  private disposed = false

  constructor(options: ScanCameraOptions) {
    this.opts = options
    this.maxAutoRetries = options.maxAutoRetries ?? MAX_AUTO_RETRIES
    this.startTimeoutMs = options.startTimeoutMs ?? START_TIMEOUT_MS
    this.frameTimeoutMs = options.frameTimeoutMs ?? FRAME_TIMEOUT_MS
    this.retryDelayMs = options.retryDelayMs ?? RETRY_DELAY_MS
    document.addEventListener('visibilitychange', this.onVisibility)
    // A page restored from the back/forward cache fires no visibilitychange at all.
    window.addEventListener('pageshow', this.onShown)
    window.addEventListener('pagehide', this.onHidden)
  }

  get current(): CameraState {
    return this.state
  }

  /** The scanner that is showing right now — for the torch. Null whenever the camera is not live. */
  get liveScanner(): QrScanner | null {
    return this.live?.scanner ?? null
  }

  /**
   * Bring the camera up, replacing whatever is there. `onDecoded` is the handler for this request and
   * for every restart made on its behalf.
   *
   * `fresh` is for a tap by the person on «Yenidən cəhd et» and nothing else: it lets this start make
   * a new request even though the last one has not been answered. Without it a silent request is
   * taken over, never doubled (header: ONE REQUEST AT A TIME).
   *
   * Resolves with the first thing worth telling the person: live, failed or slow — or idle when
   * something newer (a stop, another start, the page going to the background) took over. The same
   * states reach `onState`, along with the later ones.
   */
  start(onDecoded: (text: string) => void, options: { fresh?: boolean } = {}): Promise<CameraState> {
    if (this.disposed) return Promise.resolve(IDLE)
    this.handler = onDecoded
    this.wanted = true
    this.recoveries = 0
    const settled = this.run('request')
    this.freshFor = options.fresh ? this.token : null
    return settled
  }

  /**
   * Release the camera. Resolves once nothing of ours holds it — the selfie's front camera is opened
   * straight after this, and on a phone that allows one camera at a time it must really be free.
   */
  stop(): Promise<void> {
    this.wanted = false
    if (this.disposed) return Promise.resolve()
    if (this.live || this.isRunning()) this.log('stop', { from: this.state.status })
    const my = this.bump()
    this.releaseNow()
    const done = this.enqueue(() => this.release())
    this.publish(my, IDLE)
    return done
  }

  /** The screen is going away. Like stop(), and nothing is said to the page afterwards. */
  dispose(): void {
    if (this.disposed) return
    this.wanted = false
    this.bump()
    this.releaseNow()
    void this.enqueue(() => this.release())
    this.disposed = true
    this.shownWaiters = []
    document.removeEventListener('visibilitychange', this.onVisibility)
    window.removeEventListener('pageshow', this.onShown)
    window.removeEventListener('pagehide', this.onHidden)
  }

  // ── what the phone does to us ─────────────────────────────────────────────────────────────────

  private readonly onVisibility = (): void => {
    if (pageHidden()) this.onHidden()
    else this.onShown()
  }

  /** Hidden: let go. The phone is about to take the camera anyway, in its own time and without
   *  telling us; released by us it is a known state, and nothing films behind a locked screen. */
  private readonly onHidden = (): void => {
    if (this.disposed || !this.wanted) return
    if (!this.live && !this.isRunning()) return
    this.log('suspend', { from: this.state.status })
    const my = this.bump()
    this.releaseNow()
    void this.enqueue(() => this.release())
    this.publish(my, IDLE)
  }

  /** Back in front of somebody. If the camera is still wanted and is not showing, ask again — also
   *  after a failure: «icazə ver» in the phone's settings and come back is the commonest repair. */
  private readonly onShown = (): void => {
    if (this.disposed || pageHidden()) return
    // A start that was asked for behind a locked screen has been waiting for exactly this. Told
    // directly: a hidden page's timers are throttled, and may be a long time noticing by themselves.
    const waiting = this.shownWaiters
    this.shownWaiters = []
    waiting.forEach((wake) => wake())
    if (!this.wanted || this.isRunning()) return
    if (this.live) {
      if (!this.healthy(this.live)) this.lost(this.live, 'stalled')
      return
    }
    this.recoveries = 0
    this.log('resume', { from: this.state.status })
    void this.run('visible')
  }

  private healthy(session: Session): boolean {
    const seen = look(session.box)
    return seen.frames && seen.playing && seen.trackLive && !seen.track?.muted
  }

  /** A running camera stopped delivering. Bring it back — a bounded number of times. */
  private lost(session: Session, why: 'ended' | 'muted' | 'stalled'): void {
    if (this.disposed || this.live !== session) return
    const hidden = pageHidden()
    this.log('lost', { why, hidden, liveMs: Date.now() - session.liveAt })
    if (hidden) {
      // Nobody is looking. onShown brings it back when somebody is.
      const my = this.bump()
      this.releaseNow()
      void this.enqueue(() => this.release())
      this.publish(my, IDLE)
      return
    }
    if (Date.now() - session.liveAt >= STABLE_MS) this.recoveries = 0
    if (this.recoveries >= this.maxAutoRetries) {
      const my = this.bump()
      this.releaseNow()
      void this.enqueue(() => this.release())
      this.publish(my, { status: 'failed', kind: 'inuse', cause: 'lost' })
      return
    }
    this.recoveries++
    void this.run(why)
  }

  private watch(session: Session): void {
    const track = session.track
    if (!track) return
    let muteTimer: ReturnType<typeof setTimeout> | undefined
    const onEnded = () => this.lost(session, 'ended')
    const onMute = () => {
      clearTimeout(muteTimer)
      muteTimer = setTimeout(() => {
        if (track.muted) this.lost(session, 'muted')
      }, MUTE_GRACE_MS)
    }
    const onUnmute = () => clearTimeout(muteTimer)
    track.addEventListener('ended', onEnded)
    track.addEventListener('mute', onMute)
    track.addEventListener('unmute', onUnmute)
    session.off.push(() => {
      clearTimeout(muteTimer)
      track.removeEventListener('ended', onEnded)
      track.removeEventListener('mute', onMute)
      track.removeEventListener('unmute', onUnmute)
    })
  }

  // ── bookkeeping ───────────────────────────────────────────────────────────────────────────────

  private log(event: CameraLogEvent, detail?: Record<string, unknown>): void {
    try {
      this.opts.log?.(event, detail)
    } catch {
      /* logging never breaks the camera */
    }
  }

  private isRunning(): boolean {
    return this.active !== null && this.active === this.token
  }

  private stale(my: number): boolean {
    return this.disposed || my !== this.token
  }

  /** Everything begun before this is no longer wanted. */
  private bump(): number {
    this.token++
    const waiting = this.waiters
    this.waiters = []
    waiting.forEach((wake) => wake())
    const settle = this.settle
    this.settle = null
    settle?.(IDLE)
    return this.token
  }

  private untilStale(my: number): Promise<'stale'> {
    if (this.stale(my)) return Promise.resolve('stale')
    return new Promise((resolve) => this.waiters.push(() => resolve('stale')))
  }

  /** Wait `ms` — or less, if this work is overtaken meanwhile. A stop() is never kept waiting on a
   *  timer of ours: the selfie's camera opens as soon as it returns. */
  private pause(my: number, ms: number): Promise<void> {
    if (this.stale(my)) return Promise.resolve()
    return new Promise((resolve) => {
      const wake = () => {
        clearTimeout(timer)
        resolve()
      }
      const timer = setTimeout(() => {
        const at = this.waiters.indexOf(wake)
        if (at >= 0) this.waiters.splice(at, 1)
        resolve()
      }, ms)
      this.waiters.push(wake)
    })
  }

  /** Say what the camera is doing — unless whoever is saying it has been overtaken. */
  private publish(my: number, state: CameraState): void {
    if (this.stale(my)) return
    this.state = state
    try {
      this.opts.onState(state)
    } catch {
      /* the page's handler is the page's problem; the camera carries on */
    }
    if (state.status !== 'starting') {
      const settle = this.settle
      this.settle = null
      settle?.(state)
    }
  }

  private enqueue<T>(job: () => Promise<T>): Promise<T> {
    const next = this.chain.then(job, job)
    this.chain = next.catch(() => {})
    return next
  }

  private run(reason: string): Promise<CameraState> {
    const my = this.bump()
    this.active = my
    const settled = new Promise<CameraState>((resolve) => {
      this.settle = resolve
    })
    void this.enqueue(() => this.drive(my, reason))
    return settled
  }

  // ── bringing it up ────────────────────────────────────────────────────────────────────────────

  private async drive(my: number, reason: string): Promise<void> {
    try {
      await this.release()
      let failure: Failure | null = null
      for (let attempt = 1; attempt <= 1 + this.maxAutoRetries; attempt++) {
        if (this.stale(my)) return
        if (attempt > 1) {
          this.log('retry', { attempt, of: 1 + this.maxAutoRetries, after: failure?.cause, kind: failure?.kind })
          // The phone needs a moment to finish closing a camera before it will open one.
          await this.pause(my, this.retryDelayMs * (attempt - 1))
          if (this.stale(my)) return
        }
        this.publish(my, { status: 'starting', attempt })
        const outcome = await this.attempt(my, attempt, reason)
        if (outcome === 'stale') return
        if (outcome === 'live') {
          this.publish(my, { status: 'live' })
          return
        }
        failure = outcome
        if (!outcome.retryable) break
      }
      if (failure) this.publish(my, { status: 'failed', kind: failure.kind, cause: failure.cause })
    } catch (err) {
      // Nothing above is meant to throw. If it does, the person still gets a retry button.
      this.log('error', { unexpected: true, message: String((err as { message?: string } | null)?.message ?? err).slice(0, 200) })
      await this.release().catch(() => {})
      this.publish(my, { status: 'failed', kind: this.opts.classify(err), cause: 'error' })
    } finally {
      if (this.active === my) this.active = null
    }
  }

  private async attempt(my: number, attempt: number, reason: string): Promise<'live' | 'stale' | Failure> {
    void cameraPermission().then((state) => { this.permission = state })

    // A camera attached to a reader that is not on screen IS the black screen (header, 2).
    const reader = await this.untilReaderOnScreen(my)
    if (reader === 'stale') return 'stale'
    if (reader === 'nowhere') {
      // Wanted, and nowhere to show it. Opening the camera now would light its indicator for nothing.
      this.log('timeout', { phase: 'reader', attempt, ms: READER_WAIT_MS })
      return { kind: 'unknown', cause: 'surface', retryable: true }
    }

    const began = Date.now()
    let session: Session | null = null
    let phase: 'load' | 'start' = 'load'
    // The clock on «nothing has happened yet»: the scanner being downloaded, then the browser being
    // asked. Past it the page is told, so it can say something and offer a way to ask again.
    let slow: ReturnType<typeof setTimeout> | undefined
    const clock = (ms: number) => {
      clearTimeout(slow)
      slow = setTimeout(() => {
        if (this.stale(my) || session?.answered) return
        let focused: boolean | null = null
        try { focused = document.hasFocus() } catch { /* not available */ }
        this.log('timeout', { phase, attempt, ms: Date.now() - (session?.askedAt ?? began), focused, permission: this.permission })
        this.publish(my, { status: 'slow' })
      }, Math.max(ms, 0))
    }
    clock(this.startTimeoutMs)

    try {
      let Ctor: QrScannerCtor
      try {
        // Raced with being overtaken: a download that stalls must never hold up a stop() — the
        // check-in's selfie waits on that.
        const loaded = await Promise.race([this.opts.load(), this.untilStale(my)])
        if (loaded === 'stale') return 'stale'
        Ctor = loaded.Html5Qrcode
      } catch (err) {
        return this.failure(err, attempt, began)
      }
      if (this.stale(my)) return 'stale'

      await this.untilPreviousTeardown()
      if (this.stale(my)) return 'stale'

      const host = document.getElementById(this.opts.readerId)
      if (!host) {
        // The page asked for a camera and has nowhere to put one. Not the phone's fault; say so plainly.
        this.log('error', { attempt, kind: 'unknown', message: 'reader element missing' })
        return { kind: 'unknown', cause: 'surface', retryable: false }
      }

      phase = 'start'
      const silent = this.pending && !this.pending.answered ? this.pending : null
      const fresh = this.freshFor === my
      this.freshFor = null
      if (silent && !fresh) {
        // The browser is still thinking about the last request. That request is the one this start
        // waits for — a second is never made behind it (header: ONE REQUEST AT A TIME).
        session = silent
        session.owner = my
        if (session.box.parentElement !== host) host.appendChild(session.box)
        const waitedMs = Date.now() - session.askedAt
        this.log('init', { attempt, reason, adopted: true, waitedMs, readerWidth: host.clientWidth, hidden: pageHidden(), permission: this.permission })
        clock(this.startTimeoutMs - waitedMs)
      } else {
        // The person asked again over a request that is still silent: whatever that one eventually
        // answers, it answers into a box that is no longer on the page.
        silent?.box.remove()
        const opened = this.open(my, Ctor, host)
        if ('err' in opened) return this.failure(opened.err, attempt, began)
        session = opened
        this.log('init', { attempt, reason, readerWidth: host.clientWidth, hidden: pageHidden(), permission: this.permission })
      }
      return await this.settleSession(my, attempt, reason, session)
    } catch (err) {
      // Whatever went wrong, the stream does not outlive it.
      if (session?.answered) await this.discard(session)
      else if (session) this.orphan(session)
      throw err
    } finally {
      clearTimeout(slow)
    }
  }

  /** Ask the browser for the camera. The request is ours from here until it answers, whoever is —
   *  or is no longer — waiting for it. */
  private open(my: number, Ctor: QrScannerCtor, host: HTMLElement): Session | { err: unknown } {
    const box = document.createElement('div')
    box.id = `${this.opts.readerId}-cam-${++this.boxSeq}`
    box.style.width = '100%'
    host.appendChild(box)

    let scanner: QrScanner
    try {
      scanner = new Ctor(box.id, { verbose: false })
    } catch (err) {
      box.remove()
      return { err }
    }
    const session: Session = {
      scanner,
      box,
      // Only the session on screen may hand a decode to the page: not one being torn down, and not
      // one that has not been confirmed to be showing.
      starting: Promise.resolve().then(() =>
        scanner.start({ facingMode: 'environment' }, scanConfig(), (text) => { if (this.live === session) this.handler(text) }, undefined)),
      askedAt: Date.now(),
      answered: false,
      owner: my,
      liveAt: 0,
      track: null,
      off: [],
      gone: null,
    }
    const answered = () => {
      session.answered = true
      if (session.owner === null) void this.discardOrphan(session)
    }
    session.starting.then(answered, answered)
    this.pending = session
    return session
  }

  /** From «asked» to «showing» — or to the reason it is not. The session is torn down on every path
   *  but the one that ends live. */
  private async settleSession(
    my: number,
    attempt: number,
    reason: string,
    session: Session,
  ): Promise<'live' | 'stale' | Failure> {
    const { askedAt } = session
    const answer = await Promise.race([
      session.starting.then(() => 'started' as const, (err: unknown) => ({ err })),
      this.untilStale(my),
    ])

    if (answer === 'stale') {
      this.orphan(session)
      return 'stale'
    }
    if (this.pending === session) this.pending = null
    if (answer !== 'started') {
      await this.discard(session)
      return this.failure(answer.err, attempt, askedAt)
    }

    const showing = await this.untilShowing(my, session)
    if (showing === 'stale') {
      await this.discard(session)
      return 'stale'
    }
    if (showing !== 'ok') {
      this.log('timeout', { phase: 'frames', attempt, ms: Date.now() - askedAt, cause: showing.cause, ...showing.facts })
      await this.discard(session)
      // Frames with nowhere to show them is not «another app has the camera» — it is ours, and unnamed.
      return { kind: showing.cause === 'surface' ? 'unknown' : 'inuse', cause: showing.cause, retryable: true }
    }

    session.liveAt = Date.now()
    this.live = session
    this.watch(session)
    this.log('ready', { attempt, reason, ms: session.liveAt - askedAt, ...look(session.box).facts })
    return 'live'
  }

  private failure(err: unknown, attempt: number, since: number): Failure {
    const kind = this.opts.classify(err)
    this.log('error', {
      attempt,
      kind,
      name: (err as { name?: string } | null)?.name ?? null,
      message: String((err as { message?: string } | null)?.message ?? err ?? '').slice(0, 200),
      ms: Date.now() - since,
      permission: this.permission,
    })
    return { kind, cause: 'error', retryable: RETRYABLE.has(kind) }
  }

  /** Wait until the page is in front of somebody and the reader has a width — for as long as the page
   *  is hidden, and for a bounded while once it is not. «nowhere»: visible, and still no reader. */
  private async untilReaderOnScreen(my: number): Promise<'ok' | 'stale' | 'nowhere'> {
    let visibleSince: number | null = null
    for (;;) {
      if (this.stale(my)) return 'stale'
      if (pageHidden()) {
        visibleSince = null
        await Promise.race([this.pause(my, 1_000), new Promise<void>((wake) => this.shownWaiters.push(wake))])
        continue
      }
      visibleSince ??= Date.now()
      const reader = document.getElementById(this.opts.readerId)
      if (reader && reader.clientWidth > 0) return 'ok'
      if (Date.now() - visibleSince >= READER_WAIT_MS) return 'nowhere'
      await this.pause(my, 50)
    }
  }

  /** A request that answered after everybody had stopped waiting is being torn down right now. Let
   *  that finish before the camera is asked for again — the phone is still closing it. */
  private async untilPreviousTeardown(): Promise<void> {
    const previous = this.pending
    if (!previous?.answered) return
    await Promise.race([previous.gone ?? Promise.resolve(), delay(STOP_TIMEOUT_MS + 500)])
  }

  private async untilShowing(
    my: number,
    session: Session,
  ): Promise<'ok' | 'stale' | { cause: 'black' | 'surface'; facts: Record<string, unknown> }> {
    const deadline = Date.now() + this.frameTimeoutMs
    for (;;) {
      if (this.stale(my)) return 'stale'
      const seen = look(session.box)
      if (seen.frames && seen.playing && seen.onScreen && seen.trackLive) {
        session.track = seen.track
        return 'ok'
      }
      // html5-qrcode calls play() and never looks at the answer.
      if (seen.video?.paused) {
        try {
          void Promise.resolve(seen.video.play()).catch(() => {})
        } catch {
          /* not playable yet */
        }
      }
      if (Date.now() >= deadline)
        return { cause: seen.frames && seen.playing && !seen.onScreen ? 'surface' : 'black', facts: seen.facts }
      await this.pause(my, POLL_MS)
    }
  }

  // ── letting it go ─────────────────────────────────────────────────────────────────────────────

  /** The camera itself, released in this very tick — before any awaiting. */
  private releaseNow(): void {
    if (this.live) stopTracks(this.live.box)
  }

  private async release(): Promise<void> {
    const live = this.live
    this.live = null
    if (live) await this.discard(live)
  }

  /**
   * We stopped waiting for this request. It is still ours. Whatever wants the camera next takes it
   * over; if nothing has by the time it answers, it is torn down there and then — a stream nobody is
   * waiting for is never left running.
   */
  private orphan(session: Session): void {
    session.owner = null
    if (session.answered) void this.discardOrphan(session)
  }

  private discardOrphan(session: Session): Promise<void> {
    return this.discard(session).then(() => {
      if (this.pending === session) this.pending = null
    })
  }

  private discard(session: Session): Promise<void> {
    session.gone ??= (async () => {
      session.off.forEach((off) => off())
      session.off = []
      // Tracks first: stop() below can throw or hang, and the track is what holds the camera.
      stopTracks(session.box)
      try {
        await Promise.race([Promise.resolve().then(() => session.scanner.stop()), delay(STOP_TIMEOUT_MS)])
      } catch {
        /* never started, or already stopped */
      }
      try {
        session.scanner.clear()
      } catch {
        /* still "scanning" in its own books — the box is removed below either way */
      }
      stopTracks(session.box)
      session.box.remove()
    })()
    return session.gone
  }
}
