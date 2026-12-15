namespace AttendanceQR.Infrastructure.Security;

/// <summary>
/// The mark of an operator-console session (audit 06.12.2026, SEC-005).
///
/// The console (/api/super) used to accept ANY token whose "sub" was on the operator allowlist: the one
/// from operator-login, but equally the one the same person got from an ordinary sign-in on their company's
/// subdomain or in the app — those tokens live about a hundred years and are kept by the account switcher on
/// every device the person ever signed in on. Only <c>operator-login</c> mints a token carrying this claim, and
/// it lives <see cref="JwtOptions.OperatorExpiryMinutes"/> rather than a century. The console requires it;
/// an ordinary token of the very same account no longer opens it.
///
/// The claim cannot be added by hand: the token is signed. An impersonation token is built from the ordinary
/// claims and never carries it either.
/// </summary>
public static class OperatorSession
{
    public const string ClaimType = "op";
    public const string ClaimValue = "1";
}
