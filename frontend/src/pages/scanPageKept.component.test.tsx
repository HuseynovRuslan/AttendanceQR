// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The scans the server now keeps instead of refusing (independent audit 09.12.2026), as the scan screen says them.
 *
 * A tap inside the five minutes after an arrival (RQ-01) is kept for a person: the arrival stands, the tap is not the exit.
 * An offline scan timed ahead of the server (AUD-13) is kept, never written by itself. Neither is a refusal, neither is
 * queued to be sent again, and neither changes what the phone knows of today.
 *
 * Driven through the QR-less branch: the same flow a decoded poster enters, without a QR camera to fake.
 */
const world = vi.hoisted(() => ({
  today: { status: 204, data: undefined } as { status: number; data: unknown },
  scans: [] as Record<string, unknown>[],
  answers: [] as { status: number; data: unknown }[],
  enqueued: [] as Record<string, unknown>[],
}))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }
const DAY_WORKER = {
  fullName: 'Gündüz İşçisi', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
  qrlessCheckIn: true, requireGeofence: true, photoRequired: false, lastCheckInUnverified: false,
  shiftStart: '09:00', shiftEnd: '18:00', isFlexible: false,
}
const IN = '2026-12-04T05:00:00Z' // 09:00 in Baku
const OPEN = { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: IN, checkOutAtUtc: null }

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async (path: string, options?: { body?: Record<string, unknown> }) => {
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.scans.push(options?.body ?? {})
    return world.answers.shift() ?? { status: 500, data: {} }
  }),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyToday: async () => world.today,
  getMyDeviceStatus: async () => ({
    status: 200,
    data: { bound: true, revoked: false, deviceLabel: null, boundAtUtc: null, activeDeviceCount: 1, autoBindEnabled: true, location: BRANCH, locations: [BRANCH] },
  }),
  getMyProfile: async () => ({ status: 200, data: DAY_WORKER }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
  allScans: async () => [],
  enqueueScan: async (item: Record<string, unknown>) => { world.enqueued.push(item) },
}))
vi.mock('html5-qrcode', () => ({
  Html5QrcodeSupportedFormats: { QR_CODE: 0 },
  Html5Qrcode: class {
    start() { return new Promise(() => {}) }
    async stop() {}
    clear() {}
  },
}))

import { knownToday } from '../lib/todayCache'
import { ScanPage } from './ScanPage'

const steps = async (ms: number) => {
  for (let t = 0; t < ms; t += 50) await act(async () => { await vi.advanceTimersByTimeAsync(50) })
}
const fix = { coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy: 15 }, timestamp: 0 } as GeolocationPosition

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T05:03:00Z')) // 09:03 in Baku
  Object.assign(world, { today: { status: 200, data: OPEN }, scans: [], answers: [], enqueued: [] })
  try { window.localStorage.clear() } catch { /* ignore */ }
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
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

async function tapCheckOut() {
  render(<MemoryRouter><ScanPage /></MemoryRouter>)
  await steps(1500)
  fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
  await steps(3000)
}

describe('a tap the server kept', () => {
  it('inside the five minutes after the arrival: «Giriş artıq qeydə alınıb», said as kept, and today stays open', async () => {
    world.answers = [{
      status: 409,
      data: {
        error: 'TooSoonToCheckOut', minutes: 5, kept: true, keptScanId: 'k1', keptReason: 'TooSoonAfterArrival',
        scanAtUtc: '2026-12-04T05:03:00Z',
      },
    }]
    await tapCheckOut()

    expect(world.scans).toHaveLength(1)
    expect(screen.getByText('Giriş artıq qeydə alınıb')).toBeTruthy()
    expect(screen.getByText('Çıxış üçün 5 dəqiqədən sonra skan edin.')).toBeTruthy()
    expect(screen.getByText(/Bu skan \(saat 09:03\) ayrıca saxlanıldı/)).toBeTruthy()
    // Not a refusal, nothing to send again, and the day the phone knows is still open at 09:00.
    expect(screen.queryByText(/qəbul edilmədi/i)).toBeNull()
    expect(screen.queryByRole('button', { name: 'Yenidən cəhd et' })).toBeNull()
    expect(world.enqueued).toEqual([])
    expect(knownToday(SUB)?.record).toMatchObject({ recordId: 'r1', checkInAtUtc: IN, checkOutAtUtc: null })
  })

  it('timed ahead of the server: «Telefonun saatı səhvdir», asked to set the clock — kept, not lost or refused', async () => {
    world.answers = [{
      status: 409,
      data: { error: 'OfflineTooOld', kept: true, keptScanId: 'k2', keptReason: 'ClockAhead', scanAtUtc: '2026-12-04T05:03:00Z' },
    }]
    await tapCheckOut()

    expect(screen.getByText('Telefonun saatı səhvdir')).toBeTruthy()
    expect(screen.getByText('Skanınız saxlanıldı — rəhbəriniz yoxlayıb qeyd edəcək.')).toBeTruthy()
    expect(screen.getByText(/Telefonun tarix və saatını düzəldin/)).toBeTruthy()
    expect(screen.queryByText(/qəbul edilmədi/i)).toBeNull()
    expect(world.enqueued).toEqual([])
    expect(knownToday(SUB)?.record).toMatchObject({ recordId: 'r1', checkOutAtUtc: null })
  })

  it('the control: a TooSoonToCheckOut with nothing kept is still the plain card, with no word of a kept scan', async () => {
    world.answers = [{ status: 409, data: { error: 'TooSoonToCheckOut', minutes: 5 } }]
    await tapCheckOut()

    expect(screen.getByText('Giriş artıq qeydə alınıb')).toBeTruthy()
    expect(screen.getByText('İndi bir şey etmək lazım deyil.')).toBeTruthy()
    expect(screen.queryByText(/ayrıca saxlanıldı/)).toBeNull()
    expect(world.enqueued).toEqual([])
  })
})
