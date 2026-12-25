using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;

namespace AttendanceQR.Api.Leaves;

/// <summary>
/// Who is filing or removing a leave, as its audit row names them: the signed-in account, the platform operator behind a
/// support session, the route and screen it came through, and the address the request came from. The desks build it from
/// their request (<see cref="Of"/>); <see cref="LeaveRecordOperations"/> takes it as plain values and never sees HTTP.
/// </summary>
public sealed record LeaveActor(Guid By, Guid? Operator, string Via, string? Ip)
{
    /// <summary>
    /// The actor of a request: <c>sub</c> (as <see cref="ClaimsPrincipalExtensions.EmployeeId"/> reads it — the
    /// leave's <see cref="LeaveRecord.CreatedByEmployeeId"/> too), the <c>imp</c> claim of a support session, and the
    /// connection's address, read the way every other audit row in the company reads it.
    /// </summary>
    public static LeaveActor Of(HttpContext http, string via) => new(
        http.User.EmployeeId(),
        Guid.TryParse(http.User.FindFirstValue("imp"), out var op) ? op : null,
        via,
        http.Connection.RemoteIpAddress?.ToString());
}

/// <summary>
/// The audit rows for a day leave filed or removed (<see cref="AuditEventType.LeaveRecordCreated"/>,
/// <see cref="AuditEventType.LeaveRecordDeleted"/>) — who did it, when, for whom, over which days, of which type, and
/// through which desk. Until HR Faza 0C nothing recorded either: a leave kept only who had filed it, and a removed one
/// left nothing at all, while the days it covered went back to Qayıb and the payroll deducted them.
///
/// One row per leave, against the person it is for (<see cref="AuditLog.EmployeeId"/>; set null by the database if
/// that person is ever deleted, the id staying in the JSON), in their company (<see cref="AuditLog.TenantId"/>), at
/// <see cref="AuditLog.CreatedAtUtc"/>, from <see cref="AuditLog.IpAddress"/>. Reason is JSON in the shape of
/// <see cref="ActivationAudit"/> and <see cref="EmploymentDatesAudit"/>. Kept 365 days like every audit row
/// (DataRetentionJob) — it says who did what, and is not where a balance is ever rebuilt from.
///
/// <para><b>Same transaction.</b> <see cref="Filed"/> and <see cref="Removed"/> only add the row to the caller's context,
/// beside the leave; the one SaveChanges that writes the leave writes the row, so there is never a leave without its row,
/// nor a row for a leave that was not written.</para>
///
/// <para><b>Never a personal detail.</b> Ids, dates, the type's name, and whether there was a note — not the note: a
/// doctor's note may name a diagnosis. No name, phone number, e-mail or identity number: the builder is never handed
/// one, so it cannot write one.</para>
/// </summary>
public static class LeaveRecordAudit
{
    /// <summary>Where a leave is filed or removed. The route, and where a person presses it.</summary>
    public static class Via
    {
        public const string AdminCreate = "POST /api/admin/leaves · Admin paneli › Məzuniyyət / İcazə";
        public const string AdminDelete = "DELETE /api/admin/leaves/{id} · Admin paneli › Məzuniyyət / İcazə";
        public const string ManagerCreate = "POST /api/manager/leaves · Menecer › Məzuniyyət / İcazə";
        public const string ManagerDelete = "DELETE /api/manager/leaves/{id} · Menecer › Məzuniyyət / İcazə";
    }

    public static class Actions
    {
        public const string Created = "created";
        public const string Deleted = "deleted";
    }

    /// <summary>
    /// Version 1. <see cref="Batch"/> ties the rows of one request together (created only). <see cref="CreatedBy"/> and
    /// <see cref="CreatedAtUtc"/> say who had filed a removed leave, and when (deleted only). «Filed for themselves» is
    /// <c>By == Target</c>, not a field of its own.
    /// </summary>
    public sealed record Entry(
        int V, string Action, Guid Tenant, Guid Target, Guid? By, Guid? Operator, string Via,
        Guid Leave, DateOnly From, DateOnly To, string Type, bool HasNote,
        Guid? Batch, Guid? CreatedBy, DateTime? CreatedAtUtc);

    // Azerbaijani letters are kept as they are, as in EmploymentDatesAudit: escaped, each «ə» would take six characters.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Adds — does not save — the row for <paramref name="leave"/>, just filed as part of <paramref name="batch"/>.</summary>
    public static AuditLog Filed(AppDbContext db, LeaveActor actor, LeaveRecord leave, Guid batch) =>
        Add(db, AuditEventType.LeaveRecordCreated, actor, leave, Actions.Created, batch, null, null);

    /// <summary>Adds — does not save — the row for <paramref name="leave"/>, about to be removed.</summary>
    public static AuditLog Removed(AppDbContext db, LeaveActor actor, LeaveRecord leave) =>
        Add(db, AuditEventType.LeaveRecordDeleted, actor, leave, Actions.Deleted, null,
            leave.CreatedByEmployeeId, DateTime.SpecifyKind(leave.CreatedAtUtc, DateTimeKind.Utc));

    private static AuditLog Add(
        AppDbContext db, AuditEventType type, LeaveActor actor, LeaveRecord leave, string action,
        Guid? batch, Guid? createdBy, DateTime? createdAtUtc)
    {
        var tenant = db.CurrentTenantId;
        var entry = new Entry(1, action, tenant, leave.EmployeeId, actor.By, actor.Operator, actor.Via,
            leave.Id, leave.FromDate, leave.ToDate, leave.Type.ToString(), leave.Note is not null,
            batch, createdBy, createdAtUtc);
        var row = new AuditLog
        {
            TenantId = tenant,
            EmployeeId = leave.EmployeeId,
            EventType = type,
            Reason = Serialize(entry, RoleChangeAudit.MaxReasonLength(db)),
            IpAddress = actor.Ip,
        };
        db.AuditLogs.Add(row);
        return row;
    }

    /// <summary>The row as JSON. It is about 500 characters against the column's 1000; a row that did not fit would
    /// fail the whole save it rides in — the leave with it — so past the limit the screen half of «via» goes first, as
    /// in <see cref="ActivationAudit.Serialize"/>.</summary>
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
}
