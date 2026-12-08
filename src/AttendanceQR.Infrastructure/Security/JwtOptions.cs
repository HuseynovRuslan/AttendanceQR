namespace AttendanceQR.Infrastructure.Security;

public class JwtOptions
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    /// <summary>HMAC-SHA256 signing key; must be at least 256 bits (32 bytes).</summary>
    public string SigningKey { get; set; } = string.Empty;

    // Effectively never expires (~100 years) — log in once, stay in, by explicit request. A JWT
    // needs *some* exp claim to stay a well-formed, standard token, so this is a very-far-future
    // date rather than omitting expiry. There is no revocation/refresh mechanism, so a leaked
    // token stays valid indefinitely; that trade-off is accepted here.
    public int ExpiryMinutes { get; set; } = 52_560_000;

    /// <summary>
    /// How long an operator-console session lasts (<see cref="OperatorSession"/>, SEC-005): 12 hours unless set
    /// (<c>Jwt__OperatorExpiryMinutes</c>). The console opens every company, so its key must not live as long as
    /// an employee's; the audit proposed 8–12 hours, and the exact figure is the owner's choice. When it runs out
    /// the console signs the operator out and asks for the PIN again — that is the whole cost.
    /// </summary>
    public int OperatorExpiryMinutes { get; set; } = 720;
}
