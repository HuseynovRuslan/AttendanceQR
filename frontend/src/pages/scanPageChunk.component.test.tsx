// @vitest-environment jsdom
import { act, cleanup, render } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The QR library's file will not load (Faza 1.1, N3). iOS 18 Safari, one morning: four «TypeError: Importing a module
 * script failed» on /scan, every one an UNHANDLED rejection — the screen's warm-up at opening asked for the file and
 * left its failure to nobody. The camera's own start, which also asks, says what became of it: a file that will not
 * load is the reload into a build whose files do, once.
 */
const world = vi.hoisted(() => ({ loads: 0 }))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }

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
    status: 200,
    data: {
      fullName: 'Test İşçi', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
      qrlessCheckIn: false, requireGeofence: true, photoRequired: true, lastCheckInUnverified: false,
    },
  }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
}))
// The file, as Safari reports a module that did not load — every time it is asked for.
vi.mock('../lib/scannerModule', () => ({
  loadScannerModule: async () => {
    world.loads++
    throw new TypeError('Importing a module script failed.')
  },
}))

import { setReloadForTests } from '../lib/chunkLoad'
import { ScanPage } from './ScanPage'

const steps = async (ms: number) => {
  for (let t = 0; t < ms; t += 50) await act(async () => { await vi.advanceTimersByTimeAsync(50) })
}
const fix = { coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy: 15 }, timestamp: 0 } as GeolocationPosition

let reloads = 0
const unhandled: unknown[] = []
const onUnhandled = (reason: unknown) => { unhandled.push(reason) }
// A real turn of the event loop, taken before the timers are faked: Node reports an unhandled rejection only then.
const realImmediate = globalThis.setImmediate

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T08:00:00Z'))
  world.loads = 0
  reloads = 0
  unhandled.length = 0
  setReloadForTests(() => { reloads++ })
  process.on('unhandledRejection', onUnhandled)
  try { window.localStorage.clear() } catch { /* ignore */ }
  sessionStorage.clear()
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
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
  // The QR camera waits for its reader to be laid out on screen; jsdom lays nothing out.
  Object.defineProperty(HTMLElement.prototype, 'clientWidth', {
    configurable: true,
    get() { return (this as HTMLElement).id === 'reader' ? 320 : 0 },
  })
})
afterEach(() => {
  cleanup()
  process.off('unhandledRejection', onUnhandled)
  setReloadForTests(null)
  // Back to jsdom's own: nothing laid out.
  delete (HTMLElement.prototype as { clientWidth?: number }).clientWidth
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('the scan screen, when the QR library will not load', () => {
  it('leaves no unhandled rejection behind, and reloads into a build whose files load — once', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(3000)
    // Let Node report whatever was left unhandled.
    await act(async () => { await new Promise((r) => realImmediate(r)) })

    expect(world.loads).toBeGreaterThanOrEqual(2) // the warm-up at opening, and the camera's own start
    expect(unhandled).toEqual([])
    expect(reloads).toBe(1)
  })
})
