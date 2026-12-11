using AttendanceQR.Api.Notifications;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Hourly leave («saatlıq icazə») in a day's figures — the owner's three-way rule: time actually worked is never
/// reduced, the leave is counted beside it, and only the leave NOT spent at work is paid (or, if unpaid, deducted), so a
/// minute is never counted twice. Lateness and early leave move only where a leave covers an edge of the shift. One
/// rule (AttendanceCalculator.ApplyHourlyLeave), the same in the nightly job and on the live board.
/// </summary>
public class HourlyLeaveMathTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private static readonly DateOnly D = new(2026, 12, 14); // a Monday

    private static DateTime At(DateOnly day, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(hour, minute)), DateTimeKind.Unspecified), Baku);

    private static DateTime At(int hour, int minute = 0) => At(D, hour, minute);

    private static EffectiveShift Shift(int startHour, int endHour, int threshold = 15) =>
        EffectiveShift.Resolve(null, null, null, 1, null, null, new Location
        {
            ShiftStart = new TimeOnly(startHour, 0), ShiftEnd = new TimeOnly(endHour, 0),
            LateThresholdMinutes = threshold, WorkDaysMask = 127,
        });

    private static AttendanceRecord Rec(DateTime? checkIn, DateTime? checkOut) =>
        new() { AttendanceDate = D, CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut };

    private static AttendanceCalculator.HourlyLeaveSpan Leave(DateTime from, DateTime to, bool paid = true) => new(from, to, paid);

    /// <summary>Compute the day as the job does, then fold the leave in — with the office pair as the presence.</summary>
    private static DayComputation Day(AttendanceRecord? record, EffectiveShift shift, bool working = true,
        IReadOnlyList<AttendanceCalculator.WorkSpan>? extra = null, params AttendanceCalculator.HourlyLeaveSpan[] leaves)
    {
        var c = AttendanceCalculator.Compute(record, shift, Baku, working,
            working ? DailySummaryStatus.Absent : DailySummaryStatus.DayOff);
        return AttendanceCalculator.ApplyHourlyLeave(c, record,
            AttendanceCalculator.PresenceOf(record, extra ?? []), shift, Baku, working, D, leaves);
    }

    // ---- the three figures --------------------------------------------------------------------------------------

    [Fact]
    public void A_day_without_leave_is_exactly_what_it_was()
    {
        var shift = Shift(9, 18);
        var plain = AttendanceCalculator.Compute(Rec(At(9, 40), At(17, 0)), shift, Baku, true, DailySummaryStatus.Absent);
        var folded = Day(Rec(At(9, 40), At(17, 0)), shift);
        Assert.Equal(plain, folded);
        Assert.Equal(0, folded.LeaveMinutes);
    }

    [Fact]
    public void Worked_time_is_never_reduced_and_leave_spent_at_work_is_not_paid_twice()
    {
        // On leave 12:00–14:00 but never scanned out: the scans say present all day. Worked stays 9 h; the leave is
        // counted as granted; none of it is paid ON TOP of the worked time.
        var d = Day(Rec(At(9), At(18)), Shift(9, 18), leaves: Leave(At(12), At(14)));
        Assert.Equal(9 * 60, d.WorkedMinutes);
        Assert.Equal(120, d.LeaveMinutes);
        Assert.Equal(0, d.PaidLeaveMinutes);
        Assert.Equal(0, d.UnpaidLeaveMinutes);
    }

    [Fact]
    public void Leave_away_from_work_is_paid_beside_the_worked_hours()
    {
        // Out 12:00–14:00 (two stretches of presence around it): worked 7 h, paid leave 2 h → paid for 9 h.
        var record = Rec(At(9), At(12));
        var afternoon = new AttendanceCalculator.WorkSpan(At(14), At(18), RosteredReturn: true);
        var c = AttendanceCalculator.Compute(record, Shift(9, 18), Baku, true, DailySummaryStatus.Absent);
        c = c with { WorkedMinutes = AttendanceCalculator.MergedWorkedMinutes(record, [afternoon], false)!.Value };
        var d = AttendanceCalculator.ApplyHourlyLeave(c, record, AttendanceCalculator.PresenceOf(record, [afternoon]),
            Shift(9, 18), Baku, true, D, [Leave(At(12), At(14))]);

        Assert.Equal(120, d.LeaveMinutes);
        Assert.Equal(120, d.PaidLeaveMinutes);
        Assert.Equal(0, d.UnpaidLeaveMinutes);
        Assert.Equal(d.WorkedMinutes + d.PaidLeaveMinutes, d.WorkedMinutes + 120);
    }

    [Fact]
    public void Coming_back_early_from_a_leave_keeps_every_minute_worked()
    {
        // Leave 15:00–18:00, but back at 16:00 and worked to 18:00: the hour away is paid leave, the two hours back are
        // worked — and are not ALSO paid as leave.
        var morning = Rec(At(9), At(15));
        var back = new AttendanceCalculator.WorkSpan(At(16), At(18), RosteredReturn: true);
        var d = AttendanceCalculator.ApplyHourlyLeave(
            new DayComputation(DailySummaryStatus.OnTime, 8 * 60, 0, 0), morning,
            AttendanceCalculator.PresenceOf(morning, [back]), Shift(9, 18), Baku, true, D, [Leave(At(15), At(18))]);
        Assert.Equal(8 * 60, d.WorkedMinutes);
        Assert.Equal(180, d.LeaveMinutes);
        Assert.Equal(60, d.PaidLeaveMinutes);
    }

    [Fact]
    public void Unpaid_leave_is_counted_apart_and_only_where_not_worked()
    {
        var record = Rec(At(9), At(13));
        var after = new AttendanceCalculator.WorkSpan(At(14), At(18), RosteredReturn: true);
        var d = AttendanceCalculator.ApplyHourlyLeave(
            new DayComputation(DailySummaryStatus.OnTime, 8 * 60, 0, 0), record,
            AttendanceCalculator.PresenceOf(record, [after]), Shift(9, 18), Baku, true, D,
            [Leave(At(12), At(14), paid: false)]);
        Assert.Equal(120, d.LeaveMinutes);
        Assert.Equal(0, d.PaidLeaveMinutes);
        Assert.Equal(60, d.UnpaidLeaveMinutes); // 12–13 was worked; only 13–14 is unpaid
    }

    // ---- lateness and early leave ------------------------------------------------------------------------------

    [Fact]
    public void A_leave_from_the_start_moves_the_hour_they_were_due_at()
    {
        var shift = Shift(9, 18);
        // Without the leave: 130 minutes late.
        Assert.Equal(DailySummaryStatus.Late, Day(Rec(At(11, 10), At(18)), shift).Status);

        var onTime = Day(Rec(At(11, 10), At(18)), shift, leaves: Leave(At(9), At(11)));
        Assert.Equal(DailySummaryStatus.OnTime, onTime.Status);   // 10 min after the leave, inside the 15 min grace
        Assert.Equal(0, onTime.LateMinutes);

        var late = Day(Rec(At(11, 30), At(18)), shift, leaves: Leave(At(9), At(11)));
        Assert.Equal(DailySummaryStatus.Late, late.Status);
        Assert.Equal(30, late.LateMinutes);                         // counted from the leave's end, not from 09:00
    }

    [Fact]
    public void Contiguous_leaves_chain_and_a_leave_in_the_middle_moves_nothing()
    {
        var shift = Shift(9, 18);
        var chained = Day(Rec(At(11, 5), At(18)), shift, leaves: [Leave(At(9), At(10)), Leave(At(10), At(11))]);
        Assert.Equal(DailySummaryStatus.OnTime, chained.Status);

        var middle = Day(Rec(At(9, 40), At(18)), shift, leaves: Leave(At(12), At(13)));
        Assert.Equal(DailySummaryStatus.Late, middle.Status);
        Assert.Equal(40, middle.LateMinutes);
    }

    [Fact]
    public void A_leave_up_to_the_end_moves_the_hour_they_were_free_to_go()
    {
        var shift = Shift(9, 18);
        Assert.Equal(120, Day(Rec(At(9), At(16)), shift).EarlyLeaveMinutes);

        Assert.Equal(0, Day(Rec(At(9), At(16)), shift, leaves: Leave(At(16), At(18))).EarlyLeaveMinutes);
        Assert.Equal(30, Day(Rec(At(9), At(15, 30)), shift, leaves: Leave(At(16), At(18))).EarlyLeaveMinutes);
        // Overtime is still measured against the shift's real end.
        Assert.Equal(0, Day(Rec(At(9), At(16)), shift, leaves: Leave(At(16), At(18))).OvertimeMinutes);
    }

    [Fact]
    public void A_night_shift_reads_its_small_hours_after_its_evening()
    {
        var night = Shift(22, 6);
        var next = D.AddDays(1);
        // Leave 22:00–23:00, in at 23:05: on time.
        Assert.Equal(DailySummaryStatus.Late, Day(Rec(At(23, 5), At(next, 6)), night).Status); // without the leave
        var start = Day(Rec(At(23, 5), At(next, 6)), night, leaves: Leave(At(22), At(23)));
        Assert.Equal(DailySummaryStatus.OnTime, start.Status);
        // Leave 05:00–06:00 the next morning, out at 05:00: not early.
        var end = Day(Rec(At(22), At(next, 5)), night, leaves: Leave(At(next, 5), At(next, 6)));
        Assert.Equal(0, end.EarlyLeaveMinutes);
        Assert.Equal(60, end.LeaveMinutes);
        // Leave 02:00–04:00 while present all night: counted, not paid on top.
        var middle = Day(Rec(At(22), At(next, 6)), night, leaves: Leave(At(next, 2), At(next, 4)));
        Assert.Equal(120, middle.LeaveMinutes);
        Assert.Equal(0, middle.PaidLeaveMinutes);
        Assert.Equal(8 * 60, middle.WorkedMinutes);
    }

    [Fact]
    public void Nothing_about_the_clock_moves_on_a_flexible_day_an_absence_or_a_day_off()
    {
        var flexible = EffectiveShift.Resolve(null, null, null, 1, null,
            new Schedule { Name = "Elastik", IsFlexible = true, WorkDaysMask = 127 }, new Location { WorkDaysMask = 127 });
        var f = Day(Rec(At(10), At(14)), flexible, leaves: Leave(At(15), At(17)));
        Assert.Equal(DailySummaryStatus.OnTime, f.Status);
        Assert.Equal(120, f.LeaveMinutes);
        Assert.Equal(120, f.PaidLeaveMinutes);

        // An absence stays an absence — two hours' leave does not excuse the rest of the day.
        var absent = Day(null, Shift(9, 18), leaves: Leave(At(9), At(11)));
        Assert.Equal(DailySummaryStatus.Absent, absent.Status);
        Assert.Equal(120, absent.PaidLeaveMinutes);

        var dayOff = Day(Rec(At(11, 30), At(15)), Shift(9, 18), working: false, leaves: Leave(At(9), At(11)));
        Assert.Equal(0, dayOff.LateMinutes);
    }

    // ---- the readers around the day ----------------------------------------------------------------------------

    [Fact]
    public void Gecikdi_waits_for_the_end_of_a_leave_covering_the_start()
    {
        var shift = Shift(9, 18);
        Assert.Equal(130, NotificationLateness.MinutesLate(shift, D, At(11, 10), Baku, false, false));
        Assert.Null(NotificationLateness.MinutesLate(shift, D, At(11, 10), Baku, false, false, [(At(9), At(11))]));
        Assert.Equal(30, NotificationLateness.MinutesLate(shift, D, At(11, 30), Baku, false, false, [(At(9), At(11))]));
        // A leave in the middle changes nothing.
        Assert.Equal(40, NotificationLateness.MinutesLate(shift, D, At(9, 40), Baku, false, false, [(At(12), At(13))]));
    }

    [Fact]
    public void The_board_does_not_call_somebody_absent_while_their_leave_runs()
    {
        var shift = Shift(9, 18);
        var moved = AttendanceCalculator.HourlyLeaveMovedStart(shift, D, [Leave(At(9), At(11))], Baku);
        Assert.Equal(D.ToDateTime(new TimeOnly(11, 0)), moved);
        var tenThirty = D.ToDateTime(new TimeOnly(10, 30));
        Assert.False(PendingRule.IsPending(DailySummaryStatus.Absent, shift, D, tenThirty));
        Assert.True(PendingRule.IsPending(DailySummaryStatus.Absent, shift, D, tenThirty, moved));
        Assert.False(PendingRule.IsPending(DailySummaryStatus.Absent, shift, D, D.ToDateTime(new TimeOnly(11, 20)), moved));
        Assert.Null(AttendanceCalculator.HourlyLeaveMovedStart(shift, D, [Leave(At(12), At(13))], Baku));
        Assert.Equal(D.ToDateTime(new TimeOnly(16, 0)),
            AttendanceCalculator.HourlyLeaveMovedEnd(shift, D, [Leave(At(16), At(18))], Baku));
    }

    [Fact]
    public void Payroll_deducts_unpaid_hours_as_a_share_of_a_day_and_nothing_else_moves()
    {
        // Each calendar month is priced on its own norm (PayrollMath.ComputeMonth, DAT-002/003); the hourly share is
        // charged beside the days, and neither the norm nor what the month accrued moves.
        var plain = PayrollMath.ComputeMonth(2200m, new PayrollMath.MonthInput(2026, 12, 21, 21, 0, 0));
        var withShare = PayrollMath.ComputeMonth(2200m, new PayrollMath.MonthInput(2026, 12, 21, 21, 0, 0, UnpaidHourShare: 0.25m));
        Assert.Equal(plain.NormDays, withShare.NormDays);   // the divisor does not move
        Assert.Equal(plain.Accrued, withShare.Accrued);
        Assert.Equal(0m, plain.Deduction);
        Assert.Equal(Math.Round(2200m * 0.25m / 21, 2, MidpointRounding.AwayFromZero), withShare.Deduction);
        Assert.Equal(withShare.Accrued - withShare.Deduction, withShare.Payable);

        Assert.Equal(9 * 60, HourlyLeaveShare.ShiftMinutes(Shift(9, 18), D));
        Assert.Equal(8 * 60, HourlyLeaveShare.ShiftMinutes(Shift(22, 6), D));
    }

    [Fact]
    public void An_hourly_share_is_charged_in_its_own_month_and_never_past_what_the_month_earned()
    {
        // Two months, each on its own norm (DAT-002/003): the share is charged only in the month it fell in.
        var period = PayrollMath.ComputePeriod(2200m, [
            new PayrollMath.MonthInput(2026, 11, 20, 20, 0, 0),
            new PayrollMath.MonthInput(2026, 12, 22, 22, 0, 0, UnpaidHourShare: 0.5m)]);
        Assert.Equal(0m, period.Months[0].Deduction);
        Assert.Equal(Math.Round(2200m * 0.5m / 22, 2, MidpointRounding.AwayFromZero), period.Months[1].Deduction);
        Assert.Equal(period.Accrued - period.Deduction, period.Payable);

        // A stretch whose every paid day is charged pays nothing, and an hourly share on top never turns into a debt.
        var allCharged = PayrollMath.ComputeMonth(2200m, new PayrollMath.MonthInput(2026, 12, 22, 2, 2, 0, UnpaidHourShare: 0.25m));
        Assert.Equal(allCharged.Accrued, allCharged.Deduction);
        Assert.Equal(0m, allCharged.Payable);
    }

    // ---- both paths, and the switch ----------------------------------------------------------------------------

    [Fact]
    public async Task The_nightly_job_and_the_live_board_agree_about_a_day_with_leave()
    {
        using var h = new Rig();
        h.Office(h.At(11, 30), h.At(16, 30));
        h.Hourly(h.At(9), h.At(11), paid: true);   // covers the start
        h.Hourly(h.At(17), h.At(18), paid: false); // covers the end

        var stored = await h.NightlyAsync();
        var live = await h.LiveAsync();

        Assert.Equal(DailySummaryStatus.Late, stored.Status);
        Assert.Equal(30, stored.LateMinutes);                  // from 11:00, not from 09:00
        Assert.Equal(30, stored.EarlyLeaveMinutes);            // from 17:00, not from 18:00
        Assert.Equal(180, stored.LeaveMinutes);
        Assert.Equal(120, stored.PaidLeaveMinutes);
        Assert.Equal(60, stored.UnpaidLeaveMinutes);
        Assert.Equal(300, stored.WorkedMinutes);

        Assert.Equal(1, live.LateCount);
        Assert.Equal(stored.WorkedMinutes / 60.0, live.TotalWorkedHours, 2);
        Assert.Equal(3.0, live.HourlyLeaveHours, 2);
        Assert.Equal(2.0, live.PaidLeaveHours, 2);
        Assert.Equal(1.0, live.UnpaidLeaveHours, 2);
        Assert.Equal(stored.EarlyLeaveMinutes / 60.0, live.EarlyLeaveHours, 2);
    }

    [Fact]
    public async Task Only_an_approved_leave_counts_and_switching_the_feature_off_changes_no_past_day()
    {
        using var h = new Rig();
        h.Office(h.At(9), h.At(18));
        h.Hourly(h.At(12), h.At(13), paid: true, HourlyLeaveStatus.Pending);
        h.Hourly(h.At(13), h.At(14), paid: true, HourlyLeaveStatus.Rejected);
        Assert.Equal(0, (await h.NightlyAsync()).LeaveMinutes);

        h.Hourly(h.At(15), h.At(16), paid: true);
        // The company never had the feature switched on at all in this rig: the granted leave still counts. The day's
        // figures follow what was granted, never the switch.
        Assert.Null(h.Db.Tenants.AsNoTracking().Single().EnabledFeatures);
        Assert.Equal(60, (await h.NightlyAsync()).LeaveMinutes);
    }

    [Fact]
    public async Task The_report_keeps_worked_leave_and_payable_hours_apart_down_to_the_day()
    {
        using var h = new Rig();
        h.Office(h.At(11, 30), h.At(16, 30));            // 5 hours at work
        h.Hourly(h.At(9), h.At(11), paid: true);          // 2 paid hours away
        h.Hourly(h.At(16), h.At(18), paid: false);        // 2 unpaid hours, the first half of it spent at work
        await h.NightlyAsync();

        var report = await h.StoredReportAsync();
        var row = Assert.Single(report.Rows);
        Assert.Equal(5.0, row.TotalWorkedHours, 2);
        Assert.Equal(4.0, row.HourlyLeaveHours, 2);
        Assert.Equal(2.0, row.PaidLeaveHours, 2);
        Assert.Equal(1.5, row.UnpaidLeaveHours, 2);       // 16:30–18:00 — the half hour at work is not unpaid leave
        Assert.Equal(7.0, row.PayableHours, 2);           // 5 worked + 2 paid away; nothing counted twice

        Assert.Equal(row.HourlyLeaveHours, report.Totals.HourlyLeaveHours, 2);
        Assert.Equal(row.PaidLeaveHours, report.Totals.PaidLeaveHours, 2);
        Assert.Equal(row.UnpaidLeaveHours, report.Totals.UnpaidLeaveHours, 2);
        Assert.Equal(row.PayableHours, report.Totals.PayableHours, 2);

        var day = Assert.Single(await h.StoredDaysAsync(), d => d.Date == h.Day);
        Assert.Equal(300, day.WorkedMinutes);
        Assert.Equal(240, day.HourlyLeaveMinutes);

        // Sent to the screens as its own figure, beside the worked hours.
        var json = System.Text.Json.JsonSerializer.Serialize(row, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Contains("\"payableHours\":7", json);
    }

    [Fact]
    public void A_row_from_before_hourly_leave_reads_its_worked_hours_as_payable()
    {
        var old = new EmployeeReportRow(Guid.NewGuid(), "Köhnə", "Ofis", 20, 0, 0, 0, 160.5, 0, 0, 0, 0);
        Assert.Equal(0, old.HourlyLeaveHours);
        Assert.Equal(160.5, old.PayableHours, 2);
    }

    // ---- the payroll report, held to itself ----------------------------------------------------------------------
    //
    // No price is named here: each figure is held to another, so these stand whichever way the payroll turns days into
    // money — they are what a change to the payroll's own arithmetic must not break. An unpaid leave charged, a paid one
    // not; a leave never charged in a report that does not hold its day (the payroll may read the month from its 1st for
    // its own counting, and a leave earlier in the month is then among the rows it holds).

    [Fact]
    public async Task The_payroll_charges_an_unpaid_hourly_leave_and_never_a_paid_one()
    {
        var unpaid = await DayWithLeaveAsync(paid: false);
        var paid = await DayWithLeaveAsync(paid: true);

        Assert.Equal(0m, paid.Deduction);
        Assert.True(unpaid.Deduction > 0m);
        // The deduction is the one difference: the same day, the same pay, less the unpaid hours' share.
        Assert.Equal(paid.Payable - unpaid.Deduction, unpaid.Payable);
        Assert.Equal(2.0, unpaid.UnpaidLeaveHours, 2);
        Assert.Equal(2.0, paid.HourlyLeaveHours, 2);
        Assert.Equal(0.0, paid.UnpaidLeaveHours, 2);

        static async Task<PayrollRow> DayWithLeaveAsync(bool paid)
        {
            using var h = new Rig();
            h.SetSalary(2200m);
            h.Office(h.At(9), h.At(16));
            h.Hourly(h.At(16), h.At(18), paid);   // two of the shift's nine hours, not spent at work
            await h.NightlyAsync();
            return Assert.Single((await h.PayrollAsync()).Rows);
        }
    }

    [Fact]
    public async Task A_report_that_starts_after_an_hourly_leave_is_the_report_it_would_be_without_it()
    {
        var withLeave = await TwoDaysAsync(leaveOnTheFirst: true);
        var without = await TwoDaysAsync(leaveOnTheFirst: false);

        Assert.Equal(0m, withLeave.Later.Deduction);
        Assert.Equal(without.Later.Payable, withLeave.Later.Payable);
        Assert.Equal(0.0, withLeave.Later.HourlyLeaveHours, 2);
        Assert.Equal(0.0, withLeave.Later.UnpaidLeaveHours, 2);

        // The stretch that holds the leave's day does charge it.
        Assert.True(withLeave.Both.Deduction > 0m);
        Assert.Equal(2.0, withLeave.Both.UnpaidLeaveHours, 2);

        // Two days of one month, both before the report's «today» (the morning after Day): an office day ending at 16:00
        // — with or without an unpaid leave for its last two hours — and a full day after it.
        static async Task<(PayrollRow Later, PayrollRow Both)> TwoDaysAsync(bool leaveOnTheFirst)
        {
            using var h = new Rig();
            var (first, later) = h.Day.Day >= 2 ? (h.Day.AddDays(-1), h.Day) : (h.Day.AddDays(-2), h.Day.AddDays(-1));
            h.SetSalary(2200m);
            h.OfficeOn(first, 9, 16);
            if (leaveOnTheFirst)
                h.HourlyOn(first, 16, 18, paid: false);
            h.OfficeOn(later, 9, 18);
            await h.NightlyOn(first);
            await h.NightlyOn(later);
            return (Assert.Single((await h.PayrollAsync(later, later)).Rows),
                    Assert.Single((await h.PayrollAsync(first, later)).Rows));
        }
    }

    /// <summary>One person at a 09:00–18:00 branch, the day under test is yesterday (the nightly job refuses today).</summary>
    private sealed class Rig : IDisposable
    {
        private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000004a1");
        public AppDbContext Db { get; }
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public Guid LocationId { get; } = Guid.NewGuid();
        public DateOnly Day { get; }

        public Rig()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"hourly-{Guid.NewGuid()}").Options, tenant);
            Day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku)).AddDays(-1);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = LocationId, TenantId = TenantId, Name = "Ofis", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            Db.Employees.Add(new Employee
            {
                Id = EmployeeId, TenantId = TenantId, FullName = "İşçi", LocationId = LocationId, Role = EmployeeRole.Employee,
                IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddDays(-30),
            });
            // One real day behind them, so they count as up and running (AttendanceCalculator.IsStillOnboarding).
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = EmployeeId, LocationId = LocationId, AttendanceDate = Day.AddDays(-20),
                CheckInAtUtc = DateTime.UtcNow.AddDays(-20), CheckOutAtUtc = DateTime.UtcNow.AddDays(-20).AddHours(8),
            });
            Db.SaveChanges();
        }

        public DateTime At(int hour, int minute = 0) => HourlyLeaveMathTests.At(Day, hour, minute);

        public void Office(DateTime checkIn, DateTime? checkOut)
        {
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = EmployeeId, LocationId = LocationId, AttendanceDate = Day,
                CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut,
            });
            Db.SaveChanges();
        }

        public void Hourly(DateTime from, DateTime to, bool paid, HourlyLeaveStatus status = HourlyLeaveStatus.Approved)
        {
            Db.HourlyLeaves.Add(new HourlyLeave
            {
                TenantId = TenantId, EmployeeId = EmployeeId, Date = Day, StartsAtUtc = from, EndsAtUtc = to,
                Minutes = (int)(to - from).TotalMinutes, IsPaid = paid, Reason = "Həkim", Status = status,
                RequestedByEmployeeId = EmployeeId,
            });
            Db.SaveChanges();
        }

        public async Task<DailySummary> NightlyAsync()
        {
            await new DailySummaryService(Db, new AppOptions { TimeZone = "Asia/Baku" }).GenerateForDateAsync(Day);
            Db.ChangeTracker.Clear();
            return Db.DailySummaries.AsNoTracking().Single(s => s.EmployeeId == EmployeeId && s.SummaryDate == Day);
        }

        /// <summary>The same day computed live: the report service's clock set to that evening, so it is «today».</summary>
        public async Task<EmployeeReportRow> LiveAsync()
        {
            var evening = new DateTimeOffset(At(20), TimeSpan.Zero);
            var reports = new ReportQueryService(Db, new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(evening));
            var (_, report) = await reports.GetSummaryAsync(Day, Day, null, EmployeeId, EmployeeRole.Admin);
            return Assert.Single(report!.Rows);
        }

        /// <summary>The period read the next morning — from the stored rows the nightly job wrote.</summary>
        public async Task<AttendanceReport> StoredReportAsync()
        {
            var (_, report) = await NextMorning().GetSummaryAsync(Day, Day, null, EmployeeId, EmployeeRole.Admin);
            return report!;
        }

        public async Task<IReadOnlyList<EmployeeDayRow>> StoredDaysAsync()
        {
            var (_, days) = await NextMorning().GetEmployeeDaysAsync(EmployeeId, Day, Day, EmployeeId, EmployeeRole.Admin);
            return days;
        }

        /// <summary>An office day on any <paramref name="day"/>, not only Day.</summary>
        public void OfficeOn(DateOnly day, int fromHour, int toHour)
        {
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = EmployeeId, LocationId = LocationId, AttendanceDate = day,
                CheckInAtUtc = HourlyLeaveMathTests.At(day, fromHour), CheckOutAtUtc = HourlyLeaveMathTests.At(day, toHour),
            });
            Db.SaveChanges();
        }

        /// <summary>An approved hourly leave on any <paramref name="day"/>.</summary>
        public void HourlyOn(DateOnly day, int fromHour, int toHour, bool paid)
        {
            var (from, to) = (HourlyLeaveMathTests.At(day, fromHour), HourlyLeaveMathTests.At(day, toHour));
            Db.HourlyLeaves.Add(new HourlyLeave
            {
                TenantId = TenantId, EmployeeId = EmployeeId, Date = day, StartsAtUtc = from, EndsAtUtc = to,
                Minutes = (int)(to - from).TotalMinutes, IsPaid = paid, Reason = "Həkim", Status = HourlyLeaveStatus.Approved,
                RequestedByEmployeeId = EmployeeId,
            });
            Db.SaveChanges();
        }

        /// <summary>The nightly job, for any <paramref name="day"/> before today.</summary>
        public async Task NightlyOn(DateOnly day)
        {
            await new DailySummaryService(Db, new AppOptions { TimeZone = "Asia/Baku" }).GenerateForDateAsync(day);
            Db.ChangeTracker.Clear();
        }

        public void SetSalary(decimal salary)
        {
            Db.Employees.Single(e => e.Id == EmployeeId).MonthlySalary = salary;
            Db.SaveChanges();
        }

        /// <summary>The day's payroll, read the next morning.</summary>
        public Task<PayrollReport> PayrollAsync() => PayrollAsync(Day, Day);

        /// <summary>A period's payroll, read the morning after Day.</summary>
        public async Task<PayrollReport> PayrollAsync(DateOnly from, DateOnly to)
        {
            var (access, report) = await NextMorning().GetPayrollAsync(from, to, null, EmployeeId, EmployeeRole.Admin);
            Assert.Equal(ReportAccess.Allowed, access);
            return report!;
        }

        private ReportQueryService NextMorning() =>
            new(Db, new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(new DateTimeOffset(At(9).AddDays(1), TimeSpan.Zero)));

        public void Dispose() => Db.Dispose();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
