// @vitest-environment jsdom
import { act, cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * A night worker's exit kept on the phone, read by the home screen (Faza 1.1, SF-2).
 *
 * The night card was built from the profile and the history Home had just loaded. With no signal both requests throw,
 * so there was no night at all — exactly when exits are queued: a 02:00 exit read «İşdəsiniz · Giriş 02:00 · Çıxış et».
 * And after noon, with the exit still on the phone, «çıxış etməyi unutmusunuz» stood above «çıxış telefonda gözləyir».
 */
const NIGHT_WORKER = { fullName: 'Test İşçi', role: 'Employee', qrlessCheckIn: false, isFlexible: false, shiftStart: '20:00', shiftEnd: '06:00' }
const NIGHT_IN = '2026-12-04T16:00:00.000Z' // 20:00 on the 4th in Baku
const EXIT = '2026-12-04T22:00:00.000Z' // 02:00 on the 5th

const world = vi.hoisted(() => ({
  online: true,
  queue: [] as unknown[],
  records: [] as unknown[],
  today: { status: 204, data: undefined } as { status: number; data: unknown },
}))

const offline = async () => { throw new TypeError('Failed to fetch') }

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'e1' }) }))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyProfile: async () => (world.online ? { status: 200, data: NIGHT_WORKER } : offline()),
  getMyAttendance: async () => (world.online ? { status: 200, data: world.records } : offline()),
  getMySummary: async () => (world.online ? { status: 200, data: { rows: [] } } : offline()),
  getMyToday: async () => (world.online ? world.today : offline()),
}))
vi.mock('../api/fieldVisits', () => ({ getMyFieldVisits: async () => ({ status: 200, data: [] }) }))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => world.queue,
}))
// The forgotten-check-out banner, as a marker: whether Home puts it up is what is tested, not what it fetches.
vi.mock('../components/MissedCheckoutBanner', () => ({ MissedCheckoutBanner: () => <div>ÇIXIŞ UNUDULUB</div> }))
// The rest of the screen, which this is not about.
vi.mock('../components/InstallHint', () => ({ InstallHint: () => null, installNudgeActive: () => false }))
vi.mock('../components/AnnouncementBanner', () => ({ AnnouncementBanner: () => null }))
vi.mock('../components/OfflineRejectBanner', () => ({ OfflineRejectBanner: () => null }))
vi.mock('../components/LeftScanNotice', () => ({ LeftScanNotice: () => null }))
vi.mock('../components/FieldVisitCards', () => ({ FieldVisitCards: () => null }))
vi.mock('../components/AwardCard', () => ({ AwardCard: () => null }))
vi.mock('../components/PushEnablePrompt', () => ({ PushEnablePrompt: () => null }))
vi.mock('../components/PhotoWarningGate', () => ({ PhotoWarningGate: () => null }))
vi.mock('../components/PresenceCheckCard', () => ({ PresenceCheckCard: () => null }))

import { rememberRecords, rememberShift, rememberToday } from '../lib/todayCache'
import { HomePage } from './HomePage'

const exitQueued = () => [{
  clientScanId: 'x1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
  clientTimestampUtc: EXIT, queuedAtMs: Date.parse(EXIT), employeeId: 'e1',
}]

function renderHome() {
  return render(
    <MemoryRouter initialEntries={['/']}>
      <Routes>
        <Route path="/" element={<HomePage />} />
        <Route path="/scan" element={<div>SKAN EKRANI</div>} />
      </Routes>
    </MemoryRouter>,
  )
}

/** What the phone kept when the app was last open with a signal: the hours, and last night's open row. */
function keptFromLastTime() {
  rememberShift('e1', NIGHT_WORKER)
  rememberRecords('e1', [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null } as never], 'all')
}

beforeEach(() => {
  // Only the clock is faked: the screen's own timers and the test's waits stay real.
  vi.useFakeTimers({ toFake: ['Date'] })
  Object.assign(world, { online: true, queue: [], records: [], today: { status: 204, data: undefined } })
  sessionStorage.clear()
  localStorage.clear()
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('no signal at 02:10, the night\'s exit taken at 02:00 kept on the phone', () => {
  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-04T22:10:00Z')) // 02:10 on the 5th in Baku
    world.online = false
    world.queue = exitQueued()
    keptFromLastTime()
  })

  it('reads as last night finished on the phone — not «İşdəsiniz · Giriş 02:00 · Çıxış et»', async () => {
    // The server said at 00:30 that today had no row of its own; the phone remembers that.
    vi.setSystemTime(new Date('2026-12-04T20:30:00Z'))
    rememberToday('e1', null)
    vi.setSystemTime(new Date('2026-12-04T22:10:00Z'))
    renderHome()

    await screen.findByText(/Gecə növbəsi · çıxış telefonda gözləyir/)
    await act(async () => { await new Promise((r) => setTimeout(r, 300)) })
    expect(screen.queryByText('İşdəsiniz')).toBeNull()
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })

  it('with nothing remembered about today either — the exit is still last night\'s, not a guess about today', async () => {
    renderHome()

    await screen.findByText(/Gecə növbəsi · çıxış telefonda gözləyir/)
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
  })
})

describe('after noon, the night\'s exit (05:50) still on the phone', () => {
  it('no «çıxış etməyi unutmusunuz» above «çıxış telefonda gözləyir»', async () => {
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z')) // 13:00 on the 5th
    const exit = '2026-12-05T01:50:00.000Z' // 05:50
    world.records = [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null }]
    world.queue = [{ ...exitQueued()[0] as object, clientTimestampUtc: exit, queuedAtMs: Date.parse(exit) }]
    renderHome()

    await screen.findByText(/Gecə növbəsi · çıxış telefonda gözləyir/)
    expect(screen.queryByText('ÇIXIŞ UNUDULUB')).toBeNull()
  })

  it('the banner itself still comes for a night nobody closed — the control', async () => {
    vi.setSystemTime(new Date('2026-12-05T09:00:00Z'))
    sessionStorage.setItem('attendanceqr.autoScan', '1')
    world.records = [{ recordId: 'r1', attendanceDate: '2026-12-04', checkInAtUtc: NIGHT_IN, checkOutAtUtc: null }]
    renderHome()

    expect(await screen.findByText('ÇIXIŞ UNUDULUB')).toBeTruthy()
  })
})
