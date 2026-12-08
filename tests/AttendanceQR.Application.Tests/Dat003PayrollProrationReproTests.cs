using AttendanceQR.Domain.Enums;
using Xunit;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Audit DAT-003 (P1): somebody who joined or left in the middle of the month was paid the whole month.
///
/// The audit's example — 660 ₼ a month, 22 working days, seven of them worked — was paid 660 ₼ instead of 210 ₼. The
/// cause was one rule: the daily rate was the salary divided by the working days the REPORT contained, and the whole
/// salary was paid for them. Seven days in the report, seven days in the divisor, 660 ₼. The same rule docked half a
/// salary for one absence on the 2nd, and paid one salary for a report spanning two months.
///
/// The fix prorates by DATES A PERSON ENTERS — «İşə qəbul tarixi», «İşdən çıxma tarixi» — and never by the account:
/// activation is not hiring (a bulk import activates a crew in one go) and switching an account off is not leaving (it
/// is also a lock, a lost phone, a mistake). Where the account says one thing and no date is entered, the line says so
/// and pays as before; it does not guess.
///
/// December 2026 at the harness's branch: 22 working days (Monday to Friday, the 31st a holiday), 30 ₼ a day.
/// </summary>
public class Dat003PayrollProrationReproTests
{
    private static readonly DateOnly Tue22 = new(2026, 12, 22);
    private static readonly DateOnly Wed9 = new(2026, 12, 9);

    [Fact]
    public async Task Audit_example_a_hire_on_the_22nd_is_paid_seven_days_210_not_660()
    {
        // From Tuesday 22 December: 22–25 and 28–30 — seven working days (the 31st is the holiday).
        using var h = InMemory();
        var p = h.Person("Yeni İşçi", hire: Tue22, activatedUtc: new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc));
        h.Days(p, Tue22, Dec31);

        var line = await h.LineAsync(p);

        Assert.Equal(22, line.NormDays);
        Assert.Equal(7, line.ScheduledDays);
        Assert.Equal(7, line.WorkDays);
        Assert.Equal(30m, line.PerDay);
        Assert.Equal(210m, line.Accrued);
        Assert.Equal(210m, line.Payable);            // was 660 ₼
        Assert.Equal(new[] { "Prorated" }, line.Notes);      // the dates were entered and used; nothing to warn about
    }

    [Fact]
    public async Task A_leaver_on_the_9th_is_paid_the_seven_days_up_to_and_including_it()
    {
        // 1–4 and 7–9 December: seven working days, the leaving date inclusive. Hired long before — the employment is
        // known at both ends, so the only note is the proration.
        using var h = InMemory();
        var p = h.Person("Gedən İşçi", hire: new DateOnly(2024, 3, 1), leave: Wed9, active: false);
        h.Days(p, Dec1, Wed9);

        var line = await h.LineAsync(p);

        Assert.Equal(7, line.ScheduledDays);
        Assert.Equal(210m, line.Accrued);
        Assert.Equal(210m, line.Payable);
        Assert.Equal(new[] { "Prorated" }, line.Notes);
    }

    [Fact]
    public async Task Switching_an_account_off_is_not_taken_for_leaving()
    {
        // The account is off since the 9th and nobody entered a leaving date. Deactivation is a lock as often as a
        // departure — so the month is paid as before, and the line says why, for a person to decide.
        using var h = InMemory();
        var p = h.Person("Deaktiv", active: false);
        h.Days(p, Dec1, Wed9);

        var line = await h.LineAsync(p);

        Assert.Null(line.TerminationDate);
        Assert.Equal(22, line.ScheduledDays);
        Assert.Equal(660m, line.Accrued);
        Assert.Contains("NoTerminationDate", line.Notes!);
        Assert.DoesNotContain("Prorated", line.Notes!);
    }

    [Fact]
    public async Task Activation_mid_month_is_not_taken_for_a_hire_date()
    {
        // The account came alive on the 21st and no hire date is entered. A bulk import does exactly this to a crew that
        // has worked here for years — so nothing is cut, and the line says why.
        using var h = InMemory();
        var p = h.Person("Aktivləşən", activatedUtc: new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc));
        h.Days(p, Tue22, Dec31);

        var line = await h.LineAsync(p);

        Assert.Null(line.HireDate);
        Assert.Equal(660m, line.Accrued);
        Assert.Contains("NoHireDate", line.Notes!);
    }

    [Fact]
    public async Task Month_to_date_pays_what_was_earned_and_docks_one_day_at_the_months_rate()
    {
        // 1–7 December, one absence on the 3rd. The norm is still the month's 22: the old rule divided by the five
        // working days the report held and docked 660 / 5 = 132 ₼ for the one absence.
        using var h = InMemory();
        var p = h.Person("Ay Başı");
        h.Days(p, Dec1, new(2026, 12, 7), d => d == new DateOnly(2026, 12, 3) ? DailySummaryStatus.Absent : Routine(d));

        var line = await h.LineAsync(p, Dec1, new(2026, 12, 7));

        Assert.Equal(22, line.NormDays);
        Assert.Equal(5, line.ScheduledDays);         // 1–4 and 7 December
        Assert.Equal(30m, line.PerDay);              // was 132 ₼
        Assert.Equal(30m, line.Deduction);
        Assert.Equal(150m, line.Accrued);            // five days earned
        Assert.Equal(120m, line.Payable);
        // Nothing prorated by a date — only the employment period nobody entered, said rather than assumed in silence.
        Assert.Equal(new[] { "EmploymentUnknown" }, line.Notes);
    }

    [Fact]
    public async Task A_one_day_report_docks_one_days_pay_not_the_salary()
    {
        // The edge the old divisor turned into the whole salary: a report of one day, absent that day.
        using var h = InMemory();
        var p = h.Person("Bir Gün");
        var d3 = new DateOnly(2026, 12, 3);
        h.Days(p, d3, d3, _ => DailySummaryStatus.Absent);

        var line = await h.LineAsync(p, d3, d3);

        Assert.Equal(30m, line.Deduction);           // was 660 ₼
        Assert.Equal(30m, line.Accrued);
        Assert.Equal(0m, line.Payable);
    }

    [Fact]
    public async Task A_period_across_two_months_prices_each_month_on_its_own()
    {
        // 16 November – 15 December. November (no holiday at this company) has 21 working days, 11 of them inside the
        // period; December 22, 11 inside. The old rule paid ONE salary for the whole span.
        using var h = InMemory();
        var p = h.Person("İki Ay");
        var from = new DateOnly(2026, 11, 16);
        var to = new DateOnly(2026, 12, 15);
        h.Days(p, from, to);

        var line = await h.LineAsync(p, from, to);

        Assert.Equal(2, line.Months!.Count);
        Assert.Equal((21, 11), (line.Months[0].NormDays, line.Months[0].PaidDays));
        Assert.Equal((22, 11), (line.Months[1].NormDays, line.Months[1].PaidDays));
        Assert.Equal(345.71m, line.Months[0].Accrued);   // 660 × 11 / 21
        Assert.Equal(330m, line.Months[1].Accrued);      // 660 × 11 / 22
        Assert.Equal(675.71m, line.Accrued);
        Assert.Equal(675.71m, line.Payable);
        Assert.Equal(0m, line.PerDay);                   // 31.43 and 30: no single rate to print…
        Assert.True(Sheet(await h.PayrollAsync(from, to))["İki Ay"]["Günlük"].IsBlank);   // …on paper either
    }

    [Fact]
    public async Task Two_whole_months_are_two_salaries()
    {
        using var h = InMemory();
        var p = h.Person("Rüb");
        var from = new DateOnly(2026, 11, 1);
        h.Days(p, from, Dec31);

        var line = await h.LineAsync(p, from, Dec31);

        Assert.Equal(1320m, line.Accrued);               // was 660 ₼
        Assert.Equal(1320m, line.Payable);
    }

    [Fact]
    public async Task Hired_and_gone_on_the_same_day_is_one_day()
    {
        // Both ends inclusive.
        using var h = InMemory();
        var wed16 = new DateOnly(2026, 12, 16);
        var p = h.Person("Bir Günlük", hire: wed16, leave: wed16, active: false);
        h.Days(p, wed16, wed16);

        var line = await h.LineAsync(p);

        Assert.Equal(1, line.ScheduledDays);
        Assert.Equal(30m, line.Accrued);
    }

    [Fact]
    public async Task Attendance_outside_the_entered_dates_is_neither_paid_nor_charged_and_is_said()
    {
        // Hired on the 22nd, but the register has an absence on the 18th (a stale mark) and a worked day on the 21st
        // (came a day early). Neither moves money — one of the date and the attendance is wrong, and only a person can
        // tell which — and the line names both.
        using var h = InMemory();
        var p = h.Person("Uyğunsuz", hire: Tue22);
        h.Days(p, new(2026, 12, 18), Dec31, d =>
            d == new DateOnly(2026, 12, 18) ? DailySummaryStatus.Absent : Routine(d));

        var line = await h.LineAsync(p);

        Assert.Equal(1, line.AbsentDays);            // the register's count, as the tabel shows it
        Assert.Equal(0, line.DeductedAbsentDays);    // …not charged
        Assert.Equal(0m, line.Deduction);
        Assert.Equal(210m, line.Accrued);            // only from the 22nd
        Assert.Contains("WorkedOutsideEmployment", line.Notes!);
        Assert.Contains("AbsentOutsideEmployment", line.Notes!);
    }

    [Fact]
    public async Task Somebody_who_left_last_month_earns_nothing_this_month()
    {
        // Left on 30 November, but the account was never switched off and the job kept writing days. Nothing is paid
        // for December, and the line says there is attendance after the leaving date.
        using var h = InMemory();
        var p = h.Person("Unudulmuş", leave: new DateOnly(2026, 11, 30));
        h.Days(p, Dec1, Dec31);

        var line = await h.LineAsync(p);

        Assert.Equal(0, line.ScheduledDays);
        Assert.Equal(0m, line.Accrued);
        Assert.Equal(0m, line.Payable);
        Assert.Contains("WorkedOutsideEmployment", line.Notes!);
    }

    [Fact]
    public async Task Everybody_employed_throughout_is_paid_exactly_as_before()
    {
        // The guard for the 114 people this changes nothing for: a whole month, employed throughout, no unpaid leave.
        // Salary less 30 ₼ per absence — the old answer too, since their month's working days were the report's.
        using var h = InMemory();
        var p = h.Person("Adi Ay");
        h.Days(p, Dec1, Dec31, d => d == new DateOnly(2026, 12, 10) ? DailySummaryStatus.Absent : Routine(d));

        var line = await h.LineAsync(p);

        Assert.Equal(22, line.NormDays);
        Assert.Equal(22, line.ScheduledDays);
        Assert.Equal(660m, line.Accrued);
        Assert.Equal(30m, line.Deduction);
        Assert.Equal(630m, line.Payable);
        // Nothing entered: the money is as before, and the line says the employment period is an assumption (round 2,
        // 2026-12: an employment nobody entered is shown as unknown, never guessed). With a hire date, no note at all.
        Assert.Equal(new[] { "EmploymentUnknown" }, line.Notes);

        var known = h.Person("Tarixli Adi Ay", hire: new DateOnly(2023, 5, 15));
        h.Days(known, Dec1, Dec31, d => d == new DateOnly(2026, 12, 10) ? DailySummaryStatus.Absent : Routine(d));
        var knownLine = await h.LineAsync(known);
        Assert.Equal(630m, knownLine.Payable);
        Assert.Null(knownLine.Notes);
    }

    [Fact]
    public async Task The_report_totals_are_the_sums_of_its_lines()
    {
        using var h = InMemory();
        var whole = h.Person("Tam");
        var hired = h.Person("Yeni", hire: Tue22);
        h.Days(whole, Dec1, Dec31);
        h.Days(hired, Tue22, Dec31);

        var report = await h.PayrollAsync(Dec1, Dec31);

        Assert.Equal(1320m, report.TotalMonthlySalary);  // what the contracts say
        Assert.Equal(870m, report.TotalAccrued);         // what was earned: 660 + 210
        Assert.Equal(report.Rows.Sum(r => r.Payable), report.TotalPayable);
        Assert.Equal(870m, report.TotalPayable);
    }

    [Fact]
    public async Task The_sheet_carries_the_entered_dates_as_dates()
    {
        // A date cell the accountant can sort and filter by — not the text «22.12.2026».
        using var h = InMemory();
        var hired = h.Person("Yeni", hire: Tue22, leave: new DateOnly(2027, 3, 31));
        h.Days(hired, Tue22, Dec31);

        var cells = Sheet(await h.PayrollAsync(Dec1, Dec31))["Yeni"];

        Assert.Equal(new DateTime(2026, 12, 22), cells["İşə qəbul"].GetDateTime());
        Assert.Equal(new DateTime(2027, 3, 31), cells["İşdən çıxma"].GetDateTime());
        Assert.Contains("mütənasib", cells["Qeyd"].GetText());
    }
}
