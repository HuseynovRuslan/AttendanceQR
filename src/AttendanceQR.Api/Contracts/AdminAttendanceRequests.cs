namespace AttendanceQR.Api.Contracts;

/// <summary>Admin correction of an existing record. Either time may be omitted to leave it as-is.</summary>
/// <param name="Reason">Why — required (CorrectionReason); kept in the audit line.</param>
public record AdminAttendanceUpdateRequest(DateTime? CheckInAtUtc, DateTime? CheckOutAtUtc, string? Reason = null);

/// <summary>Admin-created record for a day the employee never scanned at all (e.g. a forgotten
/// device, a manual override). CheckInAtUtc is required — a "record" with no check-in isn't
/// meaningful; CheckOutAtUtc is optional (creates an Incomplete record, editable later).</summary>
/// <param name="Reason">Why — required (CorrectionReason); kept in the audit line.</param>
public record AdminAttendanceCreateRequest(
    Guid EmployeeId, DateOnly Date, DateTime CheckInAtUtc, DateTime? CheckOutAtUtc, string? Reason = null);

/// <summary>The body of the corrections that carry nothing else: undoing a check-out, deleting a day.</summary>
/// <param name="Reason">Why — required (CorrectionReason); kept in the audit line.</param>
public record AttendanceCorrectionRequest(string? Reason = null);

/// <summary>
/// «Yoxlanıldı» on a doubtful offline record (SEC-003). <paramref name="CheckInFlags"/> / <paramref name="CheckOutFlags"/>
/// are the reasons the admin was SHOWN for each side (OfflineScanFlags names). When given and the record says something
/// else now — a doubtful check-out synced onto it after the list was loaded — the check is refused («Changed») rather than
/// covering a scan nobody looked at. Null (an older screen) skips the comparison.
/// </summary>
public record OfflineReviewRequest(
    string? Reason = null, IReadOnlyList<string>? CheckInFlags = null, IReadOnlyList<string>? CheckOutFlags = null);

/// <summary>
/// A person's decision on what a scan set aside (AttendanceReview, 08.12.2026). <paramref name="Outcome"/>:
/// <c>CheckOut</c> with <paramref name="CheckOutAtUtc"/> — the stretch's real end, held to the hand-typed limits — or
/// <c>Dismiss</c>: it was nothing (a repeat scan; a scan that was not this stretch's end).
/// </summary>
/// <param name="Reason">Why — required (CorrectionReason); kept in the audit line.</param>
public record ReviewDecisionRequest(string? Outcome, DateTime? CheckOutAtUtc = null, string? Reason = null)
{
    public const string CheckOut = "CheckOut";
    public const string Dismiss = "Dismiss";
}

/// <summary>
/// A person's decision on a scan the scan path kept (KeptScan, 08.12.2026 round 2). <paramref name="Outcome"/>:
/// <c>Dismiss</c> — it was nothing; <c>CheckIn</c> / <c>CheckOut</c> — its time becomes the arrival / the exit of the
/// stretch it was kept beside; <c>NewStretch</c> — a stretch written from it: arrival at its time, the exit
/// <paramref name="CheckOutAtUtc"/> when given (else left open for the person's next scan); <c>CheckInAndOut</c> — it was
/// the arrival of the OPEN stretch it was kept before, and that stretch's recorded arrival was in fact its exit (a queued
/// arrival the live exit overtook). Every time is held to what typing it in the edit is held to (ManualTimeGuard).
/// </summary>
/// <param name="Reason">Why — required (CorrectionReason); kept in the audit line and on the kept row.</param>
public record KeptScanDecisionRequest(string? Outcome, DateTime? CheckOutAtUtc = null, string? Reason = null)
{
    public const string Dismiss = "Dismiss";
    public const string CheckIn = "CheckIn";
    public const string CheckOut = "CheckOut";
    public const string NewStretch = "NewStretch";
    public const string CheckInAndOut = "CheckInAndOut";
}

/// <summary>The answer to a self-correction that waits for approval — and why, as for every correction.</summary>
public record SelfCorrectionDecisionRequest(bool Approve, string? Reason = null);

/// <summary>Whether a self-correction waits for a second approval in this company.</summary>
public record SelfCorrectionSettingRequest(bool NeedsApproval);

/// <summary>
/// «Saxta giriş» — void one scan whose selfie is not the person it claims to be.
///
/// Every field is a separate decision, and none is implied by another:
///   • <paramref name="RevokeDevice"/> — on a shared brigade phone this locks out everyone who rides
///     on that handset, not just the one person, so it is never done automatically.
///   • <paramref name="NotifyEmployee"/> — the message is an accusation. Sending it is the admin's
///     call, not a side effect of correcting a day.
/// </summary>
/// <param name="Reason">In the admin's own words. Falls back to the face-mismatch wording.</param>
public record VoidFraudRequest(string? Reason = null, bool RevokeDevice = false, bool NotifyEmployee = true);

/// <summary>
/// The photo warning's text, when the admin writes their own rather than sending the template.
/// </summary>
/// <param name="Message">Free text, capped at 500 characters. Null or blank → the neutral template
/// («şəkil yoxlamadan keçmədi, növbəti dəfə papağı çıxarın»). Whatever is written here reaches the
/// employee's phone and their in-app inbox verbatim, and is copied into the audit line with the
/// sender's id beside it.</param>
public record PhotoWarningRequest(string? Message = null);
