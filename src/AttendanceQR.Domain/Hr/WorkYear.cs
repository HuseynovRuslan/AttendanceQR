namespace AttendanceQR.Domain.Hr;

/// <summary>
/// A work year — «iş ili»: the n-th year counted from a start date, from its (n−1)-th anniversary to the day before the
/// n-th (<see cref="AnniversaryRule"/>). The year a person leaves in ends on their last day
/// (<see cref="EndsAtTermination"/>). Informational in HR Faza 1A: shown, never used to grant anything.
///
/// Counted from a start date, not from a person, so that when one person can have several stretches of employment
/// (docs/yeniden-ise-qebul-arxitektura.md) only where the start comes from changes.
/// </summary>
public sealed record WorkYear(int Number, DateOnly Start, DateOnly End, bool EndsAtTermination)
{
    /// <summary>
    /// The work year <paramref name="day"/> falls in — or, once the leaving day has passed, the last one. Null before the
    /// start, and when the leaving day is before the start (dates that cannot both be right).
    /// </summary>
    public static WorkYear? Containing(DateOnly start, DateOnly? termination, DateOnly day)
    {
        if (termination is { } t && t < start)
            return null;
        var at = termination is { } leave && leave < day ? leave : day;
        if (at < start)
            return null;
        var passed = 0;
        while (AnniversaryRule.Anniversary(start, passed + 1) <= at)
            passed++;
        var end = AnniversaryRule.Anniversary(start, passed + 1).AddDays(-1);
        var cut = termination is { } last && last < end;
        return new WorkYear(passed + 1, AnniversaryRule.Anniversary(start, passed), cut ? termination!.Value : end, cut);
    }
}
