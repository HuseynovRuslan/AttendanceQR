namespace AttendanceQR.Domain.Hr;

/// <summary>
/// On which day the n-th anniversary of a date falls — the one place the 29 February rule lives (the owner's decision 7,
/// 29.12.2026): in a year without a 29 February, the anniversary of one is the 28th. Every whole year HR counts — the
/// years of the time at the company (<see cref="CalendarSpan"/>), the bounds of a work year (<see cref="WorkYear"/>) — is
/// counted through here, so changing the rule (to 1 March, say) changes all of them together and nothing else.
///
/// Informational: nothing anybody is paid or granted is decided by it.
/// </summary>
public static class AnniversaryRule
{
    public static DateOnly Anniversary(DateOnly date, int years)
    {
        var year = date.Year + years;
        return date is { Month: 2, Day: 29 } && !DateTime.IsLeapYear(year)
            ? new DateOnly(year, 2, 28)
            : new DateOnly(year, date.Month, date.Day);
    }
}
