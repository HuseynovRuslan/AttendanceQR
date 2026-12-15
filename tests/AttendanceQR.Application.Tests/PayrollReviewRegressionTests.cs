using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// What the independent review of the DAT-002 / DAT-003 fix found, pinned through the real report service: where the
/// money was still wrong (a month's charges reaching into another month; a planned rest day on a flexible shift counted
/// as work), and where the day rows and the schedule disagree in a way the fix cannot settle from the data it has — those
/// are said on the line, never guessed (a schedule changed after its days were written, unpaid leave with no day rows,
/// a first day at work inside the period with no hire date entered).
/// </summary>
public class PayrollReviewRegressionTests
{
    private static readonly DateOnly Nov1 = new(2026, 11, 1);
    private static readonly DateOnly Nov30 = new(2026, 11, 30);
    private static readonly DateOnly Sat5 = new(2026, 12, 5);
    private static readonly DateOnly Wed16 = new(2026, 12, 16);

    [Fact]
    public async Task A_month_whose_charges_outweigh_its_pay_does_not_reach_into_another_month()
    {
        // Left on Saturday 5 December after a whole November; absent 1–4 December and marked «Qayıb» on the Saturday.
        using var h = InMemory();
        var p = h.Person("Gedən", leave: Sat5);
        h.Days(p, Nov1, Nov30);
        h.Days(p, Dec1, Sat5, _ => DailySummaryStatus.Absent);

        var both = await h.LineAsync(p, Nov1, Dec31);
        var november = await h.LineAsync(p, Nov1, Nov30);
        var december = await h.LineAsync(p, Dec1, Dec31);

        Assert.Equal(660m, november.Payable);
        Assert.Equal(0m, december.Payable);       // 4 paid days (120 ₼) against 5 charged (150 ₼): nothing, not a debt
        Assert.Equal(660m, both.Payable);         // was 630: November paying for December's excess
        Assert.Equal(november.Payable + december.Payable, both.Payable);
        // The Saturday absence is charged as before — and said.
        Assert.Contains("AbsentOnNonWorkingDay", both.Notes!);
        Assert.Contains("Prorated", both.Notes!);
    }

    [Fact]
    public async Task A_planned_rest_day_on_a_flexible_shift_is_not_a_working_day()
    {
        using var h = InMemory();
        var flexible = Guid.NewGuid();
        var rest = Guid.NewGuid();
        h.Db.Schedules.Add(new Schedule
        {
            Id = flexible, TenantId = TenantId, Name = "Elastik", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, WorkDaysMask = MonToFri, IsFlexible = true, FlexibleNormMinutes = null,
        });
        h.Db.Schedules.Add(new Schedule
        {
            Id = rest, TenantId = TenantId, Name = "İstirahət", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, WorkDaysMask = 0, IsRestDay = true,
        });
        h.Db.SaveChanges();
        var p = h.Person("Elastik İşçi", scheduleId: flexible);
        // The plan gives Wednesday 16 December off.
        h.Db.ShiftOverrides.Add(new ShiftOverride { TenantId = TenantId, EmployeeId = p, Date = Wed16, ScheduleId = rest });
        h.Db.SaveChanges();
        // Thursday 17: no scan. The night job writes every flexible day without one as a day off — nothing is due.
        var thu17 = new DateOnly(2026, 12, 17);
        h.Days(p, Dec1, Dec31, d => d == Wed16 || d == thu17 ? DailySummaryStatus.DayOff : Routine(d));

        var line = await h.LineAsync(p);

        // A flexible shift with no daily hour norm takes the branch's week (22 days in December) — less the planned rest
        // day. It used to count the rest day as work: 22.
        Assert.Equal(21, line.NormDays);
        Assert.Equal(660m, line.Payable);
        // And a flexible day off is no disagreement with the schedule: the job calls no flexible day a working day.
        Assert.DoesNotContain("DayOffOnWorkingDay", line.Notes ?? []);
    }

    [Fact]
    public async Task A_day_recorded_off_that_the_schedule_now_calls_working_is_said_on_the_line()
    {
        // Wednesday 16 was written as a day off under the week the branch had then. The norm is today's schedule's —
        // a branch's week keeps no history — so the line cannot be priced on the old week; it says so instead.
        using var h = InMemory();
        var p = h.Person("Qrafik Dəyişib");
        h.Days(p, Dec1, Dec31, d => d == Wed16 ? DailySummaryStatus.DayOff : Routine(d));

        var line = await h.LineAsync(p);

        Assert.Equal(22, line.NormDays);
        Assert.Equal(660m, line.Payable);
        Assert.Contains("DayOffOnWorkingDay", line.Notes!);
    }

    [Fact]
    public async Task Unpaid_leave_with_no_day_rows_is_said_and_not_charged()
    {
        // Switched off on the 9th with an unpaid leave on record for the rest of the month, and no leaving date. The
        // night job writes no rows for a switched-off account, and the money is read from the rows: nothing is charged,
        // as before — but the line now says the leave is there, beside «no leaving date».
        using var h = InMemory();
        var p = h.Person("Uzun Məzuniyyət", active: false);
        h.Days(p, Dec1, new DateOnly(2026, 12, 9));
        h.Db.LeaveRecords.Add(new LeaveRecord
        {
            TenantId = TenantId, EmployeeId = p, FromDate = new DateOnly(2026, 12, 10), ToDate = Dec31, Type = LeaveType.Unpaid,
            CreatedByEmployeeId = h.AdminId, CreatedAtUtc = Utc(2026, 11, 20),
        });
        h.Db.SaveChanges();

        var line = await h.LineAsync(p);

        Assert.Equal(660m, line.Payable);
        Assert.Equal(0, line.UnpaidWorkingDays);
        Assert.Contains("NoTerminationDate", line.Notes!);
        Assert.Contains("UnpaidLeaveWithoutDays", line.Notes!);
        // How many: the working days 10–30 December (the 31st is a holiday). The forecast of the same line, asked before
        // the leave began, left them unpaid — the actual cannot, with no row to read (the independent review, 2026-12):
        // the count is what the accountant deducts by hand until the owner rules (decision list Q-19).
        Assert.Equal(15, line.UnpaidLeaveWithoutDayRows);
        Assert.StartsWith("15 keçmiş iş günü qeydə alınmış ödənişsiz məzuniyyətə düşür",
            Sheet(await h.PayrollAsync(Dec1, Dec31))["Uzun Məzuniyyət"]["Qeyd"].GetText().Split("; ").Single(n => n.Contains("ödənişsiz məzuniyyət")));
    }

    [Fact]
    public async Task A_first_day_at_work_inside_the_period_with_no_hire_date_is_said()
    {
        // Imported on 2 November, first scan on 10 December, no hire date entered: the commonest DAT-003 case. Paid from
        // the period's start (nothing is guessed into a date) — and the line says so.
        using var h = InMemory();
        var p = h.Person("Gec Başlayan", activatedUtc: Utc(2026, 11, 2));
        h.Days(p, new DateOnly(2026, 12, 10), Dec31);

        var line = await h.LineAsync(p);

        Assert.Null(line.HireDate);
        Assert.Equal(660m, line.Payable);
        Assert.Contains("NoHireDate", line.Notes!);
    }

    [Fact]
    public async Task Somebody_who_started_before_the_period_carries_no_hire_date_warning_only_the_unknown_period()
    {
        // Nothing suggests a start inside December, so no «NoHireDate» warning — but no date is entered either, and the
        // line says the employment period is unknown rather than staying silent about an assumption.
        using var h = InMemory();
        var p = h.Person("Köhnə İşçi", activatedUtc: Utc(2026, 1, 1));
        h.Days(p, Nov1, Dec31);

        var line = await h.LineAsync(p);

        Assert.Equal(new[] { "EmploymentUnknown" }, line.Notes);
    }

    [Theory]
    [InlineData("2026-12-10", "2026-12-05")]   // reversed
    [InlineData("2026-01-01", "2027-01-03")]   // 367 days
    [InlineData("0001-01-01", "9999-12-31")]
    public async Task The_payroll_endpoints_refuse_a_reversed_or_overlong_range(string from, string to)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"payroll-range-{Guid.NewGuid()}").Options, tenant);
        var controller = new ReportsController(new ReportQueryService(db, new AppOptions()), null!, null!, tenant);

        var json = await controller.Payroll(DateOnly.Parse(from), DateOnly.Parse(to), null);
        var excel = await controller.PayrollExport(DateOnly.Parse(from), DateOnly.Parse(to), null);

        Assert.IsType<BadRequestObjectResult>(json);
        Assert.IsType<BadRequestObjectResult>(excel);
    }
}
