// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { HourlyLeave } from '../../api/hourlyLeave'
import { HourlyLeavesAdminPage } from './HourlyLeavesAdminPage'

/**
 * The manager's «Saatlıq icazələr» screen, rendered: the queue, a decision with its paid/unpaid choice, the note a
 * refusal must carry, a row somebody else decided meanwhile, one's own request, and a leave entered at the desk.
 * Only the network and the signed-in person are fake.
 */

const who = vi.hoisted(() => ({ role: 'Admin' as 'Admin' | 'Manager', manage: true }))

vi.mock('../../auth/AuthContext', () => ({ useAuth: () => ({ employeeId: 'me', role: who.role }) }))
vi.mock('../../auth/AccessContext', () => ({
  useScopedRole: () => who.role,
  useHolds: () => who.manage,
}))
vi.mock('../../components/EmployeeLink', () => ({ EmployeeLink: ({ name }: { name: string }) => <span>{name}</span> }))

const api = vi.hoisted(() => ({
  getHourlyLeaves: vi.fn(),
  approveHourlyLeave: vi.fn(),
  rejectHourlyLeave: vi.fn(),
  revokeHourlyLeave: vi.fn(),
  createHourlyLeave: vi.fn(),
  getEmployeeSelection: vi.fn(),
  getLeaveSubjects: vi.fn(),
}))
vi.mock('../../api/hourlyLeave', () => ({
  getHourlyLeaves: api.getHourlyLeaves,
  approveHourlyLeave: api.approveHourlyLeave,
  rejectHourlyLeave: api.rejectHourlyLeave,
  revokeHourlyLeave: api.revokeHourlyLeave,
  createHourlyLeave: api.createHourlyLeave,
}))
vi.mock('../../api/admin', () => ({ getEmployeeSelection: api.getEmployeeSelection }))
vi.mock('../../api/manager', () => ({ getLeaveSubjects: api.getLeaveSubjects }))

function leave(over: Partial<HourlyLeave> = {}): HourlyLeave {
  return {
    id: 'l1', employeeId: 'e1', employeeName: 'Aysel Məmmədova', locationName: 'Mərdəkan filialı', date: '2026-12-08',
    from: '12:00', to: '14:00', minutes: 120, isPaid: true, reason: 'Həkim qəbulu', status: 'Pending',
    createdAtUtc: '2026-12-07T08:00:00Z', requestedByName: null, decidedByName: null, decidedAtUtc: null,
    decisionNote: null, own: false, ...over,
  }
}

function rowOf(name: string): HTMLElement {
  return screen.getByText(name).closest('tr') as HTMLElement
}

beforeEach(() => {
  who.role = 'Admin'
  who.manage = true
  api.getHourlyLeaves.mockResolvedValue({ status: 200, data: [leave()] })
})

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
})

describe('the hourly leave queue', () => {
  it('opens on what waits, and offers no decision on one’s own request', async () => {
    api.getHourlyLeaves.mockResolvedValue({
      status: 200,
      data: [leave(), leave({ id: 'l2', employeeId: 'me', employeeName: 'Rəhbərin özü', own: true })],
    })
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')
    expect(api.getHourlyLeaves).toHaveBeenCalledWith({ status: 'Pending', from: undefined, to: undefined })
    expect(within(rowOf('Aysel Məmmədova')).getByText('Təsdiqlə')).toBeTruthy()
    const own = rowOf('Rəhbərin özü')
    expect(within(own).queryByText('Təsdiqlə')).toBeNull()
    expect(within(own).getByText(/Sizin müraciətiniz/)).toBeTruthy()
  })

  it('approves as unpaid, says what that costs, then reloads', async () => {
    api.approveHourlyLeave.mockResolvedValue({ status: 200, data: leave({ status: 'Approved', isPaid: false }) })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('Təsdiqlə'))
    fireEvent.click(screen.getByText('Ödənişsiz'))
    expect(screen.getByText(/2 saat maaşdan çıxılacaq/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Təsdiqlə' }))
    await waitFor(() => expect(api.approveHourlyLeave).toHaveBeenCalledWith('l1', false, undefined))
    expect(await screen.findByText('Təsdiqləndi.')).toBeTruthy()
    expect(api.getHourlyLeaves).toHaveBeenCalledTimes(2)
  })

  it('a refusal must say why — nothing is sent without it', async () => {
    api.rejectHourlyLeave.mockResolvedValue({ status: 200, data: leave({ status: 'Rejected' }) })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('Rədd et'))
    fireEvent.click(screen.getByRole('button', { name: 'Rədd et' }))
    expect(await screen.findByText(/Rədd etmə səbəbini yazın/)).toBeTruthy()
    expect(api.rejectHourlyLeave).not.toHaveBeenCalled()
    fireEvent.change(screen.getByLabelText('Səbəb (işçi görəcək)'), { target: { value: '  Növbədə adam yoxdur  ' } })
    fireEvent.click(screen.getByRole('button', { name: 'Rədd et' }))
    await waitFor(() => expect(api.rejectHourlyLeave).toHaveBeenCalledWith('l1', 'Növbədə adam yoxdur'))
    expect(await screen.findByText('Rədd edildi.')).toBeTruthy()
  })

  it('a request somebody else decided meanwhile: says so and reloads, instead of a dead end', async () => {
    api.approveHourlyLeave.mockResolvedValue({ status: 409, data: { error: 'AlreadyDecided' } })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('Təsdiqlə'))
    fireEvent.click(screen.getByRole('button', { name: 'Təsdiqlə' }))
    expect(await screen.findByText('Bu müraciət artıq həll olunub.')).toBeTruthy()
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenCalledTimes(2))
    expect(screen.queryByText('Bağla')).toBeNull()
  })

  it('an approved leave can be revoked, with a reason', async () => {
    api.getHourlyLeaves.mockResolvedValue({ status: 200, data: [leave({ status: 'Approved', decidedByName: 'Admin' })] })
    api.revokeHourlyLeave.mockResolvedValue({ status: 200, data: leave({ status: 'Revoked' }) })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('Ləğv et'))
    expect(screen.getByText(/yenidən iş vaxtı sayılır/)).toBeTruthy()
    fireEvent.change(screen.getByLabelText('Səbəb (işçi görəcək)'), { target: { value: 'Səhv yazılıb' } })
    fireEvent.click(screen.getByRole('button', { name: 'Ləğv et' }))
    await waitFor(() => expect(api.revokeHourlyLeave).toHaveBeenCalledWith('l1', 'Səhv yazılıb'))
  })

  it('an observer reads the list and is offered nothing that changes it', async () => {
    who.manage = false
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')
    expect(screen.queryByText('Təsdiqlə')).toBeNull()
    expect(screen.queryByText('Rədd et')).toBeNull()
    expect(screen.queryByText('İcazə yaz')).toBeNull()
  })

  it('switched off for the company: says so, and that nothing written before changes', async () => {
    api.getHourlyLeaves.mockResolvedValue({ status: 403, data: { error: 'FeatureDisabled', feature: 'hourly_leave' } })
    render(<HourlyLeavesAdminPage />)
    expect(await screen.findByText(/aktiv deyil\. Əvvəl yazılmış icazələr və hesabatlar dəyişmir/)).toBeTruthy()
  })

  it('a list that did not load says so — never an empty «nothing waits»', async () => {
    api.getHourlyLeaves.mockRejectedValueOnce(new TypeError('Failed to fetch'))
    render(<HourlyLeavesAdminPage />)
    expect(await screen.findByText(/Siyahı yüklənmədi/)).toBeTruthy()
    expect(screen.queryByText('Gözləyən müraciət yoxdur.')).toBeNull()
    fireEvent.click(screen.getByText('Yenidən cəhd et'))
    expect(await screen.findByText('Aysel Məmmədova')).toBeTruthy()
  })

  it('only the newest filter’s answer lands, however the answers arrive', async () => {
    let slow!: (v: unknown) => void
    api.getHourlyLeaves
      .mockReturnValueOnce(new Promise((r) => { slow = r }))
      .mockResolvedValueOnce({ status: 200, data: [leave({ id: 'l9', employeeName: 'Hamısından biri', status: 'Rejected' })] })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(screen.getByRole('button', { name: 'Hamısı' }))
    expect(await screen.findByText('Hamısından biri')).toBeTruthy()
    slow({ status: 200, data: [leave({ employeeName: 'Köhnə cavab' })] })
    await new Promise((r) => setTimeout(r, 0))
    expect(screen.queryByText('Köhnə cavab')).toBeNull()
    expect(api.getHourlyLeaves).toHaveBeenLastCalledWith({ status: 'all', from: undefined, to: undefined })
  })
})

describe('a leave entered at the desk', () => {
  it('an admin picks from the active staff, never themself; the choice of pay is sent', async () => {
    api.getEmployeeSelection.mockResolvedValue({
      status: 200,
      data: [
        { id: 'e2', fullName: 'Zaur Əliyev', locationName: 'Bilgəh', isActive: true },
        { id: 'me', fullName: 'Admin Özü', locationName: 'Mərkəz', isActive: true },
        { id: 'e3', fullName: 'Köhnə İşçi', locationName: 'Bilgəh', isActive: false },
        { id: 'e1', fullName: 'Aysel Məmmədova', locationName: 'Mərdəkan', isActive: true },
      ],
    })
    api.createHourlyLeave.mockResolvedValue({ status: 201, data: leave({ status: 'Approved' }) })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('İcazə yaz'))
    const picker = await screen.findByLabelText('İşçi') as HTMLSelectElement
    await waitFor(() => expect(picker.disabled).toBe(false))
    const names = [...picker.options].map((o) => o.textContent)
    expect(names).toEqual(['İşçini seçin', 'Aysel Məmmədova — Mərdəkan', 'Zaur Əliyev — Bilgəh'])
    expect(api.getLeaveSubjects).not.toHaveBeenCalled()

    fireEvent.click(screen.getByRole('button', { name: 'İcazəni yaz' }))
    expect(await screen.findByText('İşçini seçin.')).toBeTruthy()

    fireEvent.change(picker, { target: { value: 'e2' } })
    fireEvent.change(screen.getByLabelText('Başlanğıc'), { target: { value: '10:00' } })
    fireEvent.change(screen.getByLabelText('Bitmə'), { target: { value: '11:30' } })
    fireEvent.change(screen.getByLabelText('Səbəb'), { target: { value: 'Bank işi' } })
    expect(screen.getByText('1 saat 30 dəq')).toBeTruthy()
    const form = screen.getByText('Saatlıq icazə yaz').closest('form') as HTMLElement
    fireEvent.click(within(form).getByRole('button', { name: 'Ödənişsiz' }))
    fireEvent.click(screen.getByRole('button', { name: 'İcazəni yaz' }))
    await waitFor(() => expect(api.createHourlyLeave).toHaveBeenCalledTimes(1))
    expect(api.createHourlyLeave.mock.calls[0]![0]).toMatchObject({
      employeeId: 'e2', from: '10:00', to: '11:30', reason: 'Bank işi', isPaid: false,
    })
    expect(await screen.findByText(/İcazə yazıldı və təsdiqləndi/)).toBeTruthy()
  })

  it('a branch manager picks from their own leave subjects, without themself', async () => {
    who.role = 'Manager'
    api.getLeaveSubjects.mockResolvedValue({
      status: 200,
      data: [
        { id: 'me', fullName: 'Menecer Özü', position: 'Menecer', isSelf: true, isColleague: true },
        { id: 'e5', fullName: 'Nərmin Qasımova', position: 'Kassir', isSelf: false, isColleague: false },
      ],
    })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('İcazə yaz'))
    const picker = await screen.findByLabelText('İşçi') as HTMLSelectElement
    await waitFor(() => expect(picker.disabled).toBe(false))
    expect([...picker.options].map((o) => o.textContent)).toEqual(['İşçini seçin', 'Nərmin Qasımova — Kassir'])
    expect(api.getEmployeeSelection).not.toHaveBeenCalled()
  })

  it('a refusal from the server is said in words, and the form stays open', async () => {
    api.getEmployeeSelection.mockResolvedValue({
      status: 200, data: [{ id: 'e2', fullName: 'Zaur Əliyev', locationName: 'Bilgəh', isActive: true }],
    })
    api.createHourlyLeave.mockResolvedValue({ status: 400, data: { error: 'NotAWorkingDay' } })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('İcazə yaz'))
    const picker = await screen.findByLabelText('İşçi') as HTMLSelectElement
    await waitFor(() => expect(picker.disabled).toBe(false))
    fireEvent.change(picker, { target: { value: 'e2' } })
    fireEvent.change(screen.getByLabelText('Başlanğıc'), { target: { value: '10:00' } })
    fireEvent.change(screen.getByLabelText('Bitmə'), { target: { value: '11:00' } })
    fireEvent.change(screen.getByLabelText('Səbəb'), { target: { value: 'Bank işi' } })
    fireEvent.click(screen.getByRole('button', { name: 'İcazəni yaz' }))
    expect(await screen.findByText('Seçilən gün iş günü deyil.')).toBeTruthy()
    expect(screen.getByText('Saatlıq icazə yaz')).toBeTruthy()
  })
})
