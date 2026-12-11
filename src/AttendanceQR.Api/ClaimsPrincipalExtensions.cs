using System.Security.Claims;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Security;

namespace AttendanceQR.Api;

public static class ClaimsPrincipalExtensions
{
    /// <summary>
    /// The authenticated employee's id, from the JWT "sub" claim.
    ///
    /// Safe to call without a guard inside any [Authorize]d action, which is the only place it makes
    /// sense: the token cannot have been accepted unless "sub" already parsed as a Guid belonging to
    /// an existing, active employee — Program.cs's OnTokenValidated parses it, looks the account up
    /// and fails the token otherwise. Every call site used to re-check that by hand and return 401,
    /// which could not fire.
    ///
    /// Throws rather than returning null because there is no legitimate way to get here without a
    /// valid token. If this ever throws, the auth pipeline is broken — a 500 is the honest answer,
    /// not a 401 blamed on the caller.
    /// </summary>
    public static Guid EmployeeId(this ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("sub"), out var id)
            ? id
            : throw new InvalidOperationException(
                "No usable 'sub' claim. EmployeeId() is only valid inside an authenticated action — " +
                "an [AllowAnonymous] endpoint has no authenticated employee to name.");

    /// <summary>
    /// The authenticated employee's role, from the JWT "role" claim. Same contract as
    /// <see cref="EmployeeId"/>: JwtService writes this claim unconditionally on every token it
    /// issues, so inside an [Authorize]d action it is always present and always parses.
    ///
    /// This is the role as of ISSUANCE. It is trustworthy because changing an employee's role bumps
    /// their TokenVersion (AdminController.Update), which fails every token issued before the change
    /// — otherwise a demoted admin would keep an "Admin" claim forever, since these tokens do not
    /// expire.
    /// </summary>
    public static EmployeeRole Role(this ClaimsPrincipal user)
        => Enum.TryParse<EmployeeRole>(user.FindFirstValue("role"), out var role)
            ? role
            : throw new InvalidOperationException(
                "No usable 'role' claim. Role() is only valid inside an authenticated action.");

    /// <summary>
    /// True when this session is a support impersonation (JwtService.GenerateImpersonationToken adds the
    /// "imp" claim). Such a token's "sub" is the impersonated TENANT admin, not the operator — so it must
    /// never be treated as an operator session. If the impersonated admin happened to be an operator too,
    /// its "sub" would pass the allowlist and hand the impersonating session that operator's console
    /// powers. The operator console (SuperAdminController.IsSuperAdmin) refuses these tokens outright.
    /// </summary>
    public static bool IsImpersonating(this ClaimsPrincipal user)
        => user.HasClaim(c => c.Type == "imp");

    /// <summary>
    /// True when this session came from operator-login (<see cref="OperatorSession"/>, SEC-005) — the only token
    /// the operator console accepts. An ordinary sign-in of the same account, on a company subdomain or in the app,
    /// carries no such claim, and an impersonation token never does.
    /// </summary>
    public static bool IsOperatorSession(this ClaimsPrincipal user)
        => user.HasClaim(OperatorSession.ClaimType, OperatorSession.ClaimValue);
}
