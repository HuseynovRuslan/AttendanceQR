using AttendanceQR.Domain.Entities;

namespace AttendanceQR.Api.Leaves;

/// <summary>Why a leave request was refused before anything was locked, read for the batch or written. The names are the
/// codes both desks have always answered with (<see cref="LeaveResponses.Refusal"/>), so renaming one changes the API.</summary>
public enum LeaveCreateError
{
    DateRangeInvalid,
    DateRangeTooLong,
    EmployeeNotFound,
    NoteTooLong,

    /// <summary>Not one of the leave types (HR Faza 0D, G3) — a number the enum does not name, such as 6, 99 or -1.</summary>
    LeaveTypeInvalid,
}

/// <summary>Why one person of a batch was passed over while the others were filed. The names are the codes on the
/// wire, as <see cref="LeaveCreateError"/>.</summary>
public enum LeaveSkipReason
{
    /// <summary>The admin desk: nobody of that id in this company.</summary>
    EmployeeNotFound,

    /// <summary>The manager desk: not somebody this manager may file for (another branch, an operator, unknown).</summary>
    EmployeeNotManaged,

    /// <summary>Already off on one of these days.</summary>
    Overlaps,
}

/// <summary>What <see cref="LeaveRecordOperations.RemoveAsync"/> did. Anything but <see cref="Removed"/> wrote nothing.</summary>
public enum LeaveRemoval
{
    Removed,

    /// <summary>Not there once its person's lock was held: another removal of it committed first (G2).</summary>
    Gone,

    /// <summary>Still there, but the desk may no longer act on its person — asked again under the lock
    /// (<see cref="ILeaveSubjects.StillAllowedAsync"/>).</summary>
    NotAllowed,
}

/// <summary>A leave written by this request.</summary>
public sealed record LeaveFiled(Guid Id, Guid EmployeeId, string FullName);

/// <summary>A person passed over. <paramref name="Conflict"/> is the leave they already hold, and is set only for
/// <see cref="LeaveSkipReason.Overlaps"/>.</summary>
public sealed record LeaveSkip(Guid EmployeeId, string FullName, LeaveSkipReason Reason, LeaveRecord? Conflict = null);

/// <summary>
/// What <see cref="LeaveRecordOperations.CreateAsync"/> did. With <see cref="Error"/> set nothing was written. Without it,
/// <see cref="Created"/> may still be empty (everybody skipped) — then nothing was written either, and which status that
/// earns is each desk's own rule.
/// </summary>
public sealed record LeaveCreateResult(LeaveCreateError? Error, IReadOnlyList<LeaveFiled> Created, IReadOnlyList<LeaveSkip> Skipped)
{
    public static LeaveCreateResult Refused(LeaveCreateError error) => new(error, [], []);
}
