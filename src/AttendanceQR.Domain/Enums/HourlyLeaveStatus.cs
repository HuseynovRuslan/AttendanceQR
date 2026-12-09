namespace AttendanceQR.Domain.Enums;

/// <summary>Where an hourly leave («saatlıq icazə») stands. Only <see cref="Approved"/> moves a day's figures.</summary>
public enum HourlyLeaveStatus
{
    /// <summary>Asked for by the employee, waiting for an authorised manager.</summary>
    Pending = 0,

    /// <summary>Granted — by a decision on a request, or entered directly by an authorised manager.</summary>
    Approved = 1,

    /// <summary>Refused, with the reason the decider gave.</summary>
    Rejected = 2,

    /// <summary>Withdrawn by the employee before anybody decided.</summary>
    Cancelled = 3,

    /// <summary>Granted, then taken back by an authorised manager (the row and its history stay).</summary>
    Revoked = 4,
}
