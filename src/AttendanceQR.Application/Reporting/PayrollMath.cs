namespace AttendanceQR.Application.Reporting;

/// <summary>
/// The per-employee payroll arithmetic, pulled out of <c>GetPayrollAsync</c> so it can be tested —
/// which it never was, and the first review of it found live money being taken wrongly.
///
/// The model: a fixed monthly salary, divided by the days that were WORKING days for this person in
/// the period, and one share deducted per unexcused absence. Everything else — leave, permission,
/// business trips, overtime — moves no money here.
/// </summary>
public static class PayrollMath
{
    /// <param name="tripDays">Ezamiyyət. In the divisor DELIBERATELY and the reason this class
    /// exists: when trips were split out of <c>LeaveDays</c> so reports could tell a driver from a
    /// holiday-maker, the divisor was not updated — so every trip day silently SHRANK the divisor,
    /// which inflated the per-day rate, which inflated the deduction for any absent day the same
    /// person had. Someone with 22 worked days, 5 trip days and 1 absence was docked salary/23
    /// per day instead of salary/28 — about 22% over, per absence, since 2026-08-31. A trip is a
    /// working day (the person is WORKING, just somewhere with no poster), so it belongs in the
    /// divisor exactly as the comment above the old code always claimed.</param>
    /// <param name="unpaidDays">Ödənişsiz məzuniyyət. A SUBSET of <paramref name="leaveDays"/>, so it
    /// stays inside the divisor — an unpaid day is still a scheduled working day — and is deducted
    /// below alongside the unexcused absences.
    ///
    /// This parameter did not exist, so unpaid leave was PAID AT FULL SALARY. The word means unpaid.
    /// Found 2026-09-04 by an audit of the leave types; production held 23 such days at one company,
    /// every one of them paid. Defaulted so existing positional callers still compile — the
    /// convention used throughout these records.</param>
    public static (int Scheduled, decimal PerDay, decimal Deduction, decimal Payable) Compute(
        decimal salary, int workDays, int absentDays, int leaveDays, int permissionDays, int tripDays,
        int unpaidDays = 0,
        // Leave/permission/trip days that fell on a day this person was NOT scheduled to work — a
        // weekend inside a fortnight's holiday, a bayram inside a business trip.
        //
        // They must come OUT of the divisor. An approved leave beats the day-off rule deliberately
        // (a person on holiday over a Sunday reads as «Məzuniyyət», not «İstirahət» — that is pinned
        // by tests and is right for the board and the tabel), so those Sundays arrive here inside
        // leaveDays. Left in, they inflate the count of "working days in the period", which lowers
        // the daily rate, which under-deducts every real absence the same person had. A fortnight's
        // holiday added four phantom working days to a month.
        //
        // Subtracted rather than never-added, because leaveDays is also a REPORTED figure and must
        // keep counting calendar days: «14 gün məzuniyyət» is 14 days, weekends included.
        int offDayLeaveDays = 0,
        // «Gözlənilir» days (PendingRule): scheduled working days whose shift has not started yet. They
        // go INTO the divisor and NOT into the deduction. The divisor is a count of working days in the
        // period, and the day is one — before this existed it arrived inside absentDays and was counted
        // there; taking it out of the absence without putting it back here would have shrunk the
        // divisor and raised everybody's daily rate until the shift began.
        int pendingDays = 0,
        // Unpaid HOURLY leave («ödənişsiz saatlıq icazə») as a share of days, each day measured against its own shift
        // (HourlyLeaveShare). Deducted like unpaid leave days; NOT in the divisor — the day it fell on is already
        // counted there as the working day it was.
        decimal unpaidLeaveDayShare = 0m)
    {
        var scheduled = workDays + absentDays + leaveDays + permissionDays + tripDays - offDayLeaveDays + pendingDays;
        if (scheduled <= 0)
            return (0, 0m, 0m, salary);   // salary set but no working day fell in the period

        var perDay = Math.Round(salary / scheduled, 2, MidpointRounding.AwayFromZero);
        // Unexcused absence AND unpaid leave. Different facts about a person — one is a no-show, the
        // other agreed in advance — but the same cost: a day that is not paid for.
        var deduction = Math.Round(perDay * (absentDays + unpaidDays + Math.Max(0m, unpaidLeaveDayShare)), 2,
            MidpointRounding.AwayFromZero);
        var payable = salary - deduction;
        return (scheduled, perDay, deduction, payable < 0m ? 0m : payable);
    }
}
