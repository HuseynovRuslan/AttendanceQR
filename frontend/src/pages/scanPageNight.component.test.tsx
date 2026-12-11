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
  /** What /me/today answers — 'offline' throws, as a request with no line does. */
  today: { status: 204, data: undefined } as { status: number; data: unknown } | 'offline',
  scans: [] as Record<string, unknown>[],
  /** What the server answers to each scan, in order; after that, a check-out. */
  answers: [] as { status: number; data: unknown }[],
  /** Front-camera requests — a check-out makes none. */
  cameraAsks: 0,
  /** Whether a front camera opens and shows a picture, or there is none on this phone. */
  camera: 'none' as 'none' | 'working',
  profile: {} as Record<string, unknown>,
  /** 'down': every request to the server throws, as with no signal. */
  line: 'up' as 'up' | 'down',
  /** What the phone saved instead of sending. */
  enqueued: [] as Record<string, unknown>[],
  /** What the drain settled, with its verdict. */
  settled: [] as Record<string, unknown>[],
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
    if (world.line === 'down') throw new TypeError('Failed to fetch')
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.scans.push(options?.body ?? {})
    return world.answers.shift()
      ?? { status: 200, data: { action: 'CheckOut', recordId: 'r1', checkInAtUtc: NIGHT_IN, checkOutAtUtc: '2026-12-05T02:10:00Z' } }
  }),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyToday: async () => {
    if (world.today === 'offline') throw new TypeError('Failed to fetch')
    return world.today
  },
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
  enqueueScan: async (item: Record<string, unknown>) => { world.enqueued.push(item) },
  settleScan: async (item: Record<string, unknown>, outcome: Record<string, unknown>) => { world.settled.push({ ...item, ...outcome }) },
}))
vi.mock('html5-qrcode', () => ({
  Html5QrcodeSupportedFormats: { QR_CODE: 0 },
  Html5Qrcode: class {
    start() { return new Promise(() => {}) }
    async stop() {}
    clear() {}
  },
}))

import { rememberRecords, rememberShift, rememberToday } from '../lib/todayCache'
import { dismissLeftScan, leftScanFor } from '../lib/leftScan'
import { syncOfflineScans } from '../lib/offlineSync'
import { ScanPage } from './ScanPage'

const steps = async (ms: number) => {
  for (let t = 0; t < ms; t += 50) await act(async () => { await vi.advanceTimersByTimeAsync(50) })
}
const fix = { coords: { latitude: BRANCH.latitude, longitude: BRANCH.longitude, accuracy: 15 }, timestamp: 0 } as GeolocationPosition

/** What Home kept the last time it was open with a signal: the hours, and last night's open row. */
function keptByHome(
  profile: { shiftStart?: string | null; shiftEnd?: string | null; isFlexible?: boolean } = NIGHT_WORKER,
  checkIn = NIGHT_IN,
) {
  rememberShift(SUB, profile)
  rememberRecords(SUB, [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: checkIn, checkOutAtUtc: null } as never], 'all')
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T22:10:00Z')) // 02:10 on the 5th in Baku
  Object.assign(world, {
    queued: [], today: { status: 204, data: undefined }, scans: [], answers: [], cameraAsks: 0, camera: 'none',
    profile: NIGHT_WORKER, line: 'up', enqueued: [], settled: [],
  })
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
    value: {
      getUserMedia: async () => {
        world.cameraAsks++
        if (world.camera === 'none') throw new DOMException('no camera here', 'NotFoundError')
        const track = { readyState: 'live', stop() { this.readyState = 'ended' } }
        return { getTracks: () => [track], getVideoTracks: () => [track] } as unknown as MediaStream
      },
    },
  })
  // A front camera that shows a picture, when there is one, and a canvas that encodes it.
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(async () => {})
  Object.defineProperty(HTMLVideoElement.prototype, 'videoWidth', {
    configurable: true,
    get() { return (this as { srcObject?: unknown }).srcObject ? 640 : 0 },
  })
  Object.defineProperty(HTMLVideoElement.prototype, 'videoHeight', { configurable: true, get: () => 480 })
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockImplementation(() => ({ drawImage: () => {} }) as unknown as CanvasRenderingContext2D)
  vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((done: BlobCallback) => done(new Blob(['jpeg'], { type: 'image/jpeg' })))
  // Past the first three check-ins: no «İndi şəkil çəkiləcək» card.
  localStorage.setItem(`attendanceqr.selfieIntro.${SUB}`, '3')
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

describe('a night the phone kept, and what the server says about now (SF-2, N2; review SHOULD-FIX A)', () => {
  it('no answer at all — no signal, nothing remembered of today: the kept night is the best word, and its check-out takes no selfie', async () => {
    keptByHome()
    world.today = 'offline'
    world.line = 'down'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText(/🌙 Gecə növbəsi · Giriş:/).textContent).toMatch(/20:00 \(dünən\).*hələ çıxış etməmisiniz/)
    expect(screen.queryByText('Girişdə şəkil çəkilir')).toBeNull()
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(3000)

    expect(world.enqueued).toHaveLength(1)
    expect(world.enqueued[0]!.photoBase64).toBeUndefined()
    expect(world.cameraAsks).toBe(0)
    expect(screen.queryByRole('button', { name: /Hazıram/ })).toBeNull()
  })

  it('the server answered «nothing today»: a night kept on the phone is not read into now — the scan is an arrival, with its selfie', async () => {
    // «Elastik», in at 18:00; the 02:00 exit was saved offline and the background drain has since sent it, which the
    // rows kept on the phone never heard of. At 09:00 the server answers 204: no row today, and no night to carry.
    vi.setSystemTime(new Date('2026-12-05T05:00:00Z')) // 09:00
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    const flexible = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
    world.profile = flexible
    keptByHome(flexible, '2026-12-04T14:00:00.000Z')
    world.answers = [{ status: 200, data: { action: 'CheckIn', recordId: 'r2', checkInAtUtc: '2026-12-05T05:00:00Z' } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText(/Gecə növbəsi/)).toBeNull()
    expect(screen.getByText(/Bu gün hələ giriş etməmisiniz/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(3000)

    expect(world.cameraAsks).toBeGreaterThan(0)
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

describe("last night's arrival still on the phone after midnight (SF-3)", () => {
  it('is last night\'s shift, still on the phone — not «Bu gün hələ giriş etməmisiniz» with a selfie to come', async () => {
    vi.setSystemTime(new Date('2026-12-04T22:30:00Z')) // 02:30 on the 5th
    const arrival = '2026-12-04T18:00:00.000Z' // 22:00 on the 4th
    world.profile = { ...NIGHT_WORKER, shiftStart: '22:00', shiftEnd: '06:00' }
    world.queued = [{
      clientScanId: 'a1', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: arrival, queuedAtMs: Date.parse(arrival), employeeId: SUB,
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText(/🌙 Gecə növbəsi · Giriş:/).textContent).toMatch(/22:00 \(dünən\) \(📴 telefonda, göndərilməyi gözləyir\)/)
    expect(screen.queryByText(/Bu gün hələ giriş etməmisiniz/)).toBeNull()
    expect(screen.queryByText('Girişdə şəkil çəkilir')).toBeNull()
    expect(screen.getByRole('button', { name: 'Çıxış et' })).toBeTruthy()
  })
})

describe('/me/today carries last night over (N2)', () => {
  const CARRIED = { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null, carriedOver: true }
  const COVER = { ...NIGHT_WORKER, shiftStart: '09:00', shiftEnd: '18:00' }

  it('a night covered on a day worker\'s profile: said as last night\'s shift, and its check-out takes no selfie', async () => {
    // Nothing kept on the phone, and the person's own hours are a day shift: only the server's word says «night».
    world.profile = COVER
    world.today = { status: 200, data: CARRIED }
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText(/🌙 Gecə növbəsi · Giriş:/).textContent).toMatch(/20:00 \(dünən\).*hələ çıxış etməmisiniz/)
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(3000)

    expect(world.scans).toHaveLength(1)
    expect(world.scans[0]).not.toHaveProperty('photoBase64')
    expect(world.cameraAsks).toBe(0)
  })

  it('kept on the phone since 05:00 and read after noon with no signal: no longer a check-out — the arrival gets its selfie', async () => {
    vi.setSystemTime(new Date('2026-12-05T01:00:00Z')) // 05:00: the server carried the night over, and the phone kept it
    rememberShift(SUB, COVER)
    rememberToday(SUB, CARRIED as never)
    rememberRecords(SUB, [CARRIED as never], 'merge')
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z')) // 13:00
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    world.profile = COVER
    world.today = 'offline'
    world.answers = [{ status: 200, data: { action: 'CheckIn', recordId: 'r2', checkInAtUtc: '2026-12-05T09:00:00Z' } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText(/Gecə növbəsi/)).toBeNull()
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(3000)

    expect(world.cameraAsks).toBeGreaterThan(0)
  })

  it('«Elastik», fourteen hours in: the server still asks — «new» makes it an arrival, and the arrival gets its selfie', async () => {
    vi.setSystemTime(new Date('2026-12-05T04:00:00Z')) // 08:00, in since 18:00
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    const flexIn = '2026-12-04T14:00:00.000Z'
    world.camera = 'working'
    world.profile = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
    world.today = { status: 200, data: { ...CARRIED, checkInAtUtc: flexIn } }
    world.answers = [
      { status: 409, data: { error: 'ConfirmLongSession', checkInAtUtc: flexIn, hours: 14, sameDay: false } },
      { status: 200, data: { action: 'CheckIn', recordId: 'r2', checkInAtUtc: '2026-12-05T04:00:00Z' } },
    ]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(1000)
    expect(world.cameraAsks).toBe(0)
    fireEvent.click(screen.getByRole('button', { name: 'Xeyr, çıxışı unutmuşam — indi gəlmişəm' }))
    await steps(5000)

    expect(world.scans).toHaveLength(2)
    expect(world.scans[0]).not.toHaveProperty('photoBase64')
    expect(world.scans[1]).toMatchObject({ clientScanId: world.scans[0]!.clientScanId, longSession: 'new' })
    expect(String(world.scans[1]!.photoBase64)).toMatch(/^data:image\/jpeg/)
    expect(screen.getByText('Giriş qeydə alındı')).toBeTruthy()
  })

  it('«close» stays a check-out with no selfie — the control', async () => {
    vi.setSystemTime(new Date('2026-12-05T04:00:00Z'))
    const flexIn = '2026-12-04T14:00:00.000Z'
    world.camera = 'working'
    world.profile = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
    world.today = { status: 200, data: { ...CARRIED, checkInAtUtc: flexIn } }
    world.answers = [{ status: 409, data: { error: 'ConfirmLongSession', checkInAtUtc: flexIn, hours: 14, sameDay: false } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(1000)
    fireEvent.click(screen.getByRole('button', { name: 'Bəli, işi indi bitirirəm' }))
    await steps(3000)

    expect(world.scans).toHaveLength(2)
    expect(world.scans[1]).toMatchObject({ longSession: 'close' })
    expect(world.scans[1]).not.toHaveProperty('photoBase64')
    expect(world.cameraAsks).toBe(0)
  })
})

describe('an exit still on the phone does not end the next arrival (review BLOCKER)', () => {
  const queuedAt = (iso: string) => ({
    clientScanId: `q-${iso}`, qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
    clientTimestampUtc: iso, queuedAtMs: Date.parse(iso), employeeId: SUB,
  })
  const at = (iso: string) => {
    vi.setSystemTime(new Date(iso))
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
  }

  it("21:00, the 02:00 exit still waiting, no signal: tonight's arrival can be made — the checks run, a selfie is taken", async () => {
    at('2026-12-05T17:00:00Z') // 21:00 on the 5th
    keptByHome() // in at 20:00 on the 4th
    world.queued = [queuedAt('2026-12-04T22:00:00.000Z')] // out at 02:00 on the 5th, still on the phone
    world.today = 'offline'
    world.line = 'down'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText('Çıxış telefonda saxlanılıb')).toBeNull()
    fireEvent.click(screen.getByRole('button', { name: 'Qeyd et' }))
    await steps(3000)

    expect(world.cameraAsks).toBeGreaterThan(0)
    expect(world.enqueued).toHaveLength(1)
  })

  it('the morning after, before noon, a second tap is still refused as the same exit: the night stays finished — the control', async () => {
    at('2026-12-05T02:30:00Z') // 06:30
    keptByHome()
    world.queued = [queuedAt('2026-12-04T22:00:00.000Z')]
    world.today = 'offline'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText('Çıxış telefonda saxlanılıb')).toBeTruthy()
  })

  it('«Elastik»: last night\'s session closed on the phone at 06:00 — a new one can begin at 10:00', async () => {
    at('2026-12-05T06:00:00Z') // 10:00
    const flexible = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
    world.profile = flexible
    keptByHome(flexible, '2026-12-04T18:00:00.000Z') // in at 22:00 on the 4th
    world.queued = [queuedAt('2026-12-05T02:00:00.000Z')] // out at 06:00
    world.today = 'offline'
    world.line = 'down'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText('Çıxış telefonda saxlanılıb')).toBeNull()
    expect(screen.getByRole('button', { name: 'Qeyd et' })).toBeTruthy()
  })

  it('«Elastik»: in at 09:00 and out at 12:00 on the phone — another session at 13:00', async () => {
    at('2026-12-05T04:30:00Z') // 08:30: the server says nothing today yet, and the phone keeps that
    const flexible = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
    world.profile = flexible
    rememberShift(SUB, flexible)
    rememberToday(SUB, null)
    at('2026-12-05T09:00:00Z') // 13:00
    world.queued = [queuedAt('2026-12-05T05:00:00.000Z'), queuedAt('2026-12-05T08:00:00.000Z')]
    world.today = 'offline'
    world.line = 'down'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText('Çıxış telefonda saxlanılıb')).toBeNull()
    expect(screen.getByText(/Günün növbəti hissəsi üçün giriş edin/)).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Giriş et' })).toBeTruthy()
  })

  it('a fixed day shift in and out on the phone is finished: a third tap is refused anyway — the control', async () => {
    at('2026-12-05T04:30:00Z')
    const dayWorker = { ...NIGHT_WORKER, shiftStart: '09:00', shiftEnd: '18:00' }
    world.profile = dayWorker
    rememberShift(SUB, dayWorker)
    rememberToday(SUB, null)
    at('2026-12-05T14:30:00Z') // 18:30
    world.queued = [queuedAt('2026-12-05T05:00:00.000Z'), queuedAt('2026-12-05T14:00:00.000Z')]
    world.today = 'offline'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText('Çıxış telefonda saxlanılıb')).toBeTruthy()
  })
})

describe('«Elastik», a session past twelve hours, and cards that promise what the server will do (review SHOULD-FIX B)', () => {
  const FLEX = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
  const FLEX_IN = '2026-12-04T14:00:00.000Z' // 18:00 on the 4th
  const carried = { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: FLEX_IN, checkOutAtUtc: null, carriedOver: true }
  const at = (iso: string) => {
    vi.setSystemTime(new Date(iso))
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
  }
  beforeEach(() => {
    dismissLeftScan()
    world.profile = FLEX
    world.camera = 'working'
  })

  describe('a) the tap that cannot reach the server is asked the question on the phone', () => {
    beforeEach(() => {
      at('2026-12-05T04:00:00Z') // 08:00 — fourteen hours in
      world.today = { status: 200, data: carried }
      world.line = 'down' // the scan itself finds no line
    })

    it('«close»: kept with its answer — the replay is taken, and the card says the exit', async () => {
      render(<MemoryRouter><ScanPage /></MemoryRouter>)
      await steps(1500)
      fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
      await steps(1000)
      expect(screen.getByText(/Sessiyanız 14 saatdır açıqdır/)).toBeTruthy()
      fireEvent.click(screen.getByRole('button', { name: 'Bəli, işi indi bitirirəm' }))
      await steps(1000)

      expect(world.enqueued).toEqual([expect.objectContaining({ longSession: 'close' })])
      expect(screen.getByText('Çıxış telefonda saxlanıldı')).toBeTruthy()
      expect(world.cameraAsks).toBe(0)
    })

    it('«new»: an arrival — its selfie is taken, and it is kept with its answer', async () => {
      render(<MemoryRouter><ScanPage /></MemoryRouter>)
      await steps(1500)
      fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
      await steps(1000)
      fireEvent.click(screen.getByRole('button', { name: 'Xeyr, çıxışı unutmuşam — indi gəlmişəm' }))
      await steps(5000)

      expect(world.cameraAsks).toBeGreaterThan(0)
      expect(world.enqueued).toEqual([expect.objectContaining({ longSession: 'new', photoBase64: expect.stringMatching(/^data:image\/jpeg/) })])
      expect(screen.getByText('Giriş telefonda saxlanıldı')).toBeTruthy()
    })

    it('closed instead of answered: nothing is kept that the server would refuse — and the home screen is told', async () => {
      const view = render(<MemoryRouter><ScanPage /></MemoryRouter>)
      await steps(1500)
      fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
      await steps(1000)
      view.unmount()
      await steps(1000)

      expect(world.enqueued).toEqual([])
      expect(leftScanFor(SUB)).toMatchObject({ card: { title: 'Skan qeydə alınmadı' } })
    })
  })

  describe('b) a session begun TODAY: «new» opens nothing — the server refuses it (ForgottenCheckOutToday)', () => {
    const TODAY_IN = '2026-12-05T02:00:00.000Z' // 06:00 on the 5th
    const today = { recordId: 'r2', attendanceDate: '2026-12-05', checkInAtUtc: TODAY_IN, checkOutAtUtc: null }
    const asked = { status: 409, data: { error: 'ConfirmLongSession', checkInAtUtc: TODAY_IN, hours: 13.5, sameDay: true } }
    beforeEach(() => {
      at('2026-12-05T15:30:00Z') // 19:30
      world.today = { status: 200, data: today }
    })

    it('online: the question says what «new» leads to, and no arrival selfie is taken for a scan that opens nothing', async () => {
      world.answers = [asked, { status: 409, data: { error: 'ForgottenCheckOutToday', checkInAtUtc: TODAY_IN } }]
      render(<MemoryRouter><ScanPage /></MemoryRouter>)
      await steps(1500)
      fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
      await steps(1000)
      expect(screen.getByText(/rəhbəriniz çıxış vaxtını və gəlişinizi/)).toBeTruthy()
      fireEvent.click(screen.getByRole('button', { name: 'Xeyr, çıxışı unutmuşam — indi gəlmişəm' }))
      await steps(3000)

      expect(world.cameraAsks).toBe(0)
      expect(world.scans[1]).toMatchObject({ longSession: 'new' })
      expect(world.scans[1]).not.toHaveProperty('photoBase64')
      expect(screen.getByText('Bu günün girişi açıq qalıb')).toBeTruthy()
    })

    it('a session from an earlier day says nothing of the kind — there «new» is an arrival (the control)', async () => {
      at('2026-12-05T04:00:00Z')
      world.today = { status: 200, data: carried }
      world.answers = [{ status: 409, data: { error: 'ConfirmLongSession', checkInAtUtc: FLEX_IN, hours: 14, sameDay: false } }]
      render(<MemoryRouter><ScanPage /></MemoryRouter>)
      await steps(1500)
      fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
      await steps(1000)

      expect(screen.queryByText(/rəhbəriniz çıxış vaxtını və gəlişinizi/)).toBeNull()
    })
  })
})
describe("the remembered /me/today answer, once its night is closed (re-review, SF-A)", () => {
  // «Elastik», in at 22:00 on the 4th. At 05:00 the app is opened online: the server carries the night over, and the
  // phone remembers that answer as today's word.
  const FLEX = { ...NIGHT_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
  const IN_22 = '2026-12-04T18:00:00.000Z'
  const EXIT = '2026-12-05T02:00:00.000Z' // 06:00
  const carried = { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: IN_22, checkOutAtUtc: null, carriedOver: true }
  const at = (iso: string) => {
    vi.setSystemTime(new Date(iso))
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
  }
  beforeEach(() => {
    world.profile = FLEX
    at('2026-12-05T01:00:00Z') // 05:00
    rememberShift(SUB, FLEX)
    rememberToday(SUB, carried as never)
    rememberRecords(SUB, [carried as never], 'merge')
  })

  it('the 06:00 exit sent by the drain: at 09:00 with no signal a new session is an arrival, with its selfie', async () => {
    // 06:30: the drain delivers the exit saved offline at 06:00.
    at('2026-12-05T02:30:00Z')
    world.queued = [{
      clientScanId: 'x1', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: EXIT, queuedAtMs: Date.parse(EXIT), employeeId: SUB,
    }]
    world.answers = [{ status: 200, data: { action: 'CheckOut', recordId: 'r1', checkInAtUtc: IN_22, checkOutAtUtc: EXIT } }]
    await act(async () => { await syncOfflineScans() })
    world.queued = []
    expect(world.scans).toHaveLength(1)

    // 09:00, no signal: a new session.
    at('2026-12-05T05:00:00Z')
    world.today = 'offline'
    world.line = 'down'
    world.camera = 'working'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText(/Gecə növbəsi/)).toBeNull()
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(world.cameraAsks).toBeGreaterThan(0)
    expect(screen.getByText('Giriş telefonda saxlanıldı')).toBeTruthy()
  })

  it("an online check-out here, and the /me/today call after it failing: the same at 09:00", async () => {
    world.today = { status: 200, data: carried }
    world.answers = [{ status: 200, data: { action: 'CheckOut', recordId: 'r1', checkInAtUtc: IN_22, checkOutAtUtc: '2026-12-05T01:00:00Z', flexible: true } }]
    const first = render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    world.today = 'offline' // the reload of today that follows the scan finds no line
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(3000)
    expect(screen.getByText('Çıxışınız qeydə alındı')).toBeTruthy()
    first.unmount()

    at('2026-12-05T05:00:00Z') // 09:00
    world.line = 'down'
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText(/Gecə növbəsi/)).toBeNull()
    expect(screen.getByRole('button', { name: 'Giriş et' })).toBeTruthy()
  })
})

describe('a scan the server keeps for a person — CheckOutDeferred (08.12.2026, the owner\'s item 3)', () => {
  // 13:00 the day after: last night's stretch is still open on the server and this scan came long past its planned end.
  // The server records it and keeps its time beside the stretch for a person; the phone must say «recorded» — never the
  // error card a code it did not know used to fall to — and must not keep it to send again.
  const KEPT = '2026-12-05T09:00:05.000Z'

  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z')) // 13:00
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    world.today = { status: 204, data: undefined }
    world.camera = 'working'
  })

  it('is said as recorded, with the exit to be confirmed by the manager', async () => {
    world.answers = [{
      status: 200,
      data: { action: 'CheckOutDeferred', recordId: 'r1', checkInAtUtc: NIGHT_IN, scanAtUtc: KEPT, proposedCheckOutAtUtc: KEPT },
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(world.scans).toHaveLength(1)
    expect(screen.getByText('Skanınız qeydə alındı')).toBeTruthy()
    expect(screen.getByText(/Çıxış vaxtını rəhbəriniz təsdiqləyəcək/)).toBeTruthy()
    expect(screen.queryByText(/qəbul edilmədi/)).toBeNull()
    expect(world.enqueued).toHaveLength(0)
  })

  it('a replay the ledger answers says the same', async () => {
    world.answers = [{
      status: 200,
      data: { action: 'AlreadyRecorded', alreadyProcessed: true, recordedAction: 'CheckOutDeferred', recordedAtUtc: KEPT },
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(screen.getByText('Skanınız qeydə alındı')).toBeTruthy()
    expect(screen.getByText(/rəhbəriniz təsdiqləyəcək/)).toBeTruthy()
  })

  it('from the queue: archived as sent — no refusal, nothing reported', async () => {
    world.queued = [{
      clientScanId: 'k1', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: KEPT, queuedAtMs: Date.parse(KEPT), employeeId: SUB,
    }]
    world.answers = [{
      status: 200,
      data: { action: 'CheckOutDeferred', recordId: 'r1', checkInAtUtc: NIGHT_IN, scanAtUtc: KEPT, proposedCheckOutAtUtc: KEPT },
    }]
    await act(async () => { await syncOfflineScans() })

    expect(world.scans).toHaveLength(1)
    expect(world.settled).toEqual([expect.objectContaining({ clientScanId: 'k1', outcome: 'sent' })])
  })
})

describe('tonight after a finished morning, with no signal (08.12.2026, round 2 — the independent review\'s re-check)', () => {
  // The day 07:46 → 17:51 is remembered as the server last said it: finished. Shift 20:00–06:00, so tonight's arrival is
  // taken from 18:00 on. The phone used to read the remembered «finished» as the last word for the whole day: no camera,
  // no button, nothing even queued — and tonight went unrecorded.
  const DAY_IN = '2026-12-05T03:46:00.000Z'   // 07:46
  const DAY_OUT = '2026-12-05T13:51:00.000Z'  // 17:51

  function rememberedFinishedDay() {
    rememberShift(SUB, NIGHT_WORKER)
    const day = { recordId: 'd1', attendanceDate: '2026-12-05', checkInAtUtc: DAY_IN, checkOutAtUtc: DAY_OUT } as never
    rememberRecords(SUB, [day], 'all')
    rememberToday(SUB, day)
    world.today = 'offline'
    world.line = 'down'
  }

  it('from the early tolerance on, the phone offers tonight\'s arrival and keeps it in the queue', async () => {
    vi.setSystemTime(new Date('2026-12-05T14:30:00Z')) // 18:30
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    rememberedFinishedDay()
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText('Bu gün tamamlandı')).toBeNull()
    expect(screen.getByText(/Günün növbəti hissəsi üçün giriş edin/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(world.enqueued).toHaveLength(1)
  })

  it('tonight\'s arrival already waiting in the queue: the screen reads it, and the next scan is its exit', async () => {
    // Re-review, round 2: the phone's rule used to answer «arrive» before the queue was read — the 21:00 tap went out as a
    // second arrival, the server closed the night at 21:00 with it, and the 08:00 exit opened a stray day.
    vi.setSystemTime(new Date('2026-12-05T17:00:00Z')) // 21:00
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    rememberedFinishedDay()
    const arrival = '2026-12-05T14:10:00.000Z' // 18:10
    world.queued = [{
      clientScanId: 'q-in', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: arrival, queuedAtMs: Date.parse(arrival), employeeId: SUB,
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText(/Günün növbəti hissəsi üçün giriş edin/)).toBeNull()
    expect(screen.getByText(/hələ çıxış etməmisiniz/)).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Çıxış et' })).toBeTruthy()
  })

  it('offline all day, the morning\'s exit still in the queue: tonight\'s arrival can still be scanned (the review\'s last look)', async () => {
    vi.setSystemTime(new Date('2026-12-05T14:10:00Z')) // 18:10
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    rememberShift(SUB, NIGHT_WORKER)
    const morning = { recordId: 'd1', attendanceDate: '2026-12-05', checkInAtUtc: DAY_IN, checkOutAtUtc: null } as never
    rememberRecords(SUB, [morning], 'all')
    rememberToday(SUB, morning)
    world.today = 'offline'
    world.line = 'down'
    world.queued = [{
      clientScanId: 'q-out', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: DAY_OUT, queuedAtMs: Date.parse(DAY_OUT), employeeId: SUB,
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText('Çıxış telefonda saxlanılıb')).toBeNull()
    expect(screen.getByText(/Günün növbəti hissəsi üçün giriş edin/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(world.enqueued).toHaveLength(1)
  })

  it('the morning\'s exit AND tonight\'s arrival both in the queue: at work since 18:10, the next scan its exit (the review\'s last look, 2)', async () => {
    // Read only at the end, the day stopped at the 17:51 exit and the night rule offered «Giriş et» at 21:00: that tap went
    // out as a second arrival, the server closed the night at 21:00 with it, and the 08:00 exit opened a stray day.
    vi.setSystemTime(new Date('2026-12-05T17:00:00Z')) // 21:00
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    rememberShift(SUB, NIGHT_WORKER)
    const morning = { recordId: 'd1', attendanceDate: '2026-12-05', checkInAtUtc: DAY_IN, checkOutAtUtc: null } as never
    rememberRecords(SUB, [morning], 'all')
    rememberToday(SUB, morning)
    world.today = 'offline'
    world.line = 'down'
    const arrival = '2026-12-05T14:10:00.000Z' // 18:10
    world.queued = [DAY_OUT, arrival].map((t, i) => ({
      clientScanId: `q-${i}`, qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: t, queuedAtMs: Date.parse(t), employeeId: SUB,
    }))
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.queryByText(/Günün növbəti hissəsi üçün giriş edin/)).toBeNull()
    expect(screen.getByText(/hələ çıxış etməmisiniz/).textContent).toContain('18:10')
    expect(screen.getByRole('button', { name: 'Çıxış et' })).toBeTruthy()
  })

  it('before it, the day reads finished — and «Yenə skan edin» still lets the person scan, the server to decide', async () => {
    vi.setSystemTime(new Date('2026-12-05T12:30:00Z')) // 16:30
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    rememberedFinishedDay()
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText('Bu gün tamamlandı')).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'İşə qayıtmısınız? Yenə skan edin' }))
    await steps(1500)
    expect(screen.queryByText('Bu gün tamamlandı')).toBeNull()
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(world.enqueued).toHaveLength(1)
  })
})

describe('a scan the server could not decide and KEPT for a person (08.12.2026, round 2 — no real scan lost in silence)', () => {
  // The server answers with the code an older phone reads, and kept = true beside it. This phone must say the scan was
  // kept — never the refusal it used to be read as, never an error — and must not keep it to send again.
  const SCAN = '2026-12-05T09:00:05.000Z'

  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z')) // 13:00
    localStorage.setItem('attendanceqr.pushGateDay', new Date().toISOString().slice(0, 10))
    world.today = { status: 204, data: undefined }
    world.camera = 'working'
  })

  it('after a finished day: «Bu gün tamamlanıb», and that this scan was kept for the manager', async () => {
    world.answers = [{
      status: 409,
      data: { error: 'AlreadyCompleted', kept: true, keptScanId: 'k1', keptReason: 'AfterDayClosed', scanAtUtc: SCAN },
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(world.scans).toHaveLength(1)
    expect(screen.getByText('Bu gün tamamlanıb')).toBeTruthy()
    expect(screen.getByText(/ayrıca saxlanıldı — işə qayıtmısınızsa, rəhbəriniz onu qeyd edəcək/)).toBeTruthy()
    expect(screen.queryByText(/qəbul edilmədi/)).toBeNull()
    expect(world.enqueued).toHaveLength(0)
  })

  it('a reason the phone has no words for of its own: «Skanınız saxlanıldı», never an error', async () => {
    world.answers = [{ status: 409, data: { error: 'SomethingNew', kept: true, keptReason: 'SomethingNew', scanAtUtc: SCAN } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(screen.getByText('Skanınız saxlanıldı')).toBeTruthy()
    expect(screen.getByText(/özü yaza bilmədi və itirmədi/)).toBeTruthy()
    expect(screen.queryByText(/qəbul edilmədi/)).toBeNull()
  })

  it('a replay the ledger answers as kept says the same', async () => {
    world.answers = [{
      status: 200, data: { action: 'AlreadyRecorded', alreadyProcessed: true, recordedAction: 'KeptForReview', recordedAtUtc: SCAN },
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(5000)

    expect(screen.getByText('Skanınız saxlanıldı')).toBeTruthy()
  })

  it('from the queue: archived as kept — no refusal, nothing reported', async () => {
    world.queued = [{
      clientScanId: 'q1', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: SCAN, queuedAtMs: Date.parse(SCAN), employeeId: SUB,
    }]
    world.answers = [{ status: 409, data: { error: 'OutOfOrder', kept: true, keptReason: 'OutOfOrder', scanAtUtc: SCAN } }]
    await act(async () => { await syncOfflineScans() })

    expect(world.scans).toHaveLength(1)
    expect(world.settled).toEqual([expect.objectContaining({ clientScanId: 'q1', outcome: 'kept', code: 'OutOfOrder' })])
  })
})