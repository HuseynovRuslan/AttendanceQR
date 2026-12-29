using AttendanceQR.Domain.Hr;
using Xunit;

namespace AttendanceQR.Application.Tests.Hr;

/// <summary>
/// The HR card's calendar (HR Faza 1A): the time at the company, the work year, and the one rule for 29 February. Pure
/// date arithmetic, so every edge is pinned here — month ends, leap years, the leaving day, the day before the start.
/// </summary>
public class EmploymentTimelineTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    // ---- the time between two days, both counted ------------------------------------------------------------------

    [Fact]
    public void A_person_hired_today_has_worked_one_day()
        => Assert.Equal(new CalendarSpan(0, 0, 1), CalendarSpan.Between(D(2026, 12, 29), D(2026, 12, 29)));

    [Fact]
    public void The_cards_example_reads_five_years_nine_months_fifteen_days()
        => Assert.Equal(new CalendarSpan(5, 9, 15), CalendarSpan.Between(D(2021, 3, 15), D(2026, 12, 29)));

    [Theory]
    // The day before the anniversary closes a whole year; the anniversary itself starts the next one's first day.
    [InlineData(2021, 3, 15, 2022, 3, 14, 1, 0, 0)]
    [InlineData(2021, 3, 15, 2022, 3, 15, 1, 0, 1)]
    // Whole months by the day of the month, not by thirty days: 1 February to 28 February is one month.
    [InlineData(2026, 2, 1, 2026, 2, 28, 0, 1, 0)]
    [InlineData(2026, 1, 1, 2026, 1, 30, 0, 0, 30)]
    [InlineData(2026, 1, 1, 2026, 1, 31, 0, 1, 0)]
    // A month that ends short: 31 January is a month on to 28 February — and two months on to 31 March, not the 28th.
    [InlineData(2025, 1, 31, 2025, 2, 27, 0, 1, 0)]
    [InlineData(2025, 1, 31, 2025, 3, 30, 0, 2, 0)]
    [InlineData(2025, 1, 31, 2025, 3, 29, 0, 1, 30)]
    // A leap year's February is a month like any other.
    [InlineData(2024, 1, 31, 2024, 2, 28, 0, 1, 0)]
    [InlineData(2024, 2, 1, 2024, 2, 29, 0, 1, 0)]
    // Across the turn of a year.
    [InlineData(2025, 12, 20, 2026, 1, 9, 0, 0, 21)]
    public void Years_months_and_days_follow_the_calendar(
        int y1, int m1, int d1, int y2, int m2, int d2, int years, int months, int days)
        => Assert.Equal(new CalendarSpan(years, months, days), CalendarSpan.Between(D(y1, m1, d1), D(y2, m2, d2)));

    [Fact]
    public void A_last_day_before_the_first_is_no_span()
        => Assert.Null(CalendarSpan.Between(D(2026, 1, 2), D(2026, 1, 1)));

    // ---- 29 February: one rule, one place ---------------------------------------------------------------------------

    [Theory]
    [InlineData(1, 2025, 2, 28)]
    [InlineData(2, 2026, 2, 28)]
    [InlineData(4, 2028, 2, 29)]
    [InlineData(5, 2029, 2, 28)]
    public void The_anniversary_of_29_February_is_the_28th_in_a_year_without_one(int years, int y, int m, int d)
        => Assert.Equal(D(y, m, d), AnniversaryRule.Anniversary(D(2024, 2, 29), years));

    [Fact]
    public void Any_other_day_keeps_its_date()
        => Assert.Equal(D(2027, 3, 15), AnniversaryRule.Anniversary(D(2021, 3, 15), 6));

    [Fact]
    public void A_29_February_hire_has_a_whole_year_on_the_27th_and_the_second_starts_on_the_28th()
    {
        Assert.Equal(new CalendarSpan(1, 0, 0), CalendarSpan.Between(D(2024, 2, 29), D(2025, 2, 27)));
        Assert.Equal(new CalendarSpan(0, 11, 29), CalendarSpan.Between(D(2024, 2, 29), D(2025, 2, 26)));
        Assert.Equal(new CalendarSpan(1, 0, 1), CalendarSpan.Between(D(2024, 2, 29), D(2025, 2, 28)));

        var second = WorkYear.Containing(D(2024, 2, 29), null, D(2025, 2, 28))!;
        Assert.Equal((2, D(2025, 2, 28), D(2026, 2, 27)), (second.Number, second.Start, second.End));
        var first = WorkYear.Containing(D(2024, 2, 29), null, D(2025, 2, 27))!;
        Assert.Equal((1, D(2024, 2, 29), D(2025, 2, 27)), (first.Number, first.Start, first.End));
        // In the next leap year the anniversary is the 29th again.
        var fifth = WorkYear.Containing(D(2024, 2, 29), null, D(2028, 2, 29))!;
        Assert.Equal((5, D(2028, 2, 29), D(2029, 2, 27)), (fifth.Number, fifth.Start, fifth.End));
    }

    // ---- the work year ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_work_year_runs_from_an_anniversary_to_the_day_before_the_next()
    {
        var year = WorkYear.Containing(D(2021, 3, 15), null, D(2026, 12, 29))!;
        Assert.Equal(new WorkYear(6, D(2026, 3, 15), D(2027, 3, 14), false), year);
    }

    [Fact]
    public void The_anniversary_starts_the_next_work_year_and_the_day_before_ends_the_last()
    {
        Assert.Equal(6, WorkYear.Containing(D(2021, 3, 15), null, D(2026, 3, 15))!.Number);
        var fifth = WorkYear.Containing(D(2021, 3, 15), null, D(2026, 3, 14))!;
        Assert.Equal((5, D(2025, 3, 15), D(2026, 3, 14)), (fifth.Number, fifth.Start, fifth.End));
        Assert.Equal(1, WorkYear.Containing(D(2021, 3, 15), null, D(2021, 3, 15))!.Number);
    }

    [Fact]
    public void The_year_a_person_leaves_in_ends_on_their_last_day()
    {
        var left = WorkYear.Containing(D(2021, 3, 15), D(2026, 10, 10), D(2026, 12, 29))!;
        Assert.Equal(new WorkYear(6, D(2026, 3, 15), D(2026, 10, 10), true), left);

        // A leaving date still ahead, inside this work year: it will end there.
        var leaving = WorkYear.Containing(D(2021, 3, 15), D(2027, 1, 31), D(2026, 12, 29))!;
        Assert.Equal(new WorkYear(6, D(2026, 3, 15), D(2027, 1, 31), true), leaving);

        // Leaving on the year's own last day is not a cut year.
        var whole = WorkYear.Containing(D(2021, 3, 15), D(2027, 3, 14), D(2026, 12, 29))!;
        Assert.Equal(new WorkYear(6, D(2026, 3, 15), D(2027, 3, 14), false), whole);
    }

    [Fact]
    public void No_work_year_before_the_start_or_from_dates_that_cannot_both_be_right()
    {
        Assert.Null(WorkYear.Containing(D(2027, 1, 5), null, D(2026, 12, 29)));
        Assert.Null(WorkYear.Containing(D(2021, 3, 15), D(2021, 3, 14), D(2026, 12, 29)));
    }

    // ---- where a person stands ----------------------------------------------------------------------------------------

    [Fact]
    public void Without_a_hire_date_nothing_is_computed_even_with_a_leaving_date()
    {
        Assert.Equal(new EmploymentTimeline(EmploymentState.NoHireDate, null, null),
            EmploymentTimeline.For(null, null, D(2026, 12, 29)));
        Assert.Equal(new EmploymentTimeline(EmploymentState.NoHireDate, null, null),
            EmploymentTimeline.For(null, D(2026, 1, 1), D(2026, 12, 29)));
    }

    [Fact]
    public void A_hire_date_still_ahead_is_not_started()
        => Assert.Equal(new EmploymentTimeline(EmploymentState.NotStarted, null, null),
            EmploymentTimeline.For(D(2027, 1, 5), null, D(2026, 12, 29)));

    [Fact]
    public void A_leaving_date_before_the_hire_date_computes_nothing()
        => Assert.Equal(new EmploymentTimeline(EmploymentState.DatesInconsistent, null, null),
            EmploymentTimeline.For(D(2021, 3, 15), D(2020, 1, 1), D(2026, 12, 29)));

    [Fact]
    public void The_time_at_the_company_stops_on_the_leaving_day()
    {
        var t = EmploymentTimeline.For(D(2020, 1, 1), D(2025, 6, 30), D(2026, 12, 29));
        Assert.Equal(EmploymentState.Left, t.State);
        Assert.Equal(new CalendarSpan(5, 6, 0), t.TimeAtCompany);
        Assert.Equal(new WorkYear(6, D(2025, 1, 1), D(2025, 6, 30), true), t.WorkYear);
    }

    [Fact]
    public void The_leaving_day_itself_is_still_a_working_day()
    {
        var t = EmploymentTimeline.For(D(2020, 1, 1), D(2026, 12, 29), D(2026, 12, 29));
        Assert.Equal(EmploymentState.Working, t.State);
        Assert.Equal(new CalendarSpan(6, 11, 29), t.TimeAtCompany);
    }

    [Fact]
    public void A_leaving_date_still_ahead_counts_only_to_today()
    {
        var t = EmploymentTimeline.For(D(2026, 1, 1), D(2027, 6, 30), D(2026, 12, 29));
        Assert.Equal(EmploymentState.Working, t.State);
        Assert.Equal(new CalendarSpan(0, 11, 29), t.TimeAtCompany);
    }
}
