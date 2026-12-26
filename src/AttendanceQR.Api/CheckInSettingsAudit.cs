using System.Security.Claims;
using System.Text.Json;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;

namespace AttendanceQR.Api;

/// <summary>
/// The audit row for a change to how one person proves they are at work: «Sahə girişi icazəsi»
/// (<see cref="Employee.CanFieldCheckIn"/>), the per-person «QR posteri» and «GPS divarı»
/// (<see cref="Employee.QrlessCheckInOverride"/>, <see cref="Employee.RequireGeofenceOverride"/>), «Giriş şəkli tələb
/// olunmasın» (<see cref="Employee.PhotoExempt"/>) and «Ortaq telefon» (<see cref="Employee.CanShareDevice"/>).
///
/// Until 26.12.2026 nothing recorded them. A company asked whether the program kept undoing its branch manager's
/// settings or somebody else was changing them back. The answer had to be dug out of the nightly dumps and the
/// database's write-ahead log, which keeps a few hours: a day later there would have been no answer at all. (It was
/// the manager's own edits, and nothing had been undone.)
///
/// One row per person per save that moves at least one of the five, against that person
/// (<see cref="AuditLog.EmployeeId"/>), in their company (<see cref="AuditLog.TenantId"/>), at
/// <see cref="AuditLog.CreatedAtUtc"/>. Reason is JSON in the shape of <see cref="ActivationAudit"/>: who did it (and
/// the operator behind a support session), the route and screen it came through, and each setting that moved, from →
/// to. For the two branch settings null is «Filiala görə». A new account is recorded only when it starts with one of
/// them away from the default — that is a permission given, and «who gave him Sahə?» deserves an answer too.
///
/// A shift is not here: every change of one already lands in the plan's history with who made it (StandingShifts).
///
/// <para><b>Same transaction.</b> The row is only added to the caller's context; the caller's own SaveChanges writes
/// it with the change, so there is never a change without its row, nor a row for a change that failed.</para>
/// </summary>
public static class CheckInSettingsAudit
{
    /// <summary>Where these settings can change. The route, and where a person presses it.</summary>
    public static class Via
    {
        public const string AdminEmployeeEdit = RoleChangeAudit.Via.AdminEmployeeEdit;
        public const string AdminInvite = RoleChangeAudit.Via.AdminInvite;
        public const string AdminBulkFieldCheckIn =
            "POST /api/admin/employees/bulk-permission/field-check-in · Admin paneli › İşçilər › Seçilənlər › Sahə ziyarəti";
        public const string AdminBulkShareDevice =
            "POST /api/admin/employees/bulk-permission/share-device · Admin paneli › İşçilər › Seçilənlər › Ortaq telefon";
        public const string ManagerEmployeeEdit = ActivationAudit.Via.ManagerEmployeeEdit;
        public const string ManagerEmployeeCreate =
            "POST /api/manager/employees · Menecer › İşçilər › Yeni işçi";
        public const string ManagerBulkFieldCheckIn =
            "POST /api/manager/employees/bulk-permission/field-check-in · Menecer › İşçilər › Seçilənlər › Sahə ziyarəti";
        public const string ManagerBulkShareDevice =
            "POST /api/manager/employees/bulk-permission/share-device · Menecer › İşçilər › Seçilənlər › Ortaq telefon";

        public static string AdminBulk(BulkPermission which) =>
            which == BulkPermission.ShareDevice ? AdminBulkShareDevice : AdminBulkFieldCheckIn;

        public static string ManagerBulk(BulkPermission which) =>
            which == BulkPermission.ShareDevice ? ManagerBulkShareDevice : ManagerBulkFieldCheckIn;
    }

    public static class Actions
    {
        public const string Changed = "changed";
        public const string Created = "created";
    }

    /// <summary>The names a change is written under: the properties' own, as the API speaks them.</summary>
    public static class Fields
    {
        public const string CanFieldCheckIn = "canFieldCheckIn";
        public const string QrlessCheckInOverride = "qrlessCheckInOverride";
        public const string RequireGeofenceOverride = "requireGeofenceOverride";
        public const string PhotoExempt = "photoExempt";
        public const string CanShareDevice = "canShareDevice";
    }

    /// <summary>The five settings as they stand on one person.</summary>
    public readonly record struct Settings(
        bool CanFieldCheckIn, bool? QrlessCheckInOverride, bool? RequireGeofenceOverride, bool PhotoExempt,
        bool CanShareDevice)
    {
        /// <summary>Everybody's starting point: no field check-in, the branch's own rules, a photo taken, one phone.</summary>
        public static Settings Default => new(false, null, null, false, false);

        public static Settings Of(Employee e) =>
            new(e.CanFieldCheckIn, e.QrlessCheckInOverride, e.RequireGeofenceOverride, e.PhotoExempt, e.CanShareDevice);
    }

    /// <summary>One setting that moved. For the two branch settings null means «Filiala görə».</summary>
    public sealed record Change(string Field, bool? From, bool? To);

    public sealed record Entry(
        int V, string Action, Guid Tenant, Guid Target, Guid? By, Guid? Operator, string Via, IReadOnlyList<Change> Changes);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>What moved between <paramref name="before"/> and <paramref name="after"/>, in a fixed order.</summary>
    public static IReadOnlyList<Change> Diff(Settings before, Settings after)
    {
        var changes = new List<Change>();
        if (before.CanFieldCheckIn != after.CanFieldCheckIn)
            changes.Add(new Change(Fields.CanFieldCheckIn, before.CanFieldCheckIn, after.CanFieldCheckIn));
        if (before.QrlessCheckInOverride != after.QrlessCheckInOverride)
            changes.Add(new Change(Fields.QrlessCheckInOverride, before.QrlessCheckInOverride, after.QrlessCheckInOverride));
        if (before.RequireGeofenceOverride != after.RequireGeofenceOverride)
            changes.Add(new Change(Fields.RequireGeofenceOverride, before.RequireGeofenceOverride, after.RequireGeofenceOverride));
        if (before.PhotoExempt != after.PhotoExempt)
            changes.Add(new Change(Fields.PhotoExempt, before.PhotoExempt, after.PhotoExempt));
        if (before.CanShareDevice != after.CanShareDevice)
            changes.Add(new Change(Fields.CanShareDevice, before.CanShareDevice, after.CanShareDevice));
        return changes;
    }

    /// <summary>
    /// Adds — does not save — the row for an edit of <paramref name="employee"/> that moved any of the five away from
    /// <paramref name="before"/>; otherwise nothing. Call it after the new values are on the entity and before the
    /// caller's SaveChanges, which commits it with the change.
    /// </summary>
    public static AuditLog? AddIfChanged(
        AppDbContext db, ClaimsPrincipal user, string? ip, Guid tenantId, Employee employee, Settings before, string via)
        => Add(db, user, ip, tenantId, employee, before, Actions.Changed, via);

    /// <summary>
    /// Adds — does not save — the row for a new account that starts with any of the five away from the default;
    /// otherwise nothing. Call it once the account is in the context (EF has given it its id).
    /// </summary>
    public static AuditLog? AddIfCreatedWithAny(
        AppDbContext db, ClaimsPrincipal user, string? ip, Guid tenantId, Employee employee, string via)
        => Add(db, user, ip, tenantId, employee, Settings.Default, Actions.Created, via);

    private static AuditLog? Add(
        AppDbContext db, ClaimsPrincipal user, string? ip, Guid tenantId, Employee employee, Settings before,
        string action, string via)
    {
        var changes = Diff(before, Settings.Of(employee));
        if (changes.Count == 0)
            return null;
        var entry = new Entry(1, action, tenantId, employee.Id, ActorOf(user), OperatorBehind(user), via, changes);
        var row = new AuditLog
        {
            TenantId = tenantId,
            EmployeeId = employee.Id,
            EventType = AuditEventType.CheckInSettingsChanged,
            Reason = Serialize(entry, RoleChangeAudit.MaxReasonLength(db)),
            IpAddress = ip,
        };
        db.AuditLogs.Add(row);
        return row;
    }

    /// <summary>The row as JSON. A row that does not fit the column fails the whole save it rides in — the change with
    /// it — so past the limit the screen half of «via» goes and the route stays. Five changes and a route are far
    /// below the limit; this is the same guard <see cref="ActivationAudit"/> keeps.</summary>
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

    /// <summary>The account that made the change: the signed-in one. In a support session that is the company admin
    /// being borrowed — the operator behind it is recorded separately.</summary>
    private static Guid? ActorOf(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("sub"), out var id) ? id : null;

    /// <summary>The operator behind a support session (the token's "imp" claim), or null outside one.</summary>
    private static Guid? OperatorBehind(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("imp"), out var id) ? id : null;
}
