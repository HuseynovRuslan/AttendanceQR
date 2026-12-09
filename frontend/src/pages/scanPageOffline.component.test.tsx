// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { QueuedScan } from '../lib/offlineQueue'

/**
 * A scan the server has not heard of, as the scan screen shows it (audit 03.12.2026, P0-3).
 *
 * The brief: «Server tərəfindən təsdiqlənməmiş əməliyyatı uğurlu giriş kimi göstərmə». A tap kept on the phone got the
 * green tick, the chime and the buzz of a recorded one; and a second tap after an arrival still waiting on the phone
 * was told «Giriş artıq qeydə alınıb». Both are said as what they are now: kept on the phone, not yet sent.
 *
 * Driven through the QR-less branch, the same flow a decoded poster enters; the server is out of reach.
 */

const world = vi.hoisted(() => ({
  queued: [] as unknown[],
  enqueued: [] as Record<string, unknown>[],
  sounds: [] as string[],
  /** What the server answers to each scan, in order. Once these run out the line is down: the request throws. */
  answers: [] as { status: number; data: unknown }[],
  /** The body of every scan sent. */
  sent: [] as Record<string, unknown>[],
  /** What /me/today answers. */
  today: { status: 204, data: undefined } as { status: number; data: unknown },
}))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const BRANCH = { id: '11111111-1111-1111-1111-111111111111', name: 'Filial A', latitude: 40.4, longitude: 49.8, radiusMeters: 150 }

vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async (path: string, options?: { body?: Record<string, unknown> }) => {
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.sent.push(options?.body ?? {})
    const answer = world.answers.shift()
    if (!answer) throw new TypeError('Failed to fetch')
    return answer
  }),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyToday: async () => world.today,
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
  scansFor: async () => world.queued,
  allScans: async () => world.queued,
  enqueueScan: async (item: Record<string, unknown>) => { world.enqueued.push(item) },
  settleScan: async () => {},
}))
vi.mock('../lib/feedback', () => ({
  successFeedback: () => { world.sounds.push('success') },
  errorFeedback: () => { world.sounds.push('error') },
  savedFeedback: () => { world.sounds.push('saved') },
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

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-04T08:00:00Z'))
  Object.assign(world, { queued: [], enqueued: [], sounds: [], answers: [], sent: [], today: { status: 204, data: undefined } })
  try { window.localStorage.clear() } catch { /* ignore */ }
  localStorage.setItem('attendanceqr.device', 'd1')
  localStorage.setItem('attendanceqr.pushGateDay', '2026-12-04')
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

describe('a scan the server could not be reached for', () => {
  it('is kept on the phone and says so — not green, no tick, not the success chime', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)

    expect(world.enqueued).toHaveLength(1)
    const card = screen.getByText('Giriş telefonda saxlanıldı').closest('div.rounded-3xl') as HTMLElement
    expect(card.textContent).toContain('⏳')
    expect(card.textContent).not.toContain('✓')
    expect(card.className).not.toMatch(/emerald/)
    expect(card.textContent).toContain('Təkrar skan etməyin')
    expect(world.sounds).toEqual(['saved'])
  })

  it('a second tap right after an arrival still on the phone is not told that the arrival is recorded', async () => {
    const queued: QueuedScan = {
      clientScanId: 'q1', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: new Date(Date.now() - 60_000).toISOString(), queuedAtMs: Date.now() - 60_000, employeeId: SUB,
    }
    world.queued = [queued]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(1000)

    expect(screen.queryByText('Giriş artıq qeydə alınıb')).toBeNull()
    expect(screen.getByText('Girişiniz hələ telefondadır')).toBeTruthy()
    // The same arrival: nothing new is put in the queue for it.
    expect(world.enqueued).toHaveLength(0)
  })

  it('is kept under the id it was sent with — if the server did record it, the replay is the same scan', async () => {
    // Whether the request never left or its answer was lost on the way back, the phone cannot tell. It keeps the scan
    // under the clientScanId the server may already hold, so the replay is answered AlreadyRecorded, never recorded twice.
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)

    expect(world.sent).toHaveLength(1)
    expect(world.sent[0].clientScanId).toEqual(expect.any(String))
    expect(world.enqueued).toEqual([expect.objectContaining({ clientScanId: world.sent[0].clientScanId })])
  })
})

describe('a check-out the server recorded, its answer lost, on a day that takes another stretch (SF-4)', () => {
  it('the kept exit is not read as a new arrival — the screen offers the next stretch', async () => {
    // In at 09:00 Baku, out at 11:55:00 on the phone, recorded 11:55:04 by the server; the day takes another (mayScanAgain).
    world.today = {
      status: 200,
      data: { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: '2026-12-04T05:00:00Z', checkOutAtUtc: '2026-12-04T07:55:04Z', mayScanAgain: true },
    }
    world.queued = [{
      clientScanId: 'lost-3', qrToken: '', deviceFingerprint: 'd1', latitude: BRANCH.latitude, longitude: BRANCH.longitude,
      clientTimestampUtc: '2026-12-04T07:55:00.000Z', queuedAtMs: Date.parse('2026-12-04T07:55:20.000Z'), employeeId: SUB,
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)

    expect(screen.getByText(/Günün növbəti hissəsi üçün giriş edin/)).toBeTruthy()
    expect(screen.queryByText(/hələ çıxış etməmisiniz/)).toBeNull()
    expect(screen.getByRole('button', { name: 'Giriş et' })).toBeTruthy()
  })
})

describe('the server already had this very scan (AlreadyRecorded)', () => {
  // Its clientScanId is in the server's ledger: recorded on a send whose answer never came back. Such a scan was
  // recorded, and is said as recorded — green, the success chime — never as an error: it used to read
  // «QR kod qəbul edilmədi · HTTP 200».
  it('says what was recorded and when, where the server says so', async () => {
    world.answers = [{
      status: 200,
      data: { action: 'AlreadyRecorded', alreadyProcessed: true, recordedAction: 'CheckIn', recordedAtUtc: '2026-12-04T07:59:30Z' },
    }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)

    const card = screen.getByText('Giriş qeydə alınıb').closest('div.rounded-3xl') as HTMLElement
    expect(card.textContent).toContain('✓')
    expect(card.textContent).toContain('Saat 11:59')
    expect(card.className).toMatch(/emerald/)
    expect(screen.queryByText('QR kod qəbul edilmədi')).toBeNull()
    expect(world.sounds).toEqual(['success'])
    expect(world.enqueued).toHaveLength(0)
  })

  it('is still a recorded scan from a server that says nothing more', async () => {
    world.answers = [{ status: 200, data: { action: 'AlreadyRecorded', alreadyProcessed: true } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)

    const card = screen.getByText('Skanınız qeydə alınıb').closest('div.rounded-3xl') as HTMLElement
    expect(card.textContent).toContain('✓')
    expect(card.textContent).not.toContain('Saat')
    expect(card.className).toMatch(/emerald/)
    expect(screen.queryByText('QR kod qəbul edilmədi')).toBeNull()
    expect(world.enqueued).toHaveLength(0)
  })
})

describe("the server's answers about the scan's own id", () => {
  it('ScanBusy (503 — another scan of this person is still being written): kept on the phone under the same id', async () => {
    world.answers = [{ status: 503, data: { error: 'ScanBusy' } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)

    expect(world.sent).toHaveLength(1)
    expect(world.enqueued).toEqual([expect.objectContaining({ clientScanId: world.sent[0].clientScanId })])
    const card = screen.getByText('Giriş telefonda saxlanıldı').closest('div.rounded-3xl') as HTMLElement
    expect(card.textContent).toContain('⏳')
    expect(card.className).not.toMatch(/emerald/)
    expect(world.sounds).toEqual(['saved'])
  })

  it('ClientScanIdConflict (409 — the id belongs to another scan): refused, scan again — not kept, never green', async () => {
    world.answers = [{ status: 409, data: { error: 'ClientScanIdConflict' } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)

    const card = screen.getByText('Skan qəbul edilmədi').closest('div.rounded-3xl') as HTMLElement
    expect(card.textContent).toContain('Yenidən skan edin.')
    expect(card.textContent).toContain('✕')
    expect(card.className).toMatch(/rose/)
    expect(card.textContent).not.toContain('Şəbəkə xətası')
    // Nothing was recorded, and nothing is kept to be sent again: the way on is a new scan.
    expect(world.enqueued).toHaveLength(0)
    expect(world.sounds).toEqual(['error'])
    expect(screen.getByRole('button', { name: 'Yenidən cəhd et' })).toBeTruthy()
  })
})

describe('«Elastik qrafik»: the long-session question was answered, then the line dropped (audit P1-B)', () => {
  const ASKED = { status: 409, data: { error: 'ConfirmLongSession', checkInAtUtc: '2026-12-03T18:00:00Z', hours: 14, sameDay: false } }

  it.each([
    ['close', 'Bəli, işi indi bitirirəm'],
    ['new', 'Xeyr, çıxışı unutmuşam — indi gəlmişəm'],
  ])('the answer «%s» is kept with the scan saved on the phone — the replay cannot be asked again', async (answer, button) => {
    world.answers = [ASKED]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)
    fireEvent.click(screen.getByRole('button', { name: button }))
    await steps(1000)

    // Asked, answered, sent again with the answer — and that request found no line.
    expect(world.sent).toHaveLength(2)
    expect(world.sent[1]).toMatchObject({ clientScanId: world.sent[0].clientScanId, longSession: answer })
    expect(world.enqueued).toHaveLength(1)
    expect(world.enqueued[0]).toMatchObject({ clientScanId: world.sent[0].clientScanId, longSession: answer })
  })

  it.each([
    ['close', 'Bəli, işi indi bitirirəm', 'Çıxış telefonda saxlanıldı'],
    ['new', 'Xeyr, çıxışı unutmuşam — indi gəlmişəm', 'Giriş telefonda saxlanıldı'],
  ])('the saved card says what the answer «%s» makes of the tap (SF-1)', async (_answer, button, title) => {
    world.answers = [ASKED]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)
    fireEvent.click(screen.getByRole('button', { name: button }))
    await steps(1000)

    expect(screen.getByText(title)).toBeTruthy()
  })

  it('«new» for a session begun today is kept, but the card does not promise an arrival the server will refuse (review SHOULD-FIX B)', async () => {
    // At work since 03:00 today by the server's word; the long-session question is answered «new», and the line drops.
    // On the same day the server opens nothing for «new» (ForgottenCheckOutToday): the tap is kept — its time reaches
    // the Problems screen when it is sent — and the card says what will happen.
    world.today = { status: 200, data: { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: '2026-12-03T23:00:00Z', checkOutAtUtc: null } }
    world.answers = [{ status: 409, data: { error: 'ConfirmLongSession', checkInAtUtc: '2026-12-03T23:00:00Z', hours: 13, sameDay: true } }]
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Çıxış et' }))
    await steps(1000)
    fireEvent.click(screen.getByRole('button', { name: 'Xeyr, çıxışı unutmuşam — indi gəlmişəm' }))
    await steps(1000)

    expect(world.enqueued[0]).toMatchObject({ longSession: 'new' })
    expect(screen.queryByText('Giriş telefonda saxlanıldı')).toBeNull()
    expect(screen.queryByText('Çıxış telefonda saxlanıldı')).toBeNull()
    const card = screen.getByText('Skan telefonda saxlanıldı').closest('div.rounded-3xl') as HTMLElement
    expect(card.textContent).toContain('rəhbəriniz çıxış vaxtını və gəlişinizi')
  })

  it('a scan nobody was asked about is saved without an answer', async () => {
    render(<MemoryRouter><ScanPage /></MemoryRouter>)
    await steps(1500)
    fireEvent.click(screen.getByRole('button', { name: 'Giriş et' }))
    await steps(1000)

    expect(world.enqueued).toHaveLength(1)
    expect(world.enqueued[0]).not.toHaveProperty('longSession')
  })
})
