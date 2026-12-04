// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { dismissLeftScan, leftScanFor } from '../lib/leftScan'
import { timingReport } from '../lib/scanTiming'

/**
 * Closing the scan screen in the middle of a check-in — «Bağla», the back button, anything that takes the screen away.
 *
 * Audit 03.12.2026, P0-1: leaving while the front camera was still opening, the new code opened it anyway and sent a
 * selfie of whatever was in front of the phone after the person had gone. The owner's decision (04.12.2026): closing
 * does not cancel the check-in, it sends it WITHOUT a photo. So, at every moment after the poster: no camera is asked
 * for once the screen is closed, no frame is taken, every camera that was opening is let go, the check-in still goes
 * — at once, not when a countdown ends — and the home screen is told how it ended.
 *
 * Driven through the QR-less branch: the same selfie-and-send flow a decoded poster enters, without a QR camera to
 * fake. The front camera, the video element and the canvas are stand-ins; everything else is the real screen.
 */

const world = vi.hoisted(() => ({
  /** How long the front camera takes to open, in fake ms. */
  frontDelay: 0,
  /** True once the test has closed the screen. */
  closed: false,
  /** Every front-camera request, and whether the screen was already closed when it was made. */
  asks: [] as { afterClose: boolean }[],
  tracks: [] as { stopped: boolean }[],
  scans: [] as Record<string, unknown>[],
  /** While set, the server holds its answer to a scan until this settles. */
  hold: null as Promise<void> | null,
  /** This many front-camera asks fail «busy» (NotReadableError) before one opens. */
  busy: 0,
  /** Whether an opened front camera shows a picture at all. */
  frames: true,
}))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async (path: string, options?: { body?: Record<string, unknown> }) => {
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.scans.push(options?.body ?? {})
    if (world.hold) await world.hold
    return { status: 200, data: { action: 'CheckIn', recordId: 'r1', checkInAtUtc: '2026-12-04T08:00:00Z' } }
  }),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyToday: async () => ({ status: 204, data: undefined }),
  getMyDeviceStatus: async () => ({
    status: 200,
    data: { bound: true, revoked: false, deviceLabel: null, boundAtUtc: null, activeDeviceCount: 1, autoBindEnabled: true, location: BRANCH, locations: [BRANCH] },
  }),
  getMyProfile: async () => ({
    status: 200,
    data: {
      fullName: 'Xədicə', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
      qrlessCheckIn: true, requireGeofence: true, photoRequired: true, lastCheckInUnverified: false,
    },
  }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
}))
vi.mock('html5-qrcode', () => ({
  Html5QrcodeSupportedFormats: { QR_CODE: 0 },
  Html5Qrcode: class {
    start() { return new Promise(() => {}) }
    async stop() {}
    clear() {}
  },
}))

import { ScanPage } from './ScanPage'

const steps = async (ms: number) => {
  for (let t = 0; t < ms; t += 50) await act(async () => { await vi.advanceTimersByTimeAsync(50) })
}
const fix = { coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy: 15 }, timestamp: 0 } as GeolocationPosition

function frontCamera() {
  const track = { readyState: 'live', stopped: false, stop() { this.readyState = 'ended'; this.stopped = true } }
  world.tracks.push(track)
  return { getTracks: () => [track], getVideoTracks: () => [track] } as unknown as MediaStream
}

/** The screen up to its «Giriş et» button, then the tap. */
async function tapCheckIn() {
  const view = render(<MemoryRouter><ScanPage /></MemoryRouter>)
  await steps(1500)
  fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
  return view
}

function close(view: ReturnType<typeof render>) {
  world.closed = true
  view.unmount()
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T08:00:00Z'))
  Object.assign(world, { frontDelay: 0, closed: false, asks: [], tracks: [], scans: [], hold: null, busy: 0, frames: true })
  dismissLeftScan()
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', '2026-12-04')
  // Past the first three check-ins: no «İndi şəkil çəkiləcək» card unless a test asks for it.
  localStorage.setItem(`attendanceqr.selfieIntro.${SUB}`, '3')
  vi.stubGlobal('fetch', vi.fn(async () => ({ ok: false, json: async () => ({}) })))
  Object.defineProperty(navigator, 'permissions', {
    configurable: true,
    value: { query: async ({ name }: { name: string }) => ({ state: name === 'geolocation' ? 'granted' : 'prompt' }) },
  })
  Object.defineProperty(navigator, 'geolocation', {
    configurable: true,
    value: {
      watchPosition: (ok: PositionCallback) => { setTimeout(() => ok(fix), 50); return 1 },
      clearWatch: () => {},
      getCurrentPosition: (ok: PositionCallback) => { setTimeout(() => ok(fix), 50) },
    },
  })
  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: {
      getUserMedia: async () => {
        world.asks.push({ afterClose: world.closed })
        await new Promise((r) => setTimeout(r, world.frontDelay))
        if (world.busy > 0) {
          world.busy--
          throw new DOMException('Could not start video source', 'NotReadableError')
        }
        return frontCamera()
      },
    },
  })
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(async () => {})
  Object.defineProperty(HTMLVideoElement.prototype, 'videoWidth', {
    configurable: true,
    get() { return world.frames && (this as { srcObject?: unknown }).srcObject ? 640 : 0 },
  })
  Object.defineProperty(HTMLVideoElement.prototype, 'videoHeight', { configurable: true, get: () => 480 })
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockImplementation(() => ({ drawImage: () => {} }) as unknown as CanvasRenderingContext2D)
  vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((done: BlobCallback) => done(new Blob(['jpeg'], { type: 'image/jpeg' })))
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('a check-in whose screen stays open', () => {
  it('takes the selfie and sends it — the control for everything below', async () => {
    await tapCheckIn()
    await steps(5000)

    expect(world.scans).toHaveLength(1)
    expect(String(world.scans[0].photoBase64)).toMatch(/^data:image\/jpeg/)
    expect(screen.getByText('Giriş qeydə alındı')).toBeTruthy()
    expect(leftScanFor(SUB)).toBeNull()
  })
})

describe('a front camera the phone has not let go of yet (audit 03.12.2026, P1-9)', () => {
  it('is asked for again, for longer — the check-in keeps its photo', async () => {
    // The early ask and the next three answer «busy». The old code asked three times in all, then went without.
    world.busy = 4
    await tapCheckIn()
    await steps(8000)

    expect(world.asks).toHaveLength(5)
    expect(world.scans).toHaveLength(1)
    expect(String(world.scans[0].photoBase64)).toMatch(/^data:image\/jpeg/)
    expect(world.tracks.every((t) => t.stopped)).toBe(true)
  })

  it('one that never frees itself costs at most 2.4 s more; the check-in goes without a photo, and says why', async () => {
    world.busy = 99
    await tapCheckIn()
    await steps(8000)

    expect(world.asks).toHaveLength(5)
    expect(world.scans).toHaveLength(1)
    expect(world.scans[0].photoBase64).toBeUndefined()
    expect(timingReport()).toContain('şəkil yoxdur: busy')
  })
})

describe('a front camera that never answers (audit 03.12.2026, P2-3)', () => {
  it('holds the check-in for 8 s at most — then it goes without a photo, and says why', async () => {
    // getUserMedia neither opens nor fails, as some phones do. (Under 2^31 ms: a longer timer fires at once.)
    world.frontDelay = 2_000_000_000
    await tapCheckIn()
    await steps(12_000)

    expect(world.scans).toHaveLength(1)
    expect(world.scans[0].photoBase64).toBeUndefined()
    expect(timingReport()).toContain('şəkil yoxdur: timeout')
    // Not asked a second time: a camera that hangs on the first ask hangs on the next.
    expect(world.asks).toHaveLength(1)
  })
})

describe('a front camera whose preview never starts playing (audit P2-g)', () => {
  // video.play() answers once the stream shows a picture; a camera that opens and never sends a frame left it pending,
  // and the check-in stood on the photo screen for good — nothing sent.
  const playNeverAnswers = () =>
    vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(() => new Promise<void>(() => {}))

  it('with a picture, a play() that never answers does not hold up the photo', async () => {
    playNeverAnswers()
    await tapCheckIn()
    await steps(8000)

    expect(world.scans).toHaveLength(1)
    expect(String(world.scans[0].photoBase64)).toMatch(/^data:image\/jpeg/)
  })

  it('with no picture, the check-in waits seconds, not for ever — it goes without a photo, and says why', async () => {
    world.frames = false
    playNeverAnswers()
    await tapCheckIn()
    await steps(15_000)

    expect(world.scans).toHaveLength(1)
    expect(world.scans[0].photoBase64).toBeUndefined()
    expect(timingReport()).toContain('şəkil yoxdur: noframe')
    expect(world.tracks.every((t) => t.stopped)).toBe(true)
  })
})

describe('closing the screen after the tap', () => {
  it('while the front camera is still opening: no photo, no camera after closing, and the camera is let go', async () => {
    world.frontDelay = 2500
    const view = await tapCheckIn()
    await steps(800)
    expect(world.asks).toHaveLength(1)

    close(view)
    // Long enough for the old code to have opened a second camera and taken its picture (about 7 s here).
    await steps(10_000)

    expect(world.asks.filter((a) => a.afterClose)).toHaveLength(0)
    expect(world.scans).toHaveLength(1)
    expect(world.scans[0].photoBase64).toBeUndefined()
    expect(world.tracks.every((t) => t.stopped)).toBe(true)
  })

  it('on the live preview: nothing is taken after closing, and the home screen is told how it ended', async () => {
    const view = await tapCheckIn()
    await steps(700)
    expect(screen.getByText('Ekrana baxın')).toBeTruthy()

    close(view)
    await steps(3000)

    expect(world.scans).toHaveLength(1)
    expect(world.scans[0].photoBase64).toBeUndefined()
    expect(world.tracks.every((t) => t.stopped)).toBe(true)
    expect(leftScanFor(SUB)).toMatchObject({ noPhoto: true, card: { tone: 'green', title: 'Giriş qeydə alındı' } })
  })

  it('says at once that the scan is on its way, before its answer has come', async () => {
    let answer: (() => void) | undefined
    world.hold = new Promise<void>((r) => { answer = r })
    const view = await tapCheckIn()
    await steps(700)

    close(view)
    await steps(200)
    expect(world.scans).toHaveLength(1)
    expect(leftScanFor(SUB)).toMatchObject({ card: null, noPhoto: true })

    answer?.()
    await steps(100)
    expect(leftScanFor(SUB)).toMatchObject({ card: { title: 'Giriş qeydə alındı' } })
  })

  it('on the «İndi şəkil çəkiləcək» card: sent at once, not when the card has counted down', async () => {
    localStorage.removeItem(`attendanceqr.selfieIntro.${SUB}`)
    const view = await tapCheckIn()
    await steps(200)
    expect(screen.getByRole('button', { name: /Hazıram/ })).toBeTruthy()

    close(view)
    await steps(1000)

    expect(world.scans).toHaveLength(1)
    expect(world.scans[0].photoBase64).toBeUndefined()
    expect(world.asks.filter((a) => a.afterClose)).toHaveLength(0)
  })
})
