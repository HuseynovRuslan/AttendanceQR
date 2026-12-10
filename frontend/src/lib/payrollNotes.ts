import type { PayrollNoteCode, PayrollReport, PayrollRow } from '../api/admin'
import { fmtDate } from './format'

/**
 * The payroll line's notes (backend PayrollRow.Notes), worded. The SAME sentences the Excel sheet prints
 * (ExcelReportExporter.PayrollNoteText) — the accountant who reads the file and the one who reads the screen must be
 * told the same thing about the same line.
 */
export const PAYROLL_NOTE_TEXT: Record<PayrollNoteCode, string> = {
  Prorated: 'Maaş əmək müddətinə düşən iş günlərinə mütənasib hesablanıb (işə qəbul / işdən çıxma tarixi)',
  NoHireDate:
    'İşə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən işləmiş sayılır, halbuki hesab dövrün ortasında aktivləşib və ya ilk davamiyyət dövrün ortasındadır (yeni işçi ola bilər); maaş dövrün əvvəlindən hesablanıb — yoxlayın, tarixi işçi profilində daxil edin',
  NoTerminationDate: 'Hesab deaktivdir, işdən çıxma tarixi yazılmayıb — maaş dövrün sonuna qədər hesablanıb',
  WorkedOutsideEmployment: 'İşə qəbul tarixindən əvvəl və ya çıxma tarixindən sonra iş günü var — ödənilməyib',
  AbsentOutsideEmployment: 'İşə qəbul tarixindən əvvəl və ya çıxma tarixindən sonra qayıb var — çıxılmayıb',
  CalendarNorm: 'Qrafikdə bu ay iş günü yoxdur — norma təqvim günləri ilə götürülüb',
  AbsentOnNonWorkingDay: 'Qrafikə görə iş günü olmayan gündə «Qayıb» var — çıxılıb, yoxlayın',
  DayOffOnWorkingDay:
    'İstirahət kimi yazılmış gün hazırkı qrafikə görə iş günüdür (qrafik sonradan dəyişib?) — norma hazırkı qrafiklə hesablanıb, yoxlayın',
  UnpaidLeaveWithoutDays:
    'Keçmiş iş günlərində ödənişsiz məzuniyyət var, amma gün qeydi yoxdur (məs. deaktiv hesab) — çıxılmayıb, yoxlayın',
  EmploymentUnknown:
    'İşə qəbul tarixi qeyd olunmayıb — əmək müddəti məlum deyil; dövrün əvvəlindən işləmiş sayılır, maaş belə hesablanıb (tarix təxmin edilmir) — yoxlayın',
  MissingDayRows:
    'Davamiyyət qeydi olmayan iş günləri var — maaşa daxildir, çıxılmayıb (tabeldə «Q» görünə bilər), yoxlayın',
  OtherBranchDays:
    'Dövrdə başqa filialda qeydə alınmış günlər var — maaş o filialın cədvəlində də hesablanır; yalnız şirkət üzrə ümumi hesabatdan ödəyin',
  PendingDecisions:
    'Qərar gözlənilir (saxlanılmış skan / yoxlama gözləyən qeyd) — qərar veriləndə gün yenidən hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın',
}

/** A note somebody should act on before paying. «Prorated» is information — the dates were entered and used. */
export function isPayrollWarning(code: PayrollNoteCode): boolean {
  return code !== 'Prorated'
}

/**
 * The words for a note code; an unknown code (a newer backend) is shown as itself rather than dropped. Given the line,
 * a note with a count of its own says it — as the sheet does (ExcelReportExporter.PayrollNoteText(code, row)).
 */
export function payrollNoteText(
  code: string,
  row?: Pick<
    PayrollRow,
    | 'missingDayRows'
    | 'unpaidLeaveWithoutDayRows'
    | 'otherBranchDays'
    | 'pendingKeptScans'
    | 'pendingReviews'
    | 'pendingDecisions'
    | 'months'
  >,
): string {
  if (code === 'MissingDayRows' && (row?.missingDayRows ?? 0) > 0)
    return `${row!.missingDayRows} iş günü üçün davamiyyət qeydi yoxdur — maaşa daxildir, çıxılmayıb (tabeldə «Q» görünə bilər), yoxlayın`
  if (code === 'UnpaidLeaveWithoutDays' && (row?.unpaidLeaveWithoutDayRows ?? 0) > 0)
    return `${row!.unpaidLeaveWithoutDayRows} keçmiş iş günü qeydə alınmış ödənişsiz məzuniyyətə düşür, amma gün qeydi yoxdur (məs. deaktiv hesab) — maaşa daxildir, çıxılmayıb, yoxlayın`
  if (code === 'OtherBranchDays' && (row?.otherBranchDays ?? 0) > 0)
    return `${row!.otherBranchDays} gün başqa filialda qeydə alınıb — maaş o filialın cədvəlində də hesablanır; yalnız şirkət üzrə ümumi hesabatdan ödəyin`
  if (code === 'PendingDecisions' && row && pendingDecisionCount(row) > 0) {
    const parts = pendingDecisionParts(row)
    return `${pendingDecisionCount(row)} qərar gözlənilir${parts ? ` (${parts})` : ''} — qərar veriləndə gün yenidən hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın`
  }
  // A period across months: with no hire date every month of it is paid from its 1st — a person who started in the last
  // month is paid the months before too (RQ-07). Said on the line, never guessed into a date.
  if (code === 'NoHireDate' && (row?.months?.length ?? 0) > 1)
    return `${PAYROLL_NOTE_TEXT.NoHireDate}; dövr ${row!.months!.length} ayı əhatə edir — işə sonrakı ayda başlayıbsa, əvvəlki aylar da ödənilir`
  return (PAYROLL_NOTE_TEXT as Record<string, string>)[code] ?? code
}

/**
 * AUD-05: what still waits for a person's decision on a line — kept scans and records a scan set aside, nobody has
 * decided yet. A warning beside the pay, never in it (ExcelReportExporter's «Gözləyən qərar» column).
 */
export function pendingDecisionCount(
  row: Pick<PayrollRow, 'pendingKeptScans' | 'pendingReviews' | 'pendingDecisions'>,
): number {
  return row.pendingDecisions ?? (row.pendingKeptScans ?? 0) + (row.pendingReviews ?? 0)
}

/** «1 saxlanılmış skan, 2 yoxlama gözləyən qeyd» — the two lists on «Problemlər» (ExcelReportExporter.PendingDecisionParts). */
export function pendingDecisionParts(row: Pick<PayrollRow, 'pendingKeptScans' | 'pendingReviews'>): string {
  const parts: string[] = []
  if ((row.pendingKeptScans ?? 0) > 0) parts.push(`${row.pendingKeptScans} saxlanılmış skan`)
  if ((row.pendingReviews ?? 0) > 0) parts.push(`${row.pendingReviews} yoxlama gözləyən qeyd`)
  return parts.join(', ')
}

/** The notes that say no hire date is entered: the line counts the person as employed from the period's start (RQ-07). */
export function isHireDateUnknown(code: string): boolean {
  return code === 'NoHireDate' || code === 'EmploymentUnknown'
}

/** The calendar months a period touches — 2 for 2026-11-01 … 2026-12-31 (ExcelReportExporter.MonthsSpanned). */
export function monthsSpanned(from: string, to: string): number {
  const [fy, fm] = from.split('-').map(Number)
  const [ty, tm] = to.split('-').map(Number)
  return (ty! - fy!) * 12 + tm! - fm! + 1
}

/**
 * Decision list Q-12: the lines whose salary another branch's table counts too — the person has days with a row at a
 * branch outside this report's scope, and the line pays them anyway. Pay such a line from the company-wide report only.
 */
export function isOtherBranch(row: Pick<PayrollRow, 'otherBranchDays'>): boolean {
  return (row.otherBranchDays ?? 0) > 0
}

/**
 * The notes that say the person's employment period is not known — nothing entered where it matters: no hire date
 * (with or without a sign of a start inside the period), or a switched-off account with no leaving date. Such a line is
 * paid on an assumption, and the dates are never guessed (ExcelReportExporter.IsEmploymentUnknown).
 */
export function isEmploymentUnknown(code: string): boolean {
  return code === 'NoHireDate' || code === 'EmploymentUnknown' || code === 'NoTerminationDate'
}

/** How many lines of the report are paid on an employment period nobody entered. */
export function unknownEmploymentCount(rows: Pick<PayrollRow, 'notes'>[]): number {
  return rows.filter((r) => r.notes?.some(isEmploymentUnknown)).length
}

/**
 * What the figures of a report cover, in words — so a month-to-date figure is never read as the month, and a forecast
 * never as money earned. Null for a period that is wholly past (the figures are simply the period's).
 */
export function actualPeriodText(
  report: Pick<PayrollReport, 'from' | 'to' | 'actualTo' | 'forecastFrom'> & { rows?: unknown[] },
): string | null {
  if (!report.forecastFrom) return null
  if (!report.actualTo) {
    // The lines are the people with day rows in the period, and a day still to come has none: a period that has not
    // begun has no line to forecast. An empty forecast totalling 0 ₼ would read as «nothing to pay» — said instead.
    if (!hasForecast(report))
      return 'Dövr hələ başlamayıb — faktiki hesablama yoxdur. Proqnoz yalnız dövrdə davamiyyət qeydi olan işçilər üçün qurulur, ona görə başlamamış dövr üçün göstərilmir: ayın proqnozu üçün «Tam ay — proqnozla» seçin.'
    return `Dövr hələ başlamayıb — faktiki hesablama yoxdur. ${fmtDate(report.forecastFrom)} — ${fmtDate(report.to)} üçün yalnız proqnoz var (aşağıda, ayrıca).`
  }
  return (
    `Faktiki hesablama: ${fmtDate(report.from)} — ${fmtDate(report.actualTo)} (bu günə qədər). Cədvəldəki məbləğlər yalnız bu ` +
    `günə qədər qazanılandır; ${fmtDate(report.forecastFrom)} — ${fmtDate(report.to)} üçün proqnoz aşağıda ayrıca göstərilir ` +
    `və bu məbləğlərə daxil deyil.`
  )
}

/** Whether the report has a forecast to show: it runs past today, and it has begun or has lines (the sheet's rule). */
export function hasForecast(report: Pick<PayrollReport, 'actualTo' | 'forecastFrom'> & { rows?: unknown[] }): boolean {
  return !!report.forecastFrom && (!!report.actualTo || (report.rows?.length ?? 0) > 0)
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
