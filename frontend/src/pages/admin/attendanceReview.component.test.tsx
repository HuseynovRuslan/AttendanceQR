// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * 08.12.2026, the owner's items 1–3, on the admin's screens:
 *  • «Yoxlama gözləyən qeydlər» — what a scan set aside instead of deleting a morning or closing a stretch past 28 hours:
 *    a person types the real end (the server holds it to the hand-typed limits) or decides it was nothing;
 *  • «Ləğv et» on the doubtful offline list is offered only for a closed record of a past day — the server refuses the rest.
 */
const world = vi.hoisted(() => ({
  review: [] as unknown[],
  suspects: [] as unknown[],
  /** What the server answers to a review decision. */
  decision: { status: 200, data: { resolved: 'r1' } } as { status: number; data: unknown },
  decided: [] as unknown[],
}))

vi.mock('../../api/attendance', async (original) => ({
  ...(await original<typeof import('../../api/attendance')>()),
  getReviewRecords: async () => ({ status: 200, data: world.review }),
  resolveReview: async (recordId: string, outcome: string, reason: string, checkOutAtUtc?: string) => {
    world.decided.push({ recordId, outcome, reason, checkOutAtUtc })
    return world.decision
  },
  reviewOfflineRecord: async () => ({ status: 200, data: {} }),
  voidFraudRecord: async () => ({ status: 200, data: {} }),
}))
vi.mock('../../api/admin', async (original) => ({
  ...(await original<typeof import('../../api/admin')>()),
  getOfflineSuspects: async () => ({ status: 200, data: world.suspects }),
}))
// The person's name as plain text — the link's access rules are not what this is about.
vi.mock('../../components/EmployeeLink', () => ({ EmployeeLink: ({ name }: { name: string }) => <span>{name}</span> }))

import { AttendanceReviewCard } from './AttendanceReviewCard'
import { OfflineSuspectsCard } from './OfflineSuspectsCard'

const PARKED = {
  recordId: 'r1', employeeId: 'e1', employeeName: 'Gecə Gözətçisi', locationName: 'Anbar', attendanceDate: '2026-12-06',
  reason: 'MorningParked', checkInAtUtc: '2026-12-06T05:00:00Z', checkOutAtUtc: '2026-12-06T05:00:00Z',
  proposedCheckOutAtUtc: '2026-12-06T16:05:00Z', raisedAtUtc: '2026-12-06T16:05:01Z', voided: true, pendingClaim: true,
  decidable: true,
}
const DEFERRED = {
  ...PARKED, recordId: 'r2', reason: 'CheckOutDeferred', checkOutAtUtc: null, proposedCheckOutAtUtc: '2026-12-07T08:30:00Z',
  voided: false, pendingClaim: false,
}

async function giveReason(text: string) {
  fireEvent.change(await screen.findByPlaceholderText('Və ya öz sözlərinizlə yazın…'), { target: { value: text } })
  fireEvent.click(screen.getByRole('button', { name: 'Təsdiq et' }))
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-08T08:00:00Z')) // 12:00 in Baku, the 8th
  Object.assign(world, { review: [], suspects: [], decision: { status: 200, data: { resolved: 'r1' } }, decided: [] })
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('«Yoxlama gözləyən qeydlər»', () => {
  it('is hidden when nothing waits', async () => {
    const { container } = render(<MemoryRouter><AttendanceReviewCard /></MemoryRouter>)
    await waitFor(() => expect(container.textContent).toBe(''))
  })

  it('lists both kinds with why, and the claim the person filed', async () => {
    world.review = [PARKED, DEFERRED]
    render(<MemoryRouter><AttendanceReviewCard /></MemoryRouter>)

    expect(await screen.findByText(/Yoxlama gözləyən qeydlər — 2/)).toBeTruthy()
    expect(screen.getByText(/Səhər silinmədi — kənara qoyuldu/)).toBeTruthy()
    expect(screen.getByText(/28 saatdan uzun edərdi/)).toBeTruthy()
    expect(screen.getByText(/«çıxışı unutdum» sorğusu var/)).toBeTruthy()
  })

  it('writes the real end typed in, with a reason, and takes the row off the list', async () => {
    world.review = [PARKED]
    render(<MemoryRouter><AttendanceReviewCard /></MemoryRouter>)
    fireEvent.change(await screen.findByLabelText('Gecə Gözətçisi — real çıxış vaxtı'), { target: { value: '2026-12-06T17:00' } })
    fireEvent.click(screen.getByRole('button', { name: 'Çıxışı yaz' }))
    await giveReason('Telefonu söndü, 17:00-da çıxıb')

    await waitFor(() => expect(world.decided).toHaveLength(1))
    expect(world.decided[0]).toEqual({
      recordId: 'r1', outcome: 'CheckOut', reason: 'Telefonu söndü, 17:00-da çıxıb', checkOutAtUtc: '2026-12-06T13:00:00.000Z',
    })
    await waitFor(() => expect(screen.queryByText(/Yoxlama gözləyən qeydlər/)).toBeNull())
  })

  it('asks for the time before anything is sent', async () => {
    world.review = [PARKED]
    render(<MemoryRouter><AttendanceReviewCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: 'Çıxışı yaz' }))

    expect(await screen.findByText('Real çıxış vaxtını yazın.')).toBeTruthy()
    expect(world.decided).toHaveLength(0)
  })

  it('says the server\'s refusal in words, and keeps the row', async () => {
    world.review = [DEFERRED]
    world.decision = { status: 400, data: { error: 'SpanTooLong' } }
    render(<MemoryRouter><AttendanceReviewCard /></MemoryRouter>)
    fireEvent.change(await screen.findByLabelText('Gecə Gözətçisi — real çıxış vaxtı'), { target: { value: '2026-12-07T12:30' } })
    fireEvent.click(screen.getByRole('button', { name: 'Çıxışı yaz' }))
    await giveReason('Gec təhvil')

    expect(await screen.findByText(/28 saatdan uzun ola bilməz/)).toBeTruthy()
    expect(screen.getByText(/Yoxlama gözləyən qeydlər — 1/)).toBeTruthy()
  })

  it('«Heç nə» decides it without a time', async () => {
    world.review = [PARKED]
    render(<MemoryRouter><AttendanceReviewCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: 'Heç nə' }))
    await giveReason('Gecənin çıxışının təkrarı idi')

    await waitFor(() => expect(world.decided).toEqual([
      { recordId: 'r1', outcome: 'Dismiss', reason: 'Gecənin çıxışının təkrarı idi', checkOutAtUtc: undefined },
    ]))
  })

  it('a row the caller may not decide says who must, and offers no buttons', async () => {
    world.review = [{ ...PARKED, decidable: false }]
    render(<MemoryRouter><AttendanceReviewCard /></MemoryRouter>)

    expect(await screen.findByText('Admin qərar verməlidir')).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Çıxışı yaz' })).toBeNull()
  })
})

describe('«Ləğv et» on the doubtful offline list (item 2)', () => {
  const ROW = {
    recordId: 'o1', employeeId: 'e1', employeeName: 'Oflayn İşçi', locationName: 'Anbar', date: '2026-12-06',
    checkInAtUtc: '2026-12-06T05:00:00Z', checkInReceivedAtUtc: '2026-12-07T05:00:00Z', checkInFlags: ['LateSync'],
    checkOutAtUtc: '2026-12-06T13:00:00Z', checkOutReceivedAtUtc: null, checkOutFlags: [], manualBy: null, isOwn: false,
  }

  it('is offered for a closed record of a past day', async () => {
    world.suspects = [ROW]
    render(<MemoryRouter><OfflineSuspectsCard /></MemoryRouter>)
    expect(await screen.findByRole('button', { name: 'Ləğv et' })).toBeTruthy()
  })

  it('is not offered for an open record — the card says when it can be', async () => {
    world.suspects = [{ ...ROW, checkOutAtUtc: null }]
    render(<MemoryRouter><OfflineSuspectsCard /></MemoryRouter>)
    expect(await screen.findByText('Ləğv: çıxış yazılandan və gün bitəndən sonra')).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Ləğv et' })).toBeNull()
    expect(screen.getByRole('button', { name: 'Yoxlanıldı' })).toBeTruthy()
  })

  it('is not offered for today\'s record, closed or not', async () => {
    world.suspects = [{ ...ROW, date: '2026-12-08', checkInAtUtc: '2026-12-08T05:00:00Z', checkOutAtUtc: '2026-12-08T07:00:00Z' }]
    render(<MemoryRouter><OfflineSuspectsCard /></MemoryRouter>)
    expect(await screen.findByText('Ləğv: gün bitəndən sonra')).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Ləğv et' })).toBeNull()
  })
})
