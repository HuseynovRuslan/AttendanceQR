// @vitest-environment jsdom
import { act, cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * Opening the scan screen on a weak line, with today's answer already on the phone (audit 03.12.2026, P2-5).
 *
 * Older than ten seconds, that answer was not used: the screen asked the server and waited up to eight seconds for
 * it, unready, to be told what the phone already knew. Now it waits a moment at most, goes on with what the phone
 * knows — saying how old it is — and takes the server's answer when it comes.
 */
const world = vi.hoisted(() => ({ todayAfterMs: 5_000, todayCalls: 0 }))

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
  // The server, on a weak line: «no scan yet today» — eventually.
  getMyToday: async () => {
    world.todayCalls++
    await new Promise((r) => setTimeout(r, world.todayAfterMs))
    return { status: 204, data: undefined }
  },
  getMyDeviceStatus: async () => ({
    status: 200,
    data: { bound: true, revoked: false, deviceLabel: null, boundAtUtc: null, activeDeviceCount: 1, autoBindEnabled: true, location: BRANCH, locations: [BRANCH] },
  }),
  getMyProfile: async () => ({
    status: 200,
    data: {
      fullName: 'Test İşçi', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
      qrlessCheckIn: true, requireGeofence: true, photoRequired: false, lastCheckInUnverified: false,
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

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T08:00:00Z')) // 12:00 in Baku
  Object.assign(world, { todayAfterMs: 5_000, todayCalls: 0 })
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', '2026-12-04')
  // What the server said a minute ago: checked in at 09:05 (Baku), not yet out.
  localStorage.setItem(`attendanceqr.today.${SUB}`, JSON.stringify({
    date: '2026-12-04',
    record: { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: '2026-12-04T05:05:00Z', checkOutAtUtc: null },
    atMs: Date.now() - 60_000,
  }))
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
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('opening the scan screen with today already on the phone', () => {
  it('does not wait out a weak line — it says what the phone knows, and when the server answers, that', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)

    await steps(2_000)
    // The phone's answer, labelled with when it was given — at two seconds, not after the line's five.
    expect(screen.getByText(/hələ çıxış etməmisiniz/).textContent).toMatch(/09:05.*məlumatı/)

    await steps(4_000)
    // The server has spoken: its word replaces the phone's, and the label goes.
    expect(world.todayCalls).toBeGreaterThanOrEqual(1)
    expect(screen.queryByText(/hələ çıxış etməmisiniz/)).toBeNull()
    expect(screen.getByText(/Bu gün hələ giriş etməmisiniz/).textContent).not.toMatch(/məlumatı/)
  })
})
