// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { dismissLeftScan, leftScanFor } from '../lib/leftScan'

/**
 * A scan on a crew phone whose account changes while the scan is on its way (AuthContext.switchProfile writes the new
 * token, and the reload comes a moment later).
 *
 * The scan belongs to the account signed in at the tap. It is sent as that account (asOwner), kept on the phone under
 * that account if the line is down, and its answer — the card, what the phone remembers of the day — goes to that
 * account. The person now holding the phone sees none of it on their screen.
 *
 * Driven through the QR-less branch, as scanPageLeave.component.test.tsx is: the same selfie-and-send flow a decoded
 * poster enters, without a QR camera to fake. Synthetic people.
 */

function jwt(sub: string): string {
  return `x.${btoa(JSON.stringify({ sub, role: 'Employee', exp: 4102444800 }))}.x`
}
const A = 'e1'
const B = 'e2'
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }

const world = vi.hoisted(() => ({
  /** The active session's token — what getToken answers, now. */
  token: '',
  /** Every request the screen made, with whom it asked to be sent as. */
  calls: [] as { path: string; asOwner?: string }[],
  /** Runs while the scan request is on the wire — the account switch. */
  onScan: null as (() => void) | null,
  /** The scan request fails as a dropped line does. */
  drop: false,
  /** Scans kept on the phone (enqueueScan). */
  queued: [] as { employeeId?: string; clientScanId: string }[],
}))

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => world.token,
  apiRequest: vi.fn(async (path: string, options?: { asOwner?: string }) => {
    world.calls.push({ path, asOwner: options?.asOwner })
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.onScan?.()
    if (world.drop) throw new TypeError('Failed to fetch')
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
  enqueueScan: async (item: { employeeId?: string; clientScanId: string }) => { world.queued.push(item) },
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
  const track = { readyState: 'live', stop() { this.readyState = 'ended' } }
  return { getTracks: () => [track], getVideoTracks: () => [track] } as unknown as MediaStream
}

/** The screen up to its «Giriş et» button, then the tap — as A. */
async function tapCheckIn() {
  render(<MemoryRouter><ScanPage /></MemoryRouter>)
  await steps(1500)
  fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
}

/** The switch to B, made while the scan is on the wire. */
function switchToBDuringTheScan() {
  world.onScan = () => {
    world.onScan = null
    world.token = jwt(B)
  }
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T08:00:00Z'))
  Object.assign(world, { token: jwt(A), calls: [], onScan: null, drop: false, queued: [] })
  dismissLeftScan()
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', '2026-12-04')
  // Past the first three check-ins: no «İndi şəkil çəkiləcək» card.
  localStorage.setItem(`attendanceqr.selfieIntro.${A}`, '3')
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
  Object.defineProperty(navigator, 'mediaDevices', { configurable: true, value: { getUserMedia: async () => frontCamera() } })
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(async () => {})
  Object.defineProperty(HTMLVideoElement.prototype, 'videoWidth', {
    configurable: true,
    get() { return (this as { srcObject?: unknown }).srcObject ? 640 : 0 },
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

const scanCalls = () => world.calls.filter((c) => c.path === '/api/attendance/scan')

describe('a check-in answered after the phone switched accounts', () => {
  it('a stale scan screen for A cannot start a scan as B after another tab switches', async () => {
    localStorage.setItem(`attendanceqr.selfieIntro.${B}`, '3')
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    const button = screen.getByRole('button', { name: 'Giriş et' })
    world.token = jwt(B)
    act(() => {
      window.dispatchEvent(new StorageEvent('storage', {
        key: 'attendanceqr.jwt', oldValue: jwt(A), newValue: jwt(B), storageArea: localStorage,
      }))
    })
    fireEvent.click(button)
    await steps(10000)
    expect(scanCalls()).toEqual([])
    expect(world.queued).toEqual([])
  })

  it('control — no switch: sent as A, the card is on this screen', async () => {
    await tapCheckIn()
    await steps(5000)

    expect(scanCalls()).toEqual([{ path: '/api/attendance/scan', asOwner: A }])
    expect(screen.getByText('Giriş qeydə alındı')).toBeTruthy()
    expect(leftScanFor(A)).toBeNull()
  })

  it('sent as A; the card is not put on B’s screen — it waits for A', async () => {
    switchToBDuringTheScan()
    await tapCheckIn()
    await steps(5000)

    expect(scanCalls()).toEqual([{ path: '/api/attendance/scan', asOwner: A }])
    expect(screen.queryByText('Giriş qeydə alındı')).toBeNull()
    expect(leftScanFor(A)?.card?.title).toBe('Giriş qeydə alındı')
    expect(leftScanFor(B)).toBeNull()
  })
})

describe('a check-in that could not be sent, with the account switched meanwhile', () => {
  it('is kept on the phone under A, not B — and its «saved» card waits for A', async () => {
    world.drop = true
    switchToBDuringTheScan()
    await tapCheckIn()
    await steps(5000)

    expect(scanCalls()).toEqual([{ path: '/api/attendance/scan', asOwner: A }])
    expect(world.queued).toHaveLength(1)
    expect(world.queued[0].employeeId).toBe(A)
    expect(leftScanFor(A)?.card).toBeTruthy()
    expect(leftScanFor(B)).toBeNull()
  })
})
