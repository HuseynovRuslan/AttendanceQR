using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Infrastructure.Services;

public sealed record AttendanceRecordDto(
    Guid RecordId,
    DateOnly AttendanceDate,
    Guid LocationId,
    DateTime? CheckInAtUtc,
    DateTime? CheckOutAtUtc,
    string Status,
    int? FaceMatchScore,
    string FaceMatchStatus,
    // Name of the admin/manager who created or changed this record by hand (null for a real scan), so
    // both the employee's own history and an admin can see a manually-entered day is attributable.
    string? ManualByName = null,
    // True when the check-out came from this employee's own field check-out (they went home from the
    // site) rather than a poster scan. Not the same thing as ManualByName — see
    // AttendanceRecord.ClosedByFieldVisitId for why the two are kept apart.
    bool ClosedByFieldVisit = false,
    /// <summary>
    /// This day has no poster scan at all — the times come from a «səyyar» field visit.
    ///
    /// It exists because the day was INVISIBLE to the person who worked it. This list reads
    /// AttendanceRecords, a field day writes only a FieldVisit, and so a driver who checked in at a
    /// site with no poster, worked nine hours and checked out saw his own history skip the date
    /// entirely — while the payroll counted every minute of it. He assumed he had not been recorded
    /// and came to ask. The label is what tells him which kind of day it was.
    /// </summary>
    bool IsFieldDay = false,
    /// <summary>The person corrected this day themselves — allowed only where nobody else could
    /// (AttendanceSelfCorrection); «öz düzəlişi» on the row.</summary>
    bool SelfCorrected = false,
    /// <summary>
    /// The day is finished as it stands, but a scan now would open another stretch of it — the server's
    /// own answer, filled in only by <c>/me/today</c>.
    ///
    /// Without it the phone decided on its own that a closed day is a finished day, and hid the button.
    /// A driver sent out at 08:00 whose poster check-in the field visit closed came back to the centre at
    /// 12:00 and found no «Giriş et» at all: the server was ready to reopen his day
    /// (ReopenedAfterFieldVisit), but in a month not one person reached it, because the screen had
    /// already told them they were done. The phone must not second-guess the rule — it asks.
    /// </summary>
    bool MayScanAgain = false,
    /// <summary>
    /// Not today's row: LAST NIGHT's stretch, still open, which a scan right now would close (or, for an «Elastik»
    /// session of 12–16 hours, ask about). Filled in only by <c>/me/today</c>, and only when today has no row of its own.
    ///
    /// Without it a night worker's morning exit looked like a first arrival to the scan screen — it read today's row,
    /// found none, and asked for the arrival selfie (48 morning check-outs went through the selfie on 05.12.2026 alone)
    /// — while the server, rightly, closed last night's shift with that very scan. Faza 1.1, finding N2.
    /// </summary>
    bool CarriedOver = false,
    /// <summary>
    /// «Çıxış selfisi» — the exit face check on this day's check-out: the verdict (null where the check did not apply),
    /// its score, and why there is no selfie when there is none (ExitPhotoMissing). A missing selfie comes as NotChecked
    /// with its reason — never as a verdict. HasCheckOutPhoto: the selfie is in storage — the board's flag, so a
    /// profile offers the photograph of a stored selfie that waits for its check (or is never checked: no face service)
    /// and not of one still in the upload queue.
    /// </summary>
    string? CheckOutFaceMatchStatus = null,
    int? CheckOutFaceMatchScore = null,
    string? CheckOutPhotoMissing = null,
    bool HasCheckOutPhoto = false);

/// <summary>Outcome of a resource-level access check for another employee's records.</summary>
public enum AttendanceAccess
{
    Allowed,
    Forbidden
}

/// <summary>
/// Read side of attendance. Enforces <b>resource-level</b> authorization: the caller's role alone
/// does not decide access — who they are relative to the requested employee does.
/// </summary>
public interface IAttendanceQueryService
{
    /// <summary>The caller's own records — no cross-employee access is possible.</summary>
    Task<IReadOnlyList<AttendanceRecordDto>> GetOwnRecordsAsync(Guid employeeId, CancellationToken ct = default);

    /// <summary>The caller's record for a single day (today), or null. The Scan page only needs today's
    /// status to start, so it queries this one row instead of pulling the whole history.</summary>
    Task<AttendanceRecordDto?> GetTodayAsync(Guid employeeId, DateOnly date, CancellationToken ct = default);

    /// <summary>
    /// Records for <paramref name="targetEmployeeId"/>, gated by who the requester is:
    /// Admin → anyone; Manager → only Employees in their own location; Employee → only themselves.
    /// </summary>
    Task<(AttendanceAccess Access, IReadOnlyList<AttendanceRecordDto> Records)> GetForEmployeeAsync(
        Guid targetEmployeeId, Guid requesterId, EmployeeRole requesterRole, CancellationToken ct = default);
}
