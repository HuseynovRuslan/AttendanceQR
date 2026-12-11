// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { HourlyLeave } from '../../api/hourlyLeave'
import { HourlyLeavesAdminPage } from './HourlyLeavesAdminPage'

/**
 * The manager's «Saatlıq icazələr» screen, rendered: the figures at the top, the filters and what they send, the queue,
 * a decision with its paid/unpaid choice, the note a refusal must carry, a row somebody else decided meanwhile, one's
 * own request, the reason kept out of the table, and a leave entered at the desk from the drawer.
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
  getHourlyLeaveSummary: vi.fn(),
  approveHourlyLeave: vi.fn(),
  rejectHourlyLeave: vi.fn(),
  revokeHourlyLeave: vi.fn(),
  createHourlyLeave: vi.fn(),
  getEmployeeSelection: vi.fn(),
  getMyLocations: vi.fn(),
  getLeaveSubjects: vi.fn(),
  getStructures: vi.fn(),
}))
vi.mock('../../api/hourlyLeave', () => ({
  // A small page, so «more than one page» is a handful of rows here, not five hundred in jsdom.
  HOURLY_LEAVE_PAGE: 5,
  getHourlyLeaves: api.getHourlyLeaves,
  getHourlyLeaveSummary: api.getHourlyLeaveSummary,
  approveHourlyLeave: api.approveHourlyLeave,
  rejectHourlyLeave: api.rejectHourlyLeave,
  revokeHourlyLeave: api.revokeHourlyLeave,
  createHourlyLeave: api.createHourlyLeave,
}))
vi.mock('../../api/admin', () => ({ getEmployeeSelection: api.getEmployeeSelection, getMyLocations: api.getMyLocations }))
vi.mock('../../api/manager', () => ({ getLeaveSubjects: api.getLeaveSubjects }))
vi.mock('../../api/access', () => ({ getStructures: api.getStructures }))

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

const STAFF = [
  { id: 'e2', fullName: 'Zaur Əliyev', locationName: 'Bilgəh', isActive: true },
  { id: 'me', fullName: 'Admin Özü', locationName: 'Mərkəz', isActive: true },
  { id: 'e3', fullName: 'Köhnə İşçi', locationName: 'Bilgəh', isActive: false },
  { id: 'e1', fullName: 'Aysel Məmmədova', locationName: 'Mərdəkan', isActive: true },
]

beforeEach(() => {
  who.role = 'Admin'
  who.manage = true
  api.getHourlyLeaves.mockResolvedValue({ status: 200, data: [leave()] })
  api.getHourlyLeaveSummary.mockResolvedValue({
    status: 200, data: { date: '2026-12-11', pending: 3, approvedToday: 2, todayCount: 2, todayMinutes: 150 },
  })
  api.getMyLocations.mockResolvedValue({ status: 200, data: [] })
  api.getStructures.mockResolvedValue({ status: 200, data: { structures: [], unassigned: [] } })
})

afterEach(() => {
  cleanup()
  vi.resetAllMocks() // calls and queued answers both: a test's leftover answers must not reach the next one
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

  it('approves as unpaid, says what that costs, then reloads the list and the figures', async () => {
    api.approveHourlyLeave.mockResolvedValue({ status: 200, data: leave({ status: 'Approved', isPaid: false }) })
    render(<HourlyLeavesAdminPage />)
    fireEvent.click(await screen.findByText('Təsdiqlə'))
    expect(screen.getByText(/Həkim qəbulu/)).toBeTruthy() // the reason is beside the decision
    fireEvent.click(screen.getByRole('button', { name: 'Ödənişsiz' }))
    // Payroll deducts only the leave time not spent at work: the leave's length is the most it costs.
    expect(screen.getByText(/işləmədiyi saatlar maaşdan çıxılır — ən çoxu 2 saat.*işlədiyi saatlar silinmir/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Təsdiqlə' }))
    await waitFor(() => expect(api.approveHourlyLeave).toHaveBeenCalledWith('l1', false, undefined))
    expect(await screen.findByText('Təsdiqləndi.')).toBeTruthy()
    expect(screen.getByText(/ödənişsiz — işləmədiyi saatlar maaşdan çıxılacaq, ən çoxu 2 saat/)).toBeTruthy()
    expect(api.getHourlyLeaves).toHaveBeenCalledTimes(2)
    expect(api.getHourlyLeaveSummary).toHaveBeenCalledTimes(2)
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
    expect(screen.getByText(/Səbəbi işçi tətbiqdə görəcək/)).toBeTruthy()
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
    expect(await screen.findByText(/İcazə ləğv edildi/)).toBeTruthy()
  })

  it('a reason is not a column: it shows only when the row is opened', async () => {
    api.getHourlyLeaves.mockResolvedValue({
      status: 200, data: [leave({ status: 'Approved', isPaid: false, decidedByName: 'Leyla Hüseynova' })],
    })
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')
    const row = rowOf('Aysel Məmmədova')
    expect(within(row).getAllByText('Ödənişsiz').length).toBeGreaterThan(0)
    expect(within(row).getAllByText('Leyla Hüseynova').length).toBeGreaterThan(0)
    expect(screen.queryByText('Həkim qəbulu')).toBeNull()

    const more = within(row).getByRole('button', { name: 'Ətraflı' })
    expect(more.getAttribute('aria-expanded')).toBe('false')
    fireEvent.click(more)
    expect(screen.getByText('Həkim qəbulu')).toBeTruthy()
    expect(more.getAttribute('aria-expanded')).toBe('true')
    expect(screen.getByText(/işləmədiyi saatlar maaşdan çıxılır — ən çoxu 2 saat.*işlədiyi saatlar silinmir/)).toBeTruthy()
    fireEvent.click(more)
    expect(screen.queryByText('Həkim qəbulu')).toBeNull()
  })

  it('an observer reads the list and is offered nothing that changes it', async () => {
    who.manage = false
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')
    expect(screen.queryByText('Təsdiqlə')).toBeNull()
    expect(screen.queryByText('Rədd et')).toBeNull()
    expect(screen.queryByRole('button', { name: /İcazə yaz/ })).toBeNull()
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

  it('nothing waiting is said plainly', async () => {
    api.getHourlyLeaves.mockResolvedValue({ status: 200, data: [] })
    render(<HourlyLeavesAdminPage />)
    expect(await screen.findByText('Gözləyən müraciət yoxdur.')).toBeTruthy()
    expect(screen.getByText('0 qeyd')).toBeTruthy()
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

describe('a list longer than one page', () => {
  const page = (n: number, from = 0) => Array.from({ length: n }, (_, i) => leave({ id: `p${from + i}`, employeeName: `İşçi ${from + i}` }))

  it('says there is more, and the next page comes after the rows shown, under the same filters', async () => {
    api.getHourlyLeaves
      .mockResolvedValueOnce({ status: 200, data: page(5) })
      .mockRejectedValueOnce(new TypeError('Failed to fetch'))
      .mockResolvedValueOnce({ status: 200, data: [...page(1, 4), ...page(3, 5)] })
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('İşçi 0')
    expect(screen.getByText('5+ qeyd')).toBeTruthy()
    expect(screen.getByText(/5 qeyd göstərilir, siyahının davamı var/)).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: 'Növbəti 5 qeydi göstər' }))
    expect(await screen.findByText(/Növbəti qeydlər yüklənmədi/)).toBeTruthy()
    expect(screen.getByText('İşçi 4')).toBeTruthy() // what was shown stays

    fireEvent.click(screen.getByRole('button', { name: 'Növbəti 5 qeydi göstər' }))
    expect(await screen.findByText('İşçi 7')).toBeTruthy()
    expect(api.getHourlyLeaves).toHaveBeenLastCalledWith({ status: 'Pending', skip: 5 })
    // A row the server repeats (something changed between the pages) is not shown twice.
    expect(screen.getAllByText('İşçi 4')).toHaveLength(1)
    expect(screen.getByText('8 qeyd')).toBeTruthy()
    expect(screen.queryByRole('button', { name: /Növbəti/ })).toBeNull()
    await waitFor(() => expect(document.activeElement).toBe(within(rowOf('İşçi 5')).getByRole('button', { name: 'Ətraflı' })))
  })

  it('a filter changed meanwhile wins over the page that was on its way', async () => {
    let late!: (v: unknown) => void
    api.getHourlyLeaves
      .mockResolvedValueOnce({ status: 200, data: page(5) })
      .mockReturnValueOnce(new Promise((r) => { late = r }))
      .mockResolvedValueOnce({ status: 200, data: [leave({ id: 'r1', employeeName: 'Rədd olunan', status: 'Rejected' })] })
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('İşçi 0')
    fireEvent.click(screen.getByRole('button', { name: 'Növbəti 5 qeydi göstər' }))
    fireEvent.click(screen.getByRole('button', { name: 'Rədd edilib' }))
    expect(await screen.findByText('Rədd olunan')).toBeTruthy()
    late({ status: 200, data: page(3, 5) })
    await new Promise((r) => setTimeout(r, 0))
    expect(screen.queryByText('İşçi 5')).toBeNull()
    expect(screen.getByText('1 qeyd')).toBeTruthy()
  })
})

describe('the figures at the top', () => {
  it('are the server’s: what waits, what was granted today, and today’s hours', async () => {
    render(<HourlyLeavesAdminPage />)
    const stats = await screen.findByRole('region', { name: 'Göstəricilər' })
    await waitFor(() => expect(within(stats).getByText('3')).toBeTruthy())
    expect(within(stats).getByText('2')).toBeTruthy()
    expect(within(stats).getByText('2 saat 30 dəq')).toBeTruthy()
    expect(within(stats).getByText('2 icazə · 11.12.2026')).toBeTruthy()
  })

  it('figures the server could not give are left out, not guessed', async () => {
    api.getHourlyLeaveSummary.mockResolvedValue({ status: 500, data: { error: 'boom' } })
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Göstəricilər' })).toBeNull())
  })
})

describe('the filters', () => {
  it('a name, a structure, a branch and the pay are all sent to the server, and clear in one go', async () => {
    api.getMyLocations.mockResolvedValue({ status: 200, data: [{ id: 'b1', name: 'Mərdəkan' }, { id: 'b2', name: 'Bilgəh' }] })
    api.getStructures.mockResolvedValue({
      status: 200,
      data: {
        structures: [
          { id: 's1', name: 'Tibb xidməti', archived: false, createdAtUtc: '', locations: [{ id: 'b1', name: 'Mərdəkan', isActive: true }] },
          { id: 's0', name: 'Köhnə struktur', archived: true, createdAtUtc: '', locations: [] },
        ],
        unassigned: [],
      },
    })
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')

    const structure = await screen.findByLabelText('Struktur') as HTMLSelectElement
    expect([...structure.options].map((o) => o.textContent)).toEqual(['Bütün strukturlar', 'Tibb xidməti'])
    fireEvent.change(structure, { target: { value: 's1' } })
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenLastCalledWith(expect.objectContaining({ structureId: 's1' })))
    const branch = screen.getByLabelText('Filial') as HTMLSelectElement
    expect([...branch.options].map((o) => o.textContent)).toEqual(['Bütün filiallar', 'Mərdəkan'])

    fireEvent.change(screen.getByLabelText('Ödəniş'), { target: { value: 'unpaid' } })
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenLastCalledWith(expect.objectContaining({ paid: false })))

    fireEvent.change(screen.getByLabelText('Axtarış'), { target: { value: '  Aysel ' } })
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenLastCalledWith(
      expect.objectContaining({ q: 'Aysel', structureId: 's1', paid: false, status: 'Pending' }),
    ))

    fireEvent.click(screen.getAllByRole('button', { name: 'Filtrləri təmizlə' })[0]!)
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenLastCalledWith({ status: 'Pending' }))
  })

  it('a company without structures, or a manager, is not shown a structure filter', async () => {
    api.getMyLocations.mockResolvedValue({ status: 200, data: [{ id: 'b1', name: 'Mərdəkan' }] })
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')
    await waitFor(() => expect(api.getStructures).toHaveBeenCalled())
    expect(screen.queryByLabelText('Struktur')).toBeNull()
    expect(screen.queryByLabelText('Filial')).toBeNull() // one branch: nothing to choose between
    cleanup()

    who.role = 'Manager'
    api.getStructures.mockClear()
    api.getMyLocations.mockResolvedValue({ status: 200, data: [{ id: 'b1', name: 'Mərdəkan' }, { id: 'b2', name: 'Bilgəh' }] })
    render(<HourlyLeavesAdminPage />)
    expect(await screen.findByLabelText('Filial')).toBeTruthy()
    expect(screen.queryByLabelText('Struktur')).toBeNull()
    expect(api.getStructures).not.toHaveBeenCalled()
  })
})

describe('a leave entered at the desk', () => {
  async function openDrawer() {
    fireEvent.click(await screen.findByRole('button', { name: '+ İcazə yaz' }))
    const dialog = await screen.findByRole('dialog', { name: 'Saatlıq icazə yaz' })
    const picker = within(dialog).getByRole('combobox', { name: 'İşçi' }) as HTMLInputElement
    await waitFor(() => expect(picker.disabled).toBe(false))
    return { dialog, picker }
  }

  it('an admin searches the active staff, never themself, and picks with the keyboard', async () => {
    api.getEmployeeSelection.mockResolvedValue({ status: 200, data: STAFF })
    render(<HourlyLeavesAdminPage />)
    const { dialog, picker } = await openDrawer()
    expect(api.getLeaveSubjects).not.toHaveBeenCalled()
    expect(within(dialog).getByText('2 nəfərdən seçin — ad, soyad və ya filial yazın.')).toBeTruthy()

    fireEvent.click(picker)
    expect(within(dialog).getAllByRole('option').map((o) => o.textContent)).toEqual(['Aysel MəmmədovaMərdəkan', 'Zaur ƏliyevBilgəh'])

    fireEvent.change(picker, { target: { value: 'bilg' } }) // a branch finds its people too
    expect(within(dialog).getAllByRole('option').map((o) => o.textContent)).toEqual(['Zaur ƏliyevBilgəh'])
    fireEvent.change(picker, { target: { value: 'nobody' } })
    expect(within(dialog).getByText('Bu adla işçi tapılmadı.')).toBeTruthy()

    fireEvent.change(picker, { target: { value: 'ZAUR' } })
    fireEvent.keyDown(picker, { key: 'Enter' })
    expect(within(dialog).queryByRole('combobox')).toBeNull()
    expect(within(dialog).getByText('Zaur Əliyev')).toBeTruthy()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Dəyiş' }))
    expect(within(dialog).getByRole('combobox', { name: 'İşçi' })).toBeTruthy()
  })

  it('says what is missing, beside each field, and sends nothing until pay is chosen on purpose', async () => {
    api.getEmployeeSelection.mockResolvedValue({ status: 200, data: STAFF })
    render(<HourlyLeavesAdminPage />)
    const { dialog, picker } = await openDrawer()
    fireEvent.click(within(dialog).getByRole('button', { name: 'İcazəni yaz və təsdiqlə' }))
    expect(await within(dialog).findByText('İşçini seçin.')).toBeTruthy()
    expect(within(dialog).getByText('Başlanğıc və bitmə saatını seçin.')).toBeTruthy()
    expect(within(dialog).getByText('Ödənişli və ya ödənişsiz olduğunu seçin.')).toBeTruthy()
    expect(within(dialog).getByText('Səbəbi yazın.')).toBeTruthy()
    expect(document.activeElement).toBe(picker)
    expect(picker.getAttribute('aria-invalid')).toBe('true')
    expect(api.createHourlyLeave).not.toHaveBeenCalled()

    fireEvent.change(within(dialog).getByLabelText('Başlanğıc'), { target: { value: '10:00' } })
    fireEvent.change(within(dialog).getByLabelText('Bitmə'), { target: { value: '10:10' } })
    expect(within(dialog).getByText('İcazə ən azı 15 dəqiqə olmalıdır.')).toBeTruthy()
  })

  async function writeZaur(dialog: HTMLElement, picker: HTMLInputElement) {
    fireEvent.change(picker, { target: { value: 'zaur' } })
    fireEvent.mouseDown(within(dialog).getByRole('option'))
    fireEvent.change(within(dialog).getByLabelText('Başlanğıc'), { target: { value: '10:00' } })
    fireEvent.change(within(dialog).getByLabelText('Bitmə'), { target: { value: '11:30' } })
    fireEvent.click(within(dialog).getByRole('button', { name: 'Ödənişsiz' }))
    fireEvent.change(within(dialog).getByLabelText('Səbəb'), { target: { value: 'Bank işi' } })
  }
  const zaurs = leave({
    id: 'l7', employeeId: 'e2', employeeName: 'Zaur Əliyev', from: '10:00', to: '11:30', minutes: 90,
    isPaid: false, status: 'Approved', decidedByName: 'Admin Özü', decidedAtUtc: '2026-12-11T08:00:00Z',
  })

  it('writes the leave once, closes, and shows it under «Təsdiqlənib» — not under «Gözləyir» — marked as new', async () => {
    api.getEmployeeSelection.mockResolvedValue({ status: 200, data: STAFF })
    let answer!: (v: unknown) => void
    api.createHourlyLeave.mockReturnValue(new Promise((r) => { answer = r }))
    render(<HourlyLeavesAdminPage />)
    await screen.findByText('Aysel Məmmədova')
    fireEvent.change(screen.getByLabelText('Axtarış'), { target: { value: 'Aysel' } })
    const { dialog, picker } = await openDrawer()
    await writeZaur(dialog, picker)
    expect(within(dialog).getByText('1 saat 30 dəq')).toBeTruthy()

    const form = dialog.querySelector('form') as HTMLFormElement
    fireEvent.submit(form)
    fireEvent.submit(form) // a double click: the second must not send again
    expect(api.createHourlyLeave).toHaveBeenCalledTimes(1)
    expect(api.createHourlyLeave.mock.calls[0]![0]).toMatchObject({
      employeeId: 'e2', from: '10:00', to: '11:30', reason: 'Bank işi', isPaid: false,
    })
    expect(within(dialog).getByRole('button', { name: 'Yazılır…' })).toHaveProperty('disabled', true)

    // What the server's «Təsdiqlənib» list holds once the leave is written: the new one among the others.
    api.getHourlyLeaves.mockResolvedValue({
      status: 200, data: [leave({ id: 'l3', employeeName: 'Kamran Yusifov', status: 'Approved' }), zaurs],
    })
    answer({ status: 201, data: zaurs })
    expect(await screen.findByText('İcazə yazıldı və təsdiqləndi.')).toBeTruthy()
    expect(screen.getByText(/«Təsdiqlənib» siyahısında «Yeni» kimi vurğulanıb/)).toBeTruthy()
    expect(screen.queryByRole('dialog')).toBeNull()

    // The list moved to «Təsdiqlənib», every other filter cleared so nothing hides the new row.
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenLastCalledWith({ status: 'Approved' }))
    expect(screen.getByRole('button', { name: 'Təsdiqlənib' }).getAttribute('aria-pressed')).toBe('true')
    expect(screen.getByRole('button', { name: 'Gözləyir' }).getAttribute('aria-pressed')).toBe('false')
    expect((screen.getByLabelText('Axtarış') as HTMLInputElement).value).toBe('')
    const row = await waitFor(() => rowOf('Zaur Əliyev'))
    expect(within(row).getByText('Yeni')).toBeTruthy()
    // In its own place in the list, not pinned above it; the pending request is not in this list at all.
    const names = screen.getAllByRole('row').map((r) => r.textContent ?? '')
    expect(names.findIndex((t) => t.includes('Kamran Yusifov'))).toBeLessThan(names.findIndex((t) => t.includes('Zaur Əliyev')))
    expect(screen.queryByText('Aysel Məmmədova')).toBeNull()
    await waitFor(() => expect(document.activeElement).toBe(within(row).getByRole('button', { name: 'Ətraflı' })))
    expect(api.getHourlyLeaveSummary).toHaveBeenCalledTimes(2)

    // Any filter the user changes next ends the mark.
    fireEvent.click(screen.getByRole('button', { name: 'Hamısı' }))
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenLastCalledWith({ status: 'all' }))
    await waitFor(() => expect(within(rowOf('Zaur Əliyev')).queryByText('Yeni')).toBeNull())
  })

  it('a new leave the «Təsdiqlənib» list does not reach is still shown, marked, above it', async () => {
    api.getEmployeeSelection.mockResolvedValue({ status: 200, data: STAFF })
    api.createHourlyLeave.mockResolvedValue({ status: 201, data: zaurs })
    render(<HourlyLeavesAdminPage />)
    const { dialog, picker } = await openDrawer()
    await writeZaur(dialog, picker)
    api.getHourlyLeaves.mockResolvedValue({ status: 200, data: [leave({ id: 'l3', employeeName: 'Kamran Yusifov', status: 'Approved' })] })
    fireEvent.click(within(dialog).getByRole('button', { name: 'İcazəni yaz və təsdiqlə' }))
    await waitFor(() => expect(api.getHourlyLeaves).toHaveBeenLastCalledWith({ status: 'Approved' }))
    const row = await waitFor(() => rowOf('Zaur Əliyev'))
    expect(within(row).getByText('Yeni')).toBeTruthy()
    const names = screen.getAllByRole('row').map((r) => r.textContent ?? '')
    expect(names.findIndex((t) => t.includes('Zaur Əliyev'))).toBeLessThan(names.findIndex((t) => t.includes('Kamran Yusifov')))
  })

  it('a refusal from the server is said in words, and the form stays open', async () => {
    api.getEmployeeSelection.mockResolvedValue({ status: 200, data: [STAFF[0]] })
    api.createHourlyLeave.mockResolvedValue({ status: 400, data: { error: 'NotAWorkingDay' } })
    render(<HourlyLeavesAdminPage />)
    const { dialog, picker } = await openDrawer()
    fireEvent.change(picker, { target: { value: 'zaur' } })
    fireEvent.keyDown(picker, { key: 'Enter' })
    fireEvent.change(within(dialog).getByLabelText('Başlanğıc'), { target: { value: '10:00' } })
    fireEvent.change(within(dialog).getByLabelText('Bitmə'), { target: { value: '11:00' } })
    fireEvent.click(within(dialog).getByRole('button', { name: 'Ödənişli' }))
    fireEvent.change(within(dialog).getByLabelText('Səbəb'), { target: { value: 'Bank işi' } })
    fireEvent.click(within(dialog).getByRole('button', { name: 'İcazəni yaz və təsdiqlə' }))
    expect(await within(dialog).findByText('Seçilən gün iş günü deyil.')).toBeTruthy()
    expect(screen.getByRole('dialog')).toBeTruthy()
    expect(within(dialog).getByRole('button', { name: 'İcazəni yaz və təsdiqlə' })).toHaveProperty('disabled', false)
  })

  it('a branch manager picks from their own leave subjects, without themself, each with their branch', async () => {
    who.role = 'Manager'
    api.getLeaveSubjects.mockResolvedValue({
      status: 200,
      data: [
        { id: 'me', fullName: 'Menecer Özü', position: 'Menecer', locationName: 'Mərdəkan', isSelf: true, isColleague: true },
        { id: 'e5', fullName: 'Nərmin Qasımova', position: 'Kassir', locationName: 'Bilgəh', isSelf: false, isColleague: false },
      ],
    })
    render(<HourlyLeavesAdminPage />)
    const { dialog, picker } = await openDrawer()
    fireEvent.click(picker)
    expect(within(dialog).getAllByRole('option').map((o) => o.textContent)).toEqual(['Nərmin QasımovaBilgəh'])
    expect(api.getEmployeeSelection).not.toHaveBeenCalled()
  })

  it('Escape closes the list first and the drawer second; a half-written form survives a stray click outside', async () => {
    api.getEmployeeSelection.mockResolvedValue({ status: 200, data: STAFF })
    render(<HourlyLeavesAdminPage />)
    const { dialog, picker } = await openDrawer()
    fireEvent.change(within(dialog).getByLabelText('Səbəb'), { target: { value: 'Yarımçıq' } })
    fireEvent.click(document.querySelector('.acc-backdrop') as HTMLElement)
    expect(screen.getByRole('dialog')).toBeTruthy()

    fireEvent.change(picker, { target: { value: 'a' } })
    expect(within(dialog).getByRole('listbox')).toBeTruthy()
    fireEvent.keyDown(picker, { key: 'Escape' })
    expect(within(dialog).queryByRole('listbox')).toBeNull()
    expect(screen.getByRole('dialog')).toBeTruthy()
    fireEvent.keyDown(picker, { key: 'Escape' })
    expect(screen.queryByRole('dialog')).toBeNull()
    expect(api.createHourlyLeave).not.toHaveBeenCalled()
  })
})
