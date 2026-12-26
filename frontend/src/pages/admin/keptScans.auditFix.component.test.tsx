// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * «Saxlanılmış skanlar» after the independent audit of 09.12.2026: the one-step decision for a queued arrival the live exit
 * overtook («Gəliş idi — qeyddəki giriş çıxışdır», AUD-14), the names of the newer reasons, and a selfie offered only to
 * whoever may open it (AUD-02).
 */
const world = vi.hoisted(() => ({
  kept: [] as unknown[],
  decision: { status: 200, data: { resolved: 'k3' } } as { status: number; data: unknown },
  decided: [] as unknown[],
  loads: 0,
  holds: {} as Record<string, boolean>,
}))

vi.mock('../../api/attendance', async (original) => ({
  ...(await original<typeof import('../../api/attendance')>()),
  getKeptScans: async () => {
    world.loads++
    return { status: 200, data: world.kept }
  },
  resolveKeptScan: async (keptScanId: string, outcome: string, reason: string, checkOutAtUtc?: string) => {
    world.decided.push({ keptScanId, outcome, reason, checkOutAtUtc })
    return world.decision
  },
  fetchKeptScanPhoto: async () => new Blob([new Uint8Array([0xff, 0xd8])], { type: 'image/jpeg' }),
}))
vi.mock('../../auth/AccessContext', () => ({
  useHolds: (permission: string, legacy: boolean) => world.holds[permission] ?? legacy,
}))
vi.mock('../../components/EmployeeLink', () => ({ EmployeeLink: ({ name }: { name: string }) => <span>{name}</span> }))

import { KeptScansCard, keptWhy } from './KeptScansCard'
import type { KeptScanRow } from '../../api/attendance'

const LABEL = 'Gəliş idi — qeyddəki giriş çıxışdır'

/** 08:55 in Baku, queued; the live 18:05 exit came first and is on the books as the arrival of an open stretch. */
const OVERTAKEN = {
  keptScanId: 'k3', employeeId: 'e1', employeeName: 'Bağban', locationName: 'Mərkəz', attendanceDate: '2026-12-06',
  scanAtUtc: '2026-12-06T04:55:00Z', receivedAtUtc: '2026-12-06T14:10:00Z', offline: true, offlineFlags: null,
  reason: 'OutOfOrder', hasPhoto: true, accuracyMeters: 12, mockLocation: false, qrless: false,
  related: {
    recordId: 'r3', attendanceDate: '2026-12-06', checkInAtUtc: '2026-12-06T14:05:00Z', checkOutAtUtc: null, voided: false,
  },
  canCheckIn: false, canCheckOut: false, canCheckInAndOut: true, decidable: true,
}
/** A night: 19:58 on the 6th queued; the 08:02 exit on the 7th is on the books as that morning's arrival. */
const ACROSS_NIGHT = {
  ...OVERTAKEN, keptScanId: 'k4', scanAtUtc: '2026-12-06T15:58:00Z',
  related: { ...OVERTAKEN.related, recordId: 'r4', attendanceDate: '2026-12-07', checkInAtUtc: '2026-12-07T04:02:00Z' },
}

async function giveReason(text: string) {
  fireEvent.change(await screen.findByPlaceholderText('Və ya öz sözlərinizlə yazın…'), { target: { value: text } })
  fireEvent.click(screen.getByRole('button', { name: 'Təsdiq et' }))
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-08T08:00:00Z'))
  Object.assign(world, { kept: [], decision: { status: 200, data: { resolved: 'k3' } }, decided: [], loads: 0, holds: {} })
  URL.createObjectURL = vi.fn(() => 'blob:selfie')
  URL.revokeObjectURL = vi.fn()
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('«Saxlanılmış skanlar» — the audit fixes', () => {
  it('offers «Gəliş idi» only where the server hints it, and sends it with a reason and no time', async () => {
    world.kept = [OVERTAKEN, { ...OVERTAKEN, keptScanId: 'k5', canCheckInAndOut: false }]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)

    const buttons = await screen.findAllByRole('button', { name: LABEL })
    expect(buttons).toHaveLength(1)
    fireEvent.click(buttons[0])
    // Said before it is written: the open record itself gets both times.
    expect(await screen.findByText(/qeyd belə olacaq — giriş .*08:55.*, çıxış .*18:05/)).toBeTruthy()
    await giveReason('08:55-də gəlib, internet yox idi')

    await waitFor(() => expect(world.decided).toEqual([
      { keptScanId: 'k3', outcome: 'CheckInAndOut', reason: '08:55-də gəlib, internet yox idi', checkOutAtUtc: undefined },
    ]))
    await waitFor(() => expect(screen.getByText(/Saxlanılmış skanlar — 1/)).toBeTruthy())
  })

  it('across a night says the evening is written and the morning record voided', async () => {
    world.kept = [ACROSS_NIGHT]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: LABEL }))

    expect(await screen.findByText(/gününə blok yazılacaq — giriş .*19:58.*, çıxış .*08:02.*açıq qeyd ləğv ediləcək/)).toBeTruthy()
  })

  it('says a refusal in words and reloads the list when the stretch is no longer open', async () => {
    world.kept = [OVERTAKEN]
    world.decision = { status: 409, data: { error: 'RecordNotOpen' } }
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: LABEL }))
    await giveReason('Gəliş idi')

    expect(await screen.findByText(/Qeydin çıxışı artıq yazılıb/)).toBeTruthy()
    await waitFor(() => expect(world.loads).toBe(2))
  })

  it('names the newer reasons', () => {
    const row = (reason: string) => ({ ...OVERTAKEN, reason }) as unknown as KeptScanRow
    expect(keptWhy(row('CheckOutDeferred'))).toMatch(/^Təxirə salınmış çıxışın ilk skanı/)
    expect(keptWhy(row('TooSoonAfterArrival'))).toMatch(/^Girişdən 5 dəqiqə ərzində skan/)
    expect(keptWhy(row('ClockAhead'))).toMatch(/^Telefonun saatı irəli idi \(vaxt təxminidir\)/)
  })

  it('offers no selfie where the server says the caller may not open it', async () => {
    world.kept = [{ ...OVERTAKEN, hasPhoto: false }]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)

    expect(await screen.findByText(/Saxlanılmış skanlar — 1/)).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Şəkil' })).toBeNull()
  })

  it('offers no selfie to whoever lacks the selfie right, and offers it to whoever holds it', async () => {
    world.kept = [OVERTAKEN]
    world.holds = { 'attendance.photos.view': false }
    const { unmount } = render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    expect(await screen.findByText(/Saxlanılmış skanlar — 1/)).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Şəkil' })).toBeNull()
    unmount()

    world.holds = { 'attendance.photos.view': true }
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    expect(await screen.findByRole('button', { name: 'Şəkil' })).toBeTruthy()
  })
})
