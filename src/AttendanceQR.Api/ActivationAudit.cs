using System.Security.Claims;
using System.Text.Json;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api;

/// <summary>
/// The audit row for an account switched off or back on (<see cref="Employee.IsActive"/>).
///
/// Until 04.12.2026 nothing recorded it. The edit form flipped the flag in place and bumped the token version: the
/// person was signed out everywhere and could not sign back in, and nobody could say who had done it, or when. Three
/// accounts at one branch were switched off within two minutes one evening — one of them a person still at work the
/// next day — and the only trace left was the row's own transaction id.
///
/// One row per switch, against the person whose account it is (<see cref="AuditLog.EmployeeId"/>), in their company
/// (<see cref="AuditLog.TenantId"/>), at <see cref="AuditLog.CreatedAtUtc"/>. Reason is JSON in the shape of
/// <see cref="RoleChangeAudit"/>: which way, who did it (and the operator behind a support session), and the endpoint
/// and screen it came through. Never a PIN, phone or e-mail.
///
/// <para><b>Same transaction.</b> <see cref="AddIfChanged"/> only adds the row to the caller's context; the caller's
/// own SaveChanges writes it with the change, so there is never a switch without its row, nor a row for a switch
/// that failed.</para>
/// </summary>
public static class ActivationAudit
{
    /// <summary>Where an account can be switched off or on. The route, and where a person presses it.</summary>
    public static class Via
    {
        public const string AdminEmployeeEdit = RoleChangeAudit.Via.AdminEmployeeEdit;
        public const string ManagerEmployeeEdit =
            "PUT /api/manager/employees/{id} · Menecer › İşçilər › İşçini redaktə et";
        public const string OperatorReactivate =
            "POST /api/super/users/{id}/reactivate · Operator konsolu › İstifadəçini aktiv et";
    }

    public static class Actions
    {
        public const string Deactivated = "deactivated";
        public const string Reactivated = "reactivated";
    }

    public sealed record Entry(int V, string Action, Guid Tenant, Guid Target, Guid? By, Guid? Operator, string Via);

    /// <summary>The last switch of an account, as its card shows it: which way, when, by whom. <see cref="ByName"/> is
    /// a name in the account's own company, or null; <see cref="BySupport"/> says the platform's support did it — from
    /// the operator console, or inside a support session on the company's admin account.</summary>
    public sealed record LastChange(bool Deactivated, DateTime AtUtc, string? ByName, bool BySupport);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// Adds — does not save — the row for a switch from <paramref name="wasActive"/> to <paramref name="isActive"/>,
    /// when it is one; otherwise nothing. The caller's SaveChanges commits it with the change.
    /// </summary>
    public static AuditLog? AddIfChanged(
        AppDbContext db, ClaimsPrincipal user, string? ip, Guid tenantId, Guid targetId, bool wasActive, bool isActive,
        string via)
    {
        if (wasActive == isActive)
            return null;
        var entry = new Entry(1, isActive ? Actions.Reactivated : Actions.Deactivated, tenantId, targetId,
            ActorOf(user), OperatorBehind(user), via);
        var row = new AuditLog
        {
            TenantId = tenantId,
            EmployeeId = targetId,
            EventType = AuditEventType.EmployeeActivationChanged,
            Reason = Serialize(entry, RoleChangeAudit.MaxReasonLength(db)),
            IpAddress = ip,
        };
        db.AuditLogs.Add(row);
        return row;
    }

    /// <summary>The row as JSON. A row that does not fit the column fails the whole save it rides in — the switch with
    /// it — so past the limit the screen half of «via» goes and the route stays (a few hundred characters at most).</summary>
    public static string Serialize(Entry entry, int max)
    {
        var full = JsonSerializer.Serialize(entry, Json);
        return full.Length <= max
            ? full
            : JsonSerializer.Serialize(entry with { Via = entry.Via.Split(" · ")[0] }, Json);
    }

    public static Entry? Parse(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
            return null;
        try
        {
            return JsonSerializer.Deserialize<Entry>(reason, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The last switch of <paramref name="employeeId"/>'s account, or null when none was ever recorded (every switch
    /// before 04.12.2026). The name is looked up through the company's own query filter, so an operator's account —
    /// which belongs to no customer — is never named; <see cref="LastChange.BySupport"/> says it was support instead.
    /// </summary>
    public static async Task<LastChange?> LastChangeAsync(AppDbContext db, Guid employeeId, CancellationToken ct)
    {
        var row = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EmployeeId == employeeId && a.EventType == AuditEventType.EmployeeActivationChanged)
            .OrderByDescending(a => a.CreatedAtUtc)
            .Select(a => new { a.CreatedAtUtc, a.Reason })
            .FirstOrDefaultAsync(ct);
        if (row is null || Parse(row.Reason) is not { } entry)
            return null;

        var byName = entry.By is Guid by
            ? await db.Employees.AsNoTracking().Where(e => e.Id == by).Select(e => e.FullName).FirstOrDefaultAsync(ct)
            : null;
        var bySupport = entry.Operator is not null || entry.Via.StartsWith("POST /api/super/", StringComparison.Ordinal);
        return new LastChange(entry.Action == Actions.Deactivated, DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc),
            byName, bySupport);
    }

    /// <summary>The account that made the change: the signed-in one. In a support session that is the company admin
    /// being borrowed — the operator behind it is recorded separately.</summary>
    private static Guid? ActorOf(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("sub"), out var id) ? id : null;

    /// <summary>The operator behind a support session (the token's "imp" claim), or null outside one.</summary>
    private static Guid? OperatorBehind(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("imp"), out var id) ? id : null;
}
