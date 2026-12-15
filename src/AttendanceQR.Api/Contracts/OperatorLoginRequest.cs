namespace AttendanceQR.Api.Contracts;

/// <summary>
/// The operator console's sign-in (POST /api/auth/operator-login). <see cref="BypassCode"/> is the break-glass «keçid
/// kodu» of B1.1 — honoured only while OperatorUnlock:Enabled is on and only when the account is locked; otherwise it is
/// not looked at. The app and company sign-ins take <see cref="LoginRequest"/>, which has no such field.
/// </summary>
public record OperatorLoginRequest(
    string Email,
    string Password,
    string? BypassCode = null);
