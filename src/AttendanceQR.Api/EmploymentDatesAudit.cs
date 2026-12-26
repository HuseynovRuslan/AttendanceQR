using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api;

/// <summary>
/// The audit row for a change of somebody's hire or leaving date (<see cref="Employee.HireDate"/>,
/// <see cref="Employee.TerminationDate"/>) — the dates the payroll prorates the salary by (audit DAT-003). Moving one
/// moves money, so every change is kept: both dates before and after, the reason given for it, who made it (and the
/// operator behind a support session), when (<see cref="AuditLog.CreatedAtUtc"/>), and from where
/// (<see cref="AuditLog.IpAddress"/>, the route and the screen).
///
/// One row per change, against the person whose dates they are (<see cref="AuditLog.EmployeeId"/>), in their company
/// (<see cref="AuditLog.TenantId"/>). Reason is JSON, in the shape of <see cref="ActivationAudit"/>.
///
/// <para><b>Same transaction.</b> <see cref="AddIfChanged"/> only adds the row to the caller's context; the caller's
/// own SaveChanges writes it with the change, so there is never a change without its row, nor a row for a change that
/// failed. A save that changes nothing writes nothing.</para>
/// </summary>
public static class EmploymentDatesAudit
{
    /// <summary>Where the dates can change. The route, and where a person presses it.</summary>
    public static class Via
    {
        public const string AdminEmploymentDates =
            "PUT /api/admin/employees/{id}/employment-dates · Admin › İşçi profili › Əmək müddəti";
    }

    /// <summary>The longest reason accepted, in characters. With both dates, the route and the ids it keeps the row
    /// well inside the 1000-character column.</summary>
    public const int MaxReasonLength = 300;

    public sealed record Entry(
        int V, Guid Tenant, Guid Target, Guid? By, Guid? Operator, string Via,
        DateOnly? HireFrom, DateOnly? HireTo, DateOnly? TerminationFrom, DateOnly? TerminationTo, string Reason);

    /// <summary>One change, as the person's card lists it. <see cref="ByName"/> is a name in the person's own company,
    /// or null; <see cref="BySupport"/> says the platform's support made it, inside a support session.</summary>
    public sealed record HistoryItem(
        DateTime AtUtc, string? ByName, bool BySupport,
        DateOnly? HireFrom, DateOnly? HireTo, DateOnly? TerminationFrom, DateOnly? TerminationTo, string Reason);

    // Azerbaijani letters are kept as they are: escaped, each «ə» would take six of the column's thousand characters.
    // The row is read back by Parse and shown as text, never written into a page as markup.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Adds — does not save — the row for a change from (<paramref name="hireBefore"/>, <paramref name="terminationBefore"/>)
    /// to (<paramref name="hireAfter"/>, <paramref name="terminationAfter"/>), when it is one; otherwise nothing. The
    /// caller's SaveChanges commits it with the change.
    /// </summary>
    public static AuditLog? AddIfChanged(
        AppDbContext db, ClaimsPrincipal user, string? ip, Guid tenantId, Guid targetId,
        DateOnly? hireBefore, DateOnly? terminationBefore, DateOnly? hireAfter, DateOnly? terminationAfter,
        string reason, string via)
    {
        if (hireBefore == hireAfter && terminationBefore == terminationAfter)
            return null;
        var entry = new Entry(1, tenantId, targetId, ActorOf(user), OperatorBehind(user), via,
            hireBefore, hireAfter, terminationBefore, terminationAfter, reason);
        var row = new AuditLog
        {
            TenantId = tenantId,
            EmployeeId = targetId,
            EventType = AuditEventType.EmploymentDatesChanged,
            Reason = Serialize(entry, RoleChangeAudit.MaxReasonLength(db)),
            IpAddress = ip,
        };
        db.AuditLogs.Add(row);
        return row;
    }

    /// <summary>The row as JSON. A row that does not fit the column fails the whole save it rides in — the change with
    /// it — so past the limit the screen half of «via» goes first, and only then (a reason of nothing but quotes, say)
    /// the end of the reason. The dates and who changed them are never cut.</summary>
    public static string Serialize(Entry entry, int max)
    {
        var full = JsonSerializer.Serialize(entry, Json);
        if (full.Length <= max)
            return full;
        var shorter = entry with { Via = entry.Via.Split(" · ")[0] };
        var text = JsonSerializer.Serialize(shorter, Json);
        var keep = shorter.Reason.Length;
        while (text.Length > max && keep > 0)
        {
            keep = Math.Max(0, keep - 20);
            text = JsonSerializer.Serialize(shorter with { Reason = shorter.Reason[..keep] + "…" }, Json);
        }
        return text;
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
    /// Every recorded change of <paramref name="employeeId"/>'s dates, newest first. Names are looked up through the
    /// company's own query filter, so an operator's account — which belongs to no customer — is never named;
    /// <see cref="HistoryItem.BySupport"/> says it was support instead.
    /// </summary>
    public static async Task<IReadOnlyList<HistoryItem>> HistoryAsync(AppDbContext db, Guid employeeId, CancellationToken ct)
    {
        var rows = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EmployeeId == employeeId && a.EventType == AuditEventType.EmploymentDatesChanged)
            .OrderByDescending(a => a.CreatedAtUtc)
            .Select(a => new { a.CreatedAtUtc, a.Reason })
            .ToListAsync(ct);
        var entries = rows
            .Select(r => (r.CreatedAtUtc, Entry: Parse(r.Reason)))
            .Where(r => r.Entry is not null)
            .ToList();

        var actors = entries.Select(e => e.Entry!.By).OfType<Guid>().Distinct().ToList();
        var names = await db.Employees.AsNoTracking()
            .Where(e => actors.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);

        return entries.Select(e =>
        {
            var x = e.Entry!;
            return new HistoryItem(
                DateTime.SpecifyKind(e.CreatedAtUtc, DateTimeKind.Utc),
                x.By is Guid by ? names.GetValueOrDefault(by) : null,
                BySupport: x.Operator is not null,
                x.HireFrom, x.HireTo, x.TerminationFrom, x.TerminationTo, x.Reason);
        }).ToList();
    }

    /// <summary>The account that made the change: the signed-in one. In a support session that is the company admin
    /// being borrowed — the operator behind it is recorded separately.</summary>
    private static Guid? ActorOf(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("sub"), out var id) ? id : null;

    /// <summary>The operator behind a support session (the token's "imp" claim), or null outside one.</summary>
    private static Guid? OperatorBehind(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("imp"), out var id) ? id : null;
}
