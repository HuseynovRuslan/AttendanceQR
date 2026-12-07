import type { PayrollNoteCode, PayrollRow } from '../api/admin'

/**
 * The payroll line's notes (backend PayrollRow.Notes), worded. The SAME sentences the Excel sheet prints
 * (ExcelReportExporter.PayrollNoteText) — the accountant who reads the file and the one who reads the screen must be
 * told the same thing about the same line.
 */
export const PAYROLL_NOTE_TEXT: Record<PayrollNoteCode, string> = {
  Prorated: 'Maaş əmək müddətinə düşən iş günlərinə mütənasib hesablanıb (işə qəbul / işdən çıxma tarixi)',
  NoHireDate:
    'Hesab dövrün ortasında aktivləşib və ya ilk davamiyyət dövrün ortasındadır; işə qəbul tarixi yazılmayıb — maaş dövrün əvvəlindən hesablanıb',
  NoTerminationDate: 'Hesab deaktivdir, işdən çıxma tarixi yazılmayıb — maaş dövrün sonuna qədər hesablanıb',
  WorkedOutsideEmployment: 'İşə qəbul tarixindən əvvəl və ya çıxma tarixindən sonra iş günü var — ödənilməyib',
  AbsentOutsideEmployment: 'İşə qəbul tarixindən əvvəl və ya çıxma tarixindən sonra qayıb var — çıxılmayıb',
  CalendarNorm: 'Qrafikdə bu ay iş günü yoxdur — norma təqvim günləri ilə götürülüb',
  AbsentOnNonWorkingDay: 'Qrafikə görə iş günü olmayan gündə «Qayıb» var — çıxılıb, yoxlayın',
  DayOffOnWorkingDay:
    'İstirahət kimi yazılmış gün hazırkı qrafikə görə iş günüdür (qrafik sonradan dəyişib?) — norma hazırkı qrafiklə hesablanıb, yoxlayın',
  UnpaidLeaveWithoutDays:
    'Ödənişsiz məzuniyyətin gün qeydi olmayan iş günləri var (gələcək günlər və ya deaktiv hesab) — çıxılmayıb, yoxlayın',
}

/** A note somebody should act on before paying. «Prorated» is information — the dates were entered and used. */
export function isPayrollWarning(code: PayrollNoteCode): boolean {
  return code !== 'Prorated'
}

/** The words for a note code; an unknown code (a newer backend) is shown as itself rather than dropped. */
export function payrollNoteText(code: string): string {
  return (PAYROLL_NOTE_TEXT as Record<string, string>)[code] ?? code
}

/**
 * «Ödənişsiz» cell. The calendar days of unpaid leave, as the tabel prints them, and — when they differ — how many of
 * them were working days and so were charged (audit DAT-002: a Saturday inside the leave costs nothing).
 */
export function unpaidCell(row: Pick<PayrollRow, 'unpaidDays' | 'unpaidWorkingDays'>): string {
  const days = row.unpaidDays ?? 0
  const charged = row.unpaidWorkingDays
  if (charged == null || charged === days) return String(days)
  return `${days} (${charged} iş günü)`
}

/** «Qayıb» cell: the absences, and — when some fall outside the employment — how many were charged. */
export function absentCell(row: Pick<PayrollRow, 'absentDays' | 'deductedAbsentDays'>): string {
  const charged = row.deductedAbsentDays
  if (charged == null || charged === row.absentDays) return String(row.absentDays)
  return `${row.absentDays} (${charged} çıxılıb)`
}

/** The calendar month "yyyy-MM-01" .. its last day, for a month-start date. */
export function monthBounds(monthStart: string): { from: string; to: string } {
  const [y, m] = monthStart.split('-').map(Number)
  const last = new Date(Date.UTC(y!, m!, 0)).toISOString().slice(0, 10)
  return { from: monthStart.slice(0, 8) + '01', to: last }
}
