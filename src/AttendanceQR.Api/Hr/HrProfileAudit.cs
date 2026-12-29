using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Hr;

/// <summary>
/// The audit row for a change on a person's HR card (<see cref="EmployeeHrProfile"/>, HR Faza 1A): the prior service
/// before and after — years, months, days and the document — the reason given, who made it (and the operator behind a
/// support session), when (<see cref="AuditLog.CreatedAtUtc"/>) and from where (<see cref="AuditLog.IpAddress"/>, the
/// route and the screen). The shape of <see cref="EmploymentDatesAudit"/>, whose dates this card is read beside.
///
/// One row per change, against the person whose card it is, in their company. Never a name, a phone number or an
/// identity number: the person is the row's EmployeeId, the actors are ids.
///
/// <para><b>Same transaction.</b> <see cref="AddIfChanged"/> only adds the row to the caller's context; the caller's own
/// SaveChanges writes it with the change — never a change without its row, nor a row for a change that failed (a refused
/// concurrent save included). A save that changes nothing writes nothing.</para>
/// </summary>
public static class HrProfileAudit
{
    /// <summary>Where the card can change. The route, and where a person presses it.</summary>
    public static class Via
    {
        public const string AdminPriorService =
            "PUT /api/admin/hr/employees/{id}/prior-service · Admin › İşçi profili › HR məlumatları";
    }

    /// <summary>The longest reason accepted, in characters — as for the hire and leaving dates.</summary>
    public const int MaxReasonLength = EmploymentDatesAudit.MaxReasonLength;

    /// <summary>Prior service as it stood: the three numbers and the document. Null in a row: not known.</summary>
    public sealed record Prior(int Years, int Months, int Days, PriorServiceSource Source);

    public sealed record Entry(
        int V, Guid Tenant, Guid Target, Guid? By, Guid? Operator, string Via, Prior? From, Prior? To, string Reason);

    /// <summary>One change, as the card lists it. <see cref="ByName"/> is a name in the person's own company, or null;
    /// <see cref="BySupport"/> says the platform's support made it, inside a support session.</summary>
    public sealed record HistoryItem(DateTime AtUtc, string? ByName, bool BySupport, Prior? From, Prior? To, string Reason);

    // Azerbaijani letters kept as they are (see EmploymentDatesAudit); the document by name, so a row reads on its own.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Adds — does not save — the row for a change from <paramref name="before"/> to <paramref name="after"/>, when it is
    /// one; otherwise nothing.
    /// </summary>
    public static AuditLog? AddIfChanged(
        AppDbContext db, ClaimsPrincipal user, string? ip, Guid tenantId, Guid targetId,
        Prior? before, Prior? after, string reason, string via)
    {
        if (before == after)
            return null;
        var entry = new Entry(1, tenantId, targetId, ActorOf(user), OperatorBehind(user), via, before, after, reason);
        var row = new AuditLog
        {
            TenantId = tenantId,
            EmployeeId = targetId,
            EventType = AuditEventType.EmployeeHrProfileChanged,
            Reason = Serialize(entry, RoleChangeAudit.MaxReasonLength(db)),
            IpAddress = ip,
        };
        db.AuditLogs.Add(row);
        return row;
    }

    /// <summary>The row as JSON, built to fit the column: a row that does not fit fails the whole save it rides in — the
    /// change with it — so past the limit the screen half of «via» goes first, then the end of the reason. The numbers
    /// and who changed them are never cut.</summary>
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
    /// Every recorded change of <paramref name="employeeId"/>'s card, newest first. Names are looked up through the
    /// company's own query filter, so an operator's account — which belongs to no customer — is never named;
    /// <see cref="HistoryItem.BySupport"/> says it was support instead.
    /// </summary>
    public static async Task<IReadOnlyList<HistoryItem>> HistoryAsync(AppDbContext db, Guid employeeId, CancellationToken ct)
    {
        var rows = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EmployeeId == employeeId && a.EventType == AuditEventType.EmployeeHrProfileChanged)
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
                x.From, x.To, x.Reason);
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
