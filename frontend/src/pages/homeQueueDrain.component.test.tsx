// @vitest-environment jsdom
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The home screen when the queue drains (audit 03.12.2026, P1-2).
 *
 * The day on this screen is the server's word plus the scans still on the phone. When the drain sent a queued arrival,
 * the scan left the queue but the server's word was not read again — so the arrival dropped out of the card, the card
 * said «Hələ giriş etməmisiniz», and on the first open of a session that state sends the person straight to the
 * poster. A second tap there is read by the server as a check-out.
 */
const DAY_WORKER = { fullName: 'Test İşçi', role: 'Employee', qrlessCheckIn: false, isFlexible: false, shiftStart: '09:00', shiftEnd: '18:00' }

const world = vi.hoisted(() => ({
  queue: [] as unknown[],
  today: { status: 204, data: undefined } as { status: number; data: unknown },
  todayCalls: 0,
  profile: undefined as unknown,
  records: [] as unknown[],
}))

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'e1' }) }))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyProfile: async () => ({ status: 200, data: world.profile }),
  getMyAttendance: async () => ({ status: 200, data: world.records }),
  getMySummary: async () => ({ status: 200, data: { rows: [] } }),
  getMyToday: async () => { world.todayCalls++; return world.today },
}))
vi.mock('../api/fieldVisits', () => ({ getMyFieldVisits: async () => ({ status: 200, data: [] }) }))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => world.queue,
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

import { QUEUE_CHANGED } from '../lib/offlineQueue'
import { HomePage } from './HomePage'

const ARRIVAL = '2026-12-04T04:55:00.000Z' // 08:55 in Baku

beforeEach(() => {
  // Only the clock is faked: the screen's own timers and the test's waits stay real.
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-04T05:30:00Z'))
  Object.assign(world, { queue: [], today: { status: 204, data: undefined }, todayCalls: 0, profile: DAY_WORKER, records: [] })
  sessionStorage.clear()
  localStorage.clear()
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('the home screen, when a queued arrival is sent', () => {
  it('reads the day again instead of saying «not checked in» — and does not send the person back to the poster', async () => {
    // Taken at 08:55 with no signal; the server has not heard of it.
    world.queue = [{
      clientScanId: 'q1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
      clientTimestampUtc: ARRIVAL, queuedAtMs: Date.parse(ARRIVAL), employeeId: 'e1',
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

    // The drain sends it: the queue is empty and the server now has the arrival.
    world.queue = []
    world.today = {
      status: 200,
      data: { attendanceDate: '2026-12-04', checkInAtUtc: ARRIVAL, checkOutAtUtc: null, mayScanAgain: false },
    }
    await act(async () => { window.dispatchEvent(new Event(QUEUE_CHANGED)) })

    await waitFor(() => expect(screen.queryByText('📴 Göndərilməyi gözləyir')).toBeNull())
    expect(world.todayCalls).toBe(2)
    // Still at work — from the server's word now, not the phone's.
    expect(screen.getByText('Çıxış üçün skan et')).toBeTruthy()
    // Give a wrong in-between state the time it would need to show — and to send them to the scanner.
    await act(async () => { await new Promise((r) => setTimeout(r, 300)) })
    expect(screen.queryByText('Hələ giriş etməmisiniz')).toBeNull()
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })
})

describe('the home screen after midnight (audit P1-C)', () => {
  it('counts an arrival kept on the phone at 00:20 as today\'s — and does not send the person back to the poster', async () => {
    // 00:40 in Baku on the 4th; the arrival at 00:20 is still the 3rd in UTC, and the card compared UTC's date.
    vi.setSystemTime(new Date('2026-12-03T20:40:00Z'))
    const arrival = '2026-12-03T20:20:00.000Z'
    world.queue = [{
      clientScanId: 'n1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
      clientTimestampUtc: arrival, queuedAtMs: Date.parse(arrival), employeeId: 'e1',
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
    expect(screen.getByText('Çıxış üçün skan et')).toBeTruthy()
    await act(async () => { await new Promise((r) => setTimeout(r, 300)) })
    expect(screen.queryByText('Hələ giriş etməmisiniz')).toBeNull()
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })

  it("a night worker's exit kept on the phone at 02:00 closes last night — no «Çıxış et» inviting a second tap (Faza 1)", async () => {
    // In at 20:00 on the 3rd, shift 20:00–06:00, the exit at 02:00 on the 4th taken with no signal. The server will file
    // it as the night's check-out; read as today's arrival, the card said «İşdəsiniz · Çıxış et», and the second tap it
    // invited is a new arrival on the server.
    vi.setSystemTime(new Date('2026-12-03T22:10:00Z')) // 02:10 on the 4th in Baku
    world.profile = { ...DAY_WORKER, shiftStart: '20:00', shiftEnd: '06:00' }
    world.records = [{ attendanceDate: '2026-12-03', checkInAtUtc: '2026-12-03T16:00:00.000Z', checkOutAtUtc: null }]
    const exit = '2026-12-03T22:00:00.000Z'
    world.queue = [{
      clientScanId: 'n2', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
      clientTimestampUtc: exit, queuedAtMs: Date.parse(exit), employeeId: 'e1',
    }]
    render(
      <MemoryRouter initialEntries={['/']}>
        <Routes>
          <Route path="/" element={<HomePage />} />
          <Route path="/scan" element={<div>SKAN EKRANI</div>} />
        </Routes>
      </MemoryRouter>,
    )

    await screen.findByText(/Gecə növbəsi · çıxış telefonda gözləyir/)
    expect(screen.getByText('📴 Göndərilməyi gözləyir')).toBeTruthy()
    await act(async () => { await new Promise((r) => setTimeout(r, 300)) })
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
    expect(screen.queryByText('İşdəsiniz')).toBeNull()
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })
})

describe('«Elastik qrafik»: a guard\'s fourteen-hour night, its exit taken with no signal (Faza 1.1, SF-1)', () => {
  // In at 18:00 on the 4th, the exit at 08:00 on the 5th. Past twelve hours the server asks «close or new?»; a replay
  // that carries no answer is refused and the night stays open. Home called it finished.
  const GUARD = { ...DAY_WORKER, isFlexible: true, shiftStart: null, shiftEnd: null }
  const exitAt = (more: Record<string, unknown>) => [{
    clientScanId: 'g1', qrToken: 't', deviceFingerprint: 'd1', latitude: 40.4, longitude: 49.8,
    clientTimestampUtc: '2026-12-05T04:00:00.000Z', queuedAtMs: Date.parse('2026-12-05T04:00:00.000Z'), employeeId: 'e1',
    ...more,
  }]
  const renderHome = () => render(
    <MemoryRouter initialEntries={['/']}>
      <Routes>
        <Route path="/" element={<HomePage />} />
        <Route path="/scan" element={<div>SKAN EKRANI</div>} />
      </Routes>
    </MemoryRouter>,
  )

  beforeEach(() => {
    vi.setSystemTime(new Date('2026-12-05T04:10:00Z')) // 08:10 on the 5th in Baku
    world.profile = GUARD
    world.records = [{ attendanceDate: '2026-12-04', checkInAtUtc: '2026-12-04T14:00:00.000Z', checkOutAtUtc: null }]
    // The card is what this is about: the session's one jump to the scanner has been used already.
    sessionStorage.setItem('attendanceqr.autoScan', '1')
  })

  it('with no answer the night is not called finished — its card still asks for the exit', async () => {
    world.queue = exitAt({})
    renderHome()

    await screen.findByText('Çıxış üçün skan et')
    expect(screen.getByText(/Gecə növbəsi/)).toBeTruthy()
    expect(screen.queryByText(/çıxış telefonda gözləyir/)).toBeNull()
  })

  it('answered «close» before it was queued: the night is finished on the phone — and the next session can begin', async () => {
    // «Elastik»: a finished session never finishes the day (the server's mayScanAgain), so the card stays a button
    // (review, BLOCKER) and says the exit is still waiting.
    world.queue = exitAt({ longSession: 'close' })
    renderHome()

    const card = await screen.findByRole('button', { name: /Giriş et/ })
    expect(card.textContent).toMatch(/08:00.*göndərilməyi gözləyir/)
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
  })
})
