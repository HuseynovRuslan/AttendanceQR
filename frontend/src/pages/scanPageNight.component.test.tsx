// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * Last night's shift on the scan screen (Faza 1.1, SF-2 and N2).
 *
 * The scan screen took its day from /me/today, which returns only the company-TODAY row: last night's still-open row
 * was invisible. A night worker checking out in the morning was read as arriving — the selfie, and its intro card, for
 * a check-out (48 of them on 05.12, 00:00–09:00). And the queue was read against today alone: a 02:00 exit kept on the
 * phone said «Giriş: 02:00 (📴 telefonda) — hələ çıxış etməmisiniz», while Home called the night finished.
 *
 * Driven through the QR-less branch: the same flow a decoded poster enters, without a QR camera to fake.
 */
const world = vi.hoisted(() => ({
  queued: [] as unknown[],
  today: { status: 204, data: undefined } as { status: number; data: unknown },
  scans: [] as Record<string, unknown>[],
  /** What the server answers to each scan, in order; after that, a check-out. */
  answers: [] as { status: number; data: unknown }[],
  /** Front-camera requests — a check-out makes none. */
  cameraAsks: 0,
  profile: {} as Record<string, unknown>,
}))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }
const NIGHT_WORKER = {
  fullName: 'Gecə İşçisi', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
  qrlessCheckIn: true, requireGeofence: true, photoRequired: true, lastCheckInUnverified: false,
  shiftStart: '20:00', shiftEnd: '06:00', isFlexible: false,
}
const NIGHT_IN = '2026-12-04T16:00:00.000Z' // 20:00 on the 4th in Baku

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async (path: string, options?: { body?: Record<string, unknown> }) => {
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.scans.push(options?.body ?? {})
    return world.answers.shift()
      ?? { status: 200, data: { action: 'CheckOut', recordId: 'r1', checkInAtUtc: NIGHT_IN, checkOutAtUtc: '2026-12-05T02:10:00Z' } }
  }),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyToday: async () => world.today,
  getMyDeviceStatus: async () => ({
    status: 200,
    data: { bound: true, revoked: false, deviceLabel: null, boundAtUtc: null, activeDeviceCount: 1, autoBindEnabled: true, location: BRANCH, locations: [BRANCH] },
  }),
  getMyProfile: async () => ({ status: 200, data: world.profile }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => world.queued,
  allScans: async () => world.queued,
  enqueueScan: async () => {},
  settleScan: async () => {},
}))
vi.mock('html5-qrcode', () => ({
  Html5QrcodeSupportedFormats: { QR_CODE: 0 },
  Html5Qrcode: class {
    start() { return new Promise(() => {}) }
    async stop() {}
    clear() {}
  },
}))

import { rememberRecords, rememberShift } from '../lib/todayCache'
import { ScanPage } from './ScanPage'

const steps = async (ms: number) => {
  for (let t = 0; t < ms; t += 50) await act(async () => { await vi.advanceTimersByTimeAsync(50) })
}
const fix = { coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy: 15 }, timestamp: 0 } as GeolocationPosition

/** What Home kept the last time it was open with a signal: the hours, and last night's open row. */
function keptByHome(profile = NIGHT_WORKER, checkIn = NIGHT_IN) {
  rememberShift(SUB, profile)
  rememberRecords(SUB, [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: checkIn, checkOutAtUtc: null } as never], 'all')
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T22:10:00Z')) // 02:10 on the 5th in Baku
  Object.assign(world, { queued: [], today: { status: 204, data: undefined }, scans: [], answers: [], cameraAsks: 0, profile: NIGHT_WORKER })
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.device', 'd1')
  // The notification gate's once-a-day mark (lib/push keys it by the UTC date).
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
  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: { getUserMedia: async () => { world.cameraAsks++; throw new DOMException('no camera here', 'NotFoundError') } },
  })
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('a night exit kept on the phone (SF-2)', () => {
  it('reads as last night finished on the phone — the same as Home — not as a 02:00 arrival', async () => {
    keptByHome()
    world.queued = [{
      clientScanId: 'x1', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: '2026-12-04T22:00:00.000Z', queuedAtMs: Date.parse('2026-12-04T22:00:00.000Z'), employeeId: SUB,
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText('Çıxış telefonda saxlanılıb')).toBeTruthy()
    expect(screen.queryByText(/hələ çıxış etməmisiniz/)).toBeNull()
    expect(screen.queryByRole('button', { name: 'Çıxış et' })).toBeNull()
  })
})

describe('last night still open, and a server that does not say so (SF-2, N2)', () => {
  it('is said as last night\'s shift, and its check-out takes no selfie', async () => {
    keptByHome()
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText(/🌙 Gecə növbəsi · Giriş:/).textContent).toMatch(/20:00 \(dünən\).*hələ çıxış etməmisiniz/)
    expect(screen.queryByText('Girişdə şəkil çəkilir')).toBeNull()
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(3000)

    expect(world.scans).toHaveLength(1)
    expect(world.scans[0]).not.toHaveProperty('photoBase64')
    expect(world.cameraAsks).toBe(0)
    expect(screen.queryByRole('button', { name: /Hazıram/ })).toBeNull()
  })

  it('a day worker with the same open row gets no night: their scan is an arrival, with its selfie — the control', async () => {
    const dayWorker = { ...NIGHT_WORKER, shiftStart: '09:00', shiftEnd: '18:00' }
    world.profile = dayWorker
    keptByHome(dayWorker)
    world.answers = [{ status: 200, data: { action: 'CheckIn', recordId: 'r2', checkInAtUtc: '2026-12-04T22:10:00Z' } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText(/Bu gün hələ giriş etməmisiniz/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(3000)

    expect(world.cameraAsks).toBeGreaterThan(0)
  })
})
