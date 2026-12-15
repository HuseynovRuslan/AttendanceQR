namespace AttendanceQR.Api.Contracts;

/// <summary>Clearing one person's reference photo. <see cref="Reason"/> is required: it goes into the audit row
/// (ReferencePhotoAudit), 300 characters at most.</summary>
public record ReferenceResetRequest(string? Reason);

/// <summary>Clearing everyone's reference photo at once. <see cref="ExpectedCount"/> is the number of people the admin was
/// shown and confirmed (GET /api/admin/employees/reference-photos/summary); when it no longer matches, nothing is cleared
/// and the answer is 409 with the current number, to be confirmed again.</summary>
public record ReferenceResetAllRequest(string? Reason, int? ExpectedCount);
