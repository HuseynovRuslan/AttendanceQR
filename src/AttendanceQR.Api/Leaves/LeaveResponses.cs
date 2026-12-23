using AttendanceQR.Api.Contracts;

namespace AttendanceQR.Api.Leaves;

/// <summary>
/// The JSON both leave desks answer with, exactly as it was written inline in each of them — the screens read these
/// fields by name. Built from anonymous objects on purpose: a skipped person with no clash carries no conflict fields at
/// all (not <c>null</c> ones), and every row keeps its own shape when serialised.
/// </summary>
public static class LeaveResponses
{
    /// <summary>The body of a 400. A long note also says how long a note may be.</summary>
    public static object Refusal(LeaveCreateError error) => error == LeaveCreateError.NoteTooLong
        ? new { error = LeaveNote.TooLong, max = LeaveNote.MaxLength }
        : new { error = error.ToString() };

    /// <summary>The body of a 200 for a filed batch.</summary>
    public static object Batch(LeaveCreateResult result, LeaveRecordRequest request) => new
    {
        created = Created(result),
        skipped = Skipped(result),
        fromDate = request.FromDate,
        toDate = request.ToDate,
        type = request.Type.ToString(),
    };

    public static List<object> Created(LeaveCreateResult result) =>
        result.Created.Select(c => (object)new { id = c.Id, employeeId = c.EmployeeId, fullName = c.FullName }).ToList();

    public static List<object> Skipped(LeaveCreateResult result) => result.Skipped.Select(Skip).ToList();

    private static object Skip(LeaveSkip s) => s.Conflict is { } clash
        ? new
        {
            employeeId = s.EmployeeId,
            fullName = s.FullName,
            reason = s.Reason.ToString(),
            conflictType = clash.Type.ToString(),
            conflictFrom = clash.FromDate,
            conflictTo = clash.ToDate,
        }
        : new { employeeId = s.EmployeeId, fullName = s.FullName, reason = s.Reason.ToString() };
}
