namespace AttendanceQR.Application.Reporting;

/// <summary>Whether the caller is allowed to see the requested scope.</summary>
public enum ReportAccess
{
    Allowed,
    Forbidden
}

/// <summary>One employee's totals over the report period.</summary>
public sealed record EmployeeReportRow(
    Guid EmployeeId,
    string EmployeeName,
    string LocationName,
    int WorkDays,
    int LateCount,
    int AbsentDays,
    int IncompleteDays,
    double TotalWorkedHours,
    double OvertimeHours,
    int LeaveDays,
    // Ezamiyyət, counted apart. Both are stored as OnLeave — a business trip is
    // "approved, not an unexcused absence", the same as a holiday — but they are
    // opposite facts about a person: on leave they were not working, on a trip they
    // were working somewhere with no poster. Summed together, a driver away for a
    // month read as a month of annual leave on every report.
    int TripDays,
    int PermissionDays,
    // Hours the check-out fell short of shift end — the mirror of OvertimeHours. Hours-only, like
    // overtime; never auto-converted to money. At the record's tail so positional callers compile.
    double EarlyLeaveHours = 0,
    // Hours in the door BEFORE shift start. Separate from overtime on purpose — see
    // AttendanceCalculator.DayComputation for why folding it in would mint phantom hours.
    double EarlyArriveHours = 0,
    // The leave breakdown, added 2026-09-04 because the export put «Məzuniyyət», «Xəstəlik»,
    // «Ödənişsiz» and «İstirahət» in ONE column headed «Məzuniyyət/İcazə». Those are four different
    // entitlements: annual leave comes off a yearly balance, sick needs a certificate, unpaid is not
    // paid at all, and a rest day is neither. Production held 495 days of annual leave, 415 of rest,
    // 31 of sick and 23 unpaid — all reported as one number that read as annual leave.
    //
    // LeaveDays deliberately KEEPS its old meaning (every non-trip leave day) and stays where it is:
    // the payroll's divisor used to be built from it, and a figure a report has printed for months
    // keeps its meaning. (Since audit DAT-002/003 the payroll counts the person's norm from their
    // schedule directly — PayrollCalendar — and reads neither this nor OffDayLeaveDays.)
    //
    // Three of these four sum to LeaveDays; İSTİRAHƏT DOES NOT. A rest day resolves to DayOff rather
    // than OnLeave (AttendanceCalculator.ResolveNoRecordStatus), so it was never inside LeaveDays and
    // must never be added to it — it is a day off, not an entitlement, and putting it in the payroll
    // divisor would change what people are paid. It is reported beside them because the register the
    // accountant reads should say which days were rest, and because 415 of production's leave-shaped
    // days are exactly that.
    int VacationDays = 0,
    int SickDays = 0,
    int UnpaidDays = 0,
    int RestDays = 0,
    // Leave/permission/trip days that landed on a day this person was not scheduled to work. Not a
    // figure anyone reads — it existed to be taken back OUT of the old payroll divisor, which
    // counted a Sunday inside a holiday as a working day. The payroll no longer reads it (audit
    // DAT-002/003: PayrollCalendar asks the schedule itself); kept so the summary's shape holds.
    int OffDayLeaveDays = 0,
    // Who the DOCUMENTS say employs this person, when it is not the company running this report.
    // Null on almost everybody. Nothing above is computed from it — every figure in this row is about
    // where the person actually worked — but the file the owner reads has to be able to say why a
    // name on Green Garden's report sits on Bakı Abadlıq's payroll, instead of leaving them to ask.
    string? PaperEmployer = null,
    string? PaperSite = null,
    // «Gözlənilir» days (PendingRule): scheduled working days whose start + late grace has not passed
    // yet — today, or yesterday for the minutes a late-night grace runs past midnight. NOT in
    // AbsentDays, so nothing is deducted for them; added back into the payroll's count of working
    // days (PayrollMath), so the daily rate does not move while a shift has not started.
    int PendingDays = 0,
    // SEC-003. Days in the period with a record scanned OFFLINE (its time is the phone's clock), and of those, the
    // days whose phone time is in doubt and nobody has checked yet. Neither changes any figure above — the days count
    // as the records say until somebody voids one — they tell the reader which figures rest on a phone's clock.
    int OfflineDays = 0,
    int OfflineSuspectDays = 0,
    // Approved hourly leave («saatlıq icazə») in the period, in hours: all of it, and the paid / unpaid parts that were
    // not spent at work (DailySummary.LeaveMinutes). Beside TotalWorkedHours, never inside it.
    double HourlyLeaveHours = 0,
    double PaidLeaveHours = 0,
    double UnpaidLeaveHours = 0,
    // The unpaid part as a share of days, each day measured against its own shift (HourlyLeaveShare) — what the
    // payroll deducts for, beside absences and unpaid leave days.
    decimal UnpaidLeaveDayShare = 0m)
{
    /// <summary>
    /// Hours that count towards pay: the hours actually worked plus the paid hourly leave that was not spent at work.
    /// Worked out here, never stored, so a historical row (written before hourly leave existed) reads its worked hours.
    /// </summary>
    public double PayableHours => Math.Round(TotalWorkedHours + PaidLeaveHours, 2);
}

/// <summary>Column totals across all rows.</summary>
public sealed record ReportTotals(
    int WorkDays,
    int LateCount,
    int AbsentDays,
    int IncompleteDays,
    double TotalWorkedHours,
    double OvertimeHours,
    int LeaveDays,
    // Ezamiyyət, counted apart. Both are stored as OnLeave — a business trip is
    // "approved, not an unexcused absence", the same as a holiday — but they are
    // opposite facts about a person: on leave they were not working, on a trip they
    // were working somewhere with no poster. Summed together, a driver away for a
    // month read as a month of annual leave on every report.
    int TripDays,
    int PermissionDays,
    // Hours the check-out fell short of shift end — the mirror of OvertimeHours. Hours-only, like
    // overtime; never auto-converted to money. At the record's tail so positional callers compile.
    double EarlyLeaveHours = 0,
    // Hours in the door BEFORE shift start. Separate from overtime on purpose — see
    // AttendanceCalculator.DayComputation for why folding it in would mint phantom hours.
    double EarlyArriveHours = 0,
    // The leave breakdown, added 2026-09-04 because the export put «Məzuniyyət», «Xəstəlik»,
    // «Ödənişsiz» and «İstirahət» in ONE column headed «Məzuniyyət/İcazə». Those are four different
    // entitlements: annual leave comes off a yearly balance, sick needs a certificate, unpaid is not
    // paid at all, and a rest day is neither. Production held 495 days of annual leave, 415 of rest,
    // 31 of sick and 23 unpaid — all reported as one number that read as annual leave.
    //
    // LeaveDays deliberately KEEPS its old meaning (every non-trip leave day) and stays where it is:
    // the payroll's divisor used to be built from it, and a figure a report has printed for months
    // keeps its meaning. These four are additive detail, and they sum to LeaveDays.
    int VacationDays = 0,
    int SickDays = 0,
    int UnpaidDays = 0,
    int RestDays = 0,
    // Leave/permission/trip days that landed on a day this person was not scheduled to work. Not a
    // figure anyone reads — it existed to be taken back OUT of the old payroll divisor, which
    // counted a Sunday inside a holiday as a working day. The payroll no longer reads it (audit
    // DAT-002/003: PayrollCalendar asks the schedule itself); kept so the summary's shape holds.
    int OffDayLeaveDays = 0,
    // Hourly leave across the rows (EmployeeReportRow): all of it, and the paid / unpaid parts not spent at work.
    double HourlyLeaveHours = 0,
    double PaidLeaveHours = 0,
    double UnpaidLeaveHours = 0)
{
    /// <summary>The rows' payable hours added up — worked plus paid hourly leave (EmployeeReportRow.PayableHours).</summary>
    public double PayableHours => Math.Round(TotalWorkedHours + PaidLeaveHours, 2);
}

/// <summary>The full report payload, shared by the JSON and Excel endpoints.</summary>
public sealed record AttendanceReport(
    DateOnly From,
    DateOnly To,
    string ScopeLabel,
    IReadOnlyList<EmployeeReportRow> Rows,
    ReportTotals Totals);

/// <summary>A location the caller may see/filter by (invite + report filter dropdowns).</summary>
public sealed record LocationDto(Guid Id, string Name);

/// <summary>One day of an employee's month — the breakdown behind the profile's summary tiles, so a
/// "Gecikmə 3" can be expanded to the three actual days. Status is the computed DailySummaryStatus name.</summary>
public sealed record EmployeeDayRow(
    DateOnly Date,
    string Status,
    DateTime? CheckInAtUtc,
    DateTime? CheckOutAtUtc,
    int WorkedMinutes,
    int LateMinutes,
    // The leave type behind an OnLeave day ("Vacation"/"Sick"/"Unpaid"/"BusinessTrip"), so the profile
    // day-breakdown can name it instead of collapsing every leave to "Məzuniyyət". Null when not leave.
    string? LeaveType = null,
    // Approved hourly leave that day, in minutes — beside WorkedMinutes, never inside it.
    int HourlyLeaveMinutes = 0);

/// <summary>One employee's payroll line for the period, on the fixed-monthly-salary model (see
/// <see cref="PayrollMath"/>): the salary is earned over the person's working days of each calendar month, and a
/// day's share is deducted for each unexcused absence and each working day of unpaid leave. Paid leave, sick leave,
/// permission and business trips are working days that are paid. Overtime is carried as hours only — never
/// auto-converted to money.
///
/// <see cref="ScheduledDays"/> is the person's working days INSIDE the period and the employment — the days the line
/// pays for; <see cref="NormDays"/> is the whole months' working days, the divisor. They are equal for a whole month of
/// somebody employed throughout.</summary>
public sealed record PayrollRow(
    Guid EmployeeId,
    string EmployeeName,
    string LocationName,
    decimal? MonthlySalary,
    int ScheduledDays,
    int WorkDays,
    int AbsentDays,
    int LeaveDays,
    int PermissionDays,
    double OvertimeHours,
    decimal PerDay,
    decimal Deduction,
    decimal Payable,
    // Mirror of OvertimeHours, same rule: displayed as hours, never money.
    double EarlyLeaveHours = 0,
    double EarlyArriveHours = 0,
    // The same breakdown as EmployeeReportRow, carried through to the sheet the accountant actually
    // receives. LeaveDays above stays the total.
    int VacationDays = 0,
    int SickDays = 0,
    int UnpaidDays = 0,
    int RestDays = 0,
    // Ezamiyyət. NOT derivable from the others: LeaveDays already excludes trips, so the difference
    // between it and the four types above is not a trip count — it is days a summary marked OnLeave
    // that no surviving LeaveRecord covers (a record deleted after the night job ran). Carried
    // explicitly rather than computed, or the sheet would print that residue under «Ezamiyyət».
    int TripDays = 0,
    /// <summary>Days in the period the person corrected themselves — the accountant sees them before paying.</summary>
    int SelfCorrectedDays = 0,
    // SEC-003 — a WARNING beside the pay, never a change to it. The pay counts every recorded day as worked, an offline
    // one included: an honest crew without signal must be paid for its day, and only a person can tell honest from
    // backdated. So the accountant is told how much of the line rests on offline times nobody has checked yet.
    /// <summary>Days with a doubtful offline time nobody has checked («Yoxlanıldı») or voided — either side.</summary>
    int OfflineSuspectDays = 0,
    /// <summary>Of those, the days whose very PRESENCE rests on a doubtful offline arrival alone (no other arrival that
    /// day that is ordinary or already checked). Only these can move money: a doubtful departure moves hours, and hours
    /// are never paid. Never more than WorkDays.</summary>
    int OfflineDoubtfulPresenceDays = 0,
    /// <summary>How much less the line would pay if every one of those days were voided as false (each would then read
    /// Qayıb): the line priced again with them charged, <c>Payable − Payable(voided)</c> — exact under the month-count
    /// rounding and the per-month floor, which «days × PerDay» is not. An upper bound for the accountant, NOT part of
    /// Payable.</summary>
    decimal OfflineAtStake = 0m,
    // ── DAT-002 / DAT-003 (2026-12): what the money below is now computed from. At the record's tail so positional
    // callers still compile. ──
    /// <summary>The person's working days in the WHOLE month(s) the period touches — the divisor («Ayda 22 iş günü»).</summary>
    int NormDays = 0,
    /// <summary>The salary earned for <see cref="ScheduledDays"/>: the monthly salary itself for a whole month, its
    /// share for a part — «660 × 7 ÷ 22 = 210». <see cref="Payable"/> is this less <see cref="Deduction"/>. Only days
    /// up to today: a day still to come is never in it (see the Forecast fields).</summary>
    decimal Accrued = 0m,
    /// <summary>The unpaid-leave days that were charged: only those that were working days. <see cref="UnpaidDays"/>
    /// keeps counting calendar days, the way the tabel prints «ÖM» — a Sunday inside the leave is still part of it,
    /// it just costs nothing.</summary>
    int UnpaidWorkingDays = 0,
    /// <summary>The absences that were charged — those inside the employment. Equal to <see cref="AbsentDays"/>
    /// unless an absence falls before the hire date or after the leaving date.</summary>
    int DeductedAbsentDays = 0,
    /// <summary>«İşə qəbul tarixi» / «İşdən çıxma tarixi», as entered; null when not.</summary>
    DateOnly? HireDate = null,
    DateOnly? TerminationDate = null,
    /// <summary>
    /// What the accountant should look at before paying this line, as stable codes (the screen and the sheet word them):
    /// <list type="bullet">
    /// <item><c>Prorated</c> — the employment covers only part of the period's months: the salary is paid for part.</item>
    /// <item><c>NoHireDate</c> — the account came alive, or the person first turned up, inside the period and no hire
    /// date is entered: the salary is counted from the period's start. Neither is taken for a hire date.</item>
    /// <item><c>EmploymentUnknown</c> — no hire date is entered (and nothing in the period suggests a start inside it,
    /// which would be <c>NoHireDate</c>): the line assumes the person was employed before the period. Never guessed.</item>
    /// <item><c>NoTerminationDate</c> — the account is switched off and no leaving date is entered: the salary is
    /// counted to the period's end. Switching an account off is NOT taken for leaving.</item>
    /// <item><c>WorkedOutsideEmployment</c> / <c>AbsentOutsideEmployment</c> — attendance on days outside the entered
    /// dates; neither paid nor deducted.</item>
    /// <item><c>CalendarNorm</c> — a month with no working day by the person's schedule; calendar days were the norm.</item>
    /// <item><c>AbsentOnNonWorkingDay</c> — a charged «Qayıb» on a day the schedule does not hold (a mark on a day off,
    /// or a schedule changed since). Charged as before.</item>
    /// <item><c>DayOffOnWorkingDay</c> — a day recorded as a day off that today's schedule calls a working day: the
    /// branch's week, the rotation or the assigned shift changed after it was recorded, and the norm is today's.</item>
    /// <item><c>UnpaidLeaveWithoutDays</c> — unpaid leave on record over <see cref="UnpaidLeaveWithoutDayRows"/>
    /// working days that have passed with no day row (an account switched off, say): paid, not charged — the money is
    /// read from the rows, as before PR #95. Unpaid leave still to come is the forecast's, which DOES count it as not
    /// paid: the two part company only on these lines, so they say how many days. The owner's decision Q-19.</item>
    /// <item><c>MissingDayRows</c> — <see cref="MissingDayRows"/> working days up to today with no day row at all:
    /// paid, not charged, and printed «Q» by the tabel's calendar fallback. See docs/maas-tabel-uygunsuzlugu.md.</item>
    /// <item><c>OtherBranchDays</c> — <see cref="OtherBranchDays"/> days of the period have a day row at a branch
    /// outside this report's scope: the line still pays them, so the same salary is in that branch's table too. Pay it
    /// from the company-wide report only (decision list Q-12).</item>
    /// <item><c>PendingDecisions</c> — <see cref="PendingDecisions"/> things in the period still wait for a person's
    /// decision (a kept scan, a record a scan set aside): the line is priced as the days stand now, and a decision rebuilds
    /// its day, which may change the money. Check before the final pay (independent audit 09.12.2026, AUD-05).</item>
    /// </list>
    /// </summary>
    IReadOnlyList<string>? Notes = null,
    /// <summary>Each calendar month of the period, priced on its own — the figures above are their sums.</summary>
    IReadOnlyList<PayrollMonthLine>? Months = null,
    // ── Round 2 of the DAT-002 / DAT-003 fix (2026-12). ──
    /// <summary>Working days up to today, inside the period and the employment, with no day row and nothing on
    /// record to explain it (an unpaid leave, an account still being set up). Paid, never charged — see the
    /// <c>MissingDayRows</c> note.</summary>
    int MissingDayRows = 0,
    /// <summary>Working days up to today, inside the period and the employment, that an unpaid leave on record covers
    /// but that have no day row — see the <c>UnpaidLeaveWithoutDays</c> note. Paid, not charged; the count is there so
    /// the accountant can deduct them by hand until the owner rules (decision list Q-19).</summary>
    int UnpaidLeaveWithoutDayRows = 0,
    // The forecast — set only when the period runs past today, and never part of the figures above. The money fields
    // are what the WHOLE period comes to if every remaining working day is paid (today's figures plus the remaining
    // days), less unpaid leave already on record for them; null with no forecast or no salary.
    /// <summary>Working days after today inside the period and the employment: what the forecast assumes is paid.</summary>
    int? ForecastDays = null,
    /// <summary>Of <see cref="ForecastDays"/>, the days an unpaid leave on record covers — forecast as not paid.</summary>
    int? ForecastUnpaidDays = null,
    decimal? ForecastAccrued = null,
    decimal? ForecastDeduction = null,
    decimal? ForecastPayable = null,
    // ── Decision list Q-12 (2026-12): a WARNING beside the pay, never a change to it. ──
    /// <summary>Days of the period, up to today, on which the person has a day row at a branch OUTSIDE this report's
    /// scope — a stored row, or today's live day at the branch they are at now. The line still pays its working days
    /// among them (a working day with no row here is paid — <see cref="MissingDayRows"/>), so the same salary is counted
    /// again in that branch's table. Always 0 on the company-wide report. A count only: the branch is never named, so a
    /// manager learns how many days, never where.</summary>
    int OtherBranchDays = 0,
    // ── Independent audit 09.12.2026, AUD-05: a WARNING beside the pay, never a change to it. ──
    /// <summary>Scans the scan path kept for a person (KeptScan) whose day is in the period and that nobody has decided
    /// yet. In a branch view only those on days this line holds here — the rule <see cref="OfflineSuspectDays"/> follows.
    /// </summary>
    int PendingKeptScans = 0,
    /// <summary>Records of the period a scan set aside (AttendanceReview — a deferred check-out, a parked morning) that
    /// nobody has decided yet; scoped as <see cref="PendingKeptScans"/>.</summary>
    int PendingReviews = 0,
    // Hourly leave in the period (EmployeeReportRow): all of it, and the unpaid part the deduction includes.
    double HourlyLeaveHours = 0,
    double UnpaidLeaveHours = 0)
{
    /// <summary>What still waits for a person's decision on this line: <see cref="PendingKeptScans"/> +
    /// <see cref="PendingReviews"/>. The money above is priced as the days stand now; a decision rebuilds its day.</summary>
    public int PendingDecisions => PendingKeptScans + PendingReviews;
}

/// <summary>One calendar month of a payroll line. A period across two months is two of these, each on its own norm
/// and daily rate. The forecast fields mean what they mean on <see cref="PayrollRow"/>, for this month's part of the
/// period: set only when the month runs past today.</summary>
public sealed record PayrollMonthLine(
    int Year, int Month, int NormDays, int PaidDays, int AbsentDays, int UnpaidWorkingDays,
    decimal PerDay, decimal Accrued, decimal Deduction,
    int? ForecastDays = null, int? ForecastUnpaidDays = null,
    decimal? ForecastAccrued = null, decimal? ForecastDeduction = null, decimal? ForecastPayable = null);

/// <summary>The payroll report payload, shared by the JSON and Excel endpoints.</summary>
public sealed record PayrollReport(
    DateOnly From,
    DateOnly To,
    string ScopeLabel,
    IReadOnlyList<PayrollRow> Rows,
    decimal TotalMonthlySalary,
    decimal TotalDeduction,
    decimal TotalPayable,
    // SEC-003: the period's warning in one line — see PayrollRow.OfflineSuspectDays. Informational; Totals above are
    // computed exactly as before.
    int TotalOfflineSuspectDays = 0,
    decimal TotalOfflineAtStake = 0m,
    /// <summary>Σ <see cref="PayrollRow.Accrued"/> — what TotalPayable is counted down from. It equals
    /// TotalMonthlySalary only when every line is a whole month of somebody employed throughout.</summary>
    decimal TotalAccrued = 0m,
    /// <summary>The last day the figures cover: <see cref="To"/>, or the company's today when the period runs past
    /// it. Null when the whole period is still to come.</summary>
    DateOnly? ActualTo = null,
    /// <summary>The first day of the forecast when the period runs past today — the day after today, or the period's
    /// first day when all of it is still to come; else null, and every Forecast field of the report is null too.</summary>
    DateOnly? ForecastFrom = null,
    /// <summary>Σ of the lines' forecasts (lines with no salary count nothing). Null with no forecast.</summary>
    decimal? TotalForecastAccrued = null,
    decimal? TotalForecastDeduction = null,
    decimal? TotalForecastPayable = null,
    /// <summary>The report does not cover every branch of the company: a branch was picked, or the caller's «Hamısı»
    /// reaches only some branches (a manager, a branch-scoped holder in Enforced), or only their own records. Its totals
    /// are then not the company's payroll, and a line with <see cref="PayrollRow.OtherBranchDays"/> is paid in another
    /// branch's table too (decision list Q-12). False when every branch is covered: the company-wide report (or a
    /// scope that happens to hold every branch there is).</summary>
    bool PartialScope = false,
    /// <summary>
    /// The owner's rule of 08.12.2026 (decision list Q-12, item 4): the FINAL pay is read from one report only — the
    /// company-level «Hamısı», asked by somebody whose scope is the whole company, with no branch picked. Every other
    /// payroll (a branch picked; a manager's or a branch-scoped holder's «Hamısı», even one that reaches every branch) is a
    /// branch view: shown and exported as «yekun ödəniş deyil», so it is never paid from or added up with another. Only a
    /// label — not one figure of any report changes with it, and no accounting rule does.
    /// </summary>
    bool FinalPayroll = false,
    /// <summary>Σ <see cref="PayrollRow.PendingDecisions"/> — independent audit 09.12.2026, AUD-05. Informational, like
    /// <see cref="TotalOfflineSuspectDays"/>: every total above is computed exactly as without it, and it blocks nothing.</summary>
    int TotalPendingDecisions = 0);

/// <summary>One employee's live status for a single day (the "today" board).</summary>
public sealed record DayAttendanceRow(
    Guid EmployeeId,
    string EmployeeName,
    Guid LocationId,
    string LocationName,
    string Status,
    DateTime? CheckInAtUtc,
    DateTime? CheckOutAtUtc,
    // Photo-audit: this day's record id (null if the employee has no record yet) and whether that
    // record carries a check-in selfie — lets the Today board deep-link into the photo comparison
    // without an extra round-trip. No new storage: both derive from the already-loaded record.
    Guid? RecordId,
    bool HasPhoto,
    // Face-audit: similarity (0–100, null if not compared) + status string, for the flag badge.
    int? FaceMatchScore,
    string FaceMatchStatus,
    // Reasons the employee gave at the scan for arriving late / leaving early (null if none/skipped).
    string? LateArrivalReason = null,
    string? EarlyDepartureReason = null,
    // True when the record was captured offline and synced later — its time is the phone's clock, so
    // the admin can treat it with a touch more scepticism. See ProcessedScan / the Scan handler.
    bool WasOffline = false,
    // Where the employee stood at check-in (the scan's own position). Null on older records and
    // admin-created ones. Used by the dashboard map to plot people, not just their site's centre.
    double? CheckInLatitude = null,
    double? CheckInLongitude = null,
    // The approved leave type covering this day, when the status is a leave one — "Vacation" / "Sick"
    // / "Unpaid" / "Permission" / "Rest" / "BusinessTrip" (Ezamiyyət). Null otherwise. The status
    // collapses Vacation/Sick/Unpaid/BusinessTrip into OnLeave, so a screen that wants to tell Sick
    // (or a work trip) from Vacation reads this instead.
    string? LeaveType = null,
    // Name of the admin/manager who pinned this leave (LeaveRecord.CreatedByEmployeeId), so the board
    // can say who assigned the reason. Null when there is no leave for the day.
    string? LeaveAssignedBy = null,
    // The single-day leave's id, so the board can undo/change it in place (revert to Qayıb). Null for
    // a multi-day leave — those are managed in /admin/leaves, not wiped from one day's board.
    Guid? LeaveId = null,
    // The employee's job title. On the board so a morning's «who is missing» can be narrowed to one
    // trade — the gardeners, the machinists — rather than read across the whole site.
    string? Position = null,
    // Name of the admin/manager who set THIS attendance record by hand (open-record close, time fix,
    // undo-checkout). Null for a real scan — lets the board flag a manually-entered day.
    string? ManualBy = null,
    // Field/mobile attendance ([[field-visit-mobile-attendance]]): today's field check-in/out for this
    // employee, if any. When they have a field check-in but no office record, Status is set to "Field"
    // ("Sahədə") so a worker sent to an ad-hoc site isn't shown as absent on the board.
    DateTime? FieldCheckInAtUtc = null,
    DateTime? FieldCheckOutAtUtc = null,
    // Where the field check-in happened — so the dashboard map can plot on-site field workers too, not
    // just office scans.
    double? FieldCheckInLatitude = null,
    double? FieldCheckInLongitude = null,
    // True when this day's check-OUT was written by the employee's own field check-out rather than a
    // poster scan — the worker went home from the site. Distinct from ManualBy on purpose: nobody
    // typed this time in, it came from their departure with its GPS and selfie. See
    // AttendanceRecord.ClosedByFieldVisitId.
    bool ClosedByFieldVisit = false,
    // This employee's account may ride on a brigade's shared phone, so a scan of theirs did not
    // necessarily come from a device only they hold. The board shows the selfie for every one of
    // their scans rather than only for a face-flagged row: the face IS the remaining control once
    // one-phone-one-employee has been given up, and a control nobody looks at is not a control.
    bool SharedDevice = false,
    // The field visit behind FieldCheckInAtUtc, when there is one. On the board it makes the «ərazi»
    // row a way IN: one click opens that visit — where it was, how far from the target, the selfies
    // and the checklist — instead of a label saying a visit happened somewhere.
    Guid? FieldVisitId = null,
    // Who wrote this Qayıb by hand («Qayıb yaz»). Null when the day was decided by the scans alone.
    // Absence stopped being inferred for anyone who has never recorded any attendance, so on those
    // rows a Qayıb only exists because somebody said so — and a day that costs a person a day's pay
    // must carry the name of whoever decided it, the same way an assigned leave does.
    string? AbsenceMarkedBy = null,
    // «Sənəd üzrə» — whose books this person is on, when it is not the company whose board they are
    // on. Almost always null. It travels because the workbook built from this board goes to the
    // leadership every morning, and a name that appears on the wrong company's list with no
    // explanation is a question somebody has to answer by hand each time it is asked.
    string? PaperEmployer = null,
    string? PaperSite = null,
    /// <summary>How many stretches this day was worked in. One for everybody but a split-shift crew,
    /// and the board says nothing unless it is more.</summary>
    int Blocks = 1,
    /// <summary>
    /// Each stretch, in order — but only when there is more than one.
    ///
    /// The count alone was not enough to read. A row that said «07:18 → 11:19 · 2 blok» looked like
    /// one unbroken four-hour stretch with a puzzling label on it; the whole point of a split day is
    /// that the person went home in between, and the row was hiding exactly that. Null on an ordinary
    /// day, so nothing is added to the six hundred rows that have one stretch.
    /// </summary>
    IReadOnlyList<DayBlock>? BlockSpans = null,
    /// <summary>When the LAST stretch ended. The same as CheckOutAtUtc on an ordinary day; on a split
    /// day it is the night's departure, so the row reads «07:00 → 07:00» rather than stopping at the
    /// morning block and looking as though the night was never recorded.</summary>
    DateTime? LastCheckOutAtUtc = null,
    /// <summary>
    /// The hours this person is measured against ON THIS DATE — "HH:mm", the board's «İş qrafiki».
    ///
    /// Taken from the same <see cref="EffectiveShift"/> the status beside it was decided from, so the
    /// two can never disagree. It is <see cref="EffectiveShift.HoursOn"/> rather than the shift's
    /// ordinary Start/End, because a crew whose Saturday begins an hour later is judged by the later
    /// clock and must be shown it.
    /// </summary>
    string? ShiftStart = null,
    string? ShiftEnd = null,
    /// <summary>The named shift this came from («Gecə A»), or null when the hours come from the
    /// employee's own override or from the location. A name is what the admin recognises.</summary>
    string? ShiftName = null,
    /// <summary>The second stretch of a split day — 07:00–11:00 plus 22:00–07:00. Null on every
    /// ordinary shift, and sent because printing the morning window alone would hide half the hours
    /// on precisely the days where the schedule is the thing worth reading.</summary>
    string? SecondShiftStart = null,
    string? SecondShiftEnd = null,
    /// <summary>The person corrected this day themselves — allowed only where nobody else could (see
    /// AttendanceSelfCorrection), and shown as «öz düzəlişi» wherever the day is.</summary>
    bool SelfCorrected = false,
    /// <summary>«Elastik qrafik»: the shift has no hours — the board prints «Elastik» instead of 00:00–23:59, and a
    /// day with no scan is «giriş yoxdur», not a day off and not an absence.</summary>
    bool IsFlexible = false,
    /// <summary>
    /// Minutes worked on this day as the SERVER counts them — every closed session added up, the breaks between a
    /// day's sessions unpaid, an open session not counted until it is closed. The same figure the nightly summary
    /// stores and the tabel and payroll read (<c>AttendanceCalculator.MergedWorkedMinutes</c>), sent so the day's
    /// Excel prints that figure rather than a second sum of its own: a workbook whose hours differ from the tabel's
    /// for the same person and day is a payroll dispute waiting to happen.
    /// </summary>
    int? WorkedMinutes = null,
    /// <summary>
    /// How sure the phone was of where it stood, at check-in and at check-out — its own ± metres. Shown as «kobud
    /// GPS» past 100 m: such a fix is taken at once when it falls inside the fence (owner's decision, 03.12.2026), so
    /// the person may in fact have stood some way off. Not a refusal, and not a verdict — the admin reads the number
    /// (audit 03.12.2026, P1-3; owner's answer 04.12.2026: «qeyd et, admin görsün»). Null before 04.12.2026.
    /// </summary>
    int? CheckInAccuracyMeters = null,
    int? CheckOutAccuracyMeters = null,
    /// <summary>
    /// The Android app found the position came from a mock-location app («saxta GPS»). True only when the app said
    /// so; null from a browser, an older app, or a phone that could not say (audit P1-6; owner's answer 04.12.2026).
    /// </summary>
    bool? CheckInMockLocation = null,
    bool? CheckOutMockLocation = null,
    /// <summary>
    /// SEC-003: when the server RECEIVED each side, for a side scanned offline — the times above are then the phone's
    /// clock. Null for a side scanned online (its time is the server's). The board shows the two side by side.
    /// </summary>
    DateTime? CheckInReceivedAtUtc = null,
    DateTime? CheckOutReceivedAtUtc = null,
    /// <summary>SEC-003: why each side's phone time is in doubt — OfflineScanFlags names («LateSync», …); empty when
    /// it is not. Null on a day with no record.</summary>
    IReadOnlyList<string>? CheckInOfflineFlags = null,
    IReadOnlyList<string>? CheckOutOfflineFlags = null,
    /// <summary>SEC-003: a doubtful offline time on this day that nobody has checked yet («Yoxlanıldı») or voided.</summary>
    bool OfflineNeedsReview = false,
    /// <summary>
    /// «Çıxış selfisi» — the exit face check's verdict on this day's check-out, its score, whether the selfie reached
    /// storage, and why there is none when there is none (ExitPhotoMissing). The verdict is null wherever the check did
    /// not apply — a company without the module, somebody exempt from photos, a check-out made by hand — and the board
    /// then says nothing at all. A missing selfie is never a verdict: it comes as NotChecked with its reason.
    /// </summary>
    string? CheckOutFaceMatchStatus = null,
    int? CheckOutFaceMatchScore = null,
    bool HasCheckOutPhoto = false,
    string? CheckOutPhotoMissing = null);

/// <summary>
/// SEC-003: one attendance record with an offline (phone) time in doubt that nobody has checked yet — a row of the list
/// at the top of «Problemlər». Each side carries the phone's time, the server's receipt and the reasons; a side scanned
/// online has a null receipt and no reasons. Never a refused scan: the record stands and counts until it is voided.
/// </summary>
public sealed record OfflineSuspectRow(
    Guid RecordId,
    Guid EmployeeId,
    string EmployeeName,
    string LocationName,
    DateOnly Date,
    DateTime? CheckInAtUtc,
    DateTime? CheckInReceivedAtUtc,
    IReadOnlyList<string> CheckInFlags,
    DateTime? CheckOutAtUtc,
    DateTime? CheckOutReceivedAtUtc,
    IReadOnlyList<string> CheckOutFlags,
    /// <summary>Somebody already changed the times by hand (Əl ilə) — their name; null for the scan's own times.</summary>
    string? ManualBy,
    /// <summary>The caller's OWN record: they may see it, never mark it checked — a day's pay is not settled by the
    /// person it pays (the owner's rule, 2026-10-15).</summary>
    bool IsOwn);

/// <summary>One stretch of presence within a day — a check-in and, once it has happened, its
/// check-out. Only ever sent for a day worked in more than one stretch.
///
/// SEC-003: each stretch is its own record, and any of them can have come from the offline queue. The row's own
/// offline fields describe the FIRST stretch only (its times are the row's), so each stretch carries its own — or a
/// doubtful evening block behind an ordinary morning one would show nowhere on the board or in the day's file.</summary>
public sealed record DayBlock(
    DateTime? InAtUtc,
    DateTime? OutAtUtc,
    Guid? RecordId = null,
    bool WasOffline = false,
    DateTime? InReceivedAtUtc = null,
    DateTime? OutReceivedAtUtc = null,
    IReadOnlyList<string>? InOfflineFlags = null,
    IReadOnlyList<string>? OutOfflineFlags = null,
    bool OfflineNeedsReview = false);

/// <summary>One rejected scan — a row of the "Problems" screen (who couldn't scan, when, and why).</summary>
public sealed record ProblemRow(
    DateTime AtUtc,
    Guid? EmployeeId,
    string EmployeeName,
    // The site the employee is assigned to — so a geofence problem that hits one location (a poster
    // beyond the radius) is visible as such rather than scattered across a name list.
    string LocationName,
    // "Scan" = rejected before we could tell check-in from check-out (geofence/device/token all fail
    // ahead of that decision, so labelling them "Giriş" was misleading). "CheckOut" = a genuine
    // check-out attempt (the employee already had an open record). "Device" = blocked on the phone.
    string Action,
    string Reason,
    // Extra context some reasons carry — e.g. the ± metres behind "GpsInaccurate".
    string? Detail = null);

public sealed record ReasonCount(string Reason, int Count);

/// <summary>A location's geofence circle, so the Problems map can draw the boundary the rejected
/// points fall outside of. Only emitted for sites that actually had an OutsideRadius rejection.</summary>
public sealed record MapGeofence(string LocationName, double Latitude, double Longitude, int RadiusMeters);

/// <summary>Every rejected scan across a date RANGE, plus a per-reason tally and the success count.
/// A range, not a single day, because a problem two days old is invisible on a one-day view — which
/// is how a whole location's geofence failures and days of forgotten check-outs went unnoticed.</summary>
public sealed record ProblemsReport(
    DateOnly From,
    DateOnly To,
    int RejectedCount,
    int SuccessCount,
    IReadOnlyList<ReasonCount> Summary,
    IReadOnlyList<ProblemRow> Rows,
    // Geofence circles for the sites that had an OutsideRadius rejection — the map draws these, and
    // plots each rejected scan (its lat/lng carried in the row's Detail) against them.
    IReadOnlyList<MapGeofence> Geofences);

/// <summary>One date's check-in/check-out counts plus the day's attendance rate (attended ÷ expected,
/// 0–100), for the dashboard trend. The rate is what the sparkline plots — a count of check-ins is
/// nearly flat day to day (almost everyone comes), so it says nothing; the rate actually moves.</summary>
public sealed record DailyTrendPoint(DateOnly Date, int CheckIns, int CheckOuts, double AttendanceRate);

/// <summary>Check-in/check-out counts summed by day-of-week (0=Sunday..6=Saturday) across the
/// whole report range, for the "weekday pattern" bar chart.</summary>
public sealed record WeekdayPoint(int DayOfWeek, int CheckIns, int CheckOuts);

/// <summary>One employee's lateness within the report range, for the TOP-5 late list.</summary>
public sealed record TopLateRow(Guid EmployeeId, string EmployeeName, int LateCount, int TotalLateMinutes);

/// <summary>The rich dashboard payload — KPI tiles, trend/weekday charts, and a top-late list, all
/// over the requested date range and scope.</summary>
public sealed record DashboardReport(
    DateOnly From,
    DateOnly To,
    string ScopeLabel,
    int TotalCheckIns,
    int TotalCheckOuts,
    int LateCount,
    int AbsentCount,
    /// <summary>Checked in, never checked out, on a day that is OVER — someone genuinely forgot, and
    /// the day reads as zero hours until an admin closes it. Today is excluded on purpose: see
    /// <see cref="StillAtWorkCount"/>.</summary>
    int IncompleteCount,
    /// <summary>Checked in and not yet out TODAY — still at work, which is not a problem and must not
    /// be counted as a forgotten check-out. Always 0 when the range does not include today.</summary>
    int StillAtWorkCount,
    int DayOffCount,
    int LeaveCount,
    int PermissionCount,
    double TotalWorkedHours,
    double OvertimeHours,
    int OutsideRadiusCount,
    int ActiveDeviceCount,
    double CheckInOutRatio,
    double LateRate,
    double OutsideRadiusRate,
    double AvgDailyOperations,
    IReadOnlyList<DailyTrendPoint> Trend,
    IReadOnlyList<WeekdayPoint> WeekdayBreakdown,
    IReadOnlyList<TopLateRow> TopLate,
    /// <summary>İmport olunub, hələ ilk skanı yoxdur — bu gün etibarilə. Qayıba daxil deyil:
    /// LoadDayRowsAsync onları bugünkü sətirlərdən çıxarır, ona görə burada ayrıca sayılır ki,
    /// panel 294 adamın harada olduğunu deyə bilsin. Sıfır olanda gizlədilir.</summary>
    int OnboardingCount = 0);

/// <summary>
/// The monthly attendance timesheet ("Aylıq Tabel") — the grid an accountant reconciles at month end:
/// employees down the side, the days of the month across the top, one code per cell.
///
/// The codes follow the Azerbaijani T-13 convention so a bookkeeper recognises them without a key,
/// and each is derived from data the system already holds — a check-in, an approved leave, a declared
/// holiday, the location's work-day mask — rather than typed by hand. See ReportQueryService for the
/// precedence between them (showing up beats everything: a scan on a leave day is worked time).
/// </summary>
public sealed record TabelReport(
    int Year,
    int Month,
    string ScopeLabel,
    int DaysInMonth,
    IReadOnlyList<TabelRow> Rows,
    IReadOnlyList<TabelLegendItem> Legend);

public sealed record TabelRow(
    Guid EmployeeId,
    string EmployeeName,
    string? Position,
    string LocationName,
    // One code per day of the month, index 0 = day 1. Empty string for days outside the employee's
    // employment is not used — every day of the month gets a code.
    IReadOnlyList<string> Days,
    // Month totals the accountant actually copies out.
    int WorkedDays,
    int AbsentDays,
    int LeaveDays,
    double WorkedHours,
    /// <summary>Days of the month (1-based) the person corrected themselves — «öz düzəlişi» on those cells.</summary>
    IReadOnlyList<int>? SelfCorrectedDays = null,
    /// <summary>
    /// «Elastik qrafik»: per day, what to print INSTEAD of the code — the hours worked ("8", "7.5"), "0" for a day with
    /// no scan, "Açıq" for a session nobody closed. Null for a day judged on fixed hours (the code stands), and for a
    /// leave, a holiday or a future day on a flexible day too (their code says it). Null altogether when no day of the
    /// month was flexible — so every fixed-shift row is exactly what it was.
    /// </summary>
    IReadOnlyList<string?>? FlexibleCells = null,
    /// <summary>
    /// A DAILY norm summed over the month's norm days so far, for comparison only; null when none. A weekly norm is
    /// never spread over days — see <see cref="NormWeeks"/>.
    /// </summary>
    double? NormHours = null,
    /// <summary>
    /// A WEEKLY norm, compared week by week against the week's whole total (Monday to Sunday, including the days of
    /// a week that fall in the month before or after). Null when the person had no weekly norm this month.
    /// </summary>
    IReadOnlyList<TabelNormWeek>? NormWeeks = null,
    /// <summary>The weekly norm in hours (the latest in the month), for the «Norma» column; null without one.</summary>
    double? WeeklyNormHours = null,
    /// <summary>
    /// SEC-003: days of the month (1-based) with an offline (phone) time in doubt that nobody has checked yet — «!» on
    /// those cells, on screen and on paper. The code stands: the day is counted as the record says until somebody voids
    /// it. Null when there are none.
    /// </summary>
    IReadOnlyList<int>? OfflineSuspectDays = null);

/// <summary>
/// One Monday-to-Sunday week of an «Elastik qrafik» weekly norm: the norm as set (never divided into days), the hours
/// actually worked that week, whether the week is over, and whether leave or a holiday fell in it — the norm is not
/// reduced for those automatically; the flag tells the reader why a week may sit below it.
/// </summary>
public sealed record TabelNormWeek(
    DateOnly From, DateOnly To, double NormHours, double WorkedHours, bool Finished, bool HasLeaveOrHoliday);

public sealed record TabelLegendItem(string Code, string Label);

/// <summary>
/// One person whose arrivals disagree with the shift they are assigned to. See <see cref="ShiftFit"/>
/// for why this exists and for the rule; this is only the shape it is reported in.
/// </summary>
/// <param name="ShiftLabel">"20:00–06:00" — the hours themselves, since the point is to compare them.</param>
/// <param name="ScheduleName">The named shift, or null when the hours came from the location.</param>
/// <param name="EarliestIn">The span of their actual arrivals, so the reader can see the real pattern
/// rather than take the verdict on trust.</param>
public sealed record ShiftMismatchRow(
    Guid EmployeeId,
    string FullName,
    string Position,
    string LocationName,
    string ShiftLabel,
    string? ScheduleName,
    int Scans,
    int OffScans,
    int WorstGapHours,
    TimeOnly EarliestIn,
    TimeOnly LatestIn,
    /// <summary>
    /// Days stored as one impossible shift — in before dawn, out after dark — which is what a night
    /// worked on a day shift looks like from the inside. See <see cref="ShiftFit.IsSplitNight"/>.
    /// Zero for the ordinary mismatch, where only the arrival times disagree.
    /// </summary>
    int SplitNightDays = 0);

/// <summary>
/// One site's GPS circle, judged against the scans it actually refused.
/// </summary>
/// <param name="Rejections">Refused scans in the window — people who were there and could not clock in.</param>
/// <param name="PeopleAffected">How many different employees that was.</param>
/// <param name="NearestRejectedMeters">The closest anybody stood when refused. The telling number:
/// if even this is far outside, the circle is in the wrong place rather than merely too small.</param>
/// <param name="MedianRejectedMeters">Where the refusals sit as a group.</param>
/// <param name="FarthestAcceptedMeters">How far the site already accepts people from — the evidence
/// for how much room the crew really needs.</param>
public sealed record GeofenceFitRow(
    Guid LocationId,
    string LocationName,
    int RadiusMeters,
    int Rejections,
    int PeopleAffected,
    int? NearestRejectedMeters,
    int? MedianRejectedMeters,
    int? FarthestAcceptedMeters,
    string Verdict);

/// <param name="Days">How far back the refusals were read.</param>
/// <param name="Checked">Sites with the GPS wall switched on — the denominator.</param>
public sealed record GeofenceFitReport(
    int Days,
    int Checked,
    IReadOnlyList<GeofenceFitRow> Rows);

/// <param name="Days">How far back the arrivals were read.</param>
/// <param name="Checked">How many employees had enough scans to judge — the denominator, so an empty
/// list reads as "nobody is misfiled" rather than "the report did not run".</param>
public sealed record ShiftMismatchReport(
    int Days,
    int Checked,
    IReadOnlyList<ShiftMismatchRow> Rows);

/// <summary>
/// One employee whose phone is refusing to scan — a device-family failure (GPS or camera) with no
/// successful scan since. The register that turns "443 events" into a list of names a supervisor can
/// walk with a phone-settings instruction. See GetStuckDevicesAsync.
/// </summary>
public sealed record StuckDeviceRow(
    Guid EmployeeId,
    string FullName,
    string LocationName,
    string? PhoneNumber,
    DateTime LastFailureAtUtc,
    int FailureCount30d,
    /// <summary>Distinct bare failure codes, comma-joined — "GpsPermissionDenied, GpsTimeout".</summary>
    string Reasons,
    /// <summary>"ios" / "android" when the failure reports carried it; null on older rows.</summary>
    string? Platform,
    /// <summary>Their most recent successful check-in ever, or null if they have never scanned.</summary>
    DateTime? LastSuccessfulScanAtUtc);

/// <summary>
/// «İşçi Statistikaları» — one person's figures over a period, for the leadership section of the
/// dashboard. Counted from FINISHED days (DailySummary, up to yesterday) plus the leave register;
/// today is reported separately in <see cref="Today"/>, because a day still running has no verdict.
/// A percentage is null when there is nothing to divide by — shown as «—», never invented.
/// </summary>
public sealed record HrStatsEmployee(
    Guid EmployeeId,
    string Name,
    Guid LocationId,
    string LocationName,
    string? Position,
    /// <summary>Days with a check-in (on time, late, or not yet closed) on a fixed-hours shift — see <see cref="FlexibleWorkedDays"/>.</summary>
    int WorkedDays,
    int OnTimeDays,
    /// <summary>Days judged late against the person's OWN hours (their shift, else the branch's).</summary>
    int LateDays,
    int LateMinutes,
    /// <summary>Unexcused absences — Qayıb.</summary>
    int AbsentDays,
    int PermissionCount,
    int PermissionDays,
    int SickCount,
    int SickDays,
    /// <summary>Worked ÷ (worked + unexcused absences). Leave, permission and rest days are excluded.</summary>
    double? AttendancePercent,
    /// <summary>On-time ÷ (on-time + late) — days not yet closed carry no lateness verdict.</summary>
    double? OnTimePercent,
    /// <summary>Today, live: "present", "late", "permission", "sick", "leave", "absent", "dayOff" or null.</summary>
    string? Today,
    /// <summary>
    /// Days worked under «Elastik qrafik». Kept out of <see cref="WorkedDays"/> and out of both rates: nobody was due,
    /// so there is no attendance or punctuality to measure — a person on it only would otherwise read 100 %.
    /// </summary>
    int FlexibleWorkedDays = 0);

public sealed record HrStatsLocation(
    Guid LocationId,
    string Name,
    int Employees,
    double? AttendancePercent,
    int LateDays,
    int PermissionCount,
    int SickDays);

public sealed record HrStatsReport(
    DateOnly From,
    DateOnly To,
    /// <summary>The last finished day the period figures reach (yesterday, or To if earlier).</summary>
    DateOnly CountedTo,
    int ActiveEmployees,
    int PresentToday,
    int LateToday,
    int PermissionToday,
    int SickToday,
    double? AttendancePercent,
    IReadOnlyList<HrStatsEmployee> Employees,
    IReadOnlyList<HrStatsLocation> Locations);
