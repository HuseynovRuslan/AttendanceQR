using AttendanceQR.Application.Reporting;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The day-counting half of the payroll (audit DAT-002 / DAT-003): for every calendar month a report touches, the
/// person's norm, the norm days inside the period and the employment, and the days that cost money. Pure — the caller
/// says which dates were working days — so every edge is a few lines here. The money half is <see cref="PayrollMathTests"/>.
///
/// December 2026: the 1st is a Tuesday. On a Monday-to-Friday week it has 23 working days; the tests that need the
/// audit's 22 take 31 December (a Thursday) as a holiday.
/// </summary>
public class PayrollCalendarTests
{
    private static readonly DateOnly Dec1 = new(2026, 12, 1);
    private static readonly DateOnly Dec31 = new(2026, 12, 31);

    private static bool Weekday(DateOnly d) => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
    private static bool WeekdayNoHoliday(DateOnly d) => Weekday(d) && d != Dec31;

    private static PayrollCalendar.Day Worked(DateOnly d) => new(d, Absent: false, Unpaid: false, Worked: true);
    private static PayrollCalendar.Day Absent(DateOnly d) => new(d, Absent: true, Unpaid: false, Worked: false);
    private static PayrollCalendar.Day Unpaid(DateOnly d) => new(d, Absent: false, Unpaid: true, Worked: false);

    private static List<PayrollCalendar.Day> Span(DateOnly from, DateOnly to, Func<DateOnly, PayrollCalendar.Day> day)
    {
        var days = new List<PayrollCalendar.Day>();
        for (var d = from; d <= to; d = d.AddDays(1))
            days.Add(day(d));
        return days;
    }

    [Fact]
    public void The_norm_is_the_schedules_working_days_in_the_month_less_holidays()
    {
        Assert.Equal(23, PayrollCalendar.Build(Dec1, Dec31, null, null, Weekday, []).Months[0].NormDays);
        Assert.Equal(22, PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, []).Months[0].NormDays);
    }

    [Fact]
    public void Unpaid_leave_is_counted_on_working_days_only()
    {
        // DAT-002: Monday 14 to Sunday 20 — seven unpaid days on the register, five of them working days.
        var leave = Span(new(2026, 12, 14), new(2026, 12, 20), Unpaid);

        var m = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, leave).Months[0];

        Assert.Equal(5, m.UnpaidDays);
        Assert.Equal(22, m.PaidDays);   // still employed and paid for the month; the leave is a deduction, not a cut
    }

    [Fact]
    public void A_holiday_inside_unpaid_leave_is_not_counted()
    {
        var leave = Span(new(2026, 12, 28), Dec31, Unpaid);   // Mon–Thu, the 31st a holiday

        Assert.Equal(3, PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, leave).Months[0].UnpaidDays);
    }

    [Fact]
    public void A_rotation_is_its_own_calendar()
    {
        // Two on, two off from 1 December: on 1–2, 5–6, … 29–30 — sixteen days. The weekday doesn't matter.
        bool TwoOnTwoOff(DateOnly d) => (d.DayNumber - Dec1.DayNumber) % 4 < 2;
        var leave = Span(Dec1, new(2026, 12, 4), Unpaid);

        var m = PayrollCalendar.Build(Dec1, Dec31, null, null, TwoOnTwoOff, leave).Months[0];

        Assert.Equal(16, m.NormDays);
        Assert.Equal(2, m.UnpaidDays);   // 1 and 2 December; 3 and 4 were off anyway
    }

    [Fact]
    public void A_part_of_the_month_is_paid_for_its_norm_days_against_the_whole_months_norm()
    {
        // 1–7 December asked about: five working days paid, against the month's 22.
        var m = PayrollCalendar.Build(Dec1, new(2026, 12, 7), null, null, WeekdayNoHoliday, []).Months[0];

        Assert.Equal(22, m.NormDays);
        Assert.Equal(5, m.PaidDays);
    }

    [Fact]
    public void A_hire_date_cuts_the_paid_days_and_marks_the_line_prorated()
    {
        // DAT-003: hired Tuesday 22 December — seven working days to the 30th, the 31st a holiday.
        var r = PayrollCalendar.Build(Dec1, Dec31, new DateOnly(2026, 12, 22), null, WeekdayNoHoliday, []);

        Assert.Equal(22, r.Months[0].NormDays);
        Assert.Equal(7, r.Months[0].PaidDays);
        Assert.True(r.Prorated);
    }

    [Fact]
    public void A_leaving_date_is_the_last_paid_day()
    {
        var r = PayrollCalendar.Build(Dec1, Dec31, null, new DateOnly(2026, 12, 9), WeekdayNoHoliday, []);

        Assert.Equal(7, r.Months[0].PaidDays);   // 1–4 and 7–9
        Assert.True(r.Prorated);
    }

    [Fact]
    public void Both_ends_of_the_employment_are_inclusive()
    {
        var wed16 = new DateOnly(2026, 12, 16);

        Assert.Equal(1, PayrollCalendar.Build(Dec1, Dec31, wed16, wed16, WeekdayNoHoliday, []).Months[0].PaidDays);
        Assert.True(PayrollCalendar.Employed(wed16, wed16, wed16));
        Assert.False(PayrollCalendar.Employed(wed16.AddDays(-1), wed16, wed16));
        Assert.False(PayrollCalendar.Employed(wed16.AddDays(1), wed16, wed16));
        Assert.True(PayrollCalendar.Employed(wed16, null, null));
    }

    [Fact]
    public void Absences_outside_the_employment_are_not_charged_but_are_counted_apart()
    {
        // Hired on the 22nd; the register has an absence on the 18th and a worked day on the 21st.
        var days = new List<PayrollCalendar.Day> { Absent(new(2026, 12, 18)), Worked(new(2026, 12, 21)), Absent(new(2026, 12, 23)) };

        var r = PayrollCalendar.Build(Dec1, Dec31, new DateOnly(2026, 12, 22), null, WeekdayNoHoliday, days);

        Assert.Equal(1, r.Months[0].AbsentDays);   // the 23rd only
        Assert.Equal(1, r.AbsentOutside);
        Assert.Equal(1, r.WorkedOutside);
    }

    [Fact]
    public void A_period_across_months_is_one_entry_per_month_each_with_its_own_norm()
    {
        // 16 November – 15 December. November 2026 starts on a Sunday: 21 weekdays, 11 of them from the 16th.
        var r = PayrollCalendar.Build(new(2026, 11, 16), new(2026, 12, 15), null, null, WeekdayNoHoliday, []);

        Assert.Equal(2, r.Months.Count);
        Assert.Equal((2026, 11, 21, 11), (r.Months[0].Year, r.Months[0].Month, r.Months[0].NormDays, r.Months[0].PaidDays));
        Assert.Equal((2026, 12, 22, 11), (r.Months[1].Year, r.Months[1].Month, r.Months[1].NormDays, r.Months[1].PaidDays));
        Assert.False(r.Prorated);
    }

    [Fact]
    public void A_period_across_new_year_rolls_the_year()
    {
        var r = PayrollCalendar.Build(new(2026, 12, 15), new(2027, 1, 15), null, null, Weekday, []);

        Assert.Equal(new[] { (2026, 12), (2027, 1) }, r.Months.Select(m => (m.Year, m.Month)));
    }

    [Fact]
    public void A_month_with_no_working_day_falls_back_to_calendar_days_and_says_so()
    {
        // A flexible shift with no days ticked, say: no norm by the schedule. Calendar days, never «no divisor» —
        // which used to mean the whole salary for anybody, whenever they were hired.
        var r = PayrollCalendar.Build(Dec1, Dec31, new DateOnly(2026, 12, 30), null, _ => false, []);

        Assert.Equal(1, r.CalendarNormMonths);
        Assert.Equal(31, r.Months[0].NormDays);
        Assert.Equal(2, r.Months[0].PaidDays);   // the 30th and the 31st
    }

    [Fact]
    public void A_period_outside_the_employment_pays_nothing()
    {
        var hiredNextMonth = PayrollCalendar.Build(Dec1, Dec31, new DateOnly(2027, 1, 4), null, WeekdayNoHoliday, []);
        var leftLastMonth = PayrollCalendar.Build(Dec1, Dec31, null, new DateOnly(2026, 11, 30), WeekdayNoHoliday, []);

        Assert.Equal(0, hiredNextMonth.Months[0].PaidDays);
        Assert.Equal(0, leftLastMonth.Months[0].PaidDays);
        Assert.True(hiredNextMonth.Prorated);
    }

    [Fact]
    public void Nothing_entered_is_nothing_prorated()
    {
        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, []);

        Assert.False(r.Prorated);
        Assert.Equal(22, r.Months[0].PaidDays);
    }

    [Fact]
    public void Days_before_the_period_are_not_charged_only_counted_for_the_rounding()
    {
        // The caller hands over the month's rows from the 1st. The absence on the 2nd is not this line's to charge —
        // it is the running count each money figure is rounded on (PayrollMath), and only that.
        var days = new List<PayrollCalendar.Day> { Absent(new(2026, 12, 2)), Absent(new(2026, 12, 10)) };

        var m = PayrollCalendar.Build(new(2026, 12, 7), Dec31, null, null, WeekdayNoHoliday, days).Months[0];

        Assert.Equal(1, m.AbsentDays);
        Assert.Equal(1, m.ChargedBefore);
        Assert.Equal(4, m.PaidBefore);    // Tuesday 1 to Friday 4
        Assert.Equal(18, m.PaidDays);     // 7–30 December, the 31st a holiday
    }

    private static PayrollCalendar.Day DayOff(DateOnly d) => new(d, Absent: false, Unpaid: false, Worked: false, DayOff: true);

    [Fact]
    public void An_absence_on_a_day_off_is_charged_as_before_and_counted_apart()
    {
        // A «Qayıb yaz» on Saturday 12 December — the board offers it, and nothing refuses it. Not a norm day. Still
        // charged (the owner has not ruled otherwise); counted, so the line says so.
        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, [Absent(new(2026, 12, 12)), Absent(new(2026, 12, 15))]);

        Assert.Equal(2, r.Months[0].AbsentDays);
        Assert.Equal(1, r.AbsentOffNorm);
    }

    [Fact]
    public void A_recorded_day_off_on_what_the_schedule_now_calls_a_working_day_is_counted()
    {
        // Wednesday 16 was written as a day off — under a week the branch has since changed. Sunday 13 is a day off
        // either way and is not counted.
        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, [DayOff(new(2026, 12, 16)), DayOff(new(2026, 12, 13))]);

        Assert.Equal(1, r.DayOffOnNorm);
        Assert.Equal(22, r.Months[0].NormDays);   // the norm is today's schedule's; the line only says they disagree
    }

    [Fact]
    public void In_a_month_priced_on_calendar_days_a_day_off_is_not_a_disagreement()
    {
        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, _ => false, [DayOff(new(2026, 12, 16))]);

        Assert.Equal(1, r.CalendarNormMonths);
        Assert.Equal(0, r.DayOffOnNorm);
    }

    [Fact]
    public void Unpaid_leave_over_working_days_with_no_row_is_counted_and_not_charged()
    {
        // The rows stop on the 9th (the account was switched off); an unpaid leave on record runs 10–31 December.
        // 10–30 December holds fifteen weekdays (the 31st is the holiday). Nothing is charged for them — the money is
        // read from the day rows — but the line can say they are there.
        var rows = Span(Dec1, new(2026, 12, 9), d => Weekday(d) ? Worked(d) : DayOff(d));

        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, rows, d => d >= new DateOnly(2026, 12, 10));

        Assert.Equal(15, r.UnpaidWithoutDays);
        Assert.Equal(0, r.Months[0].UnpaidDays);
    }

    // ─── Round 2 (2026-12): today, the forecast, and days with no row. ──────────────────────────────────────────

    private static readonly DateOnly Dec8 = new(2026, 12, 8);

    [Fact]
    public void Only_days_up_to_today_are_paid_the_rest_are_forecast()
    {
        // Asked on Tuesday 8 December for the whole month: 1–4 and 7–8 have passed (six working days); sixteen are to
        // come. They are not paid — not yet — they are what the forecast assumes.
        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, [], today: Dec8);

        Assert.Equal(22, r.Months[0].NormDays);
        Assert.Equal(6, r.Months[0].PaidDays);
        Assert.True(r.Months[0].Forecast);
        Assert.Equal(16, r.Months[0].ForecastPaidDays);
        Assert.True(r.HasForecast);
        Assert.False(r.Prorated);   // employed throughout: nothing cut, only not yet happened
    }

    [Fact]
    public void A_period_that_ends_by_today_has_no_forecast()
    {
        var r = PayrollCalendar.Build(Dec1, Dec8, null, null, WeekdayNoHoliday, [], today: Dec8);

        Assert.Equal(6, r.Months[0].PaidDays);
        Assert.False(r.Months[0].Forecast);
        Assert.False(r.HasForecast);
    }

    [Fact]
    public void A_row_after_today_is_never_charged()
    {
        // Should one ever be there — midnight passing while the rows load — a day after today is the forecast's.
        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, [Absent(new(2026, 12, 9))], today: Dec8);

        Assert.Equal(0, r.Months[0].AbsentDays);
        Assert.Equal(16, r.Months[0].ForecastPaidDays);
    }

    [Fact]
    public void Unpaid_leave_still_to_come_is_forecast_as_unpaid_and_not_charged_today()
    {
        // An unpaid leave on record for Monday 14 to Sunday 20 December, asked on the 8th: five working days of it are
        // ahead. Nothing is charged yet; the forecast leaves them unpaid. No missing-row note for them either.
        bool Unpaid14To20(DateOnly d) => d >= new DateOnly(2026, 12, 14) && d <= new DateOnly(2026, 12, 20);
        var rows = Span(Dec1, Dec8, d => Weekday(d) ? Worked(d) : DayOff(d));

        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, rows, Unpaid14To20, today: Dec8);

        Assert.Equal(0, r.Months[0].UnpaidDays);
        Assert.Equal(5, r.Months[0].ForecastUnpaidDays);
        Assert.Equal(0, r.UnpaidWithoutDays);
        Assert.Equal(0, r.MissingDayRows);
    }

    [Fact]
    public void A_hire_date_ahead_still_marks_the_line_prorated()
    {
        // Hired on the 22nd, asked on the 8th: nothing paid yet, seven days forecast, and the line is a part of the month.
        var r = PayrollCalendar.Build(Dec1, Dec31, new DateOnly(2026, 12, 22), null, WeekdayNoHoliday, [], today: Dec8);

        Assert.Equal(0, r.Months[0].PaidDays);
        Assert.Equal(7, r.Months[0].ForecastPaidDays);
        Assert.True(r.Prorated);
    }

    [Fact]
    public void Working_days_that_passed_with_no_row_are_counted()
    {
        // Rows stop after Friday 4 December — the account was switched off, say. Monday 7 and Tuesday 8 are working days
        // that have passed with nothing on record: paid (the norm counts them), never charged, and said on the line.
        var rows = Span(Dec1, new(2026, 12, 4), Worked);

        var r = PayrollCalendar.Build(Dec1, Dec31, null, null, WeekdayNoHoliday, rows, today: Dec8);

        Assert.Equal(2, r.MissingDayRows);
        Assert.Equal(6, r.Months[0].PaidDays);
        Assert.Equal(0, r.Months[0].AbsentDays);
    }

    [Fact]
    public void A_day_with_no_row_while_the_account_was_being_set_up_is_not_counted()
    {
        // The nightly job writes nothing for an account still being set up, on purpose (the tabel prints «–»).
        var rows = Span(new(2026, 12, 7), Dec8, Worked);

        var r = PayrollCalendar.Build(Dec1, Dec8, null, null, WeekdayNoHoliday, rows, today: Dec8,
            onboardingOn: d => d < new DateOnly(2026, 12, 7));

        Assert.Equal(0, r.MissingDayRows);
    }

    [Fact]
    public void The_running_count_before_a_period_reaches_into_days_still_to_come_by_their_forecast()
    {
        // A period that starts after today: 21–31 December asked on the 8th. The count before it is the month's working
        // days 1–20 (fourteen: 1–4, 7–11, 14–18), and its charged days the unpaid leave on record ahead (14–18: five).
        bool Unpaid14To18(DateOnly d) => d >= new DateOnly(2026, 12, 14) && d <= new DateOnly(2026, 12, 18);

        var m = PayrollCalendar.Build(new(2026, 12, 21), Dec31, null, null, WeekdayNoHoliday, [], Unpaid14To18, today: Dec8).Months[0];

        Assert.Equal(14, m.PaidBefore);
        Assert.Equal(5, m.ChargedBefore);
        Assert.Equal(0, m.PaidDays);
        Assert.Equal(8, m.ForecastPaidDays);   // 21–25 and 28–30; the 31st is the holiday
    }

    [Fact]
    public void A_reversed_period_pays_and_charges_nothing()
    {
        var r = PayrollCalendar.Build(new(2026, 12, 10), new(2026, 12, 5), null, null, WeekdayNoHoliday, [Absent(new(2026, 12, 7))]);

        Assert.All(r.Months, m => Assert.Equal((0, 0), (m.PaidDays, m.AbsentDays)));
        Assert.False(r.Prorated);
    }
}
