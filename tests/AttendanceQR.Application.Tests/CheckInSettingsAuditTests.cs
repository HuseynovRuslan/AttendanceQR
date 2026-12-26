using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Change = AttendanceQR.Api.CheckInSettingsAudit.Change;
using Fields = AttendanceQR.Api.CheckInSettingsAudit.Fields;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Who changed how a person checks in — «Sahə girişi», the per-person «QR posteri» and «GPS divarı», «Giriş şəkli tələb
/// olunmasın», «Ortaq telefon». Until 26.12.2026 nothing recorded it: a company asked whether the program kept undoing
/// its branch manager's «Sahə» settings, and the answer came out of nightly dumps and the write-ahead log, which keeps
/// a few hours. Every desk that writes one of the five now leaves a row naming who, from what and to what
/// (CheckInSettingsAudit).
/// </summary>
public class CheckInSettingsAuditTests
{
    private sealed class NoSink : IAuthzShadowSink
    {
        public Task RecordAsync(AppDbContext db, ShadowRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult(key);
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string p, DateTime o, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }

    /// <summary>A request's context, holding the endpoint's permission as AuthzEnforcedMiddleware leaves it.</summary>
    private static AppDbContext Request(AccessWorld w, string permission)
    {
        var observer = new AuthzObserver(new NoSink(), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<AuthzObserver>.Instance, new OperatorAllowlist(new HashSet<Guid> { w.Operator }));
        observer.AddRequestPermission(permission);
        return w.Context(AccessWorld.TenantA, observer);
    }

    private static ClaimsPrincipal As(Guid caller, string role, Guid? supportOperator = null)
    {
        var claims = new List<Claim> { new("sub", caller.ToString()), new("role", role) };
        if (supportOperator is Guid op)
            claims.Add(new Claim("imp", op.ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static ManagerController Desk(AccessWorld w, AppDbContext db, Guid caller) =>
        new(db, new Hasher(), new NoSummary(), w.Options)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = As(caller, "Manager") } },
        };

    private static AdminController AdminDesk(AccessWorld w, AppDbContext db, Guid caller, Guid? supportOperator = null) =>
        new(db, Options.Create(new InvitationOptions()), new Hasher(),
            new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions())), w.Options, new NoPhotos(),
            NullLogger<AdminController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = As(caller, "Admin", supportOperator) },
            },
        };

    private static Employee Read(AccessWorld w, Guid id) =>
        w.Context(AccessWorld.TenantA).Employees.AsNoTracking().Single(e => e.Id == id);

    private static async Task SeedAsync(AccessWorld w, Guid id, Action<Employee> set)
    {
        using var db = w.Context(AccessWorld.TenantA);
        set(db.Employees.Single(e => e.Id == id));
        await db.SaveChangesAsync();
    }

    /// <summary>The admin form's save of <paramref name="e"/> as it stands, with the five settings as given.</summary>
    private static EmployeeUpdateRequest AdminEdit(
        Employee e, bool canFieldCheckIn = false, bool? qrless = null, bool? fence = null, bool photoExempt = false,
        bool canShareDevice = false, string? fullName = null) =>
        new(fullName ?? e.FullName, e.Email, e.LocationId, e.Role, e.IsActive, PhoneNumber: e.PhoneNumber,
            PhotoExempt: photoExempt, CanFieldCheckIn: canFieldCheckIn, CanShareDevice: canShareDevice,
            QrlessCheckInOverride: qrless, RequireGeofenceOverride: fence);

    /// <summary>The manager form's save of a person at <paramref name="branch"/>, with the settings as given.</summary>
    private static ManagerEmployeeRequest ManagerEdit(
        Guid branch, bool canFieldCheckIn = false, bool? qrless = null, bool? fence = null, string fullName = "Dəyişməyən Ad") =>
        new(FullName: fullName, Email: null, PhoneNumber: null, FatherName: null, Position: null, LocationId: branch,
            CanFieldCheckIn: canFieldCheckIn, QrlessCheckInOverride: qrless, RequireGeofenceOverride: fence, IsActive: true);

    /// <summary>The person's rows, oldest first — each one in their company, against them, and short enough for the
    /// column (the in-memory database does not enforce lengths, so this does).</summary>
    private static List<CheckInSettingsAudit.Entry> Entries(AccessWorld w, Guid id)
    {
        using var db = w.Context(AccessWorld.TenantA);
        var rows = db.AuditLogs.AsNoTracking()
            .Where(a => a.EmployeeId == id && a.EventType == AuditEventType.CheckInSettingsChanged)
            .OrderBy(a => a.CreatedAtUtc)
            .ToList();
        var max = RoleChangeAudit.MaxReasonLength(db);
        Assert.All(rows, r =>
        {
            Assert.Equal(AccessWorld.TenantA, r.TenantId);
            Assert.True(r.Reason!.Length <= max, $"Reason is {r.Reason!.Length} characters; the column takes {max}");
        });
        return rows.Select(r => CheckInSettingsAudit.Parse(r.Reason)!).ToList();
    }

    [Fact]
    public async Task An_admin_edit_names_who_moved_which_setting_from_what_to_what()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();

        var result = await AdminDesk(w, Request(w, AccessPermissions.EmployeesUpdate), w.Admin1)
            .Update(w.E1, AdminEdit(Read(w, w.E1), canFieldCheckIn: true, qrless: false, fence: true));

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(Entries(w, w.E1));
        Assert.Equal(CheckInSettingsAudit.Actions.Changed, entry.Action);
        Assert.Equal(w.E1, entry.Target);
        Assert.Equal(AccessWorld.TenantA, entry.Tenant);
        Assert.Equal(w.Admin1, entry.By);
        Assert.Null(entry.Operator);
        Assert.Equal(CheckInSettingsAudit.Via.AdminEmployeeEdit, entry.Via);
        Assert.Equal(
            new Change[]
            {
                new Change(Fields.CanFieldCheckIn, false, true),
                new Change(Fields.QrlessCheckInOverride, null, false),
                new Change(Fields.RequireGeofenceOverride, null, true),
            },
            entry.Changes);
    }

    [Fact]
    public async Task An_edit_that_leaves_the_settings_as_they_were_writes_nothing()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        await SeedAsync(w, w.E1, e => { e.CanFieldCheckIn = true; e.QrlessCheckInOverride = false; });

        Assert.IsType<OkObjectResult>(await AdminDesk(w, Request(w, AccessPermissions.EmployeesUpdate), w.Admin1)
            .Update(w.E1, AdminEdit(Read(w, w.E1), canFieldCheckIn: true, qrless: false, fullName: "Yeni Ad")));
        Assert.IsType<OkObjectResult>(await Desk(w, Request(w, AccessPermissions.EmployeesUpdate), w.M1)
            .UpdateEmployee(w.E1, ManagerEdit(w.B1, canFieldCheckIn: true, qrless: false, fullName: "Daha Yeni Ad")));

        Assert.Empty(Entries(w, w.E1));
    }

    [Fact]
    public async Task A_branch_manager_switching_Saha_off_is_written_down_against_the_manager()
    {
        // The case that asked for this: a branch manager took «Sahə girişi» away and pinned the poster and the fence
        // for a person who had had field check-in, then wondered whether the program was putting it back.
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        await SeedAsync(w, w.E1, e => e.CanFieldCheckIn = true);

        var result = await Desk(w, Request(w, AccessPermissions.EmployeesUpdate), w.M1)
            .UpdateEmployee(w.E1, ManagerEdit(w.B1, canFieldCheckIn: false, qrless: false, fence: true));

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(Entries(w, w.E1));
        Assert.Equal(w.M1, entry.By);
        Assert.Equal(CheckInSettingsAudit.Via.ManagerEmployeeEdit, entry.Via);
        Assert.Equal(
            new Change[]
            {
                new Change(Fields.CanFieldCheckIn, true, false),
                new Change(Fields.QrlessCheckInOverride, null, false),
                new Change(Fields.RequireGeofenceOverride, null, true),
            },
            entry.Changes);
    }

    [Fact]
    public async Task Putting_a_pinned_rule_back_on_the_branch_is_recorded_as_null()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        await SeedAsync(w, w.E1, e => { e.QrlessCheckInOverride = true; e.RequireGeofenceOverride = false; });

        Assert.IsType<OkObjectResult>(await AdminDesk(w, Request(w, AccessPermissions.EmployeesUpdate), w.Admin1)
            .Update(w.E1, AdminEdit(Read(w, w.E1), qrless: null, fence: null)));

        var entry = Assert.Single(Entries(w, w.E1));
        Assert.Equal(
            new Change[]
            {
                new Change(Fields.QrlessCheckInOverride, true, null),
                new Change(Fields.RequireGeofenceOverride, false, null),
            },
            entry.Changes);
    }

    [Fact]
    public async Task The_bulk_buttons_write_one_row_per_person_who_actually_moved()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        await SeedAsync(w, w.E2, e => e.CanFieldCheckIn = true);

        // Admin: «Sahə ziyarəti» for E1 and E2 — E2 already had it, so only E1 moved.
        await AdminDesk(w, Request(w, AccessPermissions.FieldCheckInGrant), w.Admin1)
            .BulkFieldCheckIn(new BulkGrantRequest([w.E1, w.E2], true));

        var e1 = Assert.Single(Entries(w, w.E1));
        Assert.Equal(w.Admin1, e1.By);
        Assert.Equal(CheckInSettingsAudit.Via.AdminBulkFieldCheckIn, e1.Via);
        Assert.Equal(new[] { new Change(Fields.CanFieldCheckIn, false, true) }, e1.Changes);
        Assert.Empty(Entries(w, w.E2));

        // Manager: «Ortaq telefon» for both of their people — both moved, a row each.
        await Desk(w, Request(w, AccessPermissions.DevicesShareGrant), w.M1)
            .BulkShareDevice(new BulkGrantRequest([w.E1, w.E2], true));

        foreach (var id in new[] { w.E1, w.E2 })
        {
            var last = Entries(w, id).Last();
            Assert.Equal(w.M1, last.By);
            Assert.Equal(CheckInSettingsAudit.Via.ManagerBulkShareDevice, last.Via);
            Assert.Equal(new[] { new Change(Fields.CanShareDevice, false, true) }, last.Changes);
        }
    }

    [Fact]
    public async Task A_new_person_is_recorded_only_when_they_start_with_an_exception()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();

        Assert.IsType<OkObjectResult>(await AdminDesk(w, Request(w, AccessPermissions.EmployeesCreate), w.Admin1)
            .Invite(new InviteRequest(FullName: "Sahəçi", Email: null, LocationId: w.B1, Role: EmployeeRole.Employee,
                PhoneNumber: "+994551110001", ActivateWithPin: true, CanFieldCheckIn: true, QrlessCheckInOverride: false)));
        Assert.IsType<OkObjectResult>(await AdminDesk(w, Request(w, AccessPermissions.EmployeesCreate), w.Admin1)
            .Invite(new InviteRequest(FullName: "Adi İşçi", Email: null, LocationId: w.B1, Role: EmployeeRole.Employee,
                PhoneNumber: "+994551110002", ActivateWithPin: true)));
        Assert.IsType<OkObjectResult>(await Desk(w, Request(w, AccessPermissions.EmployeesCreate), w.M1)
            .CreateEmployee(new ManagerEmployeeRequest(FullName: "Menecerin Sahəçisi", Email: null,
                PhoneNumber: "+994551110003", FatherName: null, Position: null, LocationId: w.B1, CanFieldCheckIn: true)));

        Guid IdOf(string name) =>
            w.Context(AccessWorld.TenantA).Employees.AsNoTracking().Single(e => e.FullName == name).Id;

        var byAdmin = Assert.Single(Entries(w, IdOf("Sahəçi")));
        Assert.Equal(CheckInSettingsAudit.Actions.Created, byAdmin.Action);
        Assert.Equal(w.Admin1, byAdmin.By);
        Assert.Equal(CheckInSettingsAudit.Via.AdminInvite, byAdmin.Via);
        Assert.Equal(
            new[] { new Change(Fields.CanFieldCheckIn, false, true), new Change(Fields.QrlessCheckInOverride, null, false) },
            byAdmin.Changes);

        Assert.Empty(Entries(w, IdOf("Adi İşçi")));

        var byManager = Assert.Single(Entries(w, IdOf("Menecerin Sahəçisi")));
        Assert.Equal(CheckInSettingsAudit.Actions.Created, byManager.Action);
        Assert.Equal(w.M1, byManager.By);
        Assert.Equal(CheckInSettingsAudit.Via.ManagerEmployeeCreate, byManager.Via);
        Assert.Equal(new[] { new Change(Fields.CanFieldCheckIn, false, true) }, byManager.Changes);
    }

    [Fact]
    public async Task A_support_session_names_the_operator_behind_the_borrowed_admin()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();

        Assert.IsType<OkObjectResult>(await AdminDesk(w, Request(w, AccessPermissions.EmployeesUpdate), w.Admin1, w.Operator)
            .Update(w.E1, AdminEdit(Read(w, w.E1), photoExempt: true)));

        var entry = Assert.Single(Entries(w, w.E1));
        Assert.Equal(w.Admin1, entry.By);
        Assert.Equal(w.Operator, entry.Operator);
        Assert.Equal(new[] { new Change(Fields.PhotoExempt, false, true) }, entry.Changes);
    }

    [Fact]
    public void Every_setting_at_once_still_fits_the_column_and_a_tight_column_keeps_the_route()
    {
        var all = CheckInSettingsAudit.Diff(
            CheckInSettingsAudit.Settings.Default, new CheckInSettingsAudit.Settings(true, true, false, true, true));
        Assert.Equal(5, all.Count);
        var entry = new CheckInSettingsAudit.Entry(1, CheckInSettingsAudit.Actions.Changed, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), CheckInSettingsAudit.Via.ManagerBulkFieldCheckIn, all);

        var full = CheckInSettingsAudit.Serialize(entry, 1000);
        Assert.True(full.Length <= 1000, $"{full.Length} characters");
        Assert.Equal(entry.Via, CheckInSettingsAudit.Parse(full)!.Via);

        var tight = CheckInSettingsAudit.Parse(CheckInSettingsAudit.Serialize(entry, full.Length - 1))!;
        Assert.Equal("POST /api/manager/employees/bulk-permission/field-check-in", tight.Via);
        Assert.Equal(all, tight.Changes);
    }
}
