// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

/**
 * «Saxlanılmış skanlar» (08.12.2026, the owner's rule: no real scan is lost in silence) — the scans the system could not
 * decide by itself, kept as they came. A person decides each: dismissed, made the stretch's arrival or exit, or written
 * as a new stretch — always with a reason, and the server's refusal said in words.
 */
const world = vi.hoisted(() => ({
  kept: [] as unknown[],
  decision: { status: 200, data: { resolved: 'k1' } } as { status: number; data: unknown },
  decided: [] as unknown[],
  photoAsked: [] as string[],
}))

vi.mock('../../api/attendance', async (original) => ({
  ...(await original<typeof import('../../api/attendance')>()),
  getKeptScans: async () => ({ status: 200, data: world.kept }),
  resolveKeptScan: async (keptScanId: string, outcome: string, reason: string, checkOutAtUtc?: string) => {
    world.decided.push({ keptScanId, outcome, reason, checkOutAtUtc })
    return world.decision
  },
  fetchKeptScanPhoto: async (id: string) => {
    world.photoAsked.push(id)
    return new Blob([new Uint8Array([0xff, 0xd8])], { type: 'image/jpeg' })
  },
}))
vi.mock('../../components/EmployeeLink', () => ({ EmployeeLink: ({ name }: { name: string }) => <span>{name}</span> }))

import { KeptScansCard } from './KeptScansCard'

/** 19:00 in Baku on the 6th, after a 08:00–17:00 day. */
const AFTER_DAY = {
  keptScanId: 'k1', employeeId: 'e1', employeeName: 'Bağban', locationName: 'Mərkəz', attendanceDate: '2026-12-06',
  scanAtUtc: '2026-12-06T15:00:00Z', receivedAtUtc: '2026-12-07T05:00:00Z', offline: true, offlineFlags: null,
  reason: 'AfterDayClosed', hasPhoto: true, accuracyMeters: 12, mockLocation: false, qrless: false,
  related: {
    recordId: 'r1', attendanceDate: '2026-12-06', checkInAtUtc: '2026-12-06T04:00:00Z', checkOutAtUtc: '2026-12-06T13:00:00Z',
    voided: false,
  },
  canCheckIn: false, canCheckOut: true, decidable: true,
}
/** An offline 07:55 tap that came after the 08:20 arrival on the books. */
const BEFORE_ARRIVAL = {
  ...AFTER_DAY, keptScanId: 'k2', reason: 'OutOfOrder', scanAtUtc: '2026-12-06T03:55:00Z', hasPhoto: false,
  related: { ...AFTER_DAY.related, checkInAtUtc: '2026-12-06T04:20:00Z', checkOutAtUtc: null },
  canCheckIn: true, canCheckOut: false,
}

async function giveReason(text: string) {
  fireEvent.change(await screen.findByPlaceholderText('Və ya öz sözlərinizlə yazın…'), { target: { value: text } })
  fireEvent.click(screen.getByRole('button', { name: 'Təsdiq et' }))
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-12-08T08:00:00Z'))
  Object.assign(world, { kept: [], decision: { status: 200, data: { resolved: 'k1' } }, decided: [], photoAsked: [] })
  // jsdom has no object URLs.
  URL.createObjectURL = vi.fn(() => 'blob:selfie')
  URL.revokeObjectURL = vi.fn()
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe('«Saxlanılmış skanlar»', () => {
  it('is hidden when nothing waits', async () => {
    const { container } = render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    await waitFor(() => expect(container.textContent).toBe(''))
  })

  it('lists each with why it was kept, how it came and the stretch it belongs to', async () => {
    world.kept = [AFTER_DAY, BEFORE_ARRIVAL]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)

    expect(await screen.findByText(/Saxlanılmış skanlar — 2/)).toBeTruthy()
    expect(screen.getByText(/Günün bütün blokları artıq bağlanmışdı/)).toBeTruthy()
    expect(screen.getByText(/qeyddəki girişdən ƏVVƏL edilib/)).toBeTruthy()
    expect(screen.getAllByText(/oflayn · çatıb/)).toHaveLength(2)
    expect(screen.getAllByText('GPS ±12 m')).toHaveLength(2)
    // Only the decisions its time can make are offered.
    expect(screen.getAllByRole('button', { name: 'Çıxış et' })).toHaveLength(1)
    expect(screen.getAllByRole('button', { name: 'Giriş et' })).toHaveLength(1)
    expect(screen.getAllByRole('button', { name: 'Yeni blok' })).toHaveLength(2)
  })

  it('shows the selfie on request, fetched with the admin\'s token', async () => {
    world.kept = [AFTER_DAY]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: 'Şəkil' }))

    expect(await screen.findByAltText('Bağban — skanın şəkli')).toBeTruthy()
    expect(world.photoAsked).toEqual(['k1'])
  })

  it('makes the earlier offline tap the arrival, with a reason, and takes the row off the list', async () => {
    world.kept = [BEFORE_ARRIVAL]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: 'Giriş et' }))
    await giveReason('İnternetsiz idi, 07:55-də gəlib')

    await waitFor(() => expect(world.decided).toEqual([
      { keptScanId: 'k2', outcome: 'CheckIn', reason: 'İnternetsiz idi, 07:55-də gəlib', checkOutAtUtc: undefined },
    ]))
    await waitFor(() => expect(screen.queryByText(/Saxlanılmış skanlar/)).toBeNull())
  })

  it('writes a new stretch with the exit typed for it', async () => {
    world.kept = [AFTER_DAY]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    fireEvent.change(await screen.findByLabelText('Bağban — yeni blokun çıxış vaxtı (istəyə görə)'),
      { target: { value: '2026-12-06T22:00' } })
    fireEvent.click(screen.getByRole('button', { name: 'Yeni blok' }))
    await giveReason('Axşam əlavə iş')

    await waitFor(() => expect(world.decided).toEqual([
      { keptScanId: 'k1', outcome: 'NewStretch', reason: 'Axşam əlavə iş', checkOutAtUtc: '2026-12-06T18:00:00.000Z' },
    ]))
  })

  it('dismisses with a reason and no time', async () => {
    world.kept = [AFTER_DAY]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: 'Rədd et' }))
    await giveReason('Səhv təkrar skan')

    await waitFor(() => expect(world.decided).toEqual([
      { keptScanId: 'k1', outcome: 'Dismiss', reason: 'Səhv təkrar skan', checkOutAtUtc: undefined },
    ]))
  })

  it('says the server\'s refusal in words and keeps the row', async () => {
    world.kept = [AFTER_DAY]
    world.decision = { status: 400, data: { error: 'OverlapsAnotherRecord' } }
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)
    fireEvent.click(await screen.findByRole('button', { name: 'Yeni blok' }))
    await giveReason('Əlavə iş')

    expect(await screen.findByText(/başqa qeydi ilə üst-üstə düşür/)).toBeTruthy()
    expect(screen.getByText(/Saxlanılmış skanlar — 1/)).toBeTruthy()
  })

  it('a row the caller may not decide says who must, and offers no buttons', async () => {
    world.kept = [{ ...AFTER_DAY, decidable: false }]
    render(<MemoryRouter><KeptScansCard /></MemoryRouter>)

    expect(await screen.findByText('Admin qərar verməlidir')).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Rədd et' })).toBeNull()
  })
})
