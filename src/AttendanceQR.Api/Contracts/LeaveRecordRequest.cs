using System.Text.Json.Serialization;
using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Api.Contracts;

/// <summary>Create an approved leave/permission range for an employee. Both dates inclusive.</summary>
public record LeaveRecordRequest(
    Guid EmployeeId,
    DateOnly FromDate,
    DateOnly ToDate,
    // One type, not a comma list of them (SingleLeaveTypeConverter), and never left out (G3c: a body without "type" was
    // read as 0, Vacation, and filed as one — no screen sends such a body). Serializer attributes, not validation ones:
    // MVC validates nothing here, so this is not the record-attribute trap described on LeaveNote below.
    [property: JsonRequired, JsonConverter(typeof(SingleLeaveTypeConverter))] LeaveType Type,
    string? Note,
    /// <summary>
    /// Several people on the same dates and the same type — the shape the work actually has. Two
    /// thirds of every leave ever filed is a one-or-two-day "İstirahət", and a rest day is something
    /// a crew takes together: filing it was one record per person, the same four fields retyped down
    /// a list. When present this wins; <see cref="EmployeeId"/> stays for a single row.
    /// </summary>
    IReadOnlyList<Guid>? EmployeeIds = null)
{
    /// <summary>Everyone this request is for, however it was addressed.</summary>
    public IReadOnlyList<Guid> Subjects =>
        EmployeeIds is { Count: > 0 } many ? many.Distinct().ToList() : [EmployeeId];
}

/// <summary>
/// The leave note's limit. LeaveRecords.Note is varchar(500), and the in-memory test store never enforces it — so
/// a longer note passed every test and failed only on Postgres, with a 500 that took the whole batch down. Checked
/// by hand in both create endpoints rather than with an attribute on the record (an attribute on a positional record
/// is the trap that once failed every scan).
/// </summary>
public static class LeaveNote
{
    public const int MaxLength = 500;
    public const string TooLong = "NoteTooLong";
}
