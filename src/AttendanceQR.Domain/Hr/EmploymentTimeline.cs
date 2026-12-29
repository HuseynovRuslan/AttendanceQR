namespace AttendanceQR.Domain.Hr;

/// <summary>Where a person stands, as far as their hire and leaving dates say.</summary>
public enum EmploymentState
{
    /// <summary>No hire date. Nothing is computed — a date is never made up from the account's activation, the first
    /// scan or anything else.</summary>
    NoHireDate,

    /// <summary>The hire date is still ahead.</summary>
    NotStarted,

    /// <summary>Hired and not left. A leaving date still ahead is not leaving yet; neither is an account switched off.</summary>
    Working,

    /// <summary>The leaving date has passed: the time at the company stopped on it.</summary>
    Left,

    /// <summary>A leaving date before the hire date. Both cannot be right, so nothing is computed from either.</summary>
    DatesInconsistent,
}

/// <summary>
/// A person's time at the company as the HR card shows it (HR Faza 1A), from <see cref="Entities.Employee.HireDate"/> and
/// <see cref="Entities.Employee.TerminationDate"/> alone, on a given day of the company's calendar.
///
/// Calendar time, informational: it is NOT the service a leave entitlement is counted from — what counts towards that,
/// and how, is a legal rule that comes with the leave rules (the owner, 29.12.2026). An account switched off is not a
/// person who left (it is also a lock, a mistake, a long leave): only the leaving date ends the time.
/// </summary>
public sealed record EmploymentTimeline(EmploymentState State, CalendarSpan? TimeAtCompany, WorkYear? WorkYear)
{
    public static EmploymentTimeline For(DateOnly? hire, DateOnly? termination, DateOnly today)
    {
        if (hire is not { } start)
            return new EmploymentTimeline(EmploymentState.NoHireDate, null, null);
        if (termination is { } t && t < start)
            return new EmploymentTimeline(EmploymentState.DatesInconsistent, null, null);
        if (today < start)
            return new EmploymentTimeline(EmploymentState.NotStarted, null, null);

        // The leaving day is still a working day; the day after it is not.
        var left = termination is { } leave && leave < today;
        return new EmploymentTimeline(
            left ? EmploymentState.Left : EmploymentState.Working,
            CalendarSpan.Between(start, left ? termination!.Value : today),
            WorkYear.Containing(start, termination, today));
    }
}
