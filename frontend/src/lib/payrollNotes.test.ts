import { describe, expect, it } from 'vitest'
import {
  absentCell,
  actualPeriodText,
  hasForecast,
  isEmploymentUnknown,
  isHireDateUnknown,
  isOtherBranch,
  isPayrollWarning,
  monthBounds,
  monthsSpanned,
  payrollNoteText,
  PAYROLL_NOTE_TEXT,
  pendingDecisionCount,
  pendingDecisionParts,
  unknownEmploymentCount,
  unpaidCell,
} from './payrollNotes'

describe('payroll notes', () => {
  it('words every code the backend sends, and passes an unknown one through', () => {
    for (const code of Object.keys(PAYROLL_NOTE_TEXT)) expect(payrollNoteText(code)).not.toBe(code)
    expect(payrollNoteText('SomethingNew')).toBe('SomethingNew')
  })

  it('treats only «Prorated» as information', () => {
    expect(isPayrollWarning('Prorated')).toBe(false)
    expect(isPayrollWarning('NoHireDate')).toBe(true)
    expect(isPayrollWarning('NoTerminationDate')).toBe(true)
    expect(isPayrollWarning('EmploymentUnknown')).toBe(true)
    expect(isPayrollWarning('MissingDayRows')).toBe(true)
  })

  it('says how many working days have no row, as the sheet does', () => {
    expect(payrollNoteText('MissingDayRows', { missingDayRows: 18 })).toBe(
      '18 iş günü üçün davamiyyət qeydi yoxdur — maaşa daxildir, çıxılmayıb (tabeldə «Q» görünə bilər), yoxlayın',
    )
    // Without the count (an older backend), the general sentence.
    expect(payrollNoteText('MissingDayRows')).toBe(PAYROLL_NOTE_TEXT.MissingDayRows)
    expect(payrollNoteText('MissingDayRows', { missingDayRows: 0 })).toBe(PAYROLL_NOTE_TEXT.MissingDayRows)
  })

  it('says how many days of a recorded unpaid leave went unrowed and uncharged (decision Q-19)', () => {
    expect(payrollNoteText('UnpaidLeaveWithoutDays', { unpaidLeaveWithoutDayRows: 14 })).toBe(
      '14 keçmiş iş günü qeydə alınmış ödənişsiz məzuniyyətə düşür, amma gün qeydi yoxdur (məs. deaktiv hesab) — maaşa daxildir, çıxılmayıb, yoxlayın',
    )
    expect(payrollNoteText('UnpaidLeaveWithoutDays')).toBe(PAYROLL_NOTE_TEXT.UnpaidLeaveWithoutDays)
  })
})

describe('a salary another branch counts too (decision list Q-12)', () => {
  it('says how many days have a row at another branch, and to pay from the company-wide report — as the sheet does', () => {
    // The same sentences as ExcelReportExporter.PayrollNoteText (PayrollBranchScopeTests pins the sheet's).
    expect(payrollNoteText('OtherBranchDays', { otherBranchDays: 16 })).toBe(
      '16 gün başqa filialda qeydə alınıb — maaş o filialın cədvəlində də hesablanır; yalnız şirkət üzrə ümumi hesabatdan ödəyin',
    )
    expect(PAYROLL_NOTE_TEXT.OtherBranchDays).toBe(
      'Dövrdə başqa filialda qeydə alınmış günlər var — maaş o filialın cədvəlində də hesablanır; yalnız şirkət üzrə ümumi hesabatdan ödəyin',
    )
    // Without the count (an older backend), the general sentence.
    expect(payrollNoteText('OtherBranchDays')).toBe(PAYROLL_NOTE_TEXT.OtherBranchDays)
    expect(payrollNoteText('OtherBranchDays', { otherBranchDays: 0 })).toBe(PAYROLL_NOTE_TEXT.OtherBranchDays)
    expect(isPayrollWarning('OtherBranchDays')).toBe(true)
  })

  it('marks a line only when it has days at another branch', () => {
    expect(isOtherBranch({ otherBranchDays: 16 })).toBe(true)
    expect(isOtherBranch({ otherBranchDays: 0 })).toBe(false)
    expect(isOtherBranch({})).toBe(false)
  })
})

describe('unknown employment period (round 2, item 3)', () => {
  it('counts a line with no hire date, or a switched-off account with no leaving date — never «Prorated»', () => {
    expect(isEmploymentUnknown('EmploymentUnknown')).toBe(true)
    expect(isEmploymentUnknown('NoHireDate')).toBe(true)
    expect(isEmploymentUnknown('NoTerminationDate')).toBe(true)
    expect(isEmploymentUnknown('Prorated')).toBe(false)
    expect(isEmploymentUnknown('MissingDayRows')).toBe(false)
    expect(
      unknownEmploymentCount([
        { notes: ['EmploymentUnknown'] },
        { notes: ['Prorated'] },
        { notes: ['NoTerminationDate', 'MissingDayRows'] },
        { notes: null },
        {},
      ]),
    ).toBe(2)
  })
})

describe('decisions still waiting (independent audit 09.12.2026, AUD-05)', () => {
  it('says how many decisions wait and in which list, as the sheet does', () => {
    // The same sentence as ExcelReportExporter.PayrollNoteText (PayrollAuditRegressionTests pins the sheet's).
    expect(payrollNoteText('PendingDecisions', { pendingKeptScans: 1, pendingReviews: 2, pendingDecisions: 3 })).toBe(
      '3 qərar gözlənilir (1 saxlanılmış skan, 2 yoxlama gözləyən qeyd) — qərar veriləndə gün yenidən hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın',
    )
    expect(payrollNoteText('PendingDecisions', { pendingKeptScans: 1, pendingReviews: 0 })).toBe(
      '1 qərar gözlənilir (1 saxlanılmış skan) — qərar veriləndə gün yenidən hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın',
    )
    // Without the count, the general sentence.
    expect(payrollNoteText('PendingDecisions')).toBe(PAYROLL_NOTE_TEXT.PendingDecisions)
    expect(payrollNoteText('PendingDecisions', { pendingKeptScans: 0, pendingReviews: 0 })).toBe(PAYROLL_NOTE_TEXT.PendingDecisions)
    expect(isPayrollWarning('PendingDecisions')).toBe(true)
  })

  it('counts a line’s decisions from the total, or from its two parts on their own', () => {
    expect(pendingDecisionCount({ pendingKeptScans: 1, pendingReviews: 2, pendingDecisions: 3 })).toBe(3)
    expect(pendingDecisionCount({ pendingKeptScans: 2, pendingReviews: 1 })).toBe(3)
    expect(pendingDecisionCount({})).toBe(0)
    expect(pendingDecisionParts({ pendingKeptScans: 0, pendingReviews: 4 })).toBe('4 yoxlama gözləyən qeyd')
  })
})

describe('no hire date (RQ-07)', () => {
  it('says the hire date is not entered and the line counts from the period’s start, asking for a check', () => {
    expect(PAYROLL_NOTE_TEXT.EmploymentUnknown).toBe(
      'İşə qəbul tarixi qeyd olunmayıb — əmək müddəti məlum deyil; dövrün əvvəlindən işləmiş sayılır, maaş belə hesablanıb (tarix təxmin edilmir) — yoxlayın',
    )
    // The same sentences as ExcelReportExporter.PayrollNoteText (PayrollAuditRegressionTests pins the sheet's).
    expect(PAYROLL_NOTE_TEXT.NoHireDate).toBe(
      'İşə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən işləmiş sayılır, halbuki hesab dövrün ortasında aktivləşib və ya ilk davamiyyət dövrün ortasındadır (yeni işçi ola bilər); maaş dövrün əvvəlindən hesablanıb — yoxlayın, tarixi işçi profilində daxil edin',
    )
    expect(PAYROLL_NOTE_TEXT.PendingDecisions).toBe(
      'Qərar gözlənilir (saxlanılmış skan / yoxlama gözləyən qeyd) — qərar veriləndə gün yenidən hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın',
    )
  })

  it('says, over several months, that the months before a start are paid too — one month says nothing of it', () => {
    const twoMonths = { months: [{}, {}] as never }
    expect(payrollNoteText('NoHireDate', twoMonths)).toBe(
      `${PAYROLL_NOTE_TEXT.NoHireDate}; dövr 2 ayı əhatə edir — işə sonrakı ayda başlayıbsa, əvvəlki aylar da ödənilir`,
    )
    expect(payrollNoteText('NoHireDate', { months: [{}] as never })).toBe(PAYROLL_NOTE_TEXT.NoHireDate)
    expect(payrollNoteText('NoHireDate')).toBe(PAYROLL_NOTE_TEXT.NoHireDate)
  })

  it('knows the hire-date notes and how many months a period touches', () => {
    expect(isHireDateUnknown('NoHireDate')).toBe(true)
    expect(isHireDateUnknown('EmploymentUnknown')).toBe(true)
    expect(isHireDateUnknown('NoTerminationDate')).toBe(false)
    expect(monthsSpanned('2026-12-01', '2026-12-31')).toBe(1)
    expect(monthsSpanned('2026-11-01', '2026-12-31')).toBe(2)
    expect(monthsSpanned('2026-12-15', '2027-01-14')).toBe(2)
  })
})

describe('what the figures cover (round 2, item 1)', () => {
  it('says nothing for a period that is over', () => {
    expect(actualPeriodText({ from: '2026-11-01', to: '2026-11-30', actualTo: '2026-11-30', forecastFrom: null })).toBeNull()
  })
  it('says the money stops at today and the forecast is apart', () => {
    const text = actualPeriodText({ from: '2026-12-01', to: '2026-12-31', actualTo: '2026-12-08', forecastFrom: '2026-12-09' })
    expect(text).toContain('Faktiki hesablama: 01.12.2026 — 08.12.2026 (bu günə qədər)')
    expect(text).toContain('09.12.2026 — 31.12.2026 üçün proqnoz')
    expect(text).toContain('daxil deyil')
  })
  it('says a period still to come has no actual figures — and, with no line to forecast, no forecast either', () => {
    // The lines are the people with day rows in the period; a period that has not begun has none (the review, 2026-12:
    // it used to promise «yalnız proqnoz var (aşağıda)» above an empty forecast totalling 0 ₼).
    const notStarted = { from: '2027-01-01', to: '2027-01-31', actualTo: null, forecastFrom: '2027-01-01', rows: [] }
    const text = actualPeriodText(notStarted)
    expect(text).toContain('faktiki hesablama yoxdur')
    expect(text).toContain('başlamamış dövr üçün göstərilmir')
    expect(text).not.toContain('aşağıda')
    expect(hasForecast(notStarted)).toBe(false)
  })
  it('shows a forecast whenever the period has begun and runs past today', () => {
    expect(hasForecast({ actualTo: '2026-12-08', forecastFrom: '2026-12-09', rows: [] })).toBe(true)
    expect(hasForecast({ actualTo: '2026-12-31', forecastFrom: null, rows: [{}] })).toBe(false)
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
