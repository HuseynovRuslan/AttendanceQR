namespace AttendanceQR.Domain.Hr;

/// <summary>
/// A stretch of time in whole calendar years, months and days — «5 il 9 ay 15 gün» — counted the way a calendar reads:
/// a month runs from one day of a month to the same day of the next (to the last day, when the next month is shorter).
/// Never «a month is thirty days»: that is a rule some legal counts use, and choosing it is not arithmetic's call (the
/// owner, 29.12.2026). Informational — what the HR card shows; nothing is granted by it.
/// </summary>
public readonly record struct CalendarSpan(int Years, int Months, int Days)
{
    /// <summary>
    /// The time from <paramref name="first"/> to <paramref name="last"/>, both days included: somebody hired today has
    /// worked one day. Null when <paramref name="last"/> comes before <paramref name="first"/>.
    /// </summary>
    public static CalendarSpan? Between(DateOnly first, DateOnly last)
    {
        if (last < first)
            return null;
        var end = last.AddDays(1); // the first day NOT counted
        var years = 0;
        while (AnniversaryRule.Anniversary(first, years + 1) <= end)
            years++;
        var months = 0;
        while (months < 11 && MonthMark(first, years, months + 1) <= end)
            months++;
        return new CalendarSpan(years, months, end.DayNumber - MonthMark(first, years, months).DayNumber);
    }

    /// <summary>Where the stretch stands after whole years and whole months: the anniversary itself, then the same day of
    /// each later month, always counted from the first day — 31 January, 29 February, 31 March — so a short month never
    /// drags the days that follow it.</summary>
    private static DateOnly MonthMark(DateOnly first, int years, int months) =>
        months == 0 ? AnniversaryRule.Anniversary(first, years) : first.AddMonths(years * 12 + months);
}
