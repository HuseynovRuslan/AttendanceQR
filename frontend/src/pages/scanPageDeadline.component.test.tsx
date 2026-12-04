// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The scan's 20 s deadline on an Android WebView older than Chrome 103 (audit P2-g).
 *
 * There `AbortSignal.timeout` does not exist, and apiRequest used to send the scan with no deadline at all: on a
 * connection that opens and then says nothing the screen stood on «Yoxlanılır…» for good, and the tap never reached
 * the offline queue — the one place that would have kept it. The real apiRequest here, on an engine without
 * AbortSignal.timeout or AbortSignal.any, against a line that never answers the scan.
 *
 * Driven through the QR-less branch, the same flow a decoded poster enters.
 */
const world = vi.hoisted(() => ({
  enqueued: [] as Record<string, unknown>[],
  scans: [] as Record<string, unknown>[],
}))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }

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
      qrlessCheckIn: true, requireGeofence: true, photoRequired: false, lastCheckInUnverified: false,
    },
  }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
  allScans: async () => [],
  enqueueScan: async (item: Record<string, unknown>) => { world.enqueued.push(item) },
  settleScan: async () => {},
}))
vi.mock('../lib/feedback', () => ({
  successFeedback: () => {},
  errorFeedback: () => {},
  savedFeedback: () => {},
  primeFeedbackOnGesture: () => {},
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
const realTimeout = Object.getOwnPropertyDescriptor(AbortSignal, 'timeout')
const realAny = Object.getOwnPropertyDescriptor(AbortSignal, 'any')

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T08:00:00Z'))
  Object.assign(world, { enqueued: [], scans: [] })
  // An engine from before Chrome 103: no AbortSignal.timeout, no AbortSignal.any.
  delete (AbortSignal as { timeout?: unknown }).timeout
  delete (AbortSignal as { any?: unknown }).any
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.jwt', JWT)
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', '2026-12-04')
  vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
    if (String(url).endsWith('/api/attendance/scan')) {
      world.scans.push(JSON.parse(String(init?.body)))
      // The connection opens and then says nothing: only the request's own signal ever ends it.
      return new Promise((_, reject) => {
        init?.signal?.addEventListener('abort', () => reject(init.signal?.reason ?? new DOMException('aborted', 'AbortError')))
      })
    }
    return Promise.resolve({ ok: false, status: 503, text: async () => '', json: async () => ({}) })
  }))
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
  if (realTimeout) Object.defineProperty(AbortSignal, 'timeout', realTimeout)
  if (realAny) Object.defineProperty(AbortSignal, 'any', realAny)
})

describe('a scan whose request never answers, on an engine without AbortSignal.timeout', () => {
  it('is kept on the phone at the deadline, under the id it was sent with — not «Yoxlanılır…» for good', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(2000)

    // Sent, and waiting on a line that says nothing.
    expect(world.scans).toHaveLength(1)
    expect(screen.queryAllByText('Yoxlanılır…').length).toBeGreaterThan(0)
    expect(world.enqueued).toHaveLength(0)

    // Past the scan's 20 s deadline.
    await steps(19_000)

    expect(screen.queryAllByText('Yoxlanılır…')).toHaveLength(0)
    const card = screen.getByText('Giriş telefonda saxlanıldı').closest('div.rounded-3xl') as HTMLElement
    expect(card.textContent).toContain('⏳')
    expect(card.className).not.toMatch(/emerald/)
    expect(world.enqueued).toEqual([expect.objectContaining({ clientScanId: world.scans[0].clientScanId })])
  })
})
