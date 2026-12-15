using Microsoft.AspNetCore.Http;

namespace AttendanceQR.Api;

/// <summary>
/// What an API request that nobody could attribute to a company is answered with (the fail-closed tenant middleware in
/// Program.cs).
///
/// <list type="bullet">
/// <item><c>/api/super</c> — the operator console — names no company: it is attributed only through its token, so an
/// unattributable request there has a missing, expired or bad token. 401, so the console's ordinary «session over»
/// handling takes the operator back to its sign-in. It used to be the 400 below, which no client treats as «sign in
/// again»; harmless while operator tokens never expired, a dead end now that they last hours (SEC-005).</item>
/// <item>any other <c>/api</c> path that is not tenant-optional — 400 <c>TenantUnresolved</c>, as always: an
/// unattributable request must never fall through to some company's data.</item>
/// <item>everything else (a tenant-optional path, not the API) — let through.</item>
/// </list>
/// </summary>
public static class UnattributedRequest
{
    public static (int Status, string Error)? Answer(PathString path, bool tenantOptional)
    {
        if (path.StartsWithSegments("/api/super"))
            return (StatusCodes.Status401Unauthorized, "SessionExpired");
        if (path.StartsWithSegments("/api") && !tenantOptional)
            return (StatusCodes.Status400BadRequest, "TenantUnresolved");
        return null;
    }
}
