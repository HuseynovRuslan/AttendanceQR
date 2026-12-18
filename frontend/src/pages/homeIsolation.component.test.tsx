// @vitest-environment jsdom
import { act, cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * The home screen on a crew phone, when the account changes while its day is still being read.
 *
 * A switch (AuthContext.switchProfile) writes the new token and reloads the app a moment later. An answer for the
 * previous account that lands in that moment is kept on the phone as THAT account's — never as the new one's — and
 * does not change what is on screen. The day is asked for as its owner (asOwner), so its token is the owner's own.
 */
const DAY_WORKER = { fullName: 'Test İşçi', role: 'Employee', qrlessCheckIn: false, isFlexible: false, shiftStart: '09:00', shiftEnd: '18:00' }
const ARRIVAL = '2026-12-04T04:55:00.000Z' // 08:55 in Baku

const world = vi.hoisted(() => ({
  todayAsked: [] as unknown[],
  /** Resolves the held /me/today answer. */
  answerToday: null as ((r: { status: number; data: unknown }) => void) | null,
}))

vi.mock('../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'e1' }) }))
vi.mock('../api/attendance', async (original) => ({
  ...(await original<typeof import('../api/attendance')>()),
  getMyProfile: async () => ({ status: 200, data: DAY_WORKER }),
  getMyAttendance: async () => ({ status: 200, data: [] }),
  getMySummary: async () => ({ status: 200, data: { rows: [] } }),
  getMyToday: (options: unknown) => {
    world.todayAsked.push(options)
    return new Promise((resolve) => { world.answerToday = resolve })
  },
}))
vi.mock('../api/fieldVisits', () => ({ getMyFieldVisits: async () => ({ status: 200, data: [] }) }))
vi.mock('../lib/offlineQueue', async (original) => ({
  ...(await original<typeof import('../lib/offlineQueue')>()),
  scansFor: async () => [],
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

import { knownToday } from '../lib/todayCache'
import { HomePage } from './HomePage'

function jwt(sub: string): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_')
  return `${b64({ alg: 'HS256' })}.${b64({ sub, role: 'Employee' })}.sig`
}

const A_CHECKED_IN = { attendanceDate: '2026-12-04', checkInAtUtc: ARRIVAL, checkOutAtUtc: null, mayScanAgain: false }

function mount() {
  render(
    <MemoryRouter initialEntries={['/']}>
      <Routes>
        <Route path="/" element={<HomePage />} />
        <Route path="/scan" element={<div>SKAN EKRANI</div>} />
      </Routes>
    </MemoryRouter>,
  )
}

/** Let the held request be made, then answer it. */
async function answerToday(r: { status: number; data: unknown }, beforeAnswer?: () => void) {
  await act(async () => { await new Promise((res) => setTimeout(res, 20)) })
  beforeAnswer?.()
  await act(async () => {
    world.answerToday!(r)
    await new Promise((res) => setTimeout(res, 20))
  })
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-04T05:30:00Z'))
  Object.assign(world, { todayAsked: [], answerToday: null })
  sessionStorage.clear()
  localStorage.clear()
  localStorage.setItem('attendanceqr.jwt', jwt('e1'))
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('the home screen’s day, asked for as its owner', () => {
  it('control — no switch: A’s day is shown and kept as A’s', async () => {
    mount()
    await answerToday({ status: 200, data: A_CHECKED_IN })

    expect(world.todayAsked).toEqual([{ asOwner: 'e1' }])
    expect(screen.getByText('Çıxış üçün skan et')).toBeTruthy()
    expect(knownToday('e1')?.record?.checkInAtUtc).toBe(ARRIVAL)
  })

  it('A’s answer, landing after the switch to B: kept as A’s, not as B’s, and nothing on screen changes', async () => {
    mount()
    await answerToday({ status: 200, data: A_CHECKED_IN }, () => {
      localStorage.setItem('attendanceqr.jwt', jwt('e2')) // the switch; the reload has not come yet
    })

    expect(world.todayAsked).toEqual([{ asOwner: 'e1' }])
    // Kept for A, who it belongs to…
    expect(knownToday('e1')?.record?.checkInAtUtc).toBe(ARRIVAL)
    // …and B's day on this phone is untouched.
    expect(knownToday('e2')).toBeNull()
    // The screen did not take A's day in: no «at work» card for the person now holding the phone, and no send-off to
    // the scanner either.
    expect(screen.queryByText('Çıxış üçün skan et')).toBeNull()
    expect(screen.queryByText('SKAN EKRANI')).toBeNull()
  })
})
