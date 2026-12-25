// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { REFINE_MS } from '../lib/geo'

/**
 * The scan screen's «dəqiq məkan» texts on the iPhone app.
 *
 * When the phone reports a position that is only roughly right (precise location switched off), the scan screen tells
 * the person where to switch it back on: in the banner over the camera, and in the card of a scan the server refused
 * as too far away. On the web and in the Android app that is Chrome's settings. The iPhone app has no Chrome: there the
 * switch is in the app's own settings. The iPhone signal (lib/host isIosApp) is switched on or off per test; the web
 * text must stay word for word. Synthetic people and answers only.
 */

const SUB = 'synthetic-e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }
/** «Approximate location» margin (lib/geo looksApproximate: 1000 m and up). */
const ROUGH = 2000

const world = vi.hoisted(() => ({
  ios: false,
  /** The person's branch takes check-ins without a poster — the selfie-and-send flow, with no QR camera to fake. */
  qrless: false,
  /** The accuracy of each position the phone gives, in the order it is asked; the last one repeats. */
  accuracies: [] as number[],
  /** What the server answers a scan; by default it refuses it as too far away. */
  answer: null as { status: number; data: unknown } | null,
}))

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async (path: string) =>
    path === '/api/attendance/scan'
      ? world.answer ?? { status: 400, data: { error: 'OutsideRadius', distanceMeters: 1800 } }
      : { status: 202, data: {} }),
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
      fullName: 'Sınaq', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
      qrlessCheckIn: world.qrless, requireGeofence: true, photoRequired: true, lastCheckInUnverified: false,
    },
  }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
}))
vi.mock('../lib/host', async (original) => ({
  ...(await original<typeof import('../lib/host')>()),
  isIosApp: () => world.ios,
}))
vi.mock('html5-qrcode', () => ({
  Html5QrcodeSupportedFormats: { QR_CODE: 0 },
  Html5Qrcode: class {
    start() {
      return new Promise(() => {})
    }
    async stop() {}
    clear() {}
  },
}))

import { ScanPage } from './ScanPage'

/** In quarter-second steps: React renders between them, as it does on a phone — not once at the end. */
const seconds = async (n: number) => {
  for (let i = 0; i < n * 4; i++) await act(async () => { await vi.advanceTimersByTimeAsync(250) })
}
/** Each request for the position answers with the next accuracy in world.accuracies, at the branch itself. */
let asked = 0
const nextFix = (ok: PositionCallback) => {
  const accuracy = world.accuracies[Math.min(asked++, world.accuracies.length - 1)]
  setTimeout(() => ok({ coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy }, timestamp: 0 } as GeolocationPosition), 300)
}
const banner = () => screen.queryByText(/«dəqiq məkan» söndürülüb \(/)
const cardNote = () => screen.queryByText(/^Telefonda «dəqiq məkan» söndürülüb:/)
const CHROME_PATH = 'Parametrlər → Tətbiqlər → Chrome → İcazələr → Məkan'
// The iPhone app names the Settings app the way every other iPhone text does (GpsHelp, CameraHelp): «Ayarlar».
const IOS_PATH = 'Ayarlar → QRLog → Məkan → «Dəqiq Məkan».'
const BROWSER_WORDS = /Chrome|Tətbiqlər →|[Bb]rauzer|Safari/

function frontCamera() {
  const track = { readyState: 'live', stop() { this.readyState = 'ended' } }
  return { getTracks: () => [track], getVideoTracks: () => [track] } as unknown as MediaStream
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-03T12:26:00Z'))
  Object.assign(world, { ios: false, qrless: false, accuracies: [ROUGH], answer: null })
  asked = 0
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', '2026-12-03') // the notification question was asked today already
  // Past the first three check-ins: no «İndi şəkil çəkiləcək» card.
  localStorage.setItem(`attendanceqr.selfieIntro.${SUB}`, '3')
  vi.stubGlobal('fetch', vi.fn(async () => ({ ok: false, json: async () => ({}) })))
  Object.defineProperty(navigator, 'permissions', {
    configurable: true,
    value: { query: async ({ name }: { name: string }) => ({ state: name === 'geolocation' ? 'granted' : 'prompt' }) },
  })
  Object.defineProperty(navigator, 'geolocation', {
    configurable: true,
    value: {
      watchPosition: (ok: PositionCallback) => { nextFix(ok); return 1 },
      clearWatch: () => {},
      getCurrentPosition: (ok: PositionCallback) => { nextFix(ok) },
    },
  })
  Object.defineProperty(navigator, 'mediaDevices', { configurable: true, value: { getUserMedia: async () => frontCamera() } })
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(async () => {})
  Object.defineProperty(HTMLVideoElement.prototype, 'videoWidth', {
    configurable: true,
    get() { return (this as { srcObject?: unknown }).srcObject ? 640 : 0 },
  })
  Object.defineProperty(HTMLVideoElement.prototype, 'videoHeight', { configurable: true, get: () => 480 })
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockImplementation(() => ({ drawImage: () => {} }) as unknown as CanvasRenderingContext2D)
  vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((done: BlobCallback) => done(new Blob(['jpeg'], { type: 'image/jpeg' })))
  // jsdom lays nothing out; the camera only attaches to a reader that has a width.
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(300)
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('the «dəqiq məkan» banner over the camera', () => {
  // An approximate fix is never taken as inside the fence at once: the phone gets the full REFINE_MS (lib/geo).
  const settle = () => seconds(REFINE_MS / 1000 + 3)

  it('points the iPhone app to its own settings, and names no browser', async () => {
    world.ios = true
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await settle()

    const text = banner()?.textContent ?? ''
    expect(text).toContain(IOS_PATH)
    expect(text).not.toMatch(BROWSER_WORDS)
  })

  it('keeps the Chrome path on the web, word for word', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await settle()

    expect(banner()?.textContent).toBe(`Telefonda «dəqiq məkan» söndürülüb (±${ROUGH} m) — skan rədd edilə bilər. ${CHROME_PATH}.`)
  })
})

describe('the card of a scan the server refused as too far, taken with an approximate position', () => {
  /** A good position for the checks, an approximate one for the scan itself; the server answers OutsideRadius. */
  async function refusedScan() {
    world.qrless = true
    world.accuracies = [15, ROUGH]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(2)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await seconds(REFINE_MS / 1000 + 5)
  }

  it('points the iPhone app to its own settings, and names no browser', async () => {
    world.ios = true
    await refusedScan()

    expect(screen.getByText('Yeriniz təsdiqlənmədi')).toBeTruthy()
    const text = cardNote()?.textContent ?? ''
    expect(text).toBe(`Telefonda «dəqiq məkan» söndürülüb: ${IOS_PATH} Açıq havada gözləmək kömək etmir.`)
    expect(text).not.toMatch(BROWSER_WORDS)
    // The AI helper is not in the iPhone app, so a refused scan does not offer it either (App.tsx, /help).
    expect(document.querySelector('a[href="/help"]')).toBeNull()
  })

  it('keeps the Chrome path on the web, word for word', async () => {
    await refusedScan()

    expect(screen.getByText('Yeriniz təsdiqlənmədi')).toBeTruthy()
    expect(cardNote()?.textContent).toBe(
      `Telefonda «dəqiq məkan» söndürülüb: ${CHROME_PATH} → «Dəqiq məkandan istifadə». Açıq havada gözləmək kömək etmir.`,
    )
    expect(screen.getByRole('link', { name: '💬 Kömək al' }).getAttribute('href')).toBe('/help')
  })
})

describe('the card of a check-in made with a selfie: what it says about the face', () => {
  /** The server's answer to a check-in; faceMatch left out is a server that did not get to say. */
  async function checkIn(faceMatch?: string) {
    world.qrless = true
    world.accuracies = [15]
    world.answer = { status: 200, data: { action: 'CheckIn', checkInAtUtc: '2026-12-03T12:26:00Z', faceMatch } }
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(2)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await seconds(REFINE_MS / 1000 + 5)
    expect(screen.getByText('Giriş qeydə alındı')).toBeTruthy()
    return screen.getByText(/^Saat /).textContent ?? ''
  }

  it('without an agreement to compare: the photo is kept for the manager, and no check is promised — on any phone', async () => {
    for (const ios of [true, false]) {
      world.ios = ios
      const line = await checkIn('Skipped')
      expect(line).toContain('Şəkil rəhbər üçün saxlanıldı')
      expect(line).not.toMatch(/üz/i)
      cleanup()
    }
  })

  it('a verdict that did not come yet is promised, in the iPhone app as on the web', async () => {
    for (const ios of [true, false]) {
      world.ios = ios
      expect(await checkIn()).toContain('Üz sonra yoxlanacaq')
      cleanup()
    }
  })
})
