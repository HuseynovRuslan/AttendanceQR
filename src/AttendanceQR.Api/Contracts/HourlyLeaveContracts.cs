namespace AttendanceQR.Api.Contracts;

// Hourly leave («saatlıq icazə»). Plain records with no validation attributes on purpose — a [property: Range] on a
// record 500s every request; the controllers check by hand (HourlyLeaveRules).

/// <summary>An employee asks for hours off on one working day. <c>From</c>/<c>To</c> are "HH:mm" local; an end at or
/// before the start crosses midnight. <c>ClientRequestId</c> makes a retried submit one request.</summary>
public record HourlyLeaveRequestBody(
    DateOnly Date,
    string? From = null,
    string? To = null,
    string? Reason = null,
    Guid? ClientRequestId = null);

/// <summary>An authorised manager enters an hourly leave directly — granted at once.</summary>
public record HourlyLeaveDeskBody(
    Guid EmployeeId,
    DateOnly Date,
    string? From = null,
    string? To = null,
    string? Reason = null,
    bool IsPaid = true);

/// <summary>A decision on a request. <c>IsPaid</c> (approve only) sets paid/unpaid — omitted keeps what it was (paid
/// by default). <c>Note</c> is required to reject or revoke.</summary>
public record HourlyLeaveDecisionBody(bool? IsPaid = null, string? Note = null);
