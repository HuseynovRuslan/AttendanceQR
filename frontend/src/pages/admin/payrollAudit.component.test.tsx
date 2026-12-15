// @vitest-environment jsdom
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { formatMoney } from '../../lib/money'
import { PayrollPage } from './PayrollPage'

/**
 * The independent audit of 09.12.2026, on the payroll screen:
 * - AUD-05: kept scans and records a scan set aside, still waiting for a person, are said above the table, in a column
 *   of their own and on the line — the money is the line's as before, and the final label stays;
 * - RQ-07: a line with no hire date says so where the date would stand, and the warning above the table counts those
 *   lines and says what a period of several months pays.
 * The clock is Tuesday 8 December 2026, 08:00 in Bakı.
 */

const net = vi.hoisted(() => ({
  payroll: (() => null) as (path: string) => unknown,
}))

vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  apiRequest: vi.fn(async (path: string) => {
    if (path.startsWith('/api/reports/payroll?')) return { status: 200, data: net.payroll(path) }
    if (path === '/api/reports/my-locations') return { status: 200, data: [] }
    return { status: 404, data: null }
  }),
}))
vi.mock('../../components/EmployeeLink', () => ({
  EmployeeLink: ({ name }: { name: string }) => <>{name}</>,
}))

const DEC8_MORNING = new Date('2026-12-08T04:00:00Z')

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(DEC8_MORNING)
})
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

function line(over: Record<string, unknown> = {}) {
  return {
    employeeId: 'e1', employeeName: 'Gözləyən', locationName: 'Mərkəz', monthlySalary: 660,
    scheduledDays: 22, workDays: 20, absentDays: 1, leaveDays: 0, tripDays: 0, permissionDays: 0, overtimeHours: 0,
    earlyLeaveHours: 0, earlyArriveHours: 0, perDay: 30, deduction: 30, payable: 630, normDays: 22, accrued: 660,
    hireDate: '2024-03-01', notes: null, months: null, missingDayRows: 0,
    ...over,
  }
}

function report(path: string, over: Record<string, unknown> = {}) {
  const q = new URLSearchParams(path.split('?')[1])
  return {
    from: q.get('from'), to: q.get('to'), scopeLabel: 'Bütün filiallar', rows: [line()],
    totalMonthlySalary: 660, totalDeduction: 30, totalPayable: 630, totalAccrued: 660,
    actualTo: q.get('to'), forecastFrom: null, partialScope: false, finalPayroll: true,
    ...over,
  }
}

const cell = (label: string, row = 0) =>
  document.querySelectorAll(`tbody td[data-label="${label}"]`)[row]?.textContent

function renderPage() {
  render(
    <MemoryRouter>
      <PayrollPage />
    </MemoryRouter>,
  )
}

describe('payroll screen: decisions still waiting (AUD-05)', () => {
  it('says them above the table, in their own column and on the line — the money and the final label as before', async () => {
    net.payroll = (path) =>
      report(path, {
        rows: [
          line({ notes: ['PendingDecisions'], pendingKeptScans: 1, pendingReviews: 2, pendingDecisions: 3 }),
          line({ employeeId: 'e2', employeeName: 'Sakit', absentDays: 0, deduction: 0, payable: 660 }),
        ],
        totalDeduction: 30, totalPayable: 1290, totalAccrued: 1320, totalMonthlySalary: 1320,
        totalPendingDecisions: 3,
      })
    renderPage()

    await waitFor(() => expect(screen.getByTestId('pending-decisions-warning')).toBeTruthy())
    const warning = screen.getByTestId('pending-decisions-warning').textContent!
    expect(warning).toContain('Diqqət: 1 işçi üzrə gözləyən qərar var')
    expect(warning).toContain('(3 qərar: saxlanılmış skan və ya yoxlama gözləyən qeyd) — yekun ödənişdən əvvəl yoxlayın.')
    expect(warning).toContain('«Ödəniləcək» dəyişə bilər; maaş qaydası dəyişməyib')
    const link = screen.getByRole('link', { name: '«Problemlər» → «Saxlanılmış skanlar» və «Yoxlama gözləyən qeydlər»' })
    expect(link.getAttribute('href')).toBe('/admin/problems')

    // The column: the count on the line that has decisions, nothing on the other; the total under it.
    expect(screen.getByRole('columnheader', { name: 'Gözləyən qərar' })).toBeTruthy()
    expect(cell('Gözləyən qərar', 0)).toBe('3')
    expect(cell('Gözləyən qərar', 1)).toBe('')
    expect(screen.getByTestId('pending-decisions-total').textContent).toBe('3')

    // The line's own words — the sheet's «Qeyd».
    expect(
      screen.getByText(
        '3 qərar gözlənilir (1 saxlanılmış skan, 2 yoxlama gözləyən qeyd) — qərar veriləndə gün yenidən hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın',
      ),
    ).toBeTruthy()

    // The money is the report's — 30 ₼ off, 630 ₼ to pay — and nothing is blocked: still the final payroll, still exportable.
    expect(cell('Çıxılan', 0)).toBe(formatMoney(30))
    expect(cell('Ödəniləcək', 0)).toBe(formatMoney(630))
    expect(screen.getByTestId('payroll-final')).toBeTruthy()
    expect((screen.getByRole('button', { name: /Excel export/ }) as HTMLButtonElement).disabled).toBe(false)
  })

  it('says nothing of the kind when nothing waits', async () => {
    net.payroll = (path) => report(path)
    renderPage()

    await waitFor(() => expect(cell('Ödəniləcək', 0)).toBe(formatMoney(630)))
    expect(screen.queryByTestId('pending-decisions-warning')).toBeNull()
    expect(screen.queryByRole('columnheader', { name: 'Gözləyən qərar' })).toBeNull()
  })
})

describe('payroll screen: no hire date (RQ-07)', () => {
  it('says where the date would stand that none is entered, and counts those lines above the table', async () => {
    net.payroll = (path) =>
      report(path, {
        rows: [
          line({ employeeId: 'a', employeeName: 'Tarixsiz', hireDate: null, notes: ['EmploymentUnknown'], deduction: 0, payable: 660 }),
          line({ employeeId: 'b', employeeName: 'Yeni', hireDate: null, notes: ['NoHireDate'], deduction: 0, payable: 660 }),
          line({ employeeId: 'c', employeeName: 'Tarixli', notes: null }),
        ],
      })
    renderPage()

    await waitFor(() => expect(screen.getByTestId('employment-unknown-warning')).toBeTruthy())
    expect(screen.getAllByTestId('hire-date-missing').map((x) => x.textContent)).toEqual([
      'İşə qəbul: qeyd olunmayıb',
      'İşə qəbul: qeyd olunmayıb',
    ])
    expect(screen.getByText('İşə qəbul: 01.03.2024')).toBeTruthy()
    const warning = screen.getByTestId('employment-unknown-warning').textContent!
    expect(warning).toContain('Diqqət: 2 işçinin əmək müddəti məlum deyil.')
    expect(warning).toContain('2 işçinin işə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən (01.12.2026) işləmiş sayılır')
    expect(warning).toContain('o cümlədən 1 nəfərin hesabı dövrün ortasında aktivləşib')
    expect(warning).not.toContain('ayı əhatə edir')
    expect(warning).toContain('Tarixlər avtomatik təxmin edilmir')
    // The money is the report's.
    expect(cell('Ödəniləcək', 0)).toBe(formatMoney(660))
  })

  it('says, over two months, that the months before a start are paid too — on the warning and on the line', async () => {
    net.payroll = (path) =>
      report(path, {
        from: '2026-11-01', to: '2026-12-31', actualTo: '2026-12-08', forecastFrom: '2026-12-09',
        rows: [
          line({
            employeeName: 'Yeni İşçi', hireDate: null, notes: ['NoHireDate'], accrued: 1320, deduction: 0, payable: 1320,
            months: [
              { year: 2026, month: 11, normDays: 21, paidDays: 21, absentDays: 0, unpaidWorkingDays: 0, perDay: 31.43, accrued: 660, deduction: 0 },
              { year: 2026, month: 12, normDays: 22, paidDays: 22, absentDays: 0, unpaidWorkingDays: 0, perDay: 30, accrued: 660, deduction: 0 },
            ],
          }),
        ],
        totalPayable: 1320, totalAccrued: 1320,
      })
    renderPage()

    await waitFor(() => expect(screen.getByTestId('employment-unknown-warning')).toBeTruthy())
    const warning = screen.getByTestId('employment-unknown-warning').textContent!
    expect(warning).toContain('Dövr 2 ayı əhatə edir: işə qəbul tarixi olmayan işçi sonrakı ayda işə başlayıbsa, əvvəlki aylar da ödənilir.')
    expect(warning).toContain('dövrün əvvəlindən (01.11.2026) işləmiş sayılır')
    expect(screen.getByText(/dövr 2 ayı əhatə edir — işə sonrakı ayda başlayıbsa, əvvəlki aylar da ödənilir$/)).toBeTruthy()
    expect(cell('Ödəniləcək', 0)).toBe(formatMoney(1320))
  })
})
