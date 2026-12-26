import { API_BASE_URL, apiRequest, getToken } from './client'
import type { Role } from '../lib/jwt'
import {
  DEFAULT_STATIC_QR_VALIDITY_DAYS,
  staticQrValidityQuery,
  type StaticQrValidityRequest,
} from '../lib/staticQrValidity'

// --- reports / today -------------------------------------------------------

/**
 * One stretch of a day worked in more than one (DayBlock on the server). SEC-003: each stretch is its own record and
 * may have come from the offline queue, so it carries its own offline times and doubts — the row's offline fields are
 * the FIRST stretch's only. Older backends send the two times alone.
 */
export interface DayBlockSpan {
  inAtUtc: string | null
  outAtUtc: string | null
  recordId?: string | null
  wasOffline?: boolean
  inReceivedAtUtc?: string | null
  outReceivedAtUtc?: string | null
  inOfflineFlags?: OfflineScanFlag[] | null
  outOfflineFlags?: OfflineScanFlag[] | null
  offlineNeedsReview?: boolean
}

export interface DayAttendanceRow {
  /** The person corrected this day themselves — only where nobody else could; «öz düzəlişi» on the row. */
  selfCorrected?: boolean
  /** «Elastik qrafik»: no hours — the schedule cell says «Elastik», and a day with no scan is «Giriş yoxdur». */
  isFlexible?: boolean
  employeeId: string
  employeeName: string
  locationId: string
  locationName: string
  status: 'OnTime' | 'Late' | 'Absent' | 'Pending' | 'Onboarding' | 'Incomplete' | 'DayOff' | 'OnLeave' | 'Permission' | 'Field'
  checkInAtUtc: string | null
  checkOutAtUtc: string | null
  // Photo audit: today's record id + whether it has a check-in selfie (optional — older backends omit).
  recordId?: string | null
  hasPhoto?: boolean
  // Face audit.
  faceMatchScore?: number | null
  faceMatchStatus?: string
  /** «Çıxış selfisi»: the exit's own verdict (null where the check did not apply), its score, whether its selfie is in
   *  storage, and why there is none when there is none (an ExitPhotoMissing code). */
  checkOutFaceMatchStatus?: string | null
  checkOutFaceMatchScore?: number | null
  hasCheckOutPhoto?: boolean
  checkOutPhotoMissing?: string | null
  // Reasons the employee gave for arriving late / leaving early (null if none/skipped).
  lateArrivalReason?: string | null
  earlyDepartureReason?: string | null
  // True when captured offline and synced later — the time is the phone's clock (older backends omit).
  wasOffline?: boolean
  /** SEC-003: when the server actually RECEIVED each offline side. Null for a side scanned online — its time IS the
   *  server's. The record's own check-in/out time is the phone's clock; these sit beside it. Older backends omit. */
  checkInReceivedAtUtc?: string | null
  checkOutReceivedAtUtc?: string | null
  /** Why each side's phone time is in doubt — OfflineScanFlag names; empty/null for an ordinary scan. */
  checkInOfflineFlags?: OfflineScanFlag[] | null
  checkOutOfflineFlags?: OfflineScanFlag[] | null
  /** A doubtful offline time nobody has checked («Yoxlanıldı») or voided yet. */
  offlineNeedsReview?: boolean
  /** Where the employee stood at check-in (scan position); null on older/admin records. */
  checkInLatitude?: number | null
  checkInLongitude?: number | null
  /** The phone's own ± metres for that position at check-in / check-out. Past 100 m the board says «kobud GPS»: such
   *  a fix is taken at once inside the fence, so the person may have stood some way off (audit P1-3). Null before
   *  04.12.2026 and from older phones. */
  checkInAccuracyMeters?: number | null
  checkOutAccuracyMeters?: number | null
  /** The Android app caught a mock-location app supplying the position («saxta GPS», audit P1-6). True only when it
   *  said so; null from a browser or an older app. */
  checkInMockLocation?: boolean | null
  checkOutMockLocation?: boolean | null
  /** The leave type on a leave day — "Vacation"/"Sick"/"Unpaid"/"Permission"/"Rest"/"BusinessTrip"
   *  (Ezamiyyət) — since the status collapses Vacation/Sick/Unpaid/BusinessTrip into OnLeave. Null on
   *  a non-leave day. */
  leaveType?: string | null
  /** Name of the admin/manager who assigned the leave, for attribution on the board. */
  leaveAssignedBy?: string | null
  /** The single-day leave's id — lets the board revert/change it in place. Null for multi-day leaves. */
  leaveId?: string | null
  /** The employee's job title, so a morning's "who is missing" can be narrowed to one trade. */
  position?: string | null
  /** «Sənəd üzrə» — the employer and site the paperwork names, when they are not this board's own
   *  company. Null on nearly every row; it exists so the morning workbook can answer, on the line
   *  itself, why somebody appears on a list of a company that does not employ them. */
  paperEmployer?: string | null
  paperSite?: string | null
  /** How many stretches this day was worked in. 1 for everybody but a split-shift crew. */
  blocks?: number
  /** Each stretch, in order — sent only when there is more than one, so an ordinary row is untouched. */
  blockSpans?: DayBlockSpan[] | null
  /** When the LAST stretch ended — on a split day the night's departure, not the morning block's. */
  lastCheckOutAtUtc?: string | null
  /** Minutes worked as the SERVER counts them: closed sessions added up, the breaks between them unpaid, an open
   *  session not counted yet. The figure the tabel and payroll read — the day's Excel prints this one. */
  workedMinutes?: number | null
  /** Name of the admin/manager who set THIS record by hand (open-record close, time fix, undo-checkout).
   *  Null for a real scan — the board flags a manually-entered day. */
  manualBy?: string | null
  /** True when this day's check-out was written by the worker's own field check-out (they went home
   *  from the site). Distinct from manualBy — nobody typed the time in. */
  closedByFieldVisit?: boolean
  /** This employee's account may ride on a brigade's shared phone, so the board shows their selfie on
   *  every scan — the face is the control that remains once one-phone-one-employee is given up. */
  sharedDevice?: boolean
  /** Field/mobile attendance ([[field-visit-mobile-attendance]]): today's field check-in/out + where.
   *  When status is "Field", the worker checked in from an ad-hoc site (no office scan). */
  fieldCheckInAtUtc?: string | null
  /** The field visit behind that arrival — lets a board row open the visit itself. */
  fieldVisitId?: string | null
  fieldCheckOutAtUtc?: string | null
  fieldCheckInLatitude?: number | null
  fieldCheckInLongitude?: number | null
  /** Who wrote this Qayıb by hand («Qayıb yaz»). Null when the scans decided the day by themselves. */
  absenceMarkedBy?: string | null
  /** The hours this person is measured against ON THIS DATE ("HH:mm"), from the same EffectiveShift
   *  the status was decided from — a crew whose Saturday starts later shows the later clock. */
  shiftStart?: string | null
  shiftEnd?: string | null
  /** The named shift behind those hours («Gecə A»); null when they come from the employee's own
   *  override or from the location. The board prefers the name — it is what an admin recognises. */
  shiftName?: string | null
  /** The second stretch of a split day (07:00–11:00 + 22:00–07:00). Null on every ordinary shift. */
  secondShiftStart?: string | null
  secondShiftEnd?: string | null
}

export interface EmployeeReportRow {
  employeeId: string
  employeeName: string
  locationName: string
  workDays: number
  lateCount: number
  absentDays: number
  incompleteDays: number
  totalWorkedHours: number
  overtimeHours: number
  earlyLeaveHours: number
  earlyArriveHours: number
  leaveDays: number
  /** The breakdown behind leaveDays. Vacation + sick + unpaid = leaveDays; restDays is separate —
   *  a rest day is DayOff, never OnLeave, so it was never inside the total. */
  vacationDays?: number
  sickDays?: number
  unpaidDays?: number
  restDays?: number
  /** Ezamiyyət, apart from leave: on a trip the person WAS working, just away from a poster. */
  tripDays: number
  permissionDays: number
  /** SEC-003: days with a scan synced from the offline queue (phone time), and of those the ones whose time is in
   *  doubt and not yet checked. Older backends omit. */
  offlineDays?: number
  offlineSuspectDays?: number
  /** Approved hourly leave («saatlıq icazə») in the period: all of it, and the paid / unpaid parts not spent at work.
   *  Beside totalWorkedHours, never inside it. Absent on a server from before the module. */
  hourlyLeaveHours?: number
  paidLeaveHours?: number
  unpaidLeaveHours?: number
  /** Worked hours plus the paid hourly leave not spent at work — what counts towards pay. */
  payableHours?: number
}

export interface ReportTotals {
  workDays: number
  lateCount: number
  absentDays: number
  incompleteDays: number
  totalWorkedHours: number
  overtimeHours: number
  earlyLeaveHours: number
  earlyArriveHours: number
  leaveDays: number
  /** The breakdown behind leaveDays. Vacation + sick + unpaid = leaveDays; restDays is separate —
   *  a rest day is DayOff, never OnLeave, so it was never inside the total. */
  vacationDays?: number
  sickDays?: number
  unpaidDays?: number
  restDays?: number
  /** Ezamiyyət, apart from leave: on a trip the person WAS working, just away from a poster. */
  tripDays: number
  permissionDays: number
  /** Approved hourly leave («saatlıq icazə») in the period: all of it, and the paid / unpaid parts not spent at work.
   *  Beside totalWorkedHours, never inside it. Absent on a server from before the module. */
  hourlyLeaveHours?: number
  paidLeaveHours?: number
  unpaidLeaveHours?: number
  /** Worked hours plus the paid hourly leave not spent at work — what counts towards pay. */
  payableHours?: number
}

export interface AttendanceReport {
  from: string
  to: string
  scopeLabel: string
  rows: EmployeeReportRow[]
  totals: ReportTotals
}

// --- subscription (Abunəlik) -------------------------------------------------------------------
// Read-only, self-scoped. Plan, price and collection stay with the platform operator; this is what the
// paying company can SEE about its own subscription.

export interface MyBillingInvoice {
  year: number
  /** 1–12. */
  month: number
  amount: number
  employeeCount: number
  isPaid: boolean
  paidAtUtc: string | null
  note: string | null
}

export interface MyBilling {
  /** The package set on the company, when one was set. */
  plan: string | null
  /** Which published package this head-count falls in — shown when no plan was set explicitly. */
  packageByHeadcount: string
  onTrial: boolean
  trialEndsAtUtc: string | null
  trialDaysLeft: number
  trialEnded: boolean
  employees: number
  locations: number
  maxEmployees: number | null
  maxLocations: number | null
  monthly: {
    amount: number
    /** True when a negotiated flat price replaces the published formula. */
    isNegotiated: boolean
    formulaAmount: number
    ratePerEmployee: number
    employeeTotal: number
    locationFee: number
    locationTotal: number
  }
  invoices: MyBillingInvoice[]
}

/** GET /api/tenant/billing — this company's own subscription. Admin only. */
export function getMyBilling() {
  return apiRequest<MyBilling | { error: string }>('/api/tenant/billing')
}

export interface LocationDto {
  id: string
  name: string
}

// --- reports / dashboard -----------------------------------------------------

export interface DailyTrendPoint {
  date: string
  checkIns: number
  checkOuts: number
  /** Attendance rate for that day (attended ÷ expected, 0–100) — what the sparkline plots. */
  attendanceRate: number
}

export interface WeekdayPoint {
  dayOfWeek: number // 0=Sunday..6=Saturday
  checkIns: number
  checkOuts: number
}

export interface TopLateRow {
  employeeId: string
  employeeName: string
  lateCount: number
  totalLateMinutes: number
}

export interface DashboardReport {
  from: string
  to: string
  scopeLabel: string
  totalCheckIns: number
  totalCheckOuts: number
  lateCount: number
  absentCount: number
  incompleteCount: number
  dayOffCount: number
  leaveCount: number
  permissionCount: number
  totalWorkedHours: number
  overtimeHours: number
  outsideRadiusCount: number
  activeDeviceCount: number
  checkInOutRatio: number
  lateRate: number
  outsideRadiusRate: number
  avgDailyOperations: number
  trend: DailyTrendPoint[]
  weekdayBreakdown: WeekdayPoint[]
  topLate: TopLateRow[]
}

export function getDashboard(from: string, to: string, locationId?: string) {
  const q = new URLSearchParams({ from, to })
  if (locationId) q.set('locationId', locationId)
  return apiRequest<DashboardReport | { error: string }>(`/api/reports/dashboard?${q}`)
}

/** Full location shape returned by the admin location-management endpoints. */
export interface AdminLocation {
  id: string
  name: string
  /** When this branch's geofence was last moved, and by how far. Null = never moved. */
  geofenceMovedAtUtc: string | null
  geofenceMovedMeters: number | null
  latitude: number
  longitude: number
  radiusMeters: number
  shiftStart: string // "HH:mm"
  shiftEnd: string // "HH:mm"
  lateThresholdMinutes: number
  isActive: boolean
  // Bitmask indexed by JS Date.getDay() (Sunday=0 ... Saturday=6): bit set = working day.
  // Default 126 = every day except Sunday.
  workDaysMask: number
  /** No QR poster here: staff check in from the home screen with a selfie + GPS (see Location.QrlessCheckIn). */
  qrlessCheckIn: boolean
  /** False = the radius MEASURES instead of refusing: a scan from outside is recorded and mapped. */
  requireGeofence: boolean
  /** «Ştat» — places the branch is staffed for; the daily report's vacancy = ştat − people on its list.
   *  Null = not set. On save: a number sets it, 0 clears it, omitted leaves it as it is. */
  headcount?: number | null
  /** «Mövcudluq yoxlaması» for everybody checked in here, about every N hours (2, 3 or 4). Null = off.
   *  On save: a number sets it, 0 switches it off, omitted leaves it as it is. Admin only. */
  presenceCheckEveryHours?: number | null
}

/** Create/update payload — active state is managed separately via setLocationActive. */
/** What a branch form sends. The geofence-move stamps are read-only — the server writes them when it
 *  notices the fence has moved, and a client cannot claim its own. */
export type LocationInput = Omit<AdminLocation, 'id' | 'isActive' | 'geofenceMovedAtUtc' | 'geofenceMovedMeters'>

/** The attendance board. Omit `date` for the live today board; pass "yyyy-MM-dd" for a past day. */
export function getToday(date?: string) {
  return apiRequest<DayAttendanceRow[]>(`/api/reports/today${date ? `?date=${date}` : ''}`)
}

export interface ExportDayRowInput {
  name: string
  location: string
  status: string
  checkIn: string
  checkOut: string
  photo: string
  /** The board's own bucket for this row (see bucketOf) — the summary sheet is counted from these,
   *  never from the status text, so the workbook cannot disagree with the screen it came from. */
  bucket?: string
  position?: string
  /** «08:00» / «03:05 + açıq» / «açıq» — the server's own hours for the day (exportRows.workedText). */
  worked?: string
  /** «09:00–12:00, 13:00–18:00» — only on a day worked in more than one session. */
  sessions?: string
}

// --- «Qayıb yaz» -----------------------------------------------------------
// Absence is no longer inferred for somebody who has never recorded any attendance — the system
// cannot show they were ever handed a working way to scan, and payroll deducts a day per Qayıb. So a
// Qayıb on such a day comes from a person who watched it, and can be taken off again.

/** POST /api/admin/absence-marks — state that this employee did not come on this day. The note is the
 * correction's reason (required since 2026-10-15) — a Qayıb docks a day's pay. */
export function markAbsent(employeeId: string, date: string, reason: string) {
  return apiRequest<{ ok: true } | { error: string }>(
    '/api/admin/absence-marks',
    { method: 'POST', body: { employeeId, date, note: reason } },
  )
}

/** DELETE /api/admin/absence-marks — take the mark off and rebuild the day without it. */
export function unmarkAbsent(employeeId: string, date: string, reason: string) {
  // The reason rides in the body, not the URL: free text about a person does not belong in a log line.
  return apiRequest<{ ok: true } | { error: string }>(
    `/api/admin/absence-marks?employeeId=${employeeId}&date=${date}`,
    { method: 'DELETE', body: { reason } },
  )
}

/** A company's own form for the «Xülasə» sheet: its lines (area names) in its order. */
export interface DayTemplate {
  key: string
  name: string
  areas: string[]
}

/** GET /api/reports/day-templates — the forms this company can have «Xülasə» printed in. Empty for
 *  almost every company. */
export function getDayTemplates() {
  return apiRequest<DayTemplate[]>('/api/reports/day-templates')
}

/** POST /api/reports/export-day — send the visible board rows, download a tidy .xlsx. Returns false on
 * failure. Reads the blob directly (not JSON), so it can't ride apiRequest. */
export async function exportDayXlsx(payload: {
  title: string
  date: string
  rows: ExportDayRowInput[]
  /** Which sites the reader chose, in words — printed on both sheets so the file says what it covers. */
  scopeNote?: string
  /** What the board calls each bucket — its words, so the sheet's headings cannot drift from the
   *  screen the file was exported from. Includes «İşdə» / «Çıxış yoxdur», which only the board knows. */
  bucketLabels?: Record<string, string>
  /** The structure the rows are grouped in. A company form needs the branch view. */
  view?: 'actual' | 'paper'
  /** A company form for «Xülasə» (DayTemplate.key); absent for the standard summary. */
  template?: string
}): Promise<boolean> {
  const token = getToken()
  try {
    const res = await fetch(`${API_BASE_URL}/api/reports/export-day`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
      body: JSON.stringify(payload),
    })
    if (!res.ok) return false
    const blob = await res.blob()
    const url = URL.createObjectURL(blob)
    const a = document.createElement('a')
    a.href = url
    a.download = `davamiyyet-${payload.date}.xlsx`
    document.body.appendChild(a)
    a.click()
    a.remove()
    URL.revokeObjectURL(url)
    return true
  } catch {
    return false
  }
}

// --- problems (rejected scans) ----------------------------------------------

export interface ProblemRow {
  atUtc: string
  employeeId: string | null
  employeeName: string
  /** The employee's assigned site — so a geofence problem hitting one location is visible as such. */
  locationName: string
  /** "Scan" = rejected before check-in/out was decided (geofence/device/token). "Device" = blocked
   *  on the phone (no GPS), scan never reached the server. */
  action: 'Scan' | 'CheckOut' | 'Device'
  reason: string
  /** Extra context for some reasons — e.g. the ± metres behind "GpsInaccurate". */
  detail: string | null
}

export interface ReasonCount {
  reason: string
  count: number
}

export interface MapGeofence {
  locationName: string
  latitude: number
  longitude: number
  radiusMeters: number
}

export interface ProblemsReport {
  from: string
  to: string
  rejectedCount: number
  successCount: number
  summary: ReasonCount[]
  rows: ProblemRow[]
  /** Geofence circles for sites with an OutsideRadius rejection; the map draws these + the points. */
  geofences: MapGeofence[]
}

/** GET /api/reports/problems?from=…&to=… — who couldn't scan across the range, and why. */
export function getProblems(from: string, to: string) {
  return apiRequest<ProblemsReport | { error: string }>(`/api/reports/problems?from=${from}&to=${to}`)
}

/** Face audit: re-queue a background face-match for every record that has a check-in photo. */
export function recheckFaces() {
  return apiRequest<{ queued: number } | { error: string }>('/api/admin/attendance/recheck-faces', {
    method: 'POST',
  })
}

/** An opt-in capability a whole branch can be given at once. */
export type BulkPermission = 'ShareDevice' | 'FieldCheckIn'

/**
 * Each capability is its own route and its own right (2026-11-11): «Ortaq telefon» → devices.share_grant,
 * «Sahə ziyarəti» → field_checkin.grant. Shared with the manager's twins.
 */
export const BULK_ROUTE: Record<BulkPermission, string> = {
  ShareDevice: 'share-device',
  FieldCheckIn: 'field-check-in',
}

/** The permission-model right each capability needs — what the panel asks before offering it. */
export const BULK_RIGHT: Record<BulkPermission, string> = {
  ShareDevice: 'devices.share_grant',
  FieldCheckIn: 'field_checkin.grant',
}

/**
 * Grant or withdraw one capability across many people.
 *
 * It exists for the arithmetic: ~260 workers own no phone and need ShareDevice, whole brigades work
 * at poster-less sites and need FieldCheckIn. A checkbox each is an afternoon nobody finishes, and a
 * permission too tedious to grant properly gets granted carelessly instead.
 */
export function bulkPermission(employeeIds: string[], permission: BulkPermission, allowed: boolean) {
  return apiRequest<{ changed: number; total: number; skipped?: number } | { error: string }>(
    `/api/admin/employees/bulk-permission/${BULK_ROUTE[permission]}`,
    { method: 'POST', body: { employeeIds, allowed } },
  )
}

export function getSummary(from: string, to: string, locationId?: string) {
  const q = new URLSearchParams({ from, to })
  if (locationId) q.set('locationId', locationId)
  return apiRequest<AttendanceReport | { error: string }>(`/api/reports/summary?${q}`)
}

/** One day of an employee's month — the breakdown behind the profile summary tiles. */
export interface EmployeeDay {
  date: string
  status: 'OnTime' | 'Late' | 'Absent' | 'Incomplete' | 'DayOff' | 'OnLeave' | 'Permission'
  checkInAtUtc: string | null
  checkOutAtUtc: string | null
  workedMinutes: number
  lateMinutes: number
  /** Which leave kind, when status is OnLeave — so the day breakdown names it (Xəstəlik / Ezamiyyət /
   *  Məzuniyyət) instead of collapsing all to "Məzuniyyət". Null on a non-leave day. */
  leaveType?: string | null
  /** Approved hourly leave that day, in minutes — beside workedMinutes, never inside it. */
  hourlyLeaveMinutes?: number
}

export function getEmployeeDays(employeeId: string, from: string, to: string) {
  const q = new URLSearchParams({ employeeId, from, to })
  return apiRequest<EmployeeDay[]>(`/api/reports/employee-days?${q}`)
}

export function getMyLocations() {
  return apiRequest<LocationDto[]>('/api/reports/my-locations')
}

// --- birthdays (Doğum günləri) ---------------------------------------------

export interface BirthdayRow {
  employeeId: string
  fullName: string
  locationName: string
  birthDate: string
  day: number
  turningAge: number
  isToday: boolean
}

/** This month's birthdays (employees with a full date). Admin only. */
export function getBirthdays() {
  return apiRequest<BirthdayRow[]>('/api/admin/birthdays')
}

// --- payroll (Maaş) --------------------------------------------------------

export interface PayrollRow {
  employeeId: string
  employeeName: string
  locationName: string
  /** Fixed monthly salary in AZN; null = not set (money columns blank). */
  monthlySalary: number | null
  scheduledDays: number
  workDays: number
  absentDays: number
  leaveDays: number
  /** The breakdown behind leaveDays. Vacation + sick + unpaid = leaveDays; restDays is separate —
   *  a rest day is DayOff, never OnLeave, so it was never inside the total. */
  vacationDays?: number
  sickDays?: number
  unpaidDays?: number
  restDays?: number
  /** Ezamiyyət, apart from leave: on a trip the person WAS working, just away from a poster. */
  tripDays: number
  permissionDays: number
  overtimeHours: number
  earlyLeaveHours: number
  earlyArriveHours: number
  /** The daily rate (salary ÷ the month's norm). 0 when the period spans months whose rates differ — see `months`. */
  perDay: number
  deduction: number
  payable: number
  /** Days in the period the person corrected themselves — the accountant sees them before paying. */
  selfCorrectedDays?: number
  /** SEC-003 — a warning beside the pay, never part of it: days with a doubtful offline time nobody has checked. */
  offlineSuspectDays?: number
  /** Of those, the days whose presence rests on a doubtful offline arrival alone — the only ones that could move money. */
  offlineDoubtfulPresenceDays?: number
  /** How much less the line would pay if those days were voided as false (the line priced again). NOT part of `payable`. */
  offlineAtStake?: number
  // ── Audit DAT-002 / DAT-003 (2026-12). `scheduledDays` above is now the working days the line PAYS for: inside the
  //    period and inside the employment. Older backends omit everything below. ──
  /** The person's working days in the WHOLE month(s) — the divisor («Ayda 22 iş günü»). */
  normDays?: number
  /** The salary earned for `scheduledDays`: the salary itself for a whole month, its share for a part. */
  accrued?: number
  /** Unpaid-leave days that were charged — working days only. `unpaidDays` keeps counting calendar days. */
  unpaidWorkingDays?: number
  /** Absences that were charged — those inside the employment. */
  deductedAbsentDays?: number
  /** «İşə qəbul» / «İşdən çıxma» as entered (yyyy-MM-dd); null when not. */
  hireDate?: string | null
  terminationDate?: string | null
  /** What to look at before paying — see PAYROLL_NOTE_TEXT. */
  notes?: PayrollNoteCode[] | null
  /** Each calendar month of the period, priced on its own; the figures above are their sums. */
  months?: PayrollMonthLine[] | null
  // ── Round 2 (2026-12). The money above is what has been EARNED up to today; a period that runs past today carries a
  //    forecast beside it, never inside it. Older backends omit everything below. ──
  /** Working days up to today with no day row and nothing on record to explain it: paid, not charged — the tabel
   *  prints them «Q». See the MissingDayRows note. */
  missingDayRows?: number
  /** Working days up to today that a recorded unpaid leave covers but that have no day row (an account switched off,
   *  say): paid, not charged — the UnpaidLeaveWithoutDays note, with its count. Decision list Q-19. */
  unpaidLeaveWithoutDayRows?: number
  /** Set only when the period runs past today: working days after today that the forecast assumes are paid… */
  forecastDays?: number | null
  /** …of which an unpaid leave on record already covers these — forecast as not paid. */
  forecastUnpaidDays?: number | null
  /** The whole period as it stands if every remaining working day is paid (today's figures plus the rest). A
   *  forecast, not money earned: never add it to `accrued`/`payable`. Null with no forecast or no salary. */
  forecastAccrued?: number | null
  forecastDeduction?: number | null
  forecastPayable?: number | null
  /** Decision list Q-12 — a warning beside the pay, never part of it: days of the period up to today on which the person
   *  has a day row at a branch OUTSIDE this report's scope. The line still pays them, so the same salary is counted in
   *  that branch's table too — pay it from the company-wide report only. A count only: the branch is never named. 0 on
   *  the company-wide report. Older backends omit. */
  otherBranchDays?: number
  /** Independent audit 09.12.2026, AUD-05 — a warning beside the pay, never part of it: kept scans of the period nobody
   *  has decided yet… */
  pendingKeptScans?: number
  /** …records of the period a scan set aside (a deferred check-out, a parked morning) nobody has decided yet… */
  pendingReviews?: number
  /** …and the two together. The money is priced as the days stand now; a decision rebuilds its day. Older backends omit. */
  pendingDecisions?: number
  /** Hourly leave in the period, and its unpaid part — which «deduction» already includes. */
  hourlyLeaveHours?: number
  unpaidLeaveHours?: number
}

/** The backend's PayrollRow.Notes codes. */
export type PayrollNoteCode =
  | 'Prorated'
  | 'NoHireDate'
  | 'NoTerminationDate'
  | 'WorkedOutsideEmployment'
  | 'AbsentOutsideEmployment'
  | 'CalendarNorm'
  | 'AbsentOnNonWorkingDay'
  | 'DayOffOnWorkingDay'
  | 'UnpaidLeaveWithoutDays'
  | 'EmploymentUnknown'
  | 'MissingDayRows'
  | 'OtherBranchDays'
  | 'PendingDecisions'

/** One calendar month of a payroll line, on its own norm and daily rate. */
export interface PayrollMonthLine {
  year: number
  month: number
  normDays: number
  paidDays: number
  absentDays: number
  unpaidWorkingDays: number
  perDay: number
  accrued: number
  deduction: number
  /** As on PayrollRow, for this month's part of the period; set only when the month runs past today. */
  forecastDays?: number | null
  forecastUnpaidDays?: number | null
  forecastAccrued?: number | null
  forecastDeduction?: number | null
  forecastPayable?: number | null
}

export interface PayrollReport {
  from: string
  to: string
  scopeLabel: string
  rows: PayrollRow[]
  totalMonthlySalary: number
  totalDeduction: number
  totalPayable: number
  /** SEC-003 — see PayrollRow.offlineSuspectDays. Older backends omit. */
  totalOfflineSuspectDays?: number
  totalOfflineAtStake?: number
  /** Σ accrued — what totalPayable is counted down from. Older backends omit. */
  totalAccrued?: number
  /** The last day the figures cover (yyyy-MM-dd): `to`, or the company's today when the period runs past it. Null
   *  when the whole period is still to come. */
  actualTo?: string | null
  /** The forecast's first day when the period runs past today; null otherwise — and then every forecast field is. */
  forecastFrom?: string | null
  totalForecastAccrued?: number | null
  totalForecastDeduction?: number | null
  totalForecastPayable?: number | null
  /** Decision list Q-12: the report does not cover every branch of the company — a branch picked, or a «Hamısı» that
   *  reaches only some branches (a manager's). Its totals are not the company's payroll. Older backends omit. */
  partialScope?: boolean
  /** Item 4 of 08.12.2026: THE final payroll — the company-level «Hamısı», no branch picked, asked with company scope.
   *  Every other payroll is a branch view, never paid from. A label only: no figure changes. Older backends omit. */
  finalPayroll?: boolean
  /** AUD-05: Σ pendingDecisions of the lines. Informational — blocks nothing, changes no figure. Older backends omit. */
  totalPendingDecisions?: number
}

/** Payroll table for the period. Admin only (salaries are sensitive) → 403 for a manager. */
export function getPayroll(from: string, to: string, locationId?: string) {
  const q = new URLSearchParams({ from, to })
  if (locationId) q.set('locationId', locationId)
  return apiRequest<PayrollReport | { error: string }>(`/api/reports/payroll?${q}`)
}

/** The file name of an attachment, from its Content-Disposition — null when there is none to read. The RFC 5987 form
 *  (`filename*=UTF-8''…`, with or without a language tag) wins over the plain `filename=`, as ASP.NET sends both. The
 *  header reaches a page on another origin only because the API exposes it (SpaCors, AUD-04). */
export function attachmentName(header: string | null | undefined): string | null {
  if (!header) return null
  const star = /filename\*=UTF-8'[^']*'([^;]+)/i.exec(header)
  if (star) {
    try {
      return decodeURIComponent(star[1].trim().replace(/^"|"$/g, ''))
    } catch {
      /* fall through to the plain name */
    }
  }
  const plain = /filename="?([^";]+)"?/i.exec(header)
  return plain ? plain[1].trim() : null
}

/** Streams the payroll .xlsx back as a blob and triggers a browser download. */
export async function downloadPayrollExcel(from: string, to: string, locationId?: string): Promise<void> {
  const q = new URLSearchParams({ from, to })
  if (locationId) q.set('locationId', locationId)
  const token = getToken()
  const res = await fetch(`${API_BASE_URL}/api/reports/payroll/export?${q}`, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  })
  if (!res.ok) throw new Error(`payroll export failed: ${res.status}`)
  const blob = await res.blob()
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  // The server's own name says whether it is the final payroll or a branch view (item 4 of 08.12.2026); a server that
  // sends none keeps the old one.
  a.download = attachmentName(res.headers.get('Content-Disposition')) ?? `maas_${from}_${to}.xlsx`
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}

export function getAdminLocations() {
  return apiRequest<AdminLocation[]>('/api/admin/locations')
}

export function createLocation(input: LocationInput) {
  return apiRequest<AdminLocation | { error: string }>('/api/admin/locations', {
    method: 'POST',
    body: input,
  })
}

export function updateLocation(id: string, input: LocationInput) {
  return apiRequest<AdminLocation | { error: string }>(`/api/admin/locations/${id}`, {
    method: 'PUT',
    body: input,
  })
}

export function deleteLocation(id: string) {
  return apiRequest<{ deleted: string } | { error: string }>(`/api/admin/locations/${id}`, {
    method: 'DELETE',
  })
}

export function setLocationActive(id: string, isActive: boolean) {
  return apiRequest<AdminLocation | { error: string }>(`/api/admin/locations/${id}/active`, {
    method: 'PUT',
    body: { isActive },
  })
}

export interface StaticQrResult {
  token: string
  expiresAtUtc: string | null
  locationName: string
  permanent: boolean
  validityDays: number | null
}

/** Static QR meant to be printed and posted at the location. Defaults to 60 days. */
export function generateStaticQr(
  locationId: string,
  validity: StaticQrValidityRequest = { validityDays: DEFAULT_STATIC_QR_VALIDITY_DAYS },
) {
  const query = staticQrValidityQuery(validity)
  return apiRequest<StaticQrResult | { error: string }>(`/api/admin/locations/${locationId}/static-qr?${query}`, {
    method: 'POST',
  })
}

/** Instantly revokes every outstanding QR (kiosk + any printed poster) for this location. */
export function invalidateLocationQr(locationId: string) {
  return apiRequest<{ locationId: string; qrVersion: number } | { error: string }>(
    `/api/admin/locations/${locationId}/invalidate-qr`,
    { method: 'POST' },
  )
}

/** Streams the .xlsx back as a blob and triggers a browser download. */
export async function downloadReportExcel(from: string, to: string, locationId?: string): Promise<void> {
  const q = new URLSearchParams({ from, to })
  if (locationId) q.set('locationId', locationId)
  const token = getToken()
  const res = await fetch(`${API_BASE_URL}/api/reports/summary/export?${q}`, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  })
  if (!res.ok) throw new Error(`export failed: ${res.status}`)
  const blob = await res.blob()
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `attendance_${from}_${to}.xlsx`
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}

// --- employees -------------------------------------------------------------

export interface InviteResult {
  employeeId: string
  /** Set when the account was activated with a temporary PIN. Shown once, never readable again. */
  tempPin: string | null
  /** Set when an activation link was issued instead. */
  activationToken: string | null
  activationUrl: string | null
}

export interface InvitePayload {
  fullName: string
  /** Structured name parts; the backend composes fullName as "firstName lastName" when both are set. */
  firstName?: string | null
  lastName?: string | null
  email?: string | null
  phoneNumber?: string | null
  locationId: string
  role: Role
  fatherName?: string | null
  position?: string | null
  birthYear?: number | null
  /** Full date of birth "yyyy-MM-dd" (preferred over birthYear). */
  birthDate?: string | null
  // Per-employee work hours "HH:mm" (empty/null → the location's shift is used).
  workStart?: string | null
  workEnd?: string | null
  // Fixed monthly salary in AZN for the payroll report; null/omitted → not set.
  monthlySalary?: number | null
  // Waives the check-in selfie. Defaults to FALSE server-side, so every caller must send it or the
  // exemption is silently switched off by an unrelated edit.
  photoExempt?: boolean
  // Grants field/mobile check-in ("Sahə ziyarəti"). Same null-default trap as photoExempt: every
  // updateEmployee caller must send it, or an unrelated edit silently revokes it.
  canFieldCheckIn?: boolean
  /** May this account ride on a brigade's shared phone? Off unless an admin grants it. */
  canShareDevice?: boolean
  // This ONE person's check-in mode, overriding their branch. NULL is a real value — "follow the
  // branch" — which is why these are tri-state and not the boolean-with-a-false-default the fields
  // above are: an omitted field here leaves the person on their branch, it does not revoke anything.
  qrlessCheckInOverride?: boolean | null
  requireGeofenceOverride?: boolean | null
  // The named shift this employee is on. Set → it decides hours, days AND rotation, and the three
  // workCycle fields below are ignored server-side. Same null-default rule as photoExempt: omit it on
  // an edit and the assignment is dropped.
  scheduleId?: string | null
  // Rotation, used only when scheduleId is null. Cycle length, how many of its first days are worked,
  // and one date the employee IS working.
  workCycleDays?: number | null
  workCycleOnDays?: number | null
  workCycleAnchor?: string | null
  // Who the DOCUMENTS say employs this person, and at which of that employer's sites, when it is not
  // the company whose system they are in. Nothing computes from them — attendance follows where the
  // person actually works. Same null-default rule as the fields above: an edit that omits them
  // CLEARS them, so every updateEmployee caller sends them.
  paperEmployer?: string | null
  paperSite?: string | null
}

/**
 * ONE ROW of the roster list — what `/api/admin/employees` returns per person.
 *
 * Deliberately a different type from AdminEmployee: the list no longer carries the fields only the
 * edit form reads (email, the name parts, salary, the per-person overrides). That is not an oversight
 * to be patched by widening this type — `EmployeeUpdateRequest` null-defaults every field it is not
 * handed, so a form fed from a list row would BLANK whatever the list leaves out. The form reads
 * getEmployee(id).
 */
export interface AdminEmployeeRow {
  id: string
  fullName: string
  fatherName: string | null
  position: string | null
  /** «Sənəd üzrə» — the employer and site the paperwork names, when it differs from where they work. */
  paperEmployer?: string | null
  paperSite?: string | null
  birthYear: number | null
  /** Full date of birth "yyyy-MM-dd" (preferred over birthYear); null on rows that only had a year. */
  birthDate?: string | null
  workStart?: string | null
  workEnd?: string | null
  /** True when an admin has granted this employee field/mobile check-in ("Sahə ziyarəti"). */
  canFieldCheckIn?: boolean
  /** May this account ride on a brigade's shared phone? Off unless an admin grants it. */
  canShareDevice?: boolean
  /** «Yalnız panel» — runs the panel, is not counted on the board, the tabel or any report. Read-only here:
   *  the operator sets it, and no form sends it (so no edit can switch it off). */
  panelOnly?: boolean
  /** The named shift they are on, if any, plus its name for display. */
  scheduleId?: string | null
  scheduleName?: string | null
  /** Rotation, used only when scheduleId is null. */
  workCycleDays?: number | null
  workCycleOnDays?: number | null
  phoneNumber: string | null
  role: Role
  locationId: string
  locationName: string | null
  /** Manager only: the branches they may SEE in reports. Empty on a manager = blank panel. */
  managedLocationIds: string[]
  managedLocationNames: string[]
  isActive: boolean
  activated: boolean
  /** Still on an admin-issued temporary PIN — i.e. has never signed in and chosen their own. */
  mustChangePin: boolean
  /** "Son aktivlik" — last time the employee opened the app (home/menu load). null = never opened. */
  lastActiveAtUtc: string | null
  /** True when at least one device is subscribed to push — i.e. announcements actually reach them. */
  pushEnabled?: boolean
  hasDevice: boolean
  deviceLabel: string | null
  boundAtUtc: string | null
  /** How many devices are bound, not just whether any is. */
  deviceCount?: number
}

/**
 * ONE employee, in full — what `/api/admin/employees/{id}` returns.
 *
 * The edit form and the profile screen read this and nothing else. Every field below is one the form
 * round-trips, so a screen that updates an employee must be fed from here.
 */
export interface AdminEmployee extends AdminEmployeeRow {
  firstName: string | null
  lastName: string | null
  email: string | null
  monthlySalary?: number | null
  /** True when an admin has waived the check-in selfie for this employee. */
  photoExempt?: boolean
  /** Per-person check-in mode. null = follow the branch; true/false = a pinned exception. */
  qrlessCheckInOverride?: boolean | null
  requireGeofenceOverride?: boolean | null
  /** Rotation anchor date "yyyy-MM-dd"; only meaningful with workCycleDays. */
  workCycleAnchor?: string | null
  /** When the employee accepted the data-processing notice; null = not yet. */
  consentAcceptedAtUtc?: string | null
  /** The last time the account was switched off or back on, and by whom; null when none was recorded. */
  activationChange?: ActivationChange | null
  /** «İşə qəbul tarixi» / «İşdən çıxma tarixi» (yyyy-MM-dd) — what the payroll prorates by. Entered by a person, set
   *  only through `setEmploymentDates`; never derived from the account being activated or switched off. */
  hireDate?: string | null
  terminationDate?: string | null
  createdAtUtc: string
}

/**
 * Who switched an account off — or back on — and when (the backend's ActivationAudit). Recorded since 04.12.2026;
 * before that nothing was, so an older switch has no entry. `byName` is a name in the company, or null; `bySupport`
 * says the platform's support did it.
 */
export interface ActivationChange {
  deactivated: boolean
  atUtc: string
  byName: string | null
  bySupport: boolean
}

export type EmployeeUpdatePayload = Omit<InvitePayload, never> & {
  isActive: boolean
  /** Manager only. Omit/undefined = leave as-is; [] = clear. Ignored for other roles. */
  managedLocationIds?: string[]
}

/** What the list screen narrows by. Every one of these is applied in SQL, not in the browser. */
export interface EmployeeQuery {
  page?: number
  pageSize?: number
  search?: string
  /** '' | 'activated' | 'pending' | 'notstarted' | 'nopush' | 'nodevice' — see StatusSel. */
  status?: string
  locationId?: string | null
  role?: string
  /** «İşdən çıxanlar» — the deactivated list, which is its own page rather than a filter. */
  showLeft?: boolean
}

export interface EmployeePage {
  items: AdminEmployeeRow[]
  total: number
  page: number
  pageSize: number
}

function employeeQs(q: EmployeeQuery): string {
  const p = new URLSearchParams()
  if (q.page) p.set('page', String(q.page))
  if (q.pageSize) p.set('pageSize', String(q.pageSize))
  if (q.search?.trim()) p.set('search', q.search.trim())
  if (q.status) p.set('status', q.status)
  if (q.locationId) p.set('locationId', q.locationId)
  if (q.role) p.set('role', q.role)
  if (q.showLeft) p.set('showLeft', 'true')
  return p.toString()
}

/**
 * One page of the roster.
 *
 * It used to be the whole company — every employee with every device binding they had ever had —
 * and the browser did the searching, filtering and paging afterwards. At 914 people that was 227
 * million rows read from a 1,081-row table on production. The rows this returns are LIST rows: the
 * edit form must not be fed from them (see getEmployee).
 */
export function getEmployees(query: EmployeeQuery = {}) {
  const qs = employeeQs({ page: 1, pageSize: 25, ...query })
  return apiRequest<EmployeePage>(`/api/admin/employees${qs ? `?${qs}` : ''}`)
}

/**
 * The WHOLE roster as list rows, for the few screens that genuinely need every name at once: the
 * leave picker, the equipment picker and the «kim hansı növbədə» counts. They are pickers, not lists —
 * paging a dropdown helps nobody — but they get the same cheap projection the list page does, instead
 * of the old per-employee device bindings.
 */
export async function getAllEmployees() {
  // The server hands out at most ROSTER_PAGE rows per request (AdminController.List) and answers a
  // bigger ask with its default of 25 — so «pageSize: 2000» quietly meant «the first 25 names», and the
  // shift counts and the equipment picker saw only those. Walk the pages instead. A company of 929 is
  // five requests of the same cheap list projection.
  const all: AdminEmployeeRow[] = []
  for (let page = 1; page <= ROSTER_MAX_PAGES; page++) {
    const r = await getEmployees({ page, pageSize: ROSTER_PAGE })
    if (r.status !== 200 || !r.data || !('items' in r.data)) return { status: r.status, data: null }
    all.push(...r.data.items)
    if (r.data.items.length < ROSTER_PAGE || all.length >= r.data.total) break
  }
  return { status: 200, data: all }
}

/** The most rows one /api/admin/employees request returns — the server's cap, not a preference. */
export const ROSTER_PAGE = 200
/** A stop for the page walk: 200 × 100 is far beyond any company, and a server that kept saying «more» stops here. */
const ROSTER_MAX_PAGES = 100

/** ONE employee, in full — what the edit form and the profile screen read. */
export function getEmployee(id: string) {
  return apiRequest<AdminEmployee | { error: string }>(`/api/admin/employees/${id}`)
}

/** The numbers above the list, counted server-side over the whole filtered set. */
export interface EmployeeStats {
  total: number
  activated: number
  notStarted: number
  noPush: number
  noDevice: number
  leftCount: number
}

/**
 * Counts for the metric cards and the «Diqqət tələb edir» tiles.
 *
 * Only the branch is sent, because only the branch ever narrowed these numbers: the cards have always
 * counted ACTIVE staff at the branch on screen, and the search box, the role picker and «İşdən
 * çıxanlar» have always left them alone. The status tiles ARE the status filter, so sending `status`
 * would make every tile read its own number back.
 */
export function getEmployeeStats(locationId?: string | null) {
  const qs = locationId ? `?locationId=${encodeURIComponent(locationId)}` : ''
  return apiRequest<EmployeeStats>(`/api/admin/employees/stats${qs}`)
}

/** The flags a bulk action decides from, for one employee. */
export interface EmployeeSelectionRow {
  id: string
  fullName: string
  /** The branch, so a picker can tell two people of the same name apart. */
  locationName: string | null
  isActive: boolean
  activated: boolean
  mustChangePin: boolean
  canShareDevice: boolean
  canFieldCheckIn: boolean
}

/**
 * EVERY employee the current filters match — ids and bulk flags only.
 *
 * This is what keeps «Hamısını seç» meaning «everyone this filter matches» now that the list is
 * paged. Without it the phrase would quietly shrink to «these twenty-five», and a permission granted
 * to a branch of forty would reach the first page of it.
 */
export function getEmployeeSelection(query: EmployeeQuery = {}) {
  const qs = employeeQs({ ...query, page: undefined, pageSize: undefined })
  return apiRequest<EmployeeSelectionRow[]>(`/api/admin/employees/selection${qs ? `?${qs}` : ''}`)
}

export function invite(payload: InvitePayload) {
  return apiRequest<InviteResult | { error: string }>('/api/admin/employees/invite', {
    method: 'POST',
    body: payload,
  })
}

export function updateEmployee(id: string, payload: EmployeeUpdatePayload) {
  return apiRequest<{ id: string } | { error: string }>(`/api/admin/employees/${id}`, {
    method: 'PUT',
    body: payload,
  })
}

/** The longest reason the backend accepts for a change of employment dates (EmploymentDatesAudit.MaxReasonLength). */
export const EMPLOYMENT_DATES_REASON_MAX = 300

/**
 * PUT /api/admin/employees/{id}/employment-dates — the hire and leaving dates, on their own endpoint so that no
 * `updateEmployee` caller has to carry them (the update request blanks whatever it is not sent). null = not entered.
 * The dates move money (the payroll prorates by them), so a change needs a reason, and it is written to the audit log
 * with both dates before and after and who made it. Saving the same dates again needs no reason and writes nothing.
 * Errors: ReasonRequired, ReasonTooLong (with `max`), TerminationBeforeHire, DateOutOfRange, EmployeeNotFound.
 */
export function setEmploymentDates(id: string, hireDate: string | null, terminationDate: string | null, reason: string) {
  return apiRequest<
    { id: string; hireDate: string | null; terminationDate: string | null } | { error: string; max?: number }
  >(`/api/admin/employees/${id}/employment-dates`, { method: 'PUT', body: { hireDate, terminationDate, reason } })
}

/** One recorded change of somebody's hire or leaving date, newest first. */
export interface EmploymentDatesChange {
  atUtc: string
  /** Who made it, by name in the company; null when not known. */
  byName: string | null
  /** Made by the platform's support inside a support session. */
  bySupport: boolean
  hireFrom: string | null
  hireTo: string | null
  terminationFrom: string | null
  terminationTo: string | null
  reason: string
}

/** GET /api/admin/employees/{id}/employment-dates/history — every change of the dates, newest first. */
export function getEmploymentDatesHistory(id: string) {
  return apiRequest<EmploymentDatesChange[] | { error: string }>(`/api/admin/employees/${id}/employment-dates/history`)
}

export function deleteEmployee(id: string, force = false) {
  const q = force ? '?force=true' : ''
  return apiRequest<{ deleted: string; forced: boolean } | { error: string }>(`/api/admin/employees/${id}${q}`, {
    method: 'DELETE',
  })
}

export function reinviteEmployee(id: string) {
  return apiRequest<InviteResult | { error: string }>(`/api/admin/employees/${id}/reinvite`, {
    method: 'POST',
  })
}

/** POST /api/admin/employees/{id}/reset-pin — set a random temporary PIN for an activated employee
 * who forgot theirs (a PIN can't be read back — only reset). Returns the temp PIN to pass on. */
/**
 * POST /api/admin/employees/bulk-reset-pin — issue fresh temporary PINs to a group, returned once.
 *
 * Not a recovery: a temporary PIN is hashed the moment it is made and cannot be read back. This gives
 * everybody named a NEW one, so any PIN already handed to them stops working.
 */
export function bulkResetPin(employeeIds: string[]) {
  return apiRequest<BulkPinResult | { error: string }>('/api/admin/employees/bulk-reset-pin', {
    method: 'POST',
    body: { employeeIds },
  })
}

export interface BulkPinResult {
  issued: { id: string; fullName: string; phoneNumber: string | null; tempPin: string }[]
  skipped: { id: string; fullName: string; reason: string }[]
}

export function resetPin(id: string) {
  return apiRequest<{ tempPin: string } | { error: string }>(`/api/admin/employees/${id}/reset-pin`, {
    method: 'POST',
  })
}

// --- bulk invite -----------------------------------------------------------

export interface BulkInviteRow {
  fullName: string
  phoneNumber?: string | null
  position?: string | null
  fatherName?: string | null
  birthYear?: number | null
  /** Full date of birth "yyyy-MM-dd" (preferred over birthYear — it feeds the birthday features). */
  birthDate?: string | null
  /** Per-row branch/role by NAME; null falls back to the batch's LocationId / Role. */
  roleName?: string | null
  locationName?: string | null
}

export interface BulkInvitePayload {
  locationId: string
  role: Role
  rows: BulkInviteRow[]
}

export interface BulkInviteCreated {
  employeeId: string
  fullName: string
  phoneNumber: string | null
  activationToken: string
  activationUrl: string
}

export interface BulkInviteResult {
  createdCount: number
  failedCount: number
  created: BulkInviteCreated[]
  failed: { fullName: string; error: string }[]
}

/** POST /api/admin/employees/bulk-invite — add many employees at once (one shared location + role).
 * Each row is validated independently; failures come back per-row without blocking the rest. */
export function bulkInvite(payload: BulkInvitePayload) {
  return apiRequest<BulkInviteResult | { error: string }>('/api/admin/employees/bulk-invite', {
    method: 'POST',
    body: payload,
  })
}

export interface BulkImportCreated {
  employeeId: string
  fullName: string
  phoneNumber: string | null
  /** Temporary PIN to hand out — the employee sets their own on first login. */
  tempPin: string
}

export interface BulkImportResult {
  createdCount: number
  failedCount: number
  created: BulkImportCreated[]
  failed: { fullName: string; error: string }[]
}

/** POST /api/admin/employees/bulk-import — add many employees at once, each ACTIVATED with a temporary
 * PIN (no activation link). The employee signs in with phone + temp PIN and is forced to set their own. */
export function bulkImport(payload: BulkInvitePayload) {
  return apiRequest<BulkImportResult | { error: string }>('/api/admin/employees/bulk-import', {
    method: 'POST',
    body: payload,
  })
}

// --- missed-checkout requests (forgot to scan out) -------------------------

export interface MissedCheckoutPending {
  id: string
  employeeName: string
  locationName: string
  attendanceDate: string
  requestedCheckOutAtUtc: string
  reason: string
  requestedAtUtc: string
  /** This employee's self-reports this month — the visibility deterrent. */
  monthlyCount: number
}

/** GET /api/admin/missed-checkout/pending — forgotten-checkout requests awaiting review, scoped to the
 * caller's locations (managers) or all (admin). */
export function getMissedCheckoutPending() {
  return apiRequest<MissedCheckoutPending[]>('/api/admin/missed-checkout/pending')
}

/** POST .../approve — write the requested check-out onto the record and recompute that day. */
export function approveMissedCheckout(id: string, reason: string) {
  return apiRequest<{ status: string } | { error: string }>(`/api/admin/missed-checkout/${id}/approve`, {
    method: 'POST',
    body: { reason },
  })
}

/** POST .../reject — decline the request (the day stays open for the admin to handle). */
export function rejectMissedCheckout(id: string, reason: string) {
  return apiRequest<{ status: string } | { error: string }>(`/api/admin/missed-checkout/${id}/reject`, {
    method: 'POST',
    body: { reason },
  })
}

/** What the server read out of an uploaded .xlsx. Every field the single-employee form collects —
 *  Rol/Filial arrive as the NAMES the admin typed, resolved server-side at import. */
export interface ParsedXlsxRow {
  fullName: string
  phoneNumber: string | null
  position: string | null
  fatherName: string | null
  birthYear: number | null
  /** "yyyy-MM-dd" when the file carried a full date; null when it only had a year. */
  birthDate: string | null
  email: string | null
  roleName: string | null
  locationName: string | null
}

/** GET /api/admin/employees/xlsx-template — download a ready-to-fill .xlsx with the expected columns.
 * Returns false on failure. Authed, so it fetches the blob rather than using a plain link. */
export async function downloadXlsxTemplate(): Promise<boolean> {
  const token = getToken()
  try {
    const res = await fetch(`${API_BASE_URL}/api/admin/employees/xlsx-template`, {
      headers: token ? { Authorization: `Bearer ${token}` } : {},
    })
    if (!res.ok) return false
    const blob = await res.blob()
    const url = URL.createObjectURL(blob)
    const a = document.createElement('a')
    a.href = url
    a.download = 'isciler-sablon.xlsx'
    document.body.appendChild(a)
    a.click()
    a.remove()
    URL.revokeObjectURL(url)
    return true
  } catch {
    return false
  }
}

/** POST /api/admin/employees/parse-xlsx — upload an .xlsx and get its rows back (parsing only, creates
 * nothing). Multipart, so it can't ride the JSON apiRequest helper. */
export async function parseXlsx(file: File): Promise<{ status: number; rows: ParsedXlsxRow[] }> {
  const form = new FormData()
  form.append('file', file)
  const token = getToken()
  try {
    const res = await fetch(`${API_BASE_URL}/api/admin/employees/parse-xlsx`, {
      method: 'POST',
      headers: token ? { Authorization: `Bearer ${token}` } : {},
      body: form,
    })
    const data = res.ok ? await res.json() : null
    return { status: res.status, rows: (data?.rows as ParsedXlsxRow[]) ?? [] }
  } catch {
    return { status: 0, rows: [] }
  }
}

/** Testing helper — clears an employee's check-in/check-out history so the same account +
 * device can be used to re-test the scan flow. Keeps the account and device binding. */
export function resetEmployeeAttendance(id: string) {
  return apiRequest<{ attendanceRecordsDeleted: number; summariesDeleted: number } | { error: string }>(
    `/api/admin/employees/${id}/reset-attendance`,
    { method: 'POST' },
  )
}

/** Photo audit: clear ONE employee's reference selfie — re-seeds on their next check-in. The old picture is deleted,
 *  and the reset is written to the audit log with the admin's `reason` (required, ≤ 300 characters). */
export function resetReferencePhoto(id: string, reason: string) {
  return apiRequest<{ id: string } | { error: string; max?: number }>(`/api/admin/employees/${id}/reset-reference-photo`, {
    method: 'POST',
    body: { reason },
  })
}

/** How many people a «reset everyone» would touch — shown to the admin, who types it back to confirm. */
export function getReferencePhotoSummary() {
  return apiRequest<{ withReference: number }>('/api/admin/employees/reference-photos/summary')
}

/** Photo audit: clear ALL employees' reference selfies (e.g. all were the admin's face at setup). `expectedCount` is the
 *  number the admin confirmed; when it no longer matches, nothing is cleared and the answer is 409 `CountChanged` with
 *  the current `count`. */
export function resetAllReferencePhotos(reason: string, expectedCount: number) {
  return apiRequest<{ reset: number } | { error: string; count?: number; max?: number }>(
    '/api/admin/employees/reset-all-reference-photos',
    { method: 'POST', body: { reason, expectedCount } },
  )
}

// --- device changes --------------------------------------------------------

export interface PendingDeviceChange {
  requestId: string
  employeeId: string
  employeeName: string
  /** A short one-way tag of the device on the account now — never the device id itself, which is half
   *  of a PIN-recovery credential and does not leave the server. */
  currentDeviceTag: string | null
  /** The same tag for the device asking to be added. */
  newDeviceTag: string | null
  requestedAtUtc: string
  /** New devices this person arrived with in the last 30 days, adopted at a poster or approved. */
  recentNewDevices: number
  /** The poster has stopped adopting new phones for them: this request is the allowance running out,
   *  and approving it reopens the allowance. */
  autoBindLimitReached: boolean
}

export function getPendingDeviceChanges() {
  return apiRequest<PendingDeviceChange[]>('/api/admin/device-change/pending')
}

export function approveDeviceChange(id: string) {
  return apiRequest<{ status: string } | { error: string }>(`/api/admin/device-change/${id}/approve`, {
    method: 'POST',
  })
}

export function rejectDeviceChange(id: string) {
  return apiRequest<{ status: string } | { error: string }>(`/api/admin/device-change/${id}/reject`, {
    method: 'POST',
  })
}

// --- PIN reset requests ("PIN-i unutdum") ----------------------------------

export interface PendingPinReset {
  requestId: string
  employeeId: string
  employeeName: string
  phoneNumber: string | null
  email: string | null
  requestedAtUtc: string
}

export function getPendingPinResets() {
  return apiRequest<PendingPinReset[]>('/api/admin/pin-resets')
}

/** Resets the employee's PIN and closes the request; returns the temporary PIN to pass on. */
export function resolvePinReset(id: string) {
  return apiRequest<{ tempPin: string } | { error: string }>(`/api/admin/pin-resets/${id}/resolve`, {
    method: 'POST',
  })
}

export function dismissPinReset(id: string) {
  return apiRequest<{ status: string } | { error: string }>(`/api/admin/pin-resets/${id}/dismiss`, {
    method: 'POST',
  })
}

// --- bound devices ---------------------------------------------------------

export interface DeviceBinding {
  id: string
  employeeId: string
  employeeName: string
  deviceLabel: string | null
  /** How the binding came to exist — "AutoBind" is the one worth a second look. */
  boundVia: 'Activation' | 'AutoBind' | 'AdminApproval'
  boundAtUtc: string
  lastSeenAtUtc: string
}

/** GET /api/admin/device-bindings — every active binding, newest first. An employee holds one per
 * browser context (Safari, the installed PWA), so several rows per person is normal. */
export function getDeviceBindings() {
  return apiRequest<DeviceBinding[]>('/api/admin/device-bindings')
}

/** A handset carrying more than one employee — a brigade's shared phone. Invisible until now: every
 *  device limit is per EMPLOYEE, so nothing bounded or displayed how many accounts one phone held. */
export interface SharedDevice {
  /** One of the handset's bindings — names the handset for revoke-all. The device id itself stays on the
   *  server. */
  deviceKey: string
  label: string | null
  accountCount: number
  lastSeenAtUtc: string | null
  employees: {
    bindingId: string
    employeeId: string
    fullName: string
    position: string | null
    /** False means this account is riding on a shared phone WITHOUT permission — a leftover from
     *  before the rule existed, and a row worth an admin's decision. */
    canShareDevice: boolean
    boundAtUtc: string
  }[]
}

export function getSharedDevices() {
  return apiRequest<SharedDevice[]>('/api/admin/device-bindings/shared')
}

/** Revoke every account on one handset — the answer to a lost brigade phone. Does NOT sign anyone
 *  out; it stops that device scanning and leaves every account exactly as it was. */
export function revokeSharedDevice(deviceKey: string) {
  return apiRequest<{ revoked: number } | { error: string }>(
    `/api/admin/device-bindings/device/revoke-all?bindingId=${encodeURIComponent(deviceKey)}`,
    { method: 'POST' },
  )
}

/** POST /api/admin/device-bindings/{id}/revoke — kill one context. The row is kept and marked
 * revoked, which is what stops the next scan from silently re-adopting it. */
export function revokeDeviceBinding(id: string) {
  return apiRequest<{ status: string } | { error: string }>(`/api/admin/device-bindings/${id}/revoke`, {
    method: 'POST',
  })
}

// --- super-admin: the companies themselves ----------------------------------

/** One tenant, with the numbers that say whether it is actually in use. */
export interface SuperTenant {
  id: string
  slug: string
  displayName: string
  color: string | null
  logoUrl: string | null
  isActive: boolean
  createdAtUtc: string
  host: string
  employeeCount: number
  locationCount: number
  /** "yyyy-MM-dd" of the last scan, or null if nobody has ever scanned. */
  lastScanDate: string | null
  /** False while the company's admin account still belongs to nobody — built, not yet handed over. */
  hasAdmin: boolean
  plan: string | null
  maxEmployees: number | null
  maxLocations: number | null
  /** Negotiated flat monthly price (AZN); null = billed on the graduated per-employee formula. */
  monthlyPriceOverride: number | null
  /** Demo end date (ISO), or null for an ordinary paying subscription. */
  trialEndsAtUtc: string | null
  /** Feature keys turned OFF for this tenant (see /super/features for the catalogue). */
  disabledFeatures: string[]
  /** True when the company's last scan is Baku's today — «Bu gün skan edən». */
  scannedToday: boolean
  /** VÖEN (10 digits) or null. */
  taxId: string | null
  /** «Fəaliyyət sahəsi» — a label from /super/industries, or null. */
  industry: string | null
  /** «Məsul şəxs» — company metadata; the login is the Admin account. */
  contactName: string | null
  contactEmail: string | null
  /** 9 digits, no leading 0. */
  contactPhone: string | null
  /** When the login invitation last went out by e-mail, or null. */
  inviteSentAtUtc: string | null
}

export interface CreateTenantInput {
  slug: string
  displayName?: string
  adminName?: string
  adminPhone?: string
  /** 4 digits; omit to have one generated. */
  adminPin?: string
  locationName?: string
  latitude?: number
  longitude?: number
  taxId?: string
  industry?: string
  contactName?: string
  contactEmail?: string
  contactPhone?: string
  locationAddress?: string
  /** «İlkin status»; omitted = active. */
  isActive?: boolean
  /** Omitted = send the invitation when there is an address. */
  sendInvite?: boolean
}

/** Why the login invitation did not go by e-mail — the console then hands it over itself. */
export type InviteError = 'NotConfigured' | 'SendFailed' | 'TenantInactive'

export interface CreateTenantResult {
  id: string
  slug: string
  /** What the operator typed — the handover card names the company, not its hostname label. */
  displayName: string
  host: string
  isActive: boolean
  /** The company's admin account. It exists from creation; it belongs to nobody until named. */
  adminId: string
  adminName: string
  /** Null when the company was created without naming an admin — the ordinary case now. */
  adminPhone: string | null
  adminEmail: string | null
  /** Shown once — there is no way to read it back, only to reset it. Null with no admin named. */
  tempPin: string | null
  inviteSent: boolean
  inviteError: InviteError | null
}

/** GET /api/super/tenants/{id} — one company in depth (the details screen). */
export interface SuperTenantDetail {
  id: string
  slug: string
  displayName: string
  name: string
  color: string | null
  logoUrl: string | null
  host: string
  isActive: boolean
  createdAtUtc: string
  employeeCount: number
  locationCount: number
  checkInsThisMonth: number
  lastScanDate: string | null
  scannedToday: boolean
  hasAdmin: boolean
  taxId: string | null
  industry: string | null
  contactName: string | null
  contactEmail: string | null
  contactPhone: string | null
  inviteSentAtUtc: string | null
  /** Null when there is no admin signing in with the contact address. */
  inviteAccepted: boolean | null
  plan: string | null
  maxEmployees: number | null
  maxLocations: number | null
  monthlyPriceOverride: number | null
  trialEndsAtUtc: string | null
  disabledFeatures: string[]
  /** The opt-in features (backend TenantFeatures.OptIn) with this company's state — the «Funksiyalar» card. */
  optInFeatures?: { key: string; label: string; description: string; enabled: boolean }[]
  admins: { id: string; name: string; phone: string | null }[]
  recentActions: { actorName: string; action: string; details: string | null; createdAtUtc: string }[]
  selfCorrections: { last90Days: number; latest: SuperSelfCorrection[] }
}

export function getSuperTenantDetail(id: string, signal?: AbortSignal) {
  return apiRequest<SuperTenantDetail | { error: string }>(`/api/super/tenants/${id}`, { signal })
}

/** PUT /api/super/tenants/{id}/features/{key} — switch ONE opt-in feature on or off for a company. Idempotent;
 *  audited in the console and in the company's own log. Never part of the plan call, which replaces everything. */
export function setSuperTenantFeature(id: string, key: string, enabled: boolean) {
  return apiRequest<
    { id: string; key: string; enabled: boolean; enabledFeatures: string[]; changed: boolean } | { error: string }
  >(`/api/super/tenants/${id}/features/${encodeURIComponent(key)}`, { method: 'PUT', body: { enabled } })
}

/** GET /api/super/industries — the «Fəaliyyət sahəsi» catalogue. */
export function getIndustries() {
  return apiRequest<string[] | { error: string }>('/api/super/industries')
}

export interface TenantProfileInput {
  displayName: string
  taxId: string | null
  industry: string | null
  contactName: string | null
  contactEmail: string | null
  contactPhone: string | null
}

/** PUT /api/super/tenants/{id}/profile — «Redaktə et». Replaces every field: always send the whole form. */
export function setTenantProfile(id: string, input: TenantProfileInput) {
  return apiRequest<{ id: string } | { error: string; field?: string; max?: number }>(
    `/api/super/tenants/${id}/profile`,
    { method: 'PUT', body: input },
  )
}

export interface SendInviteResult {
  adminId: string
  fullName: string
  email: string
  tempPin: string
  inviteSent: boolean
  inviteError: InviteError | null
}

/** POST /api/super/tenants/{id}/invite — «Dəvəti göndər»: a fresh temporary PIN, mailed to the contact. */
export function sendTenantInvite(id: string) {
  return apiRequest<SendInviteResult | { error: string }>(`/api/super/tenants/${id}/invite`, { method: 'POST' })
}

/** POST /api/super/tenants/bulk-active — «Passiv et» / «Geri qaytar» on a selection. */
export function bulkSetTenantActive(ids: string[], isActive: boolean) {
  return apiRequest<
    { isActive: boolean; updated: string[]; skipped: { id: string; error: string }[] } | { error: string }
  >('/api/super/tenants/bulk-active', { method: 'POST', body: { ids, isActive } })
}

/** GET /api/super/tenants/export — the list as .xlsx (all companies, or just `ids`). Saves the file. */
export async function downloadTenantsExport(ids?: string[]): Promise<boolean> {
  const qs = ids && ids.length > 0 ? `?ids=${encodeURIComponent(ids.join(','))}` : ''
  const token = getToken()
  const res = await fetch(`${API_BASE_URL}/api/super/tenants/export${qs}`, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  })
  if (!res.ok) return false
  const blob = await res.blob()
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  const disposition = res.headers.get('Content-Disposition') ?? ''
  const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)
  a.download = match ? decodeURIComponent(match[1]) : 'sirketler.xlsx'
  document.body.appendChild(a)
  a.click()
  a.remove()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
  return true
}

export interface TenantEmployeeRow {
  id: string
  fullName: string
  position: string | null
  phone: string | null
  email: string | null
  role: 'Employee' | 'Manager' | 'Admin'
  isActive: boolean
  locationName: string | null
  lastActiveAtUtc: string | null
  createdAtUtc: string
}

export interface TenantEmployeesPage {
  total: number
  page: number
  pageSize: number
  rows: TenantEmployeeRow[]
}

/** GET /api/super/tenants/{id}/employees — the «İşçilər» tab, paged and searched on the server. */
export function getTenantEmployees(
  id: string,
  params: { q?: string; status?: 'active' | 'inactive' | 'all'; page?: number; pageSize?: number } = {},
) {
  const qs = new URLSearchParams()
  if (params.q) qs.set('q', params.q)
  if (params.status) qs.set('status', params.status)
  if (params.page) qs.set('page', String(params.page))
  if (params.pageSize) qs.set('pageSize', String(params.pageSize))
  return apiRequest<TenantEmployeesPage | { error: string }>(`/api/super/tenants/${id}/employees?${qs.toString()}`)
}

export interface TenantLocationRow {
  id: string
  name: string
  address: string | null
  isActive: boolean
  latitude: number
  longitude: number
  radiusMeters: number
  qrlessCheckIn: boolean
  employeeCount: number
  lastScanDate: string | null
}

/** GET /api/super/tenants/{id}/locations — the «Filiallar» tab. */
export function getTenantLocations(id: string) {
  return apiRequest<TenantLocationRow[] | { error: string }>(`/api/super/tenants/${id}/locations`)
}

export interface TenantScanRow {
  id: string
  employeeName: string
  locationName: string
  date: string
  checkInAtUtc: string | null
  checkOutAtUtc: string | null
  faceMatchStatus: string
}

/** GET /api/super/tenants/{id}/scans — «Bütün skanlara bax». */
export function getTenantScans(id: string, take = 100) {
  return apiRequest<TenantScanRow[] | { error: string }>(`/api/super/tenants/${id}/scans?take=${take}`)
}

export interface SuperMe {
  isSuperAdmin: boolean
  /** "Full" | "Support" | "Billing" | null (not an operator). */
  role: string | null
  /** The mutating powers this operator's role holds — used to hide actions they can't perform. */
  permissions: string[]
}

/** Who the current operator is + what their role lets them do. Asked once by the operator shell. */
export function getSuperMe() {
  return apiRequest<SuperMe>('/api/super/me')
}

// ── Operator team + roles (operator console) ─────────────────────────────────
export interface TeamMember {
  employeeId: string
  fullName: string
  phone: string | null
  tenantName: string | null
  role: string
  /** Named Full in the server's configuration (App__FullOperatorEmployeeIds) — not changeable from the console.
   *  Absent from a server older than SEC-032. */
  roleFromConfig?: boolean
  isYou: boolean
  resolved: boolean
}

export interface TeamResponse {
  roles: string[]
  rows: TeamMember[]
}

/** GET /api/super/team — every allowlisted operator + their role. */
export function getTeam() {
  return apiRequest<TeamResponse | { error: string }>('/api/super/team')
}

/** PUT /api/super/team/{employeeId}/role — set an operator's role. */
export function setOperatorRole(employeeId: string, role: string) {
  return apiRequest<{ employeeId: string; role: string } | { error: string }>(
    `/api/super/team/${employeeId}/role`,
    { method: 'PUT', body: { role } },
  )
}

export function getSuperTenants(signal?: AbortSignal) {
  return apiRequest<SuperTenant[] | { error: string }>('/api/super/tenants', { signal })
}

export interface SuperDashboard {
  totalTenants: number
  activeTenants: number
  totalEmployees: number
  checkInsToday: number
  checkInsThisMonth: number
  attention: { id: string; slug: string; displayName: string; reason: string }[]
}

/** GET /api/super/dashboard — platform-wide KPIs + a short "needs attention" list. */
export function getSuperDashboard() {
  return apiRequest<SuperDashboard | { error: string }>('/api/super/dashboard')
}

export interface SuperAuditEntry {
  id: string
  actorName: string
  action: string
  targetTenantId: string | null
  targetTenantSlug: string | null
  details: string | null
  ipAddress: string | null
  createdAtUtc: string
}

/** GET /api/super/audit — the platform action trail, most recent first. */
export function getSuperAudit(take = 100) {
  return apiRequest<SuperAuditEntry[] | { error: string }>(`/api/super/audit?take=${take}`)
}

export interface SuperUser {
  id: string
  tenantId: string
  tenantSlug: string | null
  tenantName: string | null
  fullName: string
  phone: string | null
  email: string | null
  role: string
  isActive: boolean
  mustChangePin: boolean
  lastActiveAtUtc: string | null
}

/** GET /api/super/users?q= — find any employee across all tenants (name/phone/email, min 2 chars). */
export function searchSuperUsers(q: string) {
  return apiRequest<SuperUser[] | { error: string }>(`/api/super/users?q=${encodeURIComponent(q)}`)
}

/** Reset a person's PIN (returns a one-time temp PIN) and revoke their sessions. */
export function resetSuperUserPin(id: string) {
  return apiRequest<{ id: string; tempPin: string } | { error: string }>(`/api/super/users/${id}/reset-pin`, { method: 'POST' })
}

/** Turn an account back on (undo a kill-switch that left a tenant headless). */
export function reactivateSuperUser(id: string) {
  return apiRequest<{ id: string; isActive: boolean } | { error: string }>(`/api/super/users/${id}/reactivate`, { method: 'POST' })
}

/** Invalidate every token the person holds, without touching their PIN. */
export function revokeSuperUserSessions(id: string) {
  return apiRequest<{ id: string } | { error: string }>(`/api/super/users/${id}/revoke-sessions`, { method: 'POST' })
}

export interface ImpersonateResult {
  token: string
  tenantSlug: string
  tenantName: string
  adminName: string
  /** Which seat was borrowed — the banner says "manager" rather than implying admin. */
  role: 'Admin' | 'Manager'
}

/** Someone inside a company whose session the console may borrow. Admins and managers only —
 *  a borrowed worker session could create attendance, which support must never be able to do. */
export interface ImpersonationTarget {
  id: string
  fullName: string
  role: 'Admin' | 'Manager'
  /** The name the seat is shown under (server's RoleDisplay): companyAdmin, structureManager, timekeeper, or manager
   *  where the company has no Structure Manager. Display only — the borrowed seat is decided by `role`. */
  displayRole?: string
  /** The branches a manager would see. Empty for an admin (they see everything) and for a manager
   *  with nothing assigned yet — which is itself worth seeing before borrowing them. */
  branches: string[]
}

export function getImpersonationTargets(id: string) {
  return apiRequest<ImpersonationTarget[] | { error: string }>(
    `/api/super/tenants/${id}/impersonation-targets`,
  )
}

/** POST /api/super/tenants/{id}/impersonate — mint a short-lived session inside this company.
 *  Without employeeId it borrows the founding admin, as the button did before targets could be
 *  chosen. */
export function impersonateTenant(id: string, employeeId?: string) {
  const qs = employeeId ? `?employeeId=${encodeURIComponent(employeeId)}` : ''
  return apiRequest<ImpersonateResult | { error: string }>(
    `/api/super/tenants/${id}/impersonate${qs}`,
    { method: 'POST' },
  )
}

/** POST /api/super/tenants/{id}/view — the same session with the writes taken off it.
 *  For «Qrup rəhbəri»: read the company through its own admin screens, change nothing. The token
 *  carries `ro` and the server refuses every mutating request it makes (ViewOnlyBoundary). */
export function viewTenant(id: string, employeeId?: string) {
  const qs = employeeId ? `?employeeId=${encodeURIComponent(employeeId)}` : ''
  return apiRequest<ImpersonateResult | { error: string }>(
    `/api/super/tenants/${id}/view${qs}`,
    { method: 'POST' },
  )
}

export interface SuperFeature {
  key: string
  label: string
}

/** GET /api/super/features — the togglable feature catalogue (key + Azerbaijani label). */
export function getSuperFeatures() {
  return apiRequest<SuperFeature[] | { error: string }>('/api/super/features')
}

export interface TenantPlanInput {
  plan: string | null
  maxEmployees: number | null
  maxLocations: number | null
  /** Negotiated flat monthly price (AZN); null clears it → billing uses the formula. */
  monthlyPriceOverride: number | null
  /** Feature keys to turn OFF. */
  disabledFeatures: string[]
  /**
   * Demo end date, "yyyy-MM-dd" or null for no demo.
   *
   * ALWAYS send it. This request replaces every field it names, so omitting this one clears a
   * company's demo as a side effect of editing their feature switches — the same shape of trap as
   * EmployeeUpdateRequest, which blanks what it omits.
   */
  trialEndsAtUtc: string | null
}

/** PUT /api/super/tenants/{id}/plan — set plan, soft limits, price override and disabled features. */
export function setTenantPlan(id: string, input: TenantPlanInput) {
  return apiRequest<{ id: string } | { error: string }>(`/api/super/tenants/${id}/plan`, { method: 'PUT', body: input })
}

// ── Billing (operator console) ───────────────────────────────────────────────
export interface BillingRow {
  tenantId: string
  slug: string
  displayName: string
  /** The chosen package (one of BillingResponse.packages) — it prices the company; null = none chosen. */
  plan: string | null
  /** The package the head-count falls into — what prices the company while `plan` is null. */
  autoPackage: string
  /** Live breakdown on the current package: what a period not yet marked is priced at. */
  ratePerEmployee: number
  locationCount: number
  locationFee: number
  /** What a month not yet marked costs today — on a settled month after a change, the price from next month on. */
  liveAmount: number
  /** false = a churned tenant still shown because it has a settled invoice for this period. */
  isActive: boolean
  employeeCount: number
  amount: number
  priceOverride: number | null
  isPaid: boolean
  paidAtUtc: string | null
  note: string | null
  /** true once the period has an invoice row (amount snapshotted); false = priced live. */
  settled: boolean
  /** Does not pay yet and did not pay this month: shown, but in none of the totals (amount is 0). */
  exempt: boolean
}

export interface BillingResponse {
  year: number
  month: number
  /** totalCount = the companies that owe this month; exemptCount = the ones that do not pay yet, counted apart. */
  totals: {
    billed: number; collected: number; outstanding: number; paidCount: number; totalCount: number; exemptCount: number
  }
  /** The packages a company can be put on (qrlog.az's four, «Xüsusi», «Ödənişsiz»), straight from the backend's Pricing. */
  packages: BillingPackage[]
  rows: BillingRow[]
}

export interface BillingPackage {
  name: string
  ratePerEmployee: number
  /** AZN per active branch per month — 0 on a package that charges none. */
  locationFee: number
  /** «Ödənişsiz»: the company does not pay yet and is left out of the totals. */
  nonPaying: boolean
}

/** Pricing.NonPayingPackage — the plan of a company that does not pay yet. */
export const NON_PAYING_PLAN = 'Ödənişsiz'

/**
 * How a company is priced. `{ plan }` — a package by name, or null for «Avtomatik» (the head-count's package);
 * either one REMOVES a fixed price, so the bill is calculated. `{ fixedPrice }` — «Fərdi qiymət», typed by hand.
 */
export type BillingPricingChoice = { plan: string | null } | { fixedPrice: number }

/** PUT /api/super/tenants/{id}/billing/package — set how a company is priced (see BillingPricingChoice). */
export function setBillingPackage(id: string, choice: BillingPricingChoice) {
  return apiRequest<{ tenantId: string; plan: string | null; monthlyPriceOverride: number | null } | { error: string }>(
    `/api/super/tenants/${id}/billing/package`,
    { method: 'PUT', body: choice },
  )
}

/** GET /api/super/billing — every active company's bill for a month + totals. */
export function getBilling(year: number, month: number) {
  return apiRequest<BillingResponse | { error: string }>(`/api/super/billing?year=${year}&month=${month}`)
}

/** GET /api/super/billing/export — the month on the screen as .xlsx (every company, or just `ids`). Saves the file. */
export async function downloadBillingExport(year: number, month: number, ids?: string[]): Promise<boolean> {
  const only = ids && ids.length > 0 ? `&ids=${encodeURIComponent(ids.join(','))}` : ''
  const token = getToken()
  const res = await fetch(`${API_BASE_URL}/api/super/billing/export?year=${year}&month=${month}${only}`, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  })
  if (!res.ok) return false
  const url = URL.createObjectURL(await res.blob())
  const a = document.createElement('a')
  a.href = url
  a.download = `odenisler_${year}-${String(month).padStart(2, '0')}.xlsx`
  document.body.appendChild(a)
  a.click()
  a.remove()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
  return true
}

export interface BillingMarkInput {
  year: number
  month: number
  isPaid: boolean
  amount?: number | null
  note?: string | null
}

/** POST /api/super/tenants/{id}/billing — mark a company's bill for a period paid/unpaid. */
export function markBilling(id: string, input: BillingMarkInput) {
  return apiRequest<{ tenantId: string; isPaid: boolean } | { error: string }>(
    `/api/super/tenants/${id}/billing`,
    { method: 'POST', body: input },
  )
}

// ── Health / usage (operator console) ────────────────────────────────────────
export type HealthStatus = 'healthy' | 'quiet' | 'dormant' | 'new'

export interface HealthRow {
  tenantId: string
  slug: string
  displayName: string
  plan: string | null
  employeeCount: number
  maxEmployees: number | null
  overEmployeeLimit: boolean
  locationCount: number
  maxLocations: number | null
  lastScanDate: string | null
  daysSinceLastScan: number | null
  checkInsToday: number
  checkInsThisMonth: number
  status: HealthStatus
}

export interface HealthResponse {
  summary: { healthy: number; quiet: number; dormant: number; totalActiveUsers: number; checkInsToday: number }
  rows: HealthRow[]
}

/** GET /api/super/health — every active company's live usage + activity signals, worst first. */
export function getHealth() {
  return apiRequest<HealthResponse | { error: string }>('/api/super/health')
}

// ── Scan speed on real phones (operator console, audit 03.12.2026 P1-5) ────────
export interface Spread { count: number; p50: number | null; p95: number | null; p99: number | null }

export interface ScanTelemetryReport {
  days: number
  scans: number
  errors: number
  /** From the poster read to the result on screen. */
  total: Spread
  /** The server's own time for the scan request. */
  server: Spread
  steps: { step: string; count: number; p50: number | null; p95: number | null }[]
  byPhone: { platform: string; model: string; os: string | null; count: number; p50: number | null; p95: number | null; noPhoto: number }[]
  byCompany: { company: string; count: number; p50: number | null; p95: number | null; serverP95: number | null }[]
  byBuild: { build: string; count: number; first: string; p50: number | null; p95: number | null }[]
  outcomes: { outcome: string; count: number }[]
  noPhoto: { reason: string; count: number }[]
  errorList: { message: string; count: number; last: string; path: string | null; build: string | null }[]
}

/** GET /api/super/scan-telemetry — how scans went on the phones that made them, anonymous, over the last `days`. */
export function getScanTelemetry(days: number) {
  return apiRequest<ScanTelemetryReport | { error: string }>(`/api/super/scan-telemetry?days=${days}`)
}

// ── Global announcements (operator console) ──────────────────────────────────
export interface GlobalAnnouncement {
  id: string
  title: string
  message: string
  isActive: boolean
  scheduledForUtc: string | null
  createdByName: string
  createdAtUtc: string
}

/** GET /api/super/announcements — the operator's platform-wide broadcasts, newest first. */
export function getGlobalAnnouncements() {
  return apiRequest<GlobalAnnouncement[] | { error: string }>('/api/super/announcements')
}

/** POST /api/super/announcements — broadcast a message to every company's employees. */
export function createGlobalAnnouncement(input: { title: string; message: string; scheduledForUtc?: string | null }) {
  return apiRequest<{ id: string } | { error: string }>('/api/super/announcements', { method: 'POST', body: input })
}

/** POST /api/super/announcements/{id}/retire — stop showing a broadcast (kept, not deleted). */
export function retireGlobalAnnouncement(id: string) {
  return apiRequest<{ id: string; isActive: boolean } | { error: string }>(
    `/api/super/announcements/${id}/retire`,
    { method: 'POST' },
  )
}

export function createTenant(input: CreateTenantInput) {
  return apiRequest<CreateTenantResult | { error: string }>('/api/super/tenants', { method: 'POST', body: input })
}

/**
 * POST /api/super/tenants/{id}/admin — give the company's admin account to a real person.
 *
 * The operator builds a company before it has an owner, so this is the handover: it names the admin,
 * issues the temporary PIN they sign in with, and returns it once. It claims the account the company
 * was created with rather than adding a second one, unless that account already belongs to somebody.
 */
export function setTenantAdmin(id: string, input: { phone: string; fullName?: string; pin?: string }) {
  return apiRequest<SetTenantAdminResult | { error: string }>(`/api/super/tenants/${id}/admin`, {
    method: 'POST',
    body: input,
  })
}

export interface SetTenantAdminResult {
  id: string
  fullName: string
  phone: string
  /** True when a second admin was added beside an existing one, false when the unclaimed one was named. */
  created: boolean
  tempPin: string
}

/**
 * GET /api/super/tenants/{id}/deletable — what deleting this company would destroy.
 *
 * Asked before the button is offered, so the console never shows an action that would only refuse,
 * and so the operator sees the row counts of the company they are about to remove.
 */
export function getTenantDeletable(id: string) {
  return apiRequest<TenantDeletable | { error: string }>(`/api/super/tenants/${id}/deletable`)
}

export interface TenantDeletable {
  id: string
  displayName: string
  /** False when any rail stops it — see `reason`. */
  canDelete: boolean
  /** Which rail: TenantIsActive | TenantHasHistory | TenantHasInvoices | TenantHasOperator. */
  reason: string | null
  usage: { records: number; summaries: number; visits: number; invoices: number }
  /** Row counts per table, only the non-empty ones. */
  rows: Record<string, number>
}

/** A correction somebody in the company made to their OWN day (the single-admin rule) — the platform's view. */
export interface SuperSelfCorrection {
  employeeName: string
  date: string
  kind: string
  checkInBeforeUtc: string | null
  checkOutBeforeUtc: string | null
  checkInAfterUtc: string | null
  checkOutAfterUtc: string | null
  reason: string
  atUtc: string
  awaitsApproval: boolean
}

/** GET /api/super/tenants/{id} — read here for its self-corrections: a company's only admin fixing their own
 *  pay is exactly what nobody inside that company can look over. */
export function getSuperTenantSelfCorrections(id: string) {
  return apiRequest<{ selfCorrections: { last90Days: number; latest: SuperSelfCorrection[] } } | { error: string }>(
    `/api/super/tenants/${id}`,
  )
}

/** DELETE /api/super/tenants/{id} — permanent. `confirm` must be the company's own display name. */
export function deleteTenant(id: string, confirm: string) {
  return apiRequest<DeleteTenantResult | { error: string }>(
    `/api/super/tenants/${id}`,
    { method: 'DELETE', body: { confirm } },
  )
}

export interface DeleteTenantResult {
  deleted: string
  rowsDeleted: number
  photosDeleted: number
  /** Photos named but not removed — storage has no transaction and can fail silently. */
  photosPending: number
}

export function setTenantActive(id: string, isActive: boolean) {
  return apiRequest<{ id: string; isActive: boolean } | { error: string }>(`/api/super/tenants/${id}/active`, {
    method: 'PUT',
    body: { isActive },
  })
}

export function setTenantBranding(id: string, input: { displayName?: string; color?: string; logoUrl?: string }) {
  return apiRequest<{ id: string } | { error: string }>(`/api/super/tenants/${id}/branding`, {
    method: 'PUT',
    body: input,
  })
}

// --- schedules (qrafik) — reusable shift templates for the location form ------

/** A named shift ("növbə"): hours, working days and an optional rotation, assigned to employees.
 *  Live, not a template — editing one changes how everyone on it is judged, past days included. */
export interface Schedule {
  id: string
  name: string
  /** The branch this shift belongs to, or null for one the whole company shares. */
  locationId: string | null
  /** Resolved for display; null for a company-wide shift. */
  locationName: string | null
  shiftStart: string // "HH:mm"
  shiftEnd: string
  /** The SECOND stretch of a day worked in two — «əlavə qüvvə» 07:00–11:00, home, then 22:00–07:00.
   *  Null on every ordinary shift, and that is what confines the split-shift scan path to the crews
   *  whose roster actually says two blocks. Both or neither; a half-filled pair means no window. */
  secondShiftStart?: string | null
  secondShiftEnd?: string | null
  /** True when both ends of the second stretch are set — the list badges the shift with it. */
  isSplit?: boolean
  lateThresholdMinutes: number
  workDaysMask: number
  /** Rotation; null = none and workDaysMask decides. */
  workCycleDays: number | null
  workCycleOnDays: number | null
  workCycleAnchor: string | null
  isOvernight: boolean
  /**
   * Days whose hours differ from shiftStart/shiftEnd, keyed by day number as a string
   * ("0" = Sunday … "6" = Saturday — the same layout workDaysMask uses). Only the days that DIFFER
   * appear; everything else follows the shift's own times.
   */
  dayHours: Record<string, { start: string; end: string }>
  /**
   * «Elastik qrafik»: nobody on this shift is due at any hour — they come and go when they like, several times a
   * day, across midnight if they like; the day is the hours actually worked. No lateness, no early leave, no
   * «Qayıb». The hours above mean nothing then (the server stores 00:00–23:59).
   */
  isFlexible?: boolean
  /** Optional hour norm for a flexible shift, in minutes; null = «Normasız». Comparison only. */
  flexibleNormMinutes?: number | null
  /** What the norm is counted over. A daily norm applies on the workDaysMask days. */
  flexibleNormPeriod?: 'day' | 'week'
}

/** isFlexible left out (undefined) means «unchanged» on the server — see ScheduleFlexibility. */
export type ScheduleInput = Omit<Schedule, 'id' | 'isOvernight' | 'locationName'>

/**
 * «Əvəzləmə» — the days one person worked somebody else's shift.
 *
 * A pointer to a SHIFT, never a pair of times: hours typed onto a day are a copy, and a copy drifts
 * from the rota it came from. Everything downstream — the overnight pivot that closes a night with a
 * morning scan, the working-day mask, the late threshold — then applies with no special case.
 */
export interface ShiftOverrideRow {
  id: string
  date: string
  scheduleId: string
  scheduleName: string
  shiftStart: string
  shiftEnd: string
  note: string | null
}

export function getShiftOverrides(employeeId: string) {
  return apiRequest<ShiftOverrideRow[]>(`/api/admin/shift-overrides/employee/${employeeId}`)
}

/** Re-callable for the same date — correcting «it was Gecə B» must not need a delete first. */
export function setShiftOverride(body: {
  employeeId: string
  date: string
  scheduleId: string
  note?: string | null
}) {
  return apiRequest<{ ok: true } | { error: string }>('/api/admin/shift-overrides', { method: 'POST', body })
}

export function removeShiftOverride(id: string) {
  return apiRequest<{ ok: true } | { error: string }>(`/api/admin/shift-overrides/${id}`, { method: 'DELETE' })
}

export function getSchedules() {
  return apiRequest<Schedule[]>('/api/admin/schedules')
}

export function createSchedule(input: ScheduleInput) {
  return apiRequest<Schedule | { error: string }>('/api/admin/schedules', { method: 'POST', body: input })
}

export function updateSchedule(id: string, input: ScheduleInput) {
  return apiRequest<Schedule | { error: string }>(`/api/admin/schedules/${id}`, { method: 'PUT', body: input })
}

/**
 * Put a list of employees on one shift, or clear it (scheduleId = null).
 *
 * A branch-pinned shift only reaches that branch's staff; anyone else in the list is skipped and
 * counted rather than failing the call, so a filtered list carrying one outsider still works.
 */
export function bulkSchedule(employeeIds: string[], scheduleId: string | null) {
  return apiRequest<{ changed: number; skipped: number; total: number } | { error: string }>(
    '/api/admin/employees/bulk-schedule',
    { method: 'POST', body: { employeeIds, scheduleId } },
  )
}

export function deleteSchedule(id: string) {
  return apiRequest<{ deleted: string } | { error: string }>(`/api/admin/schedules/${id}`, { method: 'DELETE' })
}

// --- Aylıq Tabel ------------------------------------------------------------

export interface TabelLegendItem {
  code: string
  label: string
}

export interface TabelRow {
  /** Days of the month (1-based) the person corrected themselves — marked on the grid. */
  selfCorrectedDays?: number[] | null
  /** SEC-003: days (1-based) recorded at a doubtful offline phone time nobody has checked yet — marked «!». */
  offlineSuspectDays?: number[] | null
  employeeId: string
  employeeName: string
  position: string | null
  locationName: string
  /** One code per day of the month, index 0 = day 1. Empty string = a day not yet reached. */
  days: string[]
  workedDays: number
  absentDays: number
  leaveDays: number
  /** The breakdown behind leaveDays. Vacation + sick + unpaid = leaveDays; restDays is separate —
   *  a rest day is DayOff, never OnLeave, so it was never inside the total. */
  vacationDays?: number
  sickDays?: number
  unpaidDays?: number
  restDays?: number
  /** Ezamiyyət, apart from leave: on a trip the person WAS working, just away from a poster. */
  tripDays: number
  workedHours: number
  /**
   * «Elastik qrafik»: per day, what to print INSTEAD of the code — hours («8», «7.5»), «0» for no scan, «Açıq» for a
   * session nobody closed; null where the code stands (a fixed-hours day, a leave, a holiday). Absent for a row with
   * no flexible day at all.
   */
  flexibleCells?: (string | null)[] | null
  /** A DAILY norm summed over the month's norm days so far — comparison only. Never set for a weekly norm. */
  normHours?: number | null
  /** A WEEKLY norm, week by week (Monday–Sunday): the week's whole total against the norm, never divided into days. */
  normWeeks?: TabelNormWeek[] | null
  /** The weekly norm in hours, for the «Norma» column. */
  weeklyNormHours?: number | null
}

export interface TabelNormWeek {
  /** Monday and Sunday, ISO dates — the edge weeks reach into the months beside this one. */
  from: string
  to: string
  normHours: number
  workedHours: number
  /** The week's Sunday has passed. */
  finished: boolean
  /** Leave or a holiday fell in it — the norm is not reduced for it, the reader is told. */
  hasLeaveOrHoliday: boolean
}

export interface TabelReport {
  year: number
  month: number
  scopeLabel: string
  daysInMonth: number
  rows: TabelRow[]
  legend: TabelLegendItem[]
}

/** The monthly timesheet grid. Manager-visible (scoped server-side to their own branch). */
export function getTabel(year: number, month: number, locationId?: string) {
  const q = new URLSearchParams({ year: String(year), month: String(month) })
  if (locationId) q.set('locationId', locationId)
  return apiRequest<TabelReport | { error: string }>(`/api/reports/tabel?${q}`)
}

/** Streams the tabel .xlsx back as a blob and triggers a browser download. */
export async function downloadTabelExcel(year: number, month: number, locationId?: string): Promise<void> {
  const q = new URLSearchParams({ year: String(year), month: String(month) })
  if (locationId) q.set('locationId', locationId)
  const token = getToken()
  const res = await fetch(`${API_BASE_URL}/api/reports/tabel/export?${q}`, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  })
  if (!res.ok) throw new Error(`tabel export failed: ${res.status}`)
  const blob = await res.blob()
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `tabel_${year}_${String(month).padStart(2, '0')}.xlsx`
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}

// --- geofence fit -----------------------------------------------------------
// Sites whose GPS circle refuses people who are standing at them. Every refusal was already in the
// audit log and on no screen: the scan fails, the worker taps four more times, gives up, and the day
// is written as Qayıb.

export interface GeofenceFitRow {
  locationId: string
  locationName: string
  radiusMeters: number
  rejections: number
  peopleAffected: number
  /** The closest anybody stood when refused — the number that says WHICH problem this is. */
  nearestRejectedMeters: number | null
  medianRejectedMeters: number | null
  /** How far the site already accepts people from, as evidence of the room the crew needs. */
  farthestAcceptedMeters: number | null
  /** "Tight" — a few metres short, widen it. "Misplaced" — the circle is somewhere else, move it. */
  verdict: 'Tight' | 'Misplaced'
}

export interface GeofenceFitReport {
  days: number
  checked: number
  rows: GeofenceFitRow[]
}

/** GET /api/reports/geofence-fit?days=… */
export function getGeofenceFit(days = 40) {
  return apiRequest<GeofenceFitReport | { error: string }>(`/api/reports/geofence-fit?days=${days}`)
}

// --- shift mismatch ---------------------------------------------------------
// People whose real arrival times disagree with the shift they are assigned to. A wrong shift is
// silent — see the backend's ShiftFit — so this is the screen that goes looking for it.

export interface ShiftMismatchRow {
  employeeId: string
  fullName: string
  position: string
  locationName: string
  /** "20:00–06:00" — the hours, because comparing them to the real ones is the whole point. */
  shiftLabel: string
  /** The named shift, or null when the hours came from the location. */
  scheduleName: string | null
  scans: number
  offScans: number
  worstGapHours: number
  /** "HH:mm:ss" — the span of their actual arrivals. */
  earliestIn: string
  latestIn: string
  /**
   * Days stored as one impossible shift — in before dawn, out after dark. That is what a night
   * worked on a day shift looks like from the inside, and the arrival times alone never show it.
   */
  splitNightDays: number
}

export interface ShiftMismatchReport {
  days: number
  /** How many employees had enough scans to judge — so an empty list reads as "nobody", not "did not run". */
  checked: number
  rows: ShiftMismatchRow[]
}

/** GET /api/reports/shift-mismatch?days=… */
export function getShiftMismatch(days = 21) {
  return apiRequest<ShiftMismatchReport | { error: string }>(`/api/reports/shift-mismatch?days=${days}`)
}

// --- stuck devices ----------------------------------------------------------
// People whose phones refuse to scan (GPS/camera family) with no successful scan since. A stuck
// phone loses a recorded day EVERY day until a human touches it — this list is who to visit.

export interface StuckDeviceRow {
  employeeId: string
  fullName: string
  locationName: string
  phoneNumber: string | null
  lastFailureAtUtc: string
  failureCount30d: number
  /** "GpsPermissionDenied, GpsTimeout" — bare codes, comma-joined. */
  reasons: string
  platform: 'ios' | 'android' | null
  lastSuccessfulScanAtUtc: string | null
}

/** GET /api/reports/stuck-devices */
export function getStuckDevices() {
  return apiRequest<StuckDeviceRow[] | { error: string }>('/api/reports/stuck-devices')
}

// --- doubtful offline records (SEC-003) ----------------------------------------
// An offline scan is written at the phone's time, and the phone's clock is the person's to change. The server records
// every such scan — a crew with no signal must never lose its day — and marks the ones whose time it cannot believe.
// This list is those marks nobody has looked at: date-independent, like the stuck devices above.

/** Why an offline scan's phone time is in doubt — the server's OfflineScanFlags, by name. */
export type OfflineScanFlag = 'LateSync' | 'ClockSkew' | 'ClockBehindServer' | 'OnlineSinceScan'

export interface OfflineSuspectRow {
  recordId: string
  employeeId: string
  employeeName: string
  locationName: string
  /** The attendance day (yyyy-MM-dd). */
  date: string
  /** Each side: the phone's time (the record's), when the server received it (null = scanned online), and why. */
  checkInAtUtc: string | null
  checkInReceivedAtUtc: string | null
  checkInFlags: OfflineScanFlag[]
  checkOutAtUtc: string | null
  checkOutReceivedAtUtc: string | null
  checkOutFlags: OfflineScanFlag[]
  /** An admin has since changed the times by hand — their name. */
  manualBy: string | null
  /** The requester's own record: they cannot check their own day. */
  isOwn: boolean
}

/** GET /api/reports/offline-suspects */
export function getOfflineSuspects() {
  return apiRequest<OfflineSuspectRow[] | { error: string }>('/api/reports/offline-suspects')
}

/** «İşçi Statistikaları» — one person's figures over the period (finished days) plus today, live. */
export interface HrStatsEmployee {
  employeeId: string
  name: string
  locationId: string
  locationName: string
  position: string | null
  workedDays: number
  onTimeDays: number
  lateDays: number
  lateMinutes: number
  absentDays: number
  permissionCount: number
  permissionDays: number
  sickCount: number
  sickDays: number
  /** null = nothing to divide by — shown as «—». */
  attendancePercent: number | null
  onTimePercent: number | null
  today: 'present' | 'late' | 'permission' | 'sick' | 'leave' | 'absent' | 'pending' | 'dayOff' | null
  /** Days worked on «Elastik qrafik» — outside workedDays and both rates: nobody was due, so there is no rate. */
  flexibleWorkedDays?: number
}

export interface HrStatsLocation {
  locationId: string
  name: string
  employees: number
  attendancePercent: number | null
  lateDays: number
  permissionCount: number
  sickDays: number
}

export interface HrStatsReport {
  from: string
  to: string
  countedTo: string
  activeEmployees: number
  presentToday: number
  lateToday: number
  permissionToday: number
  sickToday: number
  attendancePercent: number | null
  employees: HrStatsEmployee[]
  locations: HrStatsLocation[]
}

/** GET /api/reports/hr-stats — the leadership statistics section of the dashboard. */
export function getHrStats(from: string, to: string, locationId?: string) {
  const q = new URLSearchParams({ from, to })
  if (locationId) q.set('locationId', locationId)
  return apiRequest<HrStatsReport | { error: string }>(`/api/reports/hr-stats?${q}`)
}
