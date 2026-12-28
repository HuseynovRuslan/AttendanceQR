// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * «Çıxış selfisi» on the scan screen — the exit face check, a company's own switch (exit_face_check).
 *
 * Where the company has it on, a check-out takes its own selfie the short way: no intro card, no face pre-check, no
 * retake. The camera never decides whether the check-out happens: no camera, a refusal, no signal — the check-out goes
 * (or is kept on the phone) with the reason in place of the photo, and the card says so without calling it a failure.
 * Switched off, exempt, or a double tap the server will not take as a check-out: nothing changes from before.
 *
 * Driven through the QR-less branch: the same flow a decoded poster enters, without a QR camera to fake.
 */
const world = vi.hoisted(() => ({
  today: { status: 204, data: undefined } as { status: number; data: unknown },
  scans: [] as Record<string, unknown>[],
  paths: [] as string[],
  answers: [] as { status: number; data: unknown }[],
  cameraAsks: 0,
  camera: 'none' as 'none' | 'working',
  profile: {} as Record<string, unknown>,
  line: 'up' as 'up' | 'down',
  enqueued: [] as Record<string, unknown>[],
  answerMs: 0,
  sentAt: [] as number[],
}))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }
const DAY_WORKER = {
  fullName: 'Gündüz İşçisi', email: null, role: 'Employee', position: null, locationName: 'Filial A', locationId: BRANCH.id,
  qrlessCheckIn: true, requireGeofence: true, photoRequired: true, lastCheckInUnverified: true,
  shiftStart: '09:00', shiftEnd: '18:00', isFlexible: false,
}
const NOW = '2026-12-07T14:05:00.000Z'   // 18:05 in Baku
const IN = '2026-12-07T05:00:00.000Z'    // 09:00
const OPEN_DAY = { recordId: 'r1', attendanceDate: '2026-12-07', checkInAtUtc: IN, checkOutAtUtc: null }
const checkedOut = (exitPhotoStored: boolean | null) => ({
  status: 200,
  data: { action: 'CheckOut', recordId: 'r1', checkInAtUtc: IN, checkOutAtUtc: NOW, exitPhotoStored },
})

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async (path: string, options?: { body?: Record<string, unknown> }) => {
    if (world.line === 'down') throw new TypeError('Failed to fetch')
    world.paths.push(path)
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.scans.push(options?.body ?? {})
    world.sentAt.push(Date.now())
    // A server that takes its time to answer — so a time stamped at the answer could not pass for the tap's.
    if (world.answerMs > 0) await new Promise((done) => setTimeout(done, world.answerMs))
    return world.answers.shift() ?? checkedOut(null)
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
  scansFor: async () => [],
  allScans: async () => [],
  enqueueScan: async (item: Record<string, unknown>) => { world.enqueued.push(item) },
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

import { rememberCompanyFeatures, resetCompanyFeaturesForTests } from '../lib/companyFeatures'
import { ScanPage } from './ScanPage'

const steps = async (ms: number) => {
  for (let t = 0; t < ms; t += 50) await act(async () => { await vi.advanceTimersByTimeAsync(50) })
}
const fix = { coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy: 15 }, timestamp: 0 } as GeolocationPosition

/** The company has the exit face check on, as the phone last heard from the server. */
const switchedOn = () => rememberCompanyFeatures(['exit_face_check'], SUB)

async function checkOut() {
  render(<MemoryRouter><ScanPage /></MemoryRouter>)
  await steps(1500)
  fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
  await steps(5000)
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date(NOW))
  Object.assign(world, {
    today: { status: 200, data: OPEN_DAY }, scans: [], paths: [], answers: [], cameraAsks: 0, camera: 'none',
    profile: DAY_WORKER, line: 'up', enqueued: [], answerMs: 0, sentAt: [],
  })
  try { window.localStorage.clear() } catch { /* ignore */ }
  resetCompanyFeaturesForTests()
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
  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: {
      getUserMedia: async () => {
        world.cameraAsks++
        if (world.camera === 'none') throw new DOMException('no camera here', 'NotFoundError')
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

describe('the company has the exit face check on', () => {
  it('says so before the scan, then takes the exit selfie the short way and shows back the one the server kept', async () => {
    switchedOn()
    world.camera = 'working'
    world.answers = [checkedOut(true)]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    expect(screen.getByText('Çıxışda şəkil çəkilir')).toBeTruthy()
    // The branch with no poster says it on its own card too — the camera never opens unannounced.
    expect(screen.getByText(/Çıxış selfi və GPS ilə qeydə alınır\./)).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(5000)

    expect(world.cameraAsks).toBeGreaterThan(0)
    expect(world.scans).toHaveLength(1)
    expect(String(world.scans[0]!.photoBase64)).toMatch(/^data:image\/jpeg/)
    expect(world.scans[0]).not.toHaveProperty('photoMissingReason')
    // The short way: no intro card, and no paid face pre-check even for somebody whose last arrival had no face.
    expect(screen.queryByRole('button', { name: /Hazıram/ })).toBeNull()
    expect(world.paths.filter((p) => p.includes('face'))).toEqual([])
    expect(screen.getByText('Çıxış qeydə alındı')).toBeTruthy()
    expect(screen.getByAltText('Çıxış şəkli')).toBeTruthy()
  })

  it('no camera on this phone: the check-out goes at once with the reason, and the card says it plainly — not as a failure', async () => {
    switchedOn()
    world.answers = [checkedOut(false)]
    await checkOut()

    expect(world.scans).toHaveLength(1)
    expect(world.scans[0]).not.toHaveProperty('photoBase64')
    expect(world.scans[0]).toMatchObject({ photoMissingReason: 'notfound' })
    expect(screen.getByText('Çıxış qeydə alındı')).toBeTruthy()
    expect(screen.getByText(/Çıxış şəkli alınmadı — çıxışınız yenə də qeydə alındı\./)).toBeTruthy()
    expect(screen.queryByAltText('Çıxış şəkli')).toBeNull()
  })

  it('a refused camera says «denied» — the manager reads why, never a blank', async () => {
    switchedOn()
    Object.defineProperty(navigator, 'mediaDevices', {
      configurable: true,
      value: { getUserMedia: async () => { world.cameraAsks++; throw new DOMException('no', 'NotAllowedError') } },
    })
    world.answers = [checkedOut(false)]
    await checkOut()

    expect(world.scans[0]).toMatchObject({ photoMissingReason: 'denied' })
    expect(screen.getByText('Çıxış qeydə alındı')).toBeTruthy()
  })

  it('no signal: the exit is kept on the phone with its selfie — or with the reason, to be sent with it later', async () => {
    switchedOn()
    world.line = 'down'
    await checkOut()

    expect(world.enqueued).toHaveLength(1)
    expect(world.enqueued[0]).not.toHaveProperty('photoBase64', expect.anything())
    expect(world.enqueued[0]).toMatchObject({ photoMissingReason: 'notfound' })
    expect(screen.getByText('Çıxış telefonda saxlanıldı')).toBeTruthy()
  })

  it('no signal, a working camera: the exit selfie is kept with the scan, and no reason beside it', async () => {
    switchedOn()
    world.camera = 'working'
    world.line = 'down'
    await checkOut()

    expect(world.enqueued).toHaveLength(1)
    expect(String(world.enqueued[0]!.photoBase64)).toMatch(/^data:image\/jpeg/)
    expect(world.enqueued[0]).not.toHaveProperty('photoMissingReason')
    expect(screen.getByAltText('Çıxış şəkli')).toBeTruthy()
  })

  it('«busy» (503 — nothing of it written): the exit is kept with the same id, the time of the tap and the same selfie', async () => {
    // Mərhələ 3 (28.12.2026): a check-out whose database connection went with nothing of it written is answered 503
    // «ScanBusy». The phone keeps that very tap: the id the server de-duplicates on, the time it was made — not the time
    // the answer came, three seconds later — and the one selfie taken for it, not a second one.
    switchedOn()
    world.camera = 'working'
    world.answers = [{ status: 503, data: { error: 'ScanBusy' } }]
    world.answerMs = 3000
    let shots = 0
    vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((done: BlobCallback) => {
      shots++
      done(new Blob([`jpeg-${shots}`], { type: 'image/jpeg' }))
    })
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    const pressedAt = Date.now()
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(9000)

    expect(world.scans).toHaveLength(1)
    expect(world.enqueued).toHaveLength(1)
    const sent = world.scans[0]!
    const kept = world.enqueued[0]!
    expect(kept.clientScanId).toBe(sent.clientScanId)
    // The time kept is the tap's, fixed before the scan went out — not the answer's, three seconds after it. (Live, the
    // scan carries no time: the server's clock is its time. Sent again from the queue, this is the time it is given.)
    const tappedAt = Date.parse(String(kept.clientTimestampUtc))
    expect(tappedAt).toBeGreaterThanOrEqual(pressedAt)
    expect(tappedAt).toBeLessThanOrEqual(world.sentAt[0]!)
    expect(String(kept.photoBase64)).toMatch(/^data:image\/jpeg/)
    expect(kept.photoBase64).toBe(sent.photoBase64)
    expect(shots).toBe(1)
    expect(kept).not.toHaveProperty('photoMissingReason')
    expect(screen.getByText('Çıxış telefonda saxlanıldı')).toBeTruthy()
  })

  it('the server did not ask for it (switched off since): the photo taken is not shown back as kept', async () => {
    switchedOn()
    world.camera = 'working'
    world.answers = [checkedOut(null)]
    await checkOut()

    expect(screen.getByText('Çıxış qeydə alındı')).toBeTruthy()
    expect(screen.queryByAltText('Çıxış şəkli')).toBeNull()
    expect(screen.queryByText(/Çıxış şəkli alınmadı/)).toBeNull()
  })

  it('somebody exempt from photos is not photographed at the exit either', async () => {
    switchedOn()
    world.camera = 'working'
    world.profile = { ...DAY_WORKER, photoRequired: false }
    await checkOut()

    expect(world.cameraAsks).toBe(0)
    expect(world.scans[0]).not.toHaveProperty('photoBase64')
    expect(world.scans[0]).not.toHaveProperty('photoMissingReason')
    expect(screen.queryByText('Çıxışda şəkil çəkilir')).toBeNull()
  })

  it('a second tap within five minutes of arriving takes no selfie: the server records no check-out there', async () => {
    switchedOn()
    world.camera = 'working'
    world.today = { status: 200, data: { ...OPEN_DAY, checkInAtUtc: '2026-12-07T14:03:00.000Z' } }
    world.answers = [{ status: 409, data: { error: 'TooSoonToCheckOut', minutes: 5 } }]
    await checkOut()

    expect(world.cameraAsks).toBe(0)
    expect(world.scans[0]).not.toHaveProperty('photoBase64')
    expect(world.scans[0]).not.toHaveProperty('photoMissingReason')
  })
})

describe('the company does not have it (the control)', () => {
  it('a check-out is exactly what it was: no camera, no photo, no reason, no words about one', async () => {
    world.camera = 'working'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    expect(screen.queryByText('Çıxışda şəkil çəkilir')).toBeNull()
    expect(screen.getByText(/Çıxış GPS ilə qeydə alınır\./)).toBeTruthy()
    expect(screen.queryByText(/selfi və GPS/)).toBeNull()

    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(5000)

    expect(world.cameraAsks).toBe(0)
    expect(world.scans).toHaveLength(1)
    expect(world.scans[0]).not.toHaveProperty('photoBase64')
    expect(world.scans[0]).not.toHaveProperty('photoMissingReason')
    expect(screen.getByText('Çıxış qeydə alındı')).toBeTruthy()
    expect(screen.queryByAltText('Çıxış şəkli')).toBeNull()
  })
})
