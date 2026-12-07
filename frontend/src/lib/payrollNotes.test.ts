import { describe, expect, it } from 'vitest'
import { absentCell, isPayrollWarning, monthBounds, payrollNoteText, PAYROLL_NOTE_TEXT, unpaidCell } from './payrollNotes'

describe('payroll notes', () => {
  it('words every code the backend sends, and passes an unknown one through', () => {
    for (const code of Object.keys(PAYROLL_NOTE_TEXT)) expect(payrollNoteText(code)).not.toBe(code)
    expect(payrollNoteText('SomethingNew')).toBe('SomethingNew')
  })

  it('treats only «Prorated» as information', () => {
    expect(isPayrollWarning('Prorated')).toBe(false)
    expect(isPayrollWarning('NoHireDate')).toBe(true)
    expect(isPayrollWarning('NoTerminationDate')).toBe(true)
  })
})

describe('unpaid cell (DAT-002)', () => {
  it('shows the charged working days beside the calendar days when they differ', () => {
    // Monday to Sunday of unpaid leave: seven days on the tabel, five of them charged.
    expect(unpaidCell({ unpaidDays: 7, unpaidWorkingDays: 5 })).toBe('7 (5 iş günü)')
  })
  it('shows one number when every unpaid day was a working day, or the backend is older', () => {
    expect(unpaidCell({ unpaidDays: 5, unpaidWorkingDays: 5 })).toBe('5')
    expect(unpaidCell({ unpaidDays: 3 })).toBe('3')
    expect(unpaidCell({})).toBe('0')
  })
})

describe('absent cell', () => {
  it('says how many absences were charged when some fall outside the employment', () => {
    expect(absentCell({ absentDays: 3, deductedAbsentDays: 1 })).toBe('3 (1 çıxılıb)')
    expect(absentCell({ absentDays: 2, deductedAbsentDays: 2 })).toBe('2')
    expect(absentCell({ absentDays: 2 })).toBe('2')
  })
})

describe('month bounds', () => {
  it('gives the whole calendar month, leap years included', () => {
    expect(monthBounds('2026-12-01')).toEqual({ from: '2026-12-01', to: '2026-12-31' })
    expect(monthBounds('2028-02-01')).toEqual({ from: '2028-02-01', to: '2028-02-29' })
    expect(monthBounds('2026-02-01')).toEqual({ from: '2026-02-01', to: '2026-02-28' })
    expect(monthBounds('2026-04-01')).toEqual({ from: '2026-04-01', to: '2026-04-30' })
  })
})
