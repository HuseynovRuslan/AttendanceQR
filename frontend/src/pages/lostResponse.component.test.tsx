// @vitest-environment jsdom
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * A scan the server recorded whose answer never reached the phone.
 *
 * The live send timed out, or lost its line, after the server had written it. The phone cannot tell that from a request
 * that never arrived, so it kept the scan as it keeps any scan it got no answer for — under the SAME clientScanId — and
 * showed it amber, waiting on the phone. When the queue drains the server finds that id in its ledger and answers
 * 200 AlreadyRecorded: the confirmation the first answer would have been. The scan leaves the queue as recorded — not
 * refused, not kept to be sent again — nobody is told a day was lost, and the home screen stops showing it as waiting.
 *
 * The real drain (lib/offlineSync) and the real home screen, against an in-memory queue and a scripted server.
 */
const world = vi.hoisted(() => ({
  queue: [] as Record<string, unknown>[],
  archive: [] as Record<string, unknown>[],
  today: { status: 204, data: undefined } as { status: number; data: unknown },
  sent: [] as Record<string, unknown>[],
  rejects: 0,
  failures: 0,
  /** What the server says the earlier send was recorded as, and when. */
  recorded: { action: 'CheckIn', at: '2026-12-04T04:55:00.000Z' },
  profile: null as unknown,
  records: [] as unknown[],
}))

const SUB = 'e1'
const JWT = `x.${btoa(JSON.stringify({ sub: SUB, role: 'Employee', exp: 4102444800 }))}.x`
const ARRIVAL = '2026-12-04T04:55:00.000Z' // 08:55 in Baku

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: SUB }) }))
vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  getToken: () => JWT,
  apiRequest: vi.fn(async (path: string, options?: { body?: Record<string, unknown> }) => {
    if (path !== '/api/attendance/scan') return { status: 202, data: {} }
    world.sent.push(options?.body ?? {})
    return {
      status: 200,
      data: { action: 'AlreadyRecorded', alreadyProcessed: true, recordedAction: world.recorded.action, recordedAtUtc: world.recorded.at },
    }
  }),
}))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyProfile: async () => ({
    status: 200,
    data: world.profile ?? { fullName: 'Test İşçi', role: 'Employee', qrlessCheckIn: false, isFlexible: false, shiftStart: '09:00', shiftEnd: '18:00' },
  }),
  getMyAttendance: async () => ({ status: 200, data: world.records }),
  getMySummary: async () => ({ status: 200, data: { rows: [] } }),
  getMyToday: async () => world.today,
}))
vi.mock('../api/fieldVisits', () => ({ getMyFieldVisits: async () => ({ status: 200, data: [] }) }))
// The queue and its archive, in memory: settling moves a scan from one to the other and says the queue changed.
vi.mock('../lib/offlineQueue', async (original) => {
  const real = await original<typeof import('../lib/offlineQueue')>()
  return {
    ...real,
    allScans: async () => [...world.queue],
    scansFor: async (who: string | null) => world.queue.filter((s) => s.employeeId === who),
    settleScan: async (item: { clientScanId: string }, outcome: object) => {
      world.queue = world.queue.filter((s) => s.clientScanId !== item.clientScanId)
      world.archive.push({ ...item, ...outcome })
      window.dispatchEvent(new Event(real.QUEUE_CHANGED))
    },
  }
})
vi.mock('../lib/offlineRejects', async (original) => ({
  ...(await original<typeof import('../lib/offlineRejects')>()),
  addReject: () => { world.rejects++ },
}))
vi.mock('../lib/scanFailures', () => ({
  reportFailure: () => { world.failures++ },
  flushFailures: async () => {},
}))
// The rest of the screen, which this is not about.
vi.mock('../components/InstallHint', () => ({ InstallHint: () => null, installNudgeActive: () => false }))
vi.mock('../components/AnnouncementBanner', () => ({ AnnouncementBanner: () => null }))
vi.mock('../components/OfflineRejectBanner', () => ({ OfflineRejectBanner: () => null }))
vi.mock('../components/LeftScanNotice', () => ({ LeftScanNotice: () => null }))
vi.mock('../components/FieldVisitCards', () => ({ FieldVisitCards: () => null }))
vi.mock('../components/AwardCard', () => ({ AwardCard: () => null }))
vi.mock('../components/PushEnablePrompt', () => ({ PushEnablePrompt: () => null }))
vi.mock('../components/MissedCheckoutBanner', () => ({ MissedCheckoutBanner: () => null }))
vi.mock('../components/PhotoWarningGate', () => ({ PhotoWarningGate: () => null }))
vi.mock('../components/PresenceCheckCard', () => ({ PresenceCheckCard: () => null }))

import { syncOfflineScans } from '../lib/offlineSync'
import { HomePage } from './HomePage'

beforeEach(() => {
  // Only the clock is faked: the screen's own timers and the test's waits stay real.
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-04T05:30:00Z'))
  Object.assign(world, {
    queue: [], archive: [], today: { status: 204, data: undefined }, sent: [], rejects: 0, failures: 0,
    recorded: { action: 'CheckIn', at: ARRIVAL }, profile: null, records: [],
  })
  sessionStorage.clear()
  localStorage.clear()
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('a scan the server recorded whose answer never reached the phone', () => {
  it('is confirmed by its replay: archived as recorded under the same id, no refusal, and Home stops showing it as waiting', async () => {
    // The scan as the scan screen kept it when its live send got no answer.
    world.queue = [{
      clientScanId: 'lost-1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
      clientTimestampUtc: ARRIVAL, queuedAtMs: Date.parse(ARRIVAL), employeeId: SUB,
    }]
    render(
      <MemoryRouter initialEntries={['/']}>
        <Routes>
          <Route path="/" element={<HomePage />} />
          <Route path="/scan" element={<div>SKAN EKRANI</div>} />
        </Routes>
      </MemoryRouter>,
    )
    await screen.findByText('📴 Göndərilməyi gözləyir')

    // The server has had the arrival all along.
    world.today = {
      status: 200,
      data: { attendanceDate: '2026-12-04', checkInAtUtc: ARRIVAL, checkOutAtUtc: null, mayScanAgain: false },
    }
    await act(async () => { await syncOfflineScans() })

    // Replayed once, under the id it was first sent with — and settled as recorded, as what the server says it was.
    expect(world.sent).toEqual([expect.objectContaining({ clientScanId: 'lost-1', offline: true })])
    expect(world.queue).toEqual([])
    expect(world.archive).toEqual([expect.objectContaining({ clientScanId: 'lost-1', outcome: 'sent', action: 'CheckIn' })])
    expect(world.rejects).toBe(0)
    expect(world.failures).toBe(0)

    await waitFor(() => expect(screen.queryByText('📴 Göndərilməyi gözləyir')).toBeNull())
    expect(screen.getByText('Çıxış üçün skan et')).toBeTruthy()

    // Nothing is left to send: a second pass asks the server nothing.
    await act(async () => { await syncOfflineScans() })
    expect(world.sent).toHaveLength(1)
  })
})

describe('a check-out the server recorded, its answer lost, on a day that takes another stretch (Faza 1.1, SF-4)', () => {
  // «Elastik qrafik»: in at 09:00, out at 17:00. The server recorded the exit at 17:00:04; the answer never came back,
  // and the tap was kept under the same id. /me/today says the day takes another session (mayScanAgain), and Home loads
  // before the drain has sent the tap: it read the queued exit as a NEW arrival — «İşdəsiniz · Giriş 17:00 · 📴».
  const IN = '2026-12-04T05:00:00.000Z' // 09:00
  const TAP = '2026-12-04T13:00:00.000Z' // 17:00:00 on the phone
  const OUT = '2026-12-04T13:00:04.000Z' // 17:00:04 on the server
  const day = { recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: IN, checkOutAtUtc: OUT }

  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-04T13:05:00Z')) // 17:05
    world.profile = { fullName: 'Test İşçi', role: 'Employee', qrlessCheckIn: false, isFlexible: true, shiftStart: null, shiftEnd: null }
    world.records = [day]
    world.today = { status: 200, data: { ...day, mayScanAgain: true } }
    world.recorded = { action: 'CheckOut', at: OUT }
    world.queue = [{
      clientScanId: 'lost-2', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
      clientTimestampUtc: TAP, queuedAtMs: Date.parse('2026-12-04T13:00:20.000Z'), employeeId: SUB,
    }]
    // The card is what this is about.
    sessionStorage.setItem('attendanceqr.autoScan', '1')
  })

  it('Home does not read the kept exit as a new arrival — the day still takes its next session', async () => {
    render(
      <MemoryRouter initialEntries={['/']}>
        <Routes>
          <Route path="/" element={<HomePage />} />
          <Route path="/scan" element={<div>SKAN EKRANI</div>} />
        </Routes>
      </MemoryRouter>,
    )

    await screen.findByText('Yenidən işə başlayırsınızsa, giriş edin')
    expect(screen.queryByText('İşdəsiniz')).toBeNull()
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
    expect(screen.queryByText('📴 Göndərilməyi gözləyir')).toBeNull()

    // The drain confirms it: recorded as the check-out it was, under the same id, nothing refused.
    await act(async () => { await syncOfflineScans() })
    expect(world.sent).toEqual([expect.objectContaining({ clientScanId: 'lost-2', offline: true })])
    expect(world.archive).toEqual([expect.objectContaining({ clientScanId: 'lost-2', outcome: 'sent', action: 'CheckOut' })])
    expect(world.rejects).toBe(0)
    await waitFor(() => expect(screen.getByText('Yenidən işə başlayırsınızsa, giriş edin')).toBeTruthy())
    expect(screen.queryByText('İşdəsiniz')).toBeNull()
  })
})
