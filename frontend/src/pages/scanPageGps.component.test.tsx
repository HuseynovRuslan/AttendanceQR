// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { POSITION_BUDGET_MS } from '../lib/geo'

/**
 * The scan screen while the phone has no position to give.
 *
 * 03.12.2026, 16:26: two people stood in front of a screen with nothing on it but «Bu gün hələ giriş
 * etməmisiniz» and reported that the camera does not open. The camera was never asked for: the phone
 * had not answered about its place, the checklist had taken itself down after 25 seconds, and behind it
 * there was nothing. These tests hold the screen to saying something at every moment of that wait.
 */

const world = vi.hoisted(() => ({
  native: false,
  /** What the phone does when asked where it is — replaced by each test. */
  onWatch: (_ok: PositionCallback) => {},
  /** Location requests open at this moment, and how many were open when the camera was asked for. */
  openRequests: 0,
  openWhenCameraStarted: null as number | null,
}))

const JWT = `x.${btoa(JSON.stringify({ sub: 'e1', role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: 'b1', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async () => ({ status: 202, data: {} })),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyToday: async () => ({ status: 204, data: undefined }),
  getMyDeviceStatus: async () => ({
    status: 200,
    data: { bound: true, revoked: false, deviceLabel: null, boundAtUtc: null, activeDeviceCount: 1, autoBindEnabled: true, location: BRANCH, locations: [BRANCH] },
  }),
  getMyProfile: async () => ({
    status: 200, data: { fullName: 'Xədicə', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: 'b1', qrlessCheckIn: false, requireGeofence: true },
  }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
}))
vi.mock('../lib/host', async (original) => ({
  ...(await original<typeof import('../lib/host')>()),
  isNativeApp: () => world.native,
}))
vi.mock('html5-qrcode', () => ({
  Html5QrcodeSupportedFormats: { QR_CODE: 0 },
  Html5Qrcode: class {
    start() {
      world.openWhenCameraStarted ??= world.openRequests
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
const checklist = () => screen.queryByText('Cihaz təsdiqlənir')
const gpsHelp = () => screen.queryByText('GPS siqnal tapmadı')
const fix = (accuracy: number) =>
  ({ coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy }, timestamp: 0 }) as GeolocationPosition

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-03T12:26:00Z'))
  Object.assign(world, { native: false, onWatch: () => {}, openRequests: 0, openWhenCameraStarted: null })
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', '2026-12-03') // the notification question was asked today already
  vi.stubGlobal('fetch', vi.fn(async () => ({ ok: false, json: async () => ({}) })))
  Object.defineProperty(navigator, 'permissions', {
    configurable: true,
    value: { query: async ({ name }: { name: string }) => ({ state: name === 'geolocation' ? 'granted' : 'prompt' }) },
  })
  Object.defineProperty(navigator, 'geolocation', {
    configurable: true,
    value: {
      watchPosition: (ok: PositionCallback) => { world.openRequests++; world.onWatch(ok); return 1 },
      clearWatch: () => { world.openRequests-- },
      getCurrentPosition: () => {},
    },
  })
  // jsdom lays nothing out; the camera only attaches to a reader that has a width.
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(300)
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('a phone that does not say where it is', () => {
  it('never leaves an empty screen: the checklist stays until the GPS help takes its place', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(1)

    for (let at = 1; at <= POSITION_BUDGET_MS / 1000 + 20; at++) {
      expect(checklist() ?? gpsHelp(), `nothing on screen at ${at} s`).toBeTruthy()
      await seconds(1)
    }
    expect(gpsHelp()).toBeTruthy()
    expect(checklist()).toBeNull()
  })

  it('says what to do about it long before it gives up', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(5)
    expect(screen.queryByText('Telefon yerinizi hələ tapmayıb')).toBeNull()

    await seconds(10)
    expect(screen.getByText('Telefon yerinizi hələ tapmayıb')).toBeTruthy()
    expect(screen.getByText(/«Məkan» \(GPS\) açıq olsun/)).toBeTruthy()
  })

  it('ticks the phone itself as soon as the server has answered about it', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(5)

    const row = screen.getByText('Cihaz təsdiqlənir').closest('.rounded-3xl')!
    expect(row.querySelector('.spinner')).toBeNull()
    expect(row.querySelector('.check-pop')).toBeTruthy()
  })

  it('can be asked again meanwhile, and the first attempt giving up does not interrupt the second', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(20)
    fireEvent.click(screen.getByRole('button', { name: 'Yenidən yoxla' }))

    // The first attempt ends at 55 s; the second, begun at 20 s, has until 75.
    await seconds(40)
    expect(gpsHelp()).toBeNull()
    expect(checklist()).toBeTruthy()

    await seconds(17)
    expect(gpsHelp()).toBeTruthy()
  })

  it('goes on to the camera by itself when the position comes late', async () => {
    world.onWatch = (ok) => { setTimeout(() => ok(fix(15)), 40_000) }
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(39)
    expect(checklist()).toBeTruthy()
    expect(world.openWhenCameraStarted).toBeNull()

    await seconds(4)
    expect(world.openWhenCameraStarted).not.toBeNull()
    expect(gpsHelp()).toBeNull()
  })
})

describe('asking for the place and the camera at once', () => {
  // A weak signal, already inside the branch: the scan goes on at once and the phone keeps refining.
  const weakButInside = (ok: PositionCallback) => { setTimeout(() => ok(fix(600)), 300) }

  it('is fine in a browser, and saves the wait after the selfie', async () => {
    world.onWatch = weakButInside
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(3)

    expect(world.openWhenCameraStarted).toBe(1)
  })

  it('never happens in the Android app, whose one answer slot they would fight over', async () => {
    world.native = true
    world.onWatch = weakButInside
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await seconds(3)

    expect(world.openWhenCameraStarted).toBe(0)
  })
})
