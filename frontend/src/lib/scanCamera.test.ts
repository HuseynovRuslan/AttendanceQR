// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cameraFailKind } from '../components/CameraHelp'
import { MAX_AUTO_RETRIES, START_TIMEOUT_MS, ScanCamera, type CameraState, type QrScanner } from './scanCamera'

/**
 * «Skan ekranı açılır, kamera görüntüsü gəlmir — bağlayıb yenidən açanda düzəlir.»
 *
 * Each block below is one way that happened, pinned so it cannot come back:
 * a stream the phone took away while nobody listened, a camera attached to a reader that was not on
 * screen, a start that could not be called off, and a request the browser never answered.
 *
 * The scanner is a stand-in for html5-qrcode that keeps the three habits that matter: it freezes its
 * <video> to the reader's width AT THE MOMENT THE STREAM ARRIVES; its start() resolves when the
 * browser answers — which says nothing about a picture being on screen; and it keeps the `qrbox` it
 * is given BY REFERENCE and writes the viewfinder's width back into it.
 */

class FakeTrack extends EventTarget {
  kind = 'video'
  readyState: 'live' | 'ended' = 'live'
  muted = false
  stop() {
    this.readyState = 'ended'
  }
}

/** How one scanner.start() behaves. */
interface Step {
  /** 'ok' answers at once; 'later' answers when the test says so; an Error is the browser's refusal. */
  answer?: 'ok' | 'later' | Error
  /** false: the camera opened and delivers nothing — black. */
  frames?: boolean
}

const world = {
  /** What the reader measures. 0 = not laid out (an ancestor is display:none). */
  readerWidth: 320,
  hidden: false,
  /** One entry per start(), in order; the last one repeats. */
  plan: [] as Step[],
  scanners: [] as FakeScanner[],
}

class FakeScanner implements QrScanner {
  readonly el: HTMLElement
  track: FakeTrack | null = null
  video: HTMLVideoElement | null = null
  decode: (text: string) => void = () => {}
  /** The scan box this scanner was started with — as html5-qrcode left it. */
  qrbox: { width: number; height: number } | null = null
  /** Whether it was told not to decode each frame a second time, mirrored (P2-4). */
  disableFlip: boolean | undefined = undefined
  /** For a 'later' step: the browser answers now. */
  answerNow: () => void = () => {}
  refuseNow: (err: Error) => void = () => {}
  private running = false

  constructor(elementId: string) {
    const el = document.getElementById(elementId)
    if (!el) throw `HTML Element with id=${elementId} not found`
    this.el = el
    world.scanners.push(this)
  }

  start(
    _camera: MediaTrackConstraints,
    config: { qrbox: { width: number; height: number }; disableFlip?: boolean },
    onDecoded: (text: string) => void,
  ): Promise<unknown> {
    this.decode = onDecoded
    this.qrbox = config.qrbox
    this.disableFlip = config.disableFlip
    const step = (world.plan.length > 1 ? world.plan.shift() : world.plan[0]) ?? {}
    const attach = () => {
      const video = document.createElement('video')
      const track = new FakeTrack()
      // The width is read from the reader ONCE, here — exactly what html5-qrcode does.
      const frozen = world.readerWidth
      // …and so is the scan box: «qrbox is larger than the root element, truncated» — written into
      // the caller's own object (html5-qrcode.ts, validateQrboxSize → toQrdimensions).
      if (config.qrbox.width > frozen) config.qrbox.width = frozen
      Object.defineProperty(video, 'srcObject', { value: { getTracks: () => [track], getVideoTracks: () => [track] } })
      Object.defineProperty(video, 'videoWidth', { get: () => (step.frames === false ? 0 : 640) })
      Object.defineProperty(video, 'clientWidth', { get: () => frozen })
      Object.defineProperty(video, 'clientHeight', { get: () => Math.round(frozen * 0.75) })
      Object.defineProperty(video, 'paused', { get: () => false })
      video.play = () => Promise.resolve()
      this.el.appendChild(video)
      this.video = video
      this.track = track
      this.running = true
    }
    if (step.answer instanceof Error) return Promise.reject(step.answer)
    if (step.answer === 'later')
      return new Promise((resolve, reject) => {
        this.answerNow = () => { attach(); resolve(null) }
        this.refuseNow = reject
      })
    attach()
    return Promise.resolve(null)
  }

  stop(): Promise<void> {
    if (!this.running) throw 'Cannot stop, scanner is not running or paused.'
    this.running = false
    this.track?.stop()
    this.video?.remove()
    return Promise.resolve()
  }

  clear(): void {
    this.el.innerHTML = ''
  }

  getRunningTrackCapabilities(): MediaTrackCapabilities {
    return {}
  }

  applyVideoConstraints(): Promise<void> {
    return Promise.resolve()
  }
}

function browserError(name: string, message = name): Error {
  const err = new Error(message)
  err.name = name
  return err
}

function reader(): HTMLElement {
  return document.getElementById('reader')!
}

/** The videos on the page whose camera is actually on. */
function camerasOn(): number {
  return world.scanners.filter((s) => s.track?.readyState === 'live').length
}

function setHidden(hidden: boolean) {
  world.hidden = hidden
  document.dispatchEvent(new Event('visibilitychange'))
}

function make(load: () => Promise<{ Html5Qrcode: typeof FakeScanner }> = async () => ({ Html5Qrcode: FakeScanner })) {
  const states: CameraState[] = []
  const log: Array<{ event: string; detail: Record<string, unknown> }> = []
  const decoded: string[] = []
  const camera = new ScanCamera({
    readerId: 'reader',
    load,
    classify: cameraFailKind,
    onState: (s) => states.push(s),
    log: (event, detail) => log.push({ event, detail: detail ?? {} }),
  })
  made.push(camera)
  return {
    camera,
    states,
    log,
    decoded,
    events: () => log.map((l) => l.event),
    start: (options?: { fresh?: boolean }) => camera.start((text) => decoded.push(text), options),
  }
}

const made: ScanCamera[] = []
const tick = (ms = 0) => vi.advanceTimersByTimeAsync(ms)

beforeEach(() => {
  vi.useFakeTimers()
  world.readerWidth = 320
  world.hidden = false
  world.plan = [{}]
  world.scanners = []
  document.body.innerHTML = '<div id="reader"></div>'
  Object.defineProperty(reader(), 'clientWidth', { configurable: true, get: () => world.readerWidth })
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => (world.hidden ? 'hidden' : 'visible') })
})

afterEach(() => {
  made.splice(0).forEach((c) => c.dispose())
  vi.useRealTimers()
})

describe('an ordinary open', () => {
  it('shows the camera, says so, and writes down that it asked and that it is ready', async () => {
    const t = make()
    const started = t.start()
    await tick()

    expect(await started).toEqual({ status: 'live' })
    expect(t.states).toEqual([{ status: 'starting', attempt: 1 }, { status: 'live' }])
    expect(world.scanners).toHaveLength(1)
    expect(camerasOn()).toBe(1)
    expect(t.events()).toEqual(['init', 'ready'])
    expect(t.log[1].detail).toMatchObject({ attempt: 1, videoWidth: 640, boxWidth: 320, track: 'live' })
  })

  it('hands a decode to the page only while that camera is the one on screen', async () => {
    const t = make()
    void t.start()
    await tick()
    world.scanners[0].decode('poster')
    expect(t.decoded).toEqual(['poster'])

    await t.camera.stop()
    world.scanners[0].decode('a frame that was already in the pipe')
    expect(t.decoded).toEqual(['poster'])
  })
})

describe('the phone takes the camera back (the black screen that a reopen cured)', () => {
  it('releases the camera when the app goes to the background and brings it back on return', async () => {
    const t = make()
    void t.start()
    await tick()
    const first = world.scanners[0]

    setHidden(true)
    // Released by us, at once — not left for the phone to end in its own time.
    expect(first.track!.readyState).toBe('ended')
    await tick()
    expect(t.camera.current).toEqual({ status: 'idle' })
    expect(reader().querySelector('video')).toBeNull()

    setHidden(false)
    await tick()
    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(2)
    expect(camerasOn()).toBe(1)
    expect(t.events()).toEqual(['init', 'ready', 'suspend', 'resume', 'init', 'ready'])
  })

  it('does not bring back a camera the page had already given up (the selfie, a result card)', async () => {
    const t = make()
    void t.start()
    await tick()
    await t.camera.stop()

    setHidden(true)
    setHidden(false)
    await tick(5_000)

    expect(world.scanners).toHaveLength(1)
    expect(camerasOn()).toBe(0)
  })

  it('restarts a stream that ends while the page is in front of somebody', async () => {
    const t = make()
    void t.start()
    await tick()
    const first = world.scanners[0]

    first.track!.readyState = 'ended'
    first.track!.dispatchEvent(new Event('ended'))
    await tick()

    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(2)
    expect(reader().querySelectorAll('video')).toHaveLength(1)
    expect(t.events()).toContain('lost')
  })

  it('gives up on a stream that keeps being taken away, and says so — it does not restart forever', async () => {
    const t = make()
    void t.start()
    await tick()

    for (let i = 0; i <= MAX_AUTO_RETRIES; i++) {
      const current = world.scanners[world.scanners.length - 1]
      current.track!.readyState = 'ended'
      current.track!.dispatchEvent(new Event('ended'))
      await tick()
    }

    expect(t.camera.current).toEqual({ status: 'failed', kind: 'inuse', cause: 'lost' })
    expect(world.scanners).toHaveLength(1 + MAX_AUTO_RETRIES)
    expect(camerasOn()).toBe(0)
  })

  it('restarts a camera that has gone silent, but not for an interruption that heals', async () => {
    const t = make()
    void t.start()
    await tick()
    const track = world.scanners[0].track!

    track.muted = true
    track.dispatchEvent(new Event('mute'))
    await tick(1_000)
    track.muted = false
    track.dispatchEvent(new Event('unmute'))
    await tick(10_000)
    expect(world.scanners).toHaveLength(1)

    track.muted = true
    track.dispatchEvent(new Event('mute'))
    await tick(3_100)
    expect(world.scanners).toHaveLength(2)
    expect(t.camera.current).toEqual({ status: 'live' })
  })

  it('tries again when somebody comes back from the settings screen after a refusal', async () => {
    world.plan = [{ answer: browserError('NotAllowedError', 'Permission denied') }, {}]
    const t = make()
    const started = t.start()
    await tick()
    expect(await started).toEqual({ status: 'failed', kind: 'denied', cause: 'error' })

    setHidden(true)
    setHidden(false)
    await tick()

    expect(t.camera.current).toEqual({ status: 'live' })
  })
})

describe('a camera that is running but not on screen', () => {
  it('waits for the reader to be laid out before attaching, instead of freezing the video at 0px', async () => {
    world.readerWidth = 0
    const t = make()
    void t.start()
    await tick(600)
    // Nothing has been asked of the browser yet: attaching now is what made the picture 0 px wide.
    expect(world.scanners).toHaveLength(0)

    world.readerWidth = 320
    await tick(100)

    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(1)
    expect(world.scanners[0].video!.clientWidth).toBe(320)
  })

  it('does not open the camera at all while there is nowhere to show it', async () => {
    world.readerWidth = 0
    const t = make()
    const started = t.start()
    await tick(60_000)

    expect(await started).toEqual({ status: 'failed', kind: 'unknown', cause: 'surface' })
    // Not asked once: a camera opened for a reader that is not there only lights its indicator.
    expect(world.scanners).toHaveLength(0)
    expect(t.events().filter((e) => e === 'timeout')).toHaveLength(1 + MAX_AUTO_RETRIES)
  })

  it('does not call frames with nowhere to show them a working camera', async () => {
    // On screen when it was asked for, gone when the stream arrived. videoWidth is 640 the whole
    // time — the old test for «ready» — and the picture is 0 px wide.
    world.plan = [{ answer: 'later' }, {}]
    const t = make()
    void t.start()
    await tick(50)
    world.readerWidth = 0
    world.scanners[0].answerNow()
    await tick(3_400)

    expect(t.states.some((s) => s.status === 'live')).toBe(false)
    expect(world.scanners[0].video!.videoWidth).toBe(640)

    // It is taken down and asked for again once the reader is back — and that one is real.
    world.readerWidth = 320
    await tick(3_000)
    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners[0].track!.readyState).toBe('ended')
    expect(t.log.find((l) => l.event === 'timeout')!.detail).toMatchObject({ phase: 'frames', cause: 'surface', boxWidth: 0 })
  })

  it('starts every camera with its own scan box — one bad start does not shrink the next', async () => {
    // html5-qrcode writes the viewfinder's width into the qrbox it was given. With one shared object,
    // the 0 px start above left every later camera a 0 px scan box: a picture, live, that never read
    // a poster — on this screen and on every reopen, until the app was reloaded.
    world.plan = [{ answer: 'later' }, {}]
    const t = make()
    void t.start()
    await tick(50)
    world.readerWidth = 0
    world.scanners[0].answerNow()
    await tick(3_400)
    expect(world.scanners[0].qrbox).toEqual({ width: 0, height: 250 })

    world.readerWidth = 320
    await tick(3_000)

    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners[1].qrbox).toEqual({ width: 250, height: 250 })

    // …and across screens: a new controller is a new page instance.
    const next = make()
    void next.start()
    await tick()
    expect(world.scanners[2].qrbox).toEqual({ width: 250, height: 250 })
  })

  it('reads each frame once — not a second time mirrored (audit 03.12.2026, P2-4)', async () => {
    const t = make()
    void t.start()
    await tick(50)

    expect(world.scanners[0].disableFlip).toBe(true)
  })

  it('waits for the page itself when it is asked to start behind a locked screen', async () => {
    world.hidden = true
    const t = make()
    void t.start()
    await tick(8_000)
    expect(world.scanners).toHaveLength(0)

    setHidden(false)
    await tick(300)

    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(1)
  })
})

describe('a start that fails is tried again by itself — a bounded number of times', () => {
  it('recovers from a camera that opens black', async () => {
    world.plan = [{ frames: false }, {}]
    const t = make()
    const started = t.start()
    await tick(5_000)

    expect(await started).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(2)
    expect(world.scanners[0].track!.readyState).toBe('ended')
    expect(t.events()).toEqual(['init', 'timeout', 'retry', 'init', 'ready'])
    expect(t.log[1].detail).toMatchObject({ phase: 'frames', cause: 'black', videoWidth: 0 })
  })

  it('recovers from «camera busy» — the phone had not finished closing the last one', async () => {
    world.plan = [{ answer: browserError('NotReadableError', 'Could not start video source') }, {}]
    const t = make()
    const started = t.start()
    await tick(1_000)

    expect(await started).toEqual({ status: 'live' })
    expect(t.events()).toEqual(['init', 'error', 'retry', 'init', 'ready'])
  })

  it('stops after the allowed retries and hands the decision to the person', async () => {
    world.plan = [{ frames: false }]
    const t = make()
    const started = t.start()
    await tick(60_000)

    expect(await started).toEqual({ status: 'failed', kind: 'inuse', cause: 'black' })
    expect(world.scanners).toHaveLength(1 + MAX_AUTO_RETRIES)
    expect(camerasOn()).toBe(0)
    expect(reader().children).toHaveLength(0)

    // …and asking again works: nothing is left locked.
    world.plan = [{}]
    const again = t.start()
    await tick()
    expect(await again).toEqual({ status: 'live' })
  })

  it('does not retry an answer: a refusal is not asked again behind the person\'s back', async () => {
    world.plan = [{ answer: browserError('NotAllowedError', 'Permission denied') }]
    const t = make()
    const started = t.start()
    await tick(30_000)

    expect(await started).toEqual({ status: 'failed', kind: 'denied', cause: 'error' })
    expect(world.scanners).toHaveLength(1)
    expect(t.events()).toEqual(['init', 'error'])
    expect(t.log[1].detail).toMatchObject({ kind: 'denied', name: 'NotAllowedError' })
  })
})

describe('a request the browser does not answer', () => {
  it('says so after a bounded wait — and never asks a second time on its own', async () => {
    world.plan = [{ answer: 'later' }]
    const t = make()
    const started = t.start()
    await tick(START_TIMEOUT_MS - 1)
    expect(t.camera.current).toEqual({ status: 'starting', attempt: 1 })

    await tick(1)
    expect(await started).toEqual({ status: 'slow' })
    expect(t.events()).toEqual(['init', 'timeout'])
    expect(t.log[1].detail).toMatchObject({ phase: 'start', attempt: 1 })

    // A second request while the first is unanswered is what breaks the Android app's permission
    // bridge. However long it stays silent, there is still exactly one.
    await tick(120_000)
    expect(world.scanners).toHaveLength(1)
  })

  it('opens the camera when the answer finally comes (a permission prompt read slowly)', async () => {
    world.plan = [{ answer: 'later' }]
    const t = make()
    void t.start()
    await tick(START_TIMEOUT_MS + 20_000)
    expect(t.camera.current).toEqual({ status: 'slow' })

    world.scanners[0].answerNow()
    await tick()

    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(1)
  })

  it('lets the person ask again, and tears the first request down if it answers after all', async () => {
    world.plan = [{ answer: 'later' }, {}]
    const t = make()
    void t.start()
    await tick(START_TIMEOUT_MS)

    const again = t.start({ fresh: true }) // «Yenidən cəhd et»
    await tick()
    expect(await again).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(2)

    world.scanners[0].answerNow()
    await tick()
    // The late stream never reaches the screen and never keeps the camera.
    expect(world.scanners[0].track!.readyState).toBe('ended')
    expect(world.scanners[1].track!.readyState).toBe('live')
    expect(reader().querySelectorAll('video')).toHaveLength(1)
    expect(t.camera.current).toEqual({ status: 'live' })
  })

  it('does not ask a second time when the app comes back from the background with the prompt still up', async () => {
    // The permission dialog is on screen, the employee presses Home, and comes back to the same
    // dialog. Coming back used to be allowed a new request once the first had been silent a while —
    // which, in the Android app, is the lost-answer / answered-twice case this file exists to avoid.
    world.plan = [{ answer: 'later' }]
    const t = make()
    void t.start()
    await tick(4_000)

    setHidden(true)
    await tick(20_000)
    setHidden(false)
    await tick(20_000)
    expect(world.scanners).toHaveLength(1)

    world.scanners[0].answerNow() // «İcazə ver»
    await tick()
    expect(t.camera.current).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(1)
    expect(camerasOn()).toBe(1)
  })

  it('takes over the request already with the browser when the page simply asks again', async () => {
    world.plan = [{ answer: 'later' }]
    const t = make()
    const first = t.start()
    await tick(50)
    await t.camera.stop()
    const second = t.start() // the checks ran again — not a tap on «Yenidən cəhd et»
    await tick(100)
    expect(await first).toEqual({ status: 'idle' })
    expect(world.scanners).toHaveLength(1)

    world.scanners[0].answerNow()
    await tick()
    expect(await second).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(1)
  })

  it('says so when it is the scanner download that hangs, and never holds a stop() behind it', async () => {
    // The check-in's selfie waits for stop(). A stalled download used to be outside both the clock
    // and the cancellation: nothing on screen, and a stop() that never came back.
    const t = make(() => new Promise(() => {}))
    const started = t.start()
    await tick(START_TIMEOUT_MS)
    expect(await started).toEqual({ status: 'slow' })
    expect(t.log[0]).toMatchObject({ event: 'timeout', detail: { phase: 'load' } })

    let stopped = false
    void t.camera.stop().then(() => { stopped = true })
    await tick()
    expect(stopped).toBe(true)
  })

  it('shows the real reason when the slow answer turns out to be a refusal', async () => {
    world.plan = [{ answer: 'later' }]
    const t = make()
    void t.start()
    await tick(START_TIMEOUT_MS)

    world.scanners[0].refuseNow(browserError('NotAllowedError', 'Permission denied'))
    await tick()

    expect(t.camera.current).toEqual({ status: 'failed', kind: 'denied', cause: 'error' })
  })
})

describe('a poster that is already in view when the camera opens', () => {
  it('does not reopen the QR camera behind the selfie after the scan has been taken', async () => {
    // Reproduced in a real browser against the old page: decode at +75 ms, the page stops the camera
    // for the selfie, and 3.5 s later the start loop — still waiting for «a frame» from a video that
    // had been removed — called it black and opened the back camera again, under the selfie.
    const t = make()
    void t.start()
    await tick()
    world.scanners[0].decode('poster')
    expect(t.decoded).toEqual(['poster'])

    await t.camera.stop() // proceed(): release the back camera, then the selfie
    await tick(30_000)

    expect(world.scanners).toHaveLength(1)
    expect(camerasOn()).toBe(0)
    expect(t.camera.current).toEqual({ status: 'idle' })
  })

  it('does not reopen it either when the scan lands while the camera is still being confirmed', async () => {
    world.plan = [{ frames: false }]
    const t = make()
    void t.start()
    await tick(1_000) // asked, answered, no picture yet — the retry loop is armed

    await t.camera.stop()
    await tick(30_000)

    expect(world.scanners).toHaveLength(1)
    expect(camerasOn()).toBe(0)
  })
})

describe('a start that is called off', () => {
  it('leaves no camera running when stop arrives before the browser has answered', async () => {
    world.plan = [{ answer: 'later' }]
    const t = make()
    const started = t.start()
    await tick(50)

    await t.camera.stop()
    expect(await started).toEqual({ status: 'idle' })

    // The browser answers anyway. This stream used to stay on, held by nobody.
    world.scanners[0].answerNow()
    await tick()

    expect(world.scanners[0].track!.readyState).toBe('ended')
    expect(reader().querySelector('video')).toBeNull()
    expect(t.camera.current).toEqual({ status: 'idle' })
    expect(t.camera.liveScanner).toBeNull()
  })

  it('releases a camera that answers after the screen has been closed', async () => {
    world.plan = [{ answer: 'later' }]
    const t = make()
    void t.start()
    await tick(50)

    t.camera.dispose()
    reader().remove() // React has taken the screen away; there is no #reader to look anything up in

    world.scanners[0].answerNow()
    await tick()

    expect(world.scanners[0].track!.readyState).toBe('ended')
  })

  it('has let go of the camera by the time stop() resolves — the selfie opens the other one next', async () => {
    const t = make()
    void t.start()
    await tick()
    const track = world.scanners[0].track!

    const stopped = t.camera.stop()
    // In the same tick, before anything is awaited.
    expect(track.readyState).toBe('ended')
    await stopped
    expect(reader().children).toHaveLength(0)
  })

  it('ends with one camera — and one request — when two starts overlap', async () => {
    world.plan = [{ answer: 'later' }]
    const t = make()
    const first = t.start()
    await tick(50)
    const second = t.start()
    await tick(100)
    world.scanners[0].answerNow()
    await tick(100)

    expect(await first).toEqual({ status: 'idle' })
    expect(await second).toEqual({ status: 'live' })
    expect(world.scanners).toHaveLength(1)
    expect(camerasOn()).toBe(1)
    expect(reader().querySelectorAll('video')).toHaveLength(1)
  })

  it('can be asked again after any of it — nothing stays locked', async () => {
    world.plan = [{ answer: 'later' }, {}]
    const t = make()
    void t.start()
    await tick(50)
    await t.camera.stop()

    // The first request never answers at all. The old «starting» flag stayed up forever here: no
    // error, no retry, and every later start a silent no-op.
    const again = t.start()
    await tick(START_TIMEOUT_MS)
    expect(await again).toEqual({ status: 'slow' })

    const byHand = t.start({ fresh: true })
    await tick()
    expect(await byHand).toEqual({ status: 'live' })
  })
})
