// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { formatMoney } from '../../lib/money'
import { PayrollPage } from './PayrollPage'

/**
 * Decision list Q-12 on screen. Somebody who moved branch mid-month is paid their whole salary in each branch's table: a
 * branch's table pays the days whose row is at the other branch as days with no row. The server counts those days for
 * every line (`otherBranchDays`); the page warns whenever a line has any — in ANY scope: a branch picked, and a manager's
 * «Hamısı», which reaches only their own branches — and marks the line. The company-wide report flags nothing. The money
 * on screen is the server's, untouched.
 */

const net = vi.hoisted(() => ({
  calls: [] as string[],
  payroll: (() => null) as (path: string) => unknown,
  locations: [] as unknown[],
}))

vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn(async (path: string) => {
    net.calls.push(path)
    if (path.startsWith('/api/reports/payroll?')) return { status: 200, data: net.payroll(path) }
    if (path === '/api/reports/my-locations') return { status: 200, data: net.locations }
    return { status: 404, data: null }
  }),
}))
// The name cell links to the profile through the auth context; the payroll's own logic is what is under test here.
vi.mock('../../components/EmployeeLink', () => ({
  EmployeeLink: ({ name }: { name: string }) => <>{name}</>,
}))

/** 08:00 in Bakı (UTC+4) on Tuesday 8 December 2026. */
const DEC8_MORNING = new Date('2026-12-08T04:00:00Z')

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(DEC8_MORNING)
  net.calls = []
  net.locations = []
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

function line(over: Record<string, unknown> = {}) {
  return {
    employeeId: 'stays', employeeName: 'Yerində Qalan', locationName: 'Mərkəz', monthlySalary: 600,
    scheduledDays: 22, workDays: 22, absentDays: 0, leaveDays: 0, tripDays: 0, permissionDays: 0, overtimeHours: 0,
    earlyLeaveHours: 0, earlyArriveHours: 0, perDay: 27.27, deduction: 0, payable: 600, normDays: 22, accrued: 600,
    notes: null, months: null, missingDayRows: 0, otherBranchDays: 0,
    ...over,
  }
}

/** The task's example in A's table: at A to 15 December, at B from the 16th — paid in full here, and in B's table. */
const moved = () =>
  line({
    employeeId: 'moved', employeeName: 'Köçən İşçi', workDays: 11,
    notes: ['MissingDayRows', 'OtherBranchDays'], missingDayRows: 11, otherBranchDays: 16,
  })

function report(path: string, over: Record<string, unknown> = {}) {
  const q = new URLSearchParams(path.split('?')[1])
  return {
    from: q.get('from'), to: q.get('to'), scopeLabel: 'All locations', rows: [line()],
    totalMonthlySalary: 600, totalDeduction: 0, totalPayable: 600, totalAccrued: 600,
    actualTo: q.get('to'), forecastFrom: null, partialScope: false,
    ...over,
  }
}

const warning = () => screen.queryByTestId('other-branch-warning')
const markedRows = () => Array.from(document.querySelectorAll('tr[data-other-branch="true"]'))
const payrollCalls = () => net.calls.filter((c) => c.startsWith('/api/reports/payroll?'))

describe('payroll: a salary another branch counts too (decision list Q-12)', () => {
  it('flags nothing on the company-wide report', async () => {
    net.payroll = (path) => report(path, { rows: [line({ employeeId: 'moved', employeeName: 'Köçən İşçi' }), line()] })
    render(<PayrollPage />)

    await waitFor(() => expect(screen.getByText('Köçən İşçi')).toBeTruthy())
    expect(warning()).toBeNull()
    expect(markedRows()).toHaveLength(0)
    expect(screen.queryByText('Başqa filialda da')).toBeNull()
  })

  it('warns and marks the line when one branch is picked — and the coarser old hint yields to it', async () => {
    net.locations = [{ id: 'A', name: 'Mərkəz' }]
    net.payroll = (path) =>
      path.includes('locationId=A')
        ? report(path, { scopeLabel: 'Location A', partialScope: true, rows: [moved(), line()], totalPayable: 1200 })
        : report(path)
    render(<PayrollPage />)
    await waitFor(() => expect(screen.getByRole('option', { name: 'Mərkəz' })).toBeTruthy())
    expect(warning()).toBeNull()

    fireEvent.change(screen.getByRole('combobox'), { target: { value: 'A' } })
    fireEvent.click(screen.getByRole('button', { name: 'Yüklə' }))

    await waitFor(() => expect(warning()).not.toBeNull())
    expect(payrollCalls().slice(-1)[0]).toContain('locationId=A')
    const text = warning()!.textContent!
    expect(text).toContain('Diqqət: 1 işçinin maaşı başqa filialın cədvəlində də hesablanır.')
    expect(text).toContain('Hesabat bir filial üzrə açılıb — şirkət üzrə ümumi hesabat deyil.')
    expect(text).toContain('Bu işçilərin maaşını yalnız şirkət üzrə ümumi hesabatdan (bütün filiallar) ödəyin')
    expect(text).toContain('maaş iki dəfə ödənilər')
    expect(warning()!.getAttribute('role')).toBe('alert')
    // Counts only — the other branch is never named.
    expect(text).not.toContain('Novxan')
    // The precise warning stands in for the old «Filial seçilib.» hint (which still speaks for an older backend).
    expect(screen.queryByText(/Filial seçilib\./)).toBeNull()

    // The line: marked on the name and the amount, with the reason under the name — the money as the server sent it.
    const rows = markedRows()
    expect(rows).toHaveLength(1)
    const row = rows[0]!
    expect(row.textContent).toContain('Köçən İşçi')
    expect(row.textContent).toContain('Başqa filialda da')
    expect(row.textContent).toContain(
      '16 gün başqa filialda qeydə alınıb — maaş o filialın cədvəlində də hesablanır; yalnız şirkət üzrə ümumi hesabatdan ödəyin',
    )
    const pay = row.querySelector('td[data-label="Ödəniləcək"]') as HTMLElement
    expect(pay.textContent).toBe(formatMoney(600))
    expect(pay.getAttribute('title')).toContain('yalnız şirkət üzrə ümumi hesabatdan ödəyin')
    // The person who never left is not marked.
    const stays = Array.from(document.querySelectorAll('tbody tr')).find((r) => r.textContent?.includes('Yerində Qalan'))!
    expect(stays.getAttribute('data-other-branch')).toBeNull()
    expect(stays.textContent).not.toContain('Başqa filialda da')
  })

  it("warns in a manager's «Hamısı», which reaches only their own branches", async () => {
    net.payroll = (path) =>
      report(path, { scopeLabel: 'Managed locations', partialScope: true, rows: [moved(), line()], totalPayable: 1200 })
    render(<PayrollPage />)

    await waitFor(() => expect(warning()).not.toBeNull())
    // No branch was picked: this is the page's own «Hamısı».
    expect(payrollCalls()[0]).not.toContain('locationId')
    expect(warning()!.textContent).toContain(
      'Bu hesabat yalnız sizə açıq olan filialları əhatə edir — şirkət üzrə ümumi hesabat deyil.',
    )
    expect(warning()!.textContent).toContain('yalnız şirkət üzrə ümumi hesabatdan (bütün filiallar) ödəyin')
    expect(markedRows()).toHaveLength(1)
    expect(markedRows()[0]!.textContent).toContain('Köçən İşçi')
  })

  it('counts every flagged person and marks each line', async () => {
    net.payroll = (path) =>
      report(path, {
        partialScope: true,
        rows: [moved(), line({ employeeId: 'm2', employeeName: 'İkinci Köçən', otherBranchDays: 4, notes: ['OtherBranchDays'] }), line()],
      })
    render(<PayrollPage />)

    await waitFor(() => expect(warning()).not.toBeNull())
    expect(warning()!.textContent).toContain('Diqqət: 2 işçinin maaşı başqa filialın cədvəlində də hesablanır.')
    expect(markedRows()).toHaveLength(2)
    expect(screen.getByText(/^4 gün başqa filialda qeydə alınıb/)).toBeTruthy()
  })

  it('says nothing when the report covers part of the company but nobody has days elsewhere', async () => {
    net.payroll = (path) => report(path, { scopeLabel: 'Managed locations', partialScope: true, rows: [line()] })
    render(<PayrollPage />)

    await waitFor(() => expect(screen.getByText('Yerində Qalan')).toBeTruthy())
    expect(warning()).toBeNull()
    expect(markedRows()).toHaveLength(0)
  })
})

describe('payroll: the final pay comes only from the company-level «Hamısı» (item 4 of 08.12.2026)', () => {
  const finalBanner = () => screen.queryByTestId('payroll-final')
  const branchView = () => screen.queryByTestId('payroll-branch-view')

  it('the company-level «Hamısı» says it is the final payroll', async () => {
    net.payroll = (path) => report(path, { finalPayroll: true })
    render(<PayrollPage />)

    await waitFor(() => expect(finalBanner()).not.toBeNull())
    expect(finalBanner()!.textContent).toContain('Yekun maaş hesabatı')
    expect(branchView()).toBeNull()
  })

  it('a branch picked says it is a branch view and not the final pay — whether anybody moved or not', async () => {
    net.locations = [{ id: 'A', name: 'Mərkəz' }]
    net.payroll = (path) => path.includes('locationId=A')
      ? report(path, { scopeLabel: 'Location A', partialScope: true, finalPayroll: false })
      : report(path, { finalPayroll: true })
    render(<PayrollPage />)
    await waitFor(() => expect(screen.getByRole('option', { name: 'Mərkəz' })).toBeTruthy())

    fireEvent.change(screen.getByRole('combobox'), { target: { value: 'A' } })
    fireEvent.click(screen.getByRole('button', { name: 'Yüklə' }))

    await waitFor(() => expect(branchView()).not.toBeNull())
    const text = branchView()!.textContent!
    expect(text).toContain('Filial üzrə baxış — yekun ödəniş deyil.')
    expect(text).toContain('Yekun maaş yalnız şirkət üzrə «Hamısı» hesabatından')
    expect(text).toContain('filial cədvəllərini toplamayın')
    expect(branchView()!.getAttribute('role')).toBe('alert')
    expect(finalBanner()).toBeNull()
    // The money as the server sent it.
    expect(screen.getByText('Yerində Qalan')).toBeTruthy()
  })

  it("a manager's «Hamısı» is a branch view too — even one that reaches every branch", async () => {
    net.payroll = (path) => report(path, { scopeLabel: 'Managed locations', partialScope: false, finalPayroll: false })
    render(<PayrollPage />)

    await waitFor(() => expect(branchView()).not.toBeNull())
    expect(finalBanner()).toBeNull()
  })

  it('an older backend that does not say is read by the old signs', async () => {
    net.payroll = (path) => report(path, { partialScope: false })
    render(<PayrollPage />)

    await waitFor(() => expect(finalBanner()).not.toBeNull())
  })
})
