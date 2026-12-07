// @vitest-environment jsdom
import { cleanup, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { AttendanceReport, EmployeeReportRow, PayrollReport, PayrollRow } from '../../api/admin'
import { PayrollPage } from './PayrollPage'
import { ReportsPage } from './ReportsPage'

/**
 * Hourly leave on the two screens an accountant reads: its columns appear only for a period that has some, worked
 * hours stay presence only, and the payroll says the unpaid hours are already inside «Çıxılan».
 */

const api = vi.hoisted(() => ({ getSummary: vi.fn(), getPayroll: vi.fn() }))
vi.mock('../../api/admin', () => ({
  getMyLocations: vi.fn(async () => ({ status: 200, data: [] })),
  getSummary: api.getSummary,
  getPayroll: api.getPayroll,
  downloadReportExcel: vi.fn(),
  downloadPayrollExcel: vi.fn(),
}))
vi.mock('../../components/EmployeeLink', () => ({ EmployeeLink: ({ name }: { name: string }) => <span>{name}</span> }))

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
})

function reportRow(name: string, over: Partial<EmployeeReportRow> = {}): EmployeeReportRow {
  return {
    employeeId: name, employeeName: name, locationName: 'Ofis', workDays: 20, lateCount: 0, absentDays: 0,
    incompleteDays: 0, totalWorkedHours: 158, overtimeHours: 0, earlyLeaveHours: 0, earlyArriveHours: 0, leaveDays: 0,
    tripDays: 0, permissionDays: 0, ...over,
  }
}

function attendance(rows: EmployeeReportRow[]): AttendanceReport {
  const sum = (k: keyof EmployeeReportRow) => rows.reduce((t, r) => t + (Number(r[k]) || 0), 0)
  return {
    from: '2026-12-01', to: '2026-12-31', scopeLabel: 'Bütün filiallar', rows,
    totals: {
      workDays: sum('workDays'), lateCount: 0, absentDays: 0, incompleteDays: 0, totalWorkedHours: sum('totalWorkedHours'),
      overtimeHours: 0, earlyLeaveHours: 0, earlyArriveHours: 0, leaveDays: 0, tripDays: 0, permissionDays: 0,
      hourlyLeaveHours: sum('hourlyLeaveHours'), paidLeaveHours: sum('paidLeaveHours'),
      unpaidLeaveHours: sum('unpaidLeaveHours'), payableHours: sum('payableHours') || sum('totalWorkedHours'),
    },
  } as AttendanceReport
}

function payRow(name: string, over: Partial<PayrollRow> = {}): PayrollRow {
  return {
    employeeId: name, employeeName: name, locationName: 'Ofis', monthlySalary: 1000, scheduledDays: 22, workDays: 22,
    absentDays: 0, leaveDays: 0, tripDays: 0, permissionDays: 0, overtimeHours: 0, earlyLeaveHours: 0,
    earlyArriveHours: 0, perDay: 45.45, deduction: 0, payable: 1000, ...over,
  }
}

function payroll(rows: PayrollRow[]): PayrollReport {
  return {
    from: '2026-12-01', to: '2026-12-31', scopeLabel: 'Bütün filiallar', rows,
    totalMonthlySalary: rows.length * 1000, totalDeduction: rows.reduce((t, r) => t + r.deduction, 0),
    totalPayable: rows.reduce((t, r) => t + r.payable, 0),
  }
}

const headers = () => screen.getAllByRole('columnheader').map((h) => h.textContent)

describe('hourly leave on the report screen', () => {
  it('a period without any keeps the table as it was', async () => {
    api.getSummary.mockResolvedValue({ status: 200, data: attendance([reportRow('Aysel'), reportRow('Zaur')]) })
    render(<ReportsPage />)
    await screen.findByText('Aysel')
    expect(headers()).not.toContain('Saatlıq icazə')
    expect(headers()).not.toContain('Ödənişə hesablanan')
  })

  it('a period with some shows leave beside the worked hours, and what counts towards pay', async () => {
    api.getSummary.mockResolvedValue({
      status: 200,
      data: attendance([
        reportRow('Aysel', { hourlyLeaveHours: 4, paidLeaveHours: 2, unpaidLeaveHours: 1.5, payableHours: 160 }),
        reportRow('Zaur', { totalWorkedHours: 150, payableHours: 150 }),
      ]),
    })
    render(<ReportsPage />)
    const aysel = (await screen.findByText('Aysel')).closest('tr') as HTMLElement
    expect(headers().slice(-4)).toEqual(['Saatlıq icazə', 'Ödənişli icazə', 'Ödənişsiz icazə', 'Ödənişə hesablanan'])
    const cell = (label: string) => aysel.querySelector(`td[data-label="${label}"]`)!.textContent
    expect(cell('Ümumi saat')).toBe('158 saat')
    expect(cell('Saatlıq icazə')).toBe('4 saat')
    expect(cell('Ödənişli icazə')).toBe('2 saat')
    expect(cell('Ödənişsiz icazə')).toBe('1 saat 30 dəq')
    expect(cell('Ödənişə hesablanan')).toBe('160 saat')
  })
})

describe('hourly leave on the payroll screen', () => {
  it('a period without any: no columns and no note', async () => {
    api.getPayroll.mockResolvedValue({ status: 200, data: payroll([payRow('Aysel')]) })
    render(<PayrollPage />)
    await screen.findByText('Aysel')
    expect(headers()).not.toContain('Saatlıq icazə')
    expect(screen.queryByText(/artıq daxildir/)).toBeNull()
  })

  it('a period with some: the hours, and the note that the unpaid part is already deducted', async () => {
    api.getPayroll.mockResolvedValue({
      status: 200,
      data: payroll([payRow('Aysel', { hourlyLeaveHours: 3, unpaidLeaveHours: 1, deduction: 5.68, payable: 994.32 }), payRow('Zaur')]),
    })
    render(<PayrollPage />)
    const aysel = (await screen.findByText('Aysel')).closest('tr') as HTMLElement
    expect(headers().slice(-2)).toEqual(['Saatlıq icazə', 'Ödənişsiz icazə *'])
    expect(within(aysel).getByText('3 saat')).toBeTruthy()
    expect(within(aysel).getByText('1 saat')).toBeTruthy()
    expect(screen.getByText(/«Çıxılan» məbləğinə artıq daxildir/)).toBeTruthy()
  })
})
