using AttendanceQR.Domain.Enums;
using Xunit;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Audit DAT-002 (P1): unpaid leave was charged for the non-working days inside it.
///
/// The audit's example — 660 ₼ a month, 22 working days, 30 ₼ a day, an unpaid leave of five working days — was
/// charged 210 ₼ instead of 150 ₼: the leave ran Monday to Sunday, the deduction counted its seven CALENDAR days, and
/// the daily rate was divided by WORKING days. Every test here goes through the real report service, from the rows the
/// nightly job writes, the way production computes a payroll line.
///
/// December 2026 (<see cref="PayrollReproHarness"/>): the 1st is a Tuesday; 14–18 is a Monday-to-Friday week; 31
/// December is the company's holiday, which leaves the audit's 22 working days.
/// </summary>
public class Dat002UnpaidLeaveWeekendReproTests
{
    private static readonly DateOnly Mon14 = new(2026, 12, 14);
    private static readonly DateOnly Sun20 = new(2026, 12, 20);

    [Fact]
    public async Task Audit_example_five_working_days_of_unpaid_leave_cost_150_not_210()
    {
        using var h = InMemory();
        var p = h.Person("Ödənişsiz Həftə");
        h.Days(p, Dec1, Dec31);
        h.Leave(p, Mon14, Sun20, LeaveType.Unpaid);   // Monday to Sunday: 7 calendar days, 5 working days

        var line = await h.LineAsync(p);

        Assert.Equal(22, line.NormDays);
        Assert.Equal(30m, line.PerDay);
        Assert.Equal(7, line.UnpaidDays);            // the tabel's «ÖM» days — the weekend is part of the leave…
        Assert.Equal(5, line.UnpaidWorkingDays);     // …but only its working days cost money
        Assert.Equal(150m, line.Deduction);          // was 210 ₼ (7 × 30)
        Assert.Equal(660m, line.Accrued);
        Assert.Equal(510m, line.Payable);            // was 450 ₼
    }

    [Fact]
    public async Task A_holiday_inside_unpaid_leave_is_not_charged()
    {
        // 28–31 December, Monday to Thursday — and the 31st is the company's holiday: three working days.
        using var h = InMemory();
        var p = h.Person("Bayramda Məzuniyyət");
        h.Days(p, Dec1, Dec31);
        h.Leave(p, new(2026, 12, 28), Holiday, LeaveType.Unpaid);

        var line = await h.LineAsync(p);

        Assert.Equal(4, line.UnpaidDays);
        Assert.Equal(3, line.UnpaidWorkingDays);
        Assert.Equal(90m, line.Deduction);
    }

    [Fact]
    public async Task An_unpaid_leave_wholly_on_a_weekend_costs_nothing()
    {
        using var h = InMemory();
        var p = h.Person("Həftəsonu");
        h.Days(p, Dec1, Dec31);
        h.Leave(p, new(2026, 12, 19), Sun20, LeaveType.Unpaid);

        var line = await h.LineAsync(p);

        Assert.Equal(2, line.UnpaidDays);
        Assert.Equal(0, line.UnpaidWorkingDays);
        Assert.Equal(0m, line.Deduction);
        Assert.Equal(660m, line.Payable);
    }

    [Fact]
    public async Task A_six_day_shift_is_charged_its_saturday_and_divides_by_its_own_month()
    {
        // A Monday-to-Saturday crew at a Monday-to-Friday branch. Their Saturday IS a working day: the leave costs six
        // days, and their month has 26 (23 weekdays + 4 Saturdays − the holiday), so a day is 660 / 26 = 25.38.
        using var h = InMemory();
        var sixDays = h.Shift("6 günlük", 0b1111110);
        var p = h.Person("Altı Gün", scheduleId: sixDays);
        h.Days(p, Dec1, Dec31, d => d.DayOfWeek == DayOfWeek.Sunday || d == Holiday
            ? DailySummaryStatus.DayOff
            : DailySummaryStatus.OnTime);
        h.Leave(p, Mon14, Sun20, LeaveType.Unpaid);

        var line = await h.LineAsync(p);

        Assert.Equal(26, line.NormDays);
        Assert.Equal(25.38m, line.PerDay);
        Assert.Equal(6, line.UnpaidWorkingDays);
        Assert.Equal(152.31m, line.Deduction);       // 660 × 6 ÷ 26 = 152.307…, rounded once (6 × 25.38 would be 152.28)
    }

    [Fact]
    public async Task A_rotation_is_charged_only_its_on_days_inside_the_leave()
    {
        // Two on, two off from 1 December (1–2 on, 3–4 off, 5–6 on … 29–30 on, 31 off): sixteen on-days in the month
        // — the person's own calendar, not the branch's Monday-to-Friday. A leave over 1–4 December covers two on-days
        // and two off-days: two days are charged, at 660 / 16 = 41.25.
        using var h = InMemory();
        var p = h.Person("Növbəli", cycleDays: 4, cycleOnDays: 2, cycleAnchor: Dec1);
        static bool On(DateOnly d) => (d.DayNumber - Dec1.DayNumber) % 4 < 2;
        h.Days(p, Dec1, Dec31, d => On(d) && d != Holiday
            ? DailySummaryStatus.OnTime
            : DailySummaryStatus.DayOff);
        h.Leave(p, Dec1, new(2026, 12, 4), LeaveType.Unpaid);

        var line = await h.LineAsync(p);

        Assert.Equal(16, line.NormDays);
        Assert.Equal(41.25m, line.PerDay);
        Assert.Equal(4, line.UnpaidDays);
        Assert.Equal(2, line.UnpaidWorkingDays);
        Assert.Equal(82.50m, line.Deduction);
    }

    [Fact]
    public async Task Paid_leave_over_the_same_week_costs_nothing()
    {
        // The guard: only «Ödənişsiz» is charged. Annual and sick leave over the same Monday-to-Sunday cost nothing.
        using var h = InMemory();
        var annual = h.Person("İllik");
        var sick = h.Person("Xəstə");
        foreach (var (p, type) in new[] { (annual, LeaveType.Vacation), (sick, LeaveType.Sick) })
        {
            h.Days(p, Dec1, Dec31);
            h.Leave(p, Mon14, Sun20, type);
        }

        var report = await h.PayrollAsync(Dec1, Dec31);

        Assert.All(report.Rows, r =>
        {
            Assert.Equal(0m, r.Deduction);
            Assert.Equal(660m, r.Payable);
            Assert.Equal(0, r.UnpaidWorkingDays);
        });
    }

    [Fact]
    public async Task An_absence_and_unpaid_leave_are_charged_together_at_one_rate()
    {
        using var h = InMemory();
        var p = h.Person("Qayıb və Ödənişsiz");
        h.Days(p, Dec1, Dec31, d => d == new DateOnly(2026, 12, 3) ? DailySummaryStatus.Absent : Routine(d));
        h.Leave(p, Mon14, Sun20, LeaveType.Unpaid);

        var line = await h.LineAsync(p);

        Assert.Equal(1, line.DeductedAbsentDays);
        Assert.Equal(180m, line.Deduction);          // (1 + 5) × 30
        Assert.Equal(480m, line.Payable);
    }

    [Fact]
    public async Task The_screen_the_sheet_and_the_tabel_tell_the_same_story()
    {
        // Task 8 of the audit fix: the JSON line, the Excel line and the tabel must agree about the same person.
        using var h = InMemory();
        var p = h.Person("Uyğunluq");
        h.Days(p, Dec1, Dec31, d => d == new DateOnly(2026, 12, 3) ? DailySummaryStatus.Absent : Routine(d));
        h.Leave(p, Mon14, Sun20, LeaveType.Unpaid);

        var report = await h.PayrollAsync(Dec1, Dec31);
        var line = report.Rows.Single(r => r.EmployeeId == p);
        var cells = Sheet(report)["Uyğunluq"];
        var tabel = await h.TabelAsync(p);

        Assert.Equal(line.NormDays, (int)cells["Norma (iş günü)"].GetNumber());
        Assert.Equal(line.ScheduledDays, (int)cells["İş günü"].GetNumber());
        Assert.Equal(line.AbsentDays, (int)cells["Qayıb"].GetNumber());
        Assert.Equal(line.DeductedAbsentDays, (int)cells["Qayıb (çıxılan gün)"].GetNumber());
        Assert.Equal(line.UnpaidDays, (int)cells["Ödənişsiz"].GetNumber());
        Assert.Equal(line.UnpaidWorkingDays, (int)cells["Ödənişsiz (tutulan iş günü)"].GetNumber());
        Assert.Equal(line.PerDay, (decimal)cells["Günlük"].GetNumber());
        Assert.Equal(line.Accrued, (decimal)cells["Hesablanan"].GetNumber());
        Assert.Equal(line.Deduction, (decimal)cells["Çıxılan"].GetNumber());
        Assert.Equal(line.Payable, (decimal)cells["Ödəniləcək"].GetNumber());
        // The sheet multiplies out on its own: Günlük × (Qayıb (çıxılan gün) + Ödənişsiz (tutulan iş günü)) = Çıxılan,
        // and Hesablanan − Çıxılan = Ödəniləcək. 30 × (1 + 5) = 180; 660 − 180 = 480.
        Assert.Equal(180m, line.Deduction);
        Assert.Equal((decimal)cells["Çıxılan"].GetNumber(),
            (decimal)cells["Günlük"].GetNumber()
            * ((decimal)cells["Qayıb (çıxılan gün)"].GetNumber() + (decimal)cells["Ödənişsiz (tutulan iş günü)"].GetNumber()));
        Assert.Equal((decimal)cells["Ödəniləcək"].GetNumber(),
            (decimal)cells["Hesablanan"].GetNumber() - (decimal)cells["Çıxılan"].GetNumber());

        Assert.Equal(line.UnpaidDays, tabel.Days.Count(c => c == "ÖM"));
        Assert.Equal(line.AbsentDays, tabel.Days.Count(c => c == "Q"));
        Assert.Equal(line.WorkDays, tabel.WorkedDays);
        Assert.Equal(line.WorkDays, tabel.Days.Count(c => c == "İ"));
    }
}
