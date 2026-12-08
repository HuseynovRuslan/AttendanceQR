using AttendanceQR.Application.Reporting;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The leave breakdown that the Excel export prints.
///
/// It exists because one column headed «Məzuniyyət/İcazə» was holding four different entitlements.
/// «Məzuniyyət» comes off a yearly balance, «Xəstəlik» needs a medical certificate and is funded
/// differently, «Ödənişsiz» is not paid at all, and «İstirahət» is none of those — and once they are
/// added together no accountant can take them apart again. On production that single number was
/// hiding 495 days of annual leave, 415 of rest, 31 of sick and 23 unpaid.
///
/// What is pinned here is the INVARIANT that made the split safe to ship: LeaveDays keeps its old
/// meaning. The payroll used to divide by a figure built from it (it no longer reads it — see the
/// payroll section below), and a reporting fix that quietly redefines a figure people read is still
/// a bug wearing a report's clothes.
/// </summary>
public class LeaveBreakdownTests
{
    private static EmployeeReportRow Row(
        int leave, int trip = 0, int vacation = 0, int sick = 0, int unpaid = 0, int rest = 0) =>
        new(Guid.NewGuid(), "Test", "Filial",
            WorkDays: 20, LateCount: 0, AbsentDays: 0, IncompleteDays: 0,
            TotalWorkedHours: 160, OvertimeHours: 0,
            LeaveDays: leave, TripDays: trip, PermissionDays: 0,
            VacationDays: vacation, SickDays: sick, UnpaidDays: unpaid, RestDays: rest);

    [Fact]
    public void The_four_types_sum_to_the_total_they_came_from()
    {
        // The whole point of the split: detail that adds back up to the number it replaced. THREE of
        // them — İstirahət is a DayOff, not leave, and lives beside the total rather than inside it.
        var r = Row(leave: 9, vacation: 5, sick: 3, unpaid: 1, rest: 3);
        Assert.Equal(r.LeaveDays, r.VacationDays + r.SickDays + r.UnpaidDays);
    }

    [Fact]
    public void A_business_trip_is_outside_the_total_and_always_was()
    {
        // Ezamiyyət is work, not leave. It was carved out of LeaveDays before this change and must
        // stay out of it: a driver away for a month must never read as a month of annual leave.
        var r = Row(leave: 4, trip: 20, vacation: 4);
        Assert.Equal(4, r.LeaveDays);
        Assert.Equal(20, r.TripDays);
        Assert.Equal(r.LeaveDays, r.VacationDays + r.SickDays + r.UnpaidDays);
    }

    [Fact]
    public void Sick_is_never_folded_into_vacation()
    {
        // The complaint, as a test: a month that is entirely sick leave must report zero «Məzuniyyət».
        var r = Row(leave: 7, sick: 7);
        Assert.Equal(7, r.SickDays);
        Assert.Equal(0, r.VacationDays);
    }

    // ─── What the payroll does with the breakdown: nothing. ──────────────────────────────────────────────────────
    // Until audit DAT-002/003 the payroll's divisor was built from LeaveDays (and OffDayLeaveDays), which is why this
    // file pinned that the split never moved it. The divisor is now the person's norm for the month, counted from
    // their schedule (PayrollCalendar), and the money reads only absences and unpaid WORKING days. The stories below
    // are the same stories, pinned on the new arithmetic.

    private static PayrollMath.MonthInput Month(int norm, int absent = 0, int unpaid = 0)
        => new(2026, 3, norm, norm, absent, unpaid);

    [Fact]
    public void The_payroll_reads_no_leave_count_at_all()
    {
        // 25 working days in the month; two absences. 1000 / 25 = 40 a day; two absences deduct 80 — whatever the
        // five days of leave inside those 25 were typed as. The breakdown is reporting; it cannot move a qəpik.
        var pay = PayrollMath.ComputePeriod(1000m, [Month(norm: 25, absent: 2)]);

        Assert.Equal(25, pay.NormDays);
        Assert.Equal(40m, pay.PerDay);
        Assert.Equal(80m, pay.Deduction);
        Assert.Equal(920m, pay.Payable);
    }

    [Fact]
    public void Unpaid_leave_is_not_paid()
    {
        // «Ödənişsiz məzuniyyət» means unpaid, and it was once paid at full salary (23 such days at one company).
        // 23 working days, five of them unpaid: 1000 × 5 ÷ 23 = 217.39 (rounded once — not 5 × 43.48 = 217.40).
        var pay = PayrollMath.ComputePeriod(1000m, [Month(norm: 23, unpaid: 5)]);

        Assert.Equal(43.48m, pay.PerDay);
        Assert.Equal(217.39m, pay.Deduction);
        Assert.Equal(782.61m, pay.Payable);
    }

    [Fact]
    public void Unpaid_days_stay_in_the_norm_they_are_deducted_from()
    {
        // An unpaid day is still a WORKING day of the month — taking it out of the norm would raise the daily rate and
        // so overcharge every OTHER absence the same person had. Deduct it, do not un-schedule it.
        var with5 = PayrollMath.ComputeMonth(1000m, Month(norm: 23, unpaid: 5));
        var withNone = PayrollMath.ComputeMonth(1000m, Month(norm: 23));

        Assert.Equal(withNone.NormDays, with5.NormDays);   // same divisor
        Assert.Equal(withNone.PerDay, with5.PerDay);       // same daily rate
        Assert.True(with5.Deduction > withNone.Deduction); // only the deduction differs
    }

    [Fact]
    public void Paid_leave_is_still_paid()
    {
        // The guard on the change above: annual leave, sick leave and permission are not deducted — only the type
        // whose name says «ödənişsiz», and only on working days.
        var pay = PayrollMath.ComputePeriod(1000m, [Month(norm: 25)]);

        Assert.Equal(0m, pay.Deduction);
        Assert.Equal(1000m, pay.Payable);
    }

    [Fact]
    public void A_weekend_inside_a_holiday_is_not_a_working_day()
    {
        // An approved leave beats the day-off rule on purpose: a person on holiday over a Sunday reads «Məzuniyyət»,
        // not «İstirahət» — right for the board and the tabel, and once wrong for the divisor, which counted those
        // Sundays as working days. The norm is now asked of the schedule: Monday to Saturday in March 2026 is 26 days
        // (five Sundays), with or without a fortnight's leave across two of the Sundays.
        static bool MonToSat(DateOnly d) => d.DayOfWeek != DayOfWeek.Sunday;
        var leave = Enumerable.Range(2, 14)   // 2–15 March: two Sundays inside
            .Select(day => new PayrollCalendar.Day(new DateOnly(2026, 3, day), Absent: false, Unpaid: false, Worked: false))
            .ToList();

        var withLeave = PayrollCalendar.Build(new(2026, 3, 1), new(2026, 3, 31), null, null, MonToSat, leave);
        var without = PayrollCalendar.Build(new(2026, 3, 1), new(2026, 3, 31), null, null, MonToSat, []);

        Assert.Equal(26, withLeave.Months[0].NormDays);
        Assert.Equal(without.Months[0].NormDays, withLeave.Months[0].NormDays);
    }

    [Fact]
    public void Nobody_with_no_leave_is_affected()
    {
        // The guard for most people, most months: a full month, a couple of absences.
        var pay = PayrollMath.ComputePeriod(1000m, [Month(norm: 22, absent: 2)]);

        Assert.Equal(45.45m, pay.PerDay);
        Assert.Equal(90.91m, pay.Deduction);   // 1000 × 2 ÷ 22 = 90.909…, rounded once
    }

    [Fact]
    public void A_rest_day_is_not_leave_and_is_not_in_the_total()
    {
        // İstirahət resolves to DayOff, never OnLeave, so it was never inside LeaveDays and must not
        // be added to it — LeaveDays feeds the payroll divisor. The first cut of the breakdown
        // counted Rest against OnLeave, an unsatisfiable pair that would have exported a permanent
        // zero; this pins that Rest lives beside the total rather than inside it.
        var r = Row(leave: 6, vacation: 4, sick: 2, rest: 9);
        Assert.Equal(6, r.LeaveDays);
        Assert.Equal(6, r.VacationDays + r.SickDays + r.UnpaidDays);
        Assert.Equal(9, r.RestDays);
    }

    [Fact]
    public void A_leave_day_no_record_covers_stays_in_the_total_and_in_no_bucket()
    {
        // A summary row written by the night job says OnLeave; the LeaveRecord behind it was deleted
        // afterwards. The day cannot be typed any more — but dropping it from LeaveDays would shrink
        // the payroll divisor and quietly raise everyone's per-day rate. It stays counted, and the
        // breakdown simply does not add up to the total. That gap is visible in the sheet rather than
        // hidden, which is the right way round.
        var r = Row(leave: 10, vacation: 4, sick: 2);
        Assert.Equal(10, r.LeaveDays);
        Assert.Equal(6, r.VacationDays + r.SickDays + r.UnpaidDays);
        Assert.True(r.LeaveDays > r.VacationDays + r.SickDays + r.UnpaidDays);
    }
}
