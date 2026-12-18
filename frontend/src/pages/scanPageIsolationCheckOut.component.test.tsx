// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AttendanceRecord } from '../api/attendance'
import { apiRequest, setToken } from '../api/client'
import { enqueueScan } from '../lib/offlineQueue'
import { rememberCompanyFeatures, resetCompanyFeaturesForTests } from '../lib/companyFeatures'
import { dismissLeftScan, leftScanFor } from '../lib/leftScan'
import { knownToday, rememberToday } from '../lib/todayCache'

/**
 * A live check-out — with the exit selfie («çıxış selfisi») — on a crew phone whose account changes while the scan is on
 * its way (AuthContext.switchProfile writes the new token; the reload comes a moment later).
 *
 * The check-out belongs to the account signed in at the tap (A). It is sent as A (asOwner), with A's exit selfie, and
 * its answer closes A's day in what the phone remembers — never the day of B, who holds the phone by the time the
 * answer comes. B's screen shows none of it; the card waits for A.
 *
 * The companion of scanPageIsolation.component.test.tsx (check-in). Driven through the QR-less branch, as
 * scanPageExitSelfie.component.test.tsx is. Synthetic people, records and answers.
 */

function jwt(sub: string): string {
  return `x.${btoa(JSON.stringify({ sub, role: 'Employee', exp: 4102444800 }))}.x`
}
const A = 'synthetic-a'
const B = 'synthetic-b'
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }
const NOW = '2026-12-07T14:05:00.000Z' // 18:05 in Baku
const IN = '2026-12-07T05:00:00.000Z' // 09:00
const OPEN_DAY_A: AttendanceRecord = { recordId: 'rA', attendanceDate: '2026-12-07', locationId: BRANCH.id, checkInAtUtc: IN, checkOutAtUtc: null, status: 'Incomplete' }
const OPEN_DAY_B: AttendanceRecord = { recordId: 'rB', attendanceDate: '2026-12-07', locationId: BRANCH.id, checkInAtUtc: IN, checkOutAtUtc: null, status: 'Incomplete' }

const world = vi.hoisted(() => ({
  /** The active session's token — what getToken answers, now. */
  token: '',
  /** Every request the screen made, with whom it asked to be sent as, and the scan's body. */
  calls: [] as { path: string; asOwner?: string; body?: Record<string, unknown> }[],
  /** Runs while the scan request is on the wire — the account switch. */
  onScan: null as (() => void) | null,
  /** The server has taken the check-out: its /me/today answers the closed day from then on. */
  closed: false,
}))

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => world.token,
  apiRequest: vi.fn(async (path: string, options?: { asOwner?: string; body?: Record<string, unknown> }) => {
    world.calls.push({ path, asOwner: options?.asOwner, body: options?.body })
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.onScan?.()
    world.closed = true
    return {
      status: 200,
      data: { action: 'CheckOut', recordId: 'rA', checkInAtUtc: IN, checkOutAtUtc: NOW, exitPhotoStored: true },
    }
  }),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyToday: async () => ({ status: 200, data: world.closed ? { ...OPEN_DAY_A, checkOutAtUtc: NOW } : OPEN_DAY_A }),
  getMyDeviceStatus: async () => ({
    status: 200,
    data: { bound: true, revoked: false, deviceLabel: null, boundAtUtc: null, activeDeviceCount: 1, autoBindEnabled: true, location: BRANCH, locations: [BRANCH] },
  }),
  getMyProfile: async () => ({
    status: 200,
    data: {
      fullName: 'Sınaq A', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
      qrlessCheckIn: true, requireGeofence: true, photoRequired: true, lastCheckInUnverified: false,
      shiftStart: '09:00', shiftEnd: '18:00', isFlexible: false,
    },
  }),
  reportScanFailure: async () => ({ status: 202, data: undefined }),
}))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
  allScans: async () => [],
  enqueueScan: vi.fn(async () => {}),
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

import { ScanPage } from './ScanPage'

const steps = async (ms: number) => {
  for (let t = 0; t < ms; t += 50) await act(async () => { await vi.advanceTimersByTimeAsync(50) })
}
const fix = { coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy: 15 }, timestamp: 0 } as GeolocationPosition
/** The check-out card (lib/checkOutCard): «Çıxış qeydə alındı» or «Çıxışınız qeydə alındı». */
const CARD_TITLE = /^Çıxış(ınız)? qeydə alındı$/
const scanCalls = () => world.calls.filter((c) => c.path === '/api/attendance/scan')

/** The screen up to its «Çıxış et» button, then the tap — as A. */
async function tapCheckOut(afterTap?: () => void, delay = 0) {
  render(<MemoryRouter><ScanPage /></MemoryRouter>)
  await steps(1500)
  fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
  if (delay) await steps(delay)
  afterTap?.()
  await steps(6000)
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date(NOW))
  Object.assign(world, { token: jwt(A), calls: [], onScan: null, closed: false })
  dismissLeftScan()
  try { window.localStorage.clear() } catch { /* ignore */ }
  resetCompanyFeaturesForTests()
  // The company has the exit selfie on, as the phone last heard for A.
  rememberCompanyFeatures(['exit_face_check'], A)
  // Both people have an open day remembered on this phone.
  rememberToday(A, OPEN_DAY_A)
  rememberToday(B, OPEN_DAY_B)
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', NOW.slice(0, 10))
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
        const track = { readyState: 'live', stop() { this.readyState = 'ended' } }
        return { getTracks: () => [track], getVideoTracks: () => [track] } as unknown as MediaStream
      },
    },
  })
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

describe('a live check-out with the exit selfie', () => {
  it('keeps A’s exit selfie policy if the account changes while the rear camera stops', async () => {
    await tapCheckOut(() => { world.token = jwt(B) })
    expect(scanCalls().map(c => c.asOwner)).toEqual([A])
    expect(scanCalls()[0].body?.photoBase64).toBeTruthy()
  })

  it('never takes an exit selfie just because B’s company enabled it', async () => {
    rememberCompanyFeatures([], A)
    rememberCompanyFeatures(['exit_face_check'], B)
    await tapCheckOut(() => { world.token = jwt(B) })
    expect(scanCalls().map(c => c.asOwner)).toEqual([A])
    expect(scanCalls()[0].body?.photoBase64).toBeUndefined()
    expect(knownToday(B)?.record).toEqual(OPEN_DAY_B)
  })

  it.each([true, false])('switch before sending the selfie, A still saved: %s', async (saved) => {
    // Keep the screen and the real HTTP client on the same storage while the camera is working.
    const real = await vi.importActual<typeof import('../api/client')>('../api/client')
    setToken(jwt(A))
    const sent: { auth: string | null; photo?: string }[] = []
    vi.mocked(enqueueScan).mockClear()
    vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
      if (!url.endsWith('/api/attendance/scan')) return new Response('[]', { status: 200 })
      sent.push({ auth: new Headers(init.headers).get('Authorization'), photo: JSON.parse(String(init.body)).photoBase64 })
      return new Response(JSON.stringify({ action: 'CheckOut', recordId: 'rA', checkInAtUtc: IN, checkOutAtUtc: NOW }))
    }))
    const row = (id: string) => ({ employeeId: id, token: jwt(id), name: id, addedAtMs: 1 })
    localStorage.setItem('attendanceqr.profiles', JSON.stringify([row(A), row(B)]))
    await vi.mocked(apiRequest).withImplementation(real.apiRequest, async () => {
      await tapCheckOut(() => {
        expect(sent).toHaveLength(0)
        if (!saved) localStorage.setItem('attendanceqr.profiles', JSON.stringify([row(B)]))
        world.token = jwt(B)
        setToken(jwt(B))
      }, 150) // Front camera open, before the selfie is sent.
    })

    if (saved) {
      expect(sent).toEqual([{ auth: `Bearer ${jwt(A)}`, photo: expect.stringMatching(/.+/) }])
      expect(enqueueScan).not.toHaveBeenCalled()
    } else {
      expect(sent).toHaveLength(0)
      expect(enqueueScan).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
        employeeId: A, photoBase64: expect.stringMatching(/.+/), clientScanId: expect.any(String),
      }))
    }
    expect(real.getToken()).toBe(jwt(B))
    expect(knownToday(A)?.record?.checkOutAtUtc).toBe(saved ? NOW : null)
    expect(knownToday(B)?.record).toEqual(OPEN_DAY_B)
    expect(leftScanFor(B)).toBeNull()
    expect(screen.queryByText(CARD_TITLE)).toBeNull()
  })

  it('control — no switch: sent as A with the selfie, A’s day closed, the card on this screen', async () => {
    await tapCheckOut()

    expect(scanCalls().map((c) => c.asOwner)).toEqual([A])
    expect(scanCalls()[0].body?.photoBase64).toBeTruthy()
    expect(knownToday(A)?.record?.checkOutAtUtc).toBe(NOW)
    expect(knownToday(B)?.record?.checkOutAtUtc).toBeNull()
    expect(screen.getByText(CARD_TITLE)).toBeTruthy()
    expect(leftScanFor(A)).toBeNull()
  })

  it('answered after a switch to B: sent as A, A’s day closed, B’s day and screen untouched, the card waits for A', async () => {
    world.onScan = () => {
      world.onScan = null
      world.token = jwt(B)
    }
    await tapCheckOut()

    expect(scanCalls().map((c) => c.asOwner)).toEqual([A])
    expect(scanCalls()[0].body?.photoBase64).toBeTruthy()
    // What the phone remembers: A's day is the one the check-out closed. HEAD kept it under whoever was signed in when
    // the answer came (rememberCheckOut(decodeJwt(getToken())…)) — B's day would have been closed, A's left open.
    expect(knownToday(A)?.record?.checkOutAtUtc).toBe(NOW)
    expect(knownToday(B)?.record?.checkOutAtUtc).toBeNull()
    // The card is A's, and waits for A; nothing of it on B's screen.
    expect(leftScanFor(A)?.card).toBeTruthy()
    expect(leftScanFor(B)).toBeNull()
    expect(screen.queryByText(CARD_TITLE)).toBeNull()
  })
})
