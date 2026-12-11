using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The kept scans after the independent audit of 09.12.2026, through the real endpoints:
///   • a kept scan's selfie opens by the rule of the check-in selfie — «attendance.photos.view» over the PERSON's own
///     branch, never over the branch whose poster the scan was taken at; the list and the bell show the same people, and
///     the list offers a selfie only where it would open (AUD-01, AUD-02, AUD-17);
///   • «Gəliş idi — qeyddəki giriş çıxışdır»: a queued arrival the live exit overtook — the exit written as an arrival — is
///     put right in one decision, on one day or across a night (AUD-14, and the desk's side of AUD-03);
///   • an exit decided from a kept scan carries what that scan carried, and a deferred exit closed through its review
///     settles the kept scan it was (AUD-22).
/// </summary>
public class AuditFixKeptTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000af01");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private const double Lat = 40.4093;
    private const double Lng = 49.8671;
    private static readonly byte[] Selfie = [0xFF, 0xD8, 0xFF, 0xE0, 9, 8, 7, 6, 5, 4, 3, 2];
    private static readonly string SelfieBase64 = "data:image/jpeg;base64," + Convert.ToBase64String(Selfie);

    /// <summary>Tuesday 6 October 2026, and the day after.</summary>
    private static readonly DateOnly D = new(2026, 10, 6);
    private static readonly DateOnly D1 = new(2026, 10, 7);

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    private static ClaimsPrincipal Principal(Guid who, string role) =>
        new(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role)], "test"));

    private static object? Field(IActionResult r, string name) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;

    private static string? Error(IActionResult r) => Field(r, "error") as string;
    private static string? Action(IActionResult r) => Field(r, "action") as string;
    private static bool IsKept(IActionResult r) => Field(r, "kept") is true;
    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode ?? (r as StatusCodeResult)?.StatusCode;
    private static object? Prop(object row, string name) => row.GetType().GetProperty(name)?.GetValue(row);

    private static List<object> Rows(IActionResult r) =>
        Assert.IsAssignableFrom<System.Collections.IEnumerable>(Assert.IsType<OkObjectResult>(r).Value!).Cast<object>().ToList();

    // ─── a company with three branches ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The worker W belongs to branch B. A and C are other branches; each has a manager of its own (ManagerOfA, -B, -C);
    /// the admin decides. Every poster stands at the same spot, so any of them is in range. The hours are the branches'
    /// own, and W has no shift of their own — the branch's hours are W's.
    /// </summary>
    private sealed class Branches : IDisposable
    {
        public AppDbContext Db { get; }
        public Guid BranchA { get; } = Guid.NewGuid();
        public Guid BranchB { get; } = Guid.NewGuid();
        public Guid BranchC { get; } = Guid.NewGuid();
        public Guid WorkerId { get; } = Guid.NewGuid();
        public Guid ManagerOfA { get; } = Guid.NewGuid();
        public Guid ManagerOfB { get; } = Guid.NewGuid();
        public Guid ManagerOfC { get; } = Guid.NewGuid();
        public Guid AdminId { get; } = Guid.NewGuid();
        public RecordingPhotos Photos { get; } = new();
        /// <summary>The in-memory store's name: another context on it is another desk on the same server.</summary>
        public string Store { get; } = $"audit-fix-kept-{Guid.NewGuid()}";

        private readonly IQrTokenService _qr = new QrTokenService(Options.Create(new QrTokenOptions
        {
            Secret = "audit-fix-kept-scans-secret-0123", TtlSeconds = 300,
        }));

        public Branches(TimeOnly? start = null, TimeOnly? end = null)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase(Store)
                    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                    .Options,
                tenant);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            foreach (var (id, name) in new[] { (BranchA, "A"), (BranchB, "B"), (BranchC, "C") })
                Db.Locations.Add(new Location
                {
                    Id = id, TenantId = TenantId, Name = name, Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
                    ShiftStart = start ?? new TimeOnly(8, 0), ShiftEnd = end ?? new TimeOnly(17, 0), LateThresholdMinutes = 15,
                    WorkDaysMask = 127, QrVersion = 1, IsActive = true,
                });
            Person(WorkerId, "İşçi W", EmployeeRole.Employee, BranchB);
            Person(ManagerOfA, "Menecer A", EmployeeRole.Manager, BranchA, BranchA);
            Person(ManagerOfB, "Menecer B", EmployeeRole.Manager, BranchB, BranchB);
            Person(ManagerOfC, "Menecer C", EmployeeRole.Manager, BranchC, BranchC);
            Person(AdminId, "Admin", EmployeeRole.Admin, BranchA);
            Db.SaveChanges();
        }

        private void Person(Guid id, string name, EmployeeRole role, Guid home, params Guid[] managed)
        {
            Db.Employees.Add(new Employee
            {
                Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@t.local", LocationId = home,
                Role = role, IsActive = true, PasswordHash = "x",
                ActivatedAtUtc = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
            });
            foreach (var branch in managed)
                Db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantId, EmployeeId = id, LocationId = branch });
        }

        public AttendanceController Attendance(DateTime nowUtc, Guid? who = null, string role = "Employee") =>
            new(Db, _qr, new AttendanceQueryService(Db), Photos, new NoFaceQueue(), new PhotoUploadQueue(),
                new NoFace(), new DeviceBindingOptions { AutoBind = true }, new AppOptions { TimeZone = "Asia/Baku" },
                new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance,
                clock: new FixedClock(nowUtc))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(who ?? WorkerId, role) } },
            };

        public AdminAttendanceController Desk(DateTime nowUtc, Guid? who = null, string role = "Admin") =>
            new(Db, new NoSummary(), new NoFaceQueue(), Photos, NullLogger<AdminAttendanceController>.Instance,
                new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(nowUtc))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(who ?? AdminId, role) } },
            };

        /// <summary>A tap at a poster (W's own branch unless said) — live, or (with <paramref name="takenUtc"/>) from the
        /// phone's queue.</summary>
        public ScanRequest Poster(Guid? branch = null, bool photo = false, DateTime? takenUtc = null, double accuracy = 12,
            bool? mock = null) =>
            new(_qr.Generate(branch ?? BranchB, 1), "device-fp-w", Lat, Lng,
                PhotoBase64: photo ? SelfieBase64 : null, ClientScanId: Guid.NewGuid(),
                ClientTimestampUtc: takenUtc, Offline: takenUtc is not null, Accuracy: accuracy, MockLocation: mock);

        public List<AttendanceRecord> Records() =>
            Db.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == WorkerId).OrderBy(r => r.CheckInAtUtc).ToList();

        public List<KeptScan> Kept() => Db.KeptScans.AsNoTracking().OrderBy(k => k.ScanAtUtc).ToList();

        /// <summary>A record of W's, written as the scan path would have written it.</summary>
        public AttendanceRecord AddRecord(DateOnly date, DateTime checkIn, DateTime? checkOut = null, int? accuracy = 12,
            bool? mock = null)
        {
            var record = new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = WorkerId, LocationId = BranchB, AttendanceDate = date,
                CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut, Status = AttendanceStatus.OnTime,
                CheckInLatitude = Lat, CheckInLongitude = Lng, CheckInAccuracyMeters = accuracy, CheckInMockLocation = mock,
                CheckInPhotoKey = $"checkins/{date:yyyy/MM/dd}/{WorkerId}/arrival.jpg",
            };
            Db.AttendanceRecords.Add(record);
            Db.SaveChanges();
            return record;
        }

        /// <summary>A kept scan of W's, as the scan path would have kept it.</summary>
        public KeptScan AddKept(DateOnly date, DateTime scanAt, string reason, Guid? related, bool offline = true,
            DateTime? receivedAt = null, int? accuracy = 12, bool? mock = null, OfflineScanFlags flags = OfflineScanFlags.None)
        {
            var kept = new KeptScan
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = WorkerId, LocationId = BranchB, AttendanceDate = date,
                ScanAtUtc = scanAt, ReceivedAtUtc = receivedAt ?? scanAt, Offline = offline, OfflineFlags = flags,
                Latitude = Lat + 0.0001, Longitude = Lng + 0.0001, AccuracyMeters = accuracy, MockLocation = mock,
                Reason = reason, RelatedRecordId = related, Photo = Selfie,
            };
            Db.KeptScans.Add(kept);
            Db.SaveChanges();
            return kept;
        }

        public void Dispose() => Db.Dispose();
    }

    /// <summary>W's ordinary day at home (B): 08:00 in with a selfie, 17:00 out; then at 19:00 W taps A's poster with a
    /// selfie — a finished day, so the tap is KEPT, filed under branch A.</summary>
    private static async Task<(Guid RecordId, Guid KeptId)> WorkerTapsAnotherBranchAfterTheirDayAsync(Branches h)
    {
        Assert.Equal("CheckIn", Action(await h.Attendance(Utc(D, 8)).Scan(h.Poster(photo: true))));
        Assert.Equal("CheckOut", Action(await h.Attendance(Utc(D, 17)).Scan(h.Poster())));
        var record = await h.Db.AttendanceRecords.SingleAsync(r => r.EmployeeId == h.WorkerId);
        // The check-in selfie as the upload worker would have filed it (the queue is not drained here).
        record.CheckInPhotoKey = $"checkins/2026/10/06/{h.WorkerId}/{record.Id}.jpg";
        await h.Db.SaveChangesAsync();

        Assert.True(IsKept(await h.Attendance(Utc(D, 19)).Scan(h.Poster(h.BranchA, photo: true))));
        var kept = Assert.Single(h.Kept());
        Assert.Equal((h.WorkerId, h.BranchA, (Guid?)record.Id), (kept.EmployeeId, kept.LocationId, kept.RelatedRecordId));
        Assert.Equal(Selfie, kept.Photo);
        return (record.Id, kept.Id);
    }

    // ─── whose kept scans: the person's own branch (AUD-01, AUD-17) ─────────────────────────────────

    [Fact]
    public async Task The_manager_of_the_branch_a_scan_was_taken_at_neither_sees_nor_opens_the_kept_scan_of_someone_not_theirs()
    {
        using var h = new Branches();
        var (recordId, keptId) = await WorkerTapsAnotherBranchAfterTheirDayAsync(h);
        var evening = Utc(D, 20);

        // The scan was taken at A's poster; W is B's. A's manager: no row, no selfie — as the check-in selfie and the
        // decision already said.
        Assert.Empty(Rows(await h.Desk(evening, h.ManagerOfA, "Manager").KeptScans()));
        var photo = await h.Desk(evening, h.ManagerOfA, "Manager").KeptScanPhoto(keptId);
        Assert.Equal(StatusCodes.Status403Forbidden, Status(photo));
        Assert.Equal("OutOfScope", Error(photo));
        Assert.Equal(StatusCodes.Status403Forbidden, Status(await h.Attendance(evening, h.ManagerOfA, "Manager").PhotoUrl(recordId)));
        var decision = await h.Desk(evening, h.ManagerOfA, "Manager")
            .KeptScanDecision(keptId, new KeptScanDecisionRequest(KeptScanDecisionRequest.Dismiss, null, "yoxlama"));
        Assert.Equal(StatusCodes.Status403Forbidden, Status(decision));
        Assert.Equal("OutOfScope", Error(decision));

        // A manager of a third branch: nothing either.
        Assert.Empty(Rows(await h.Desk(evening, h.ManagerOfC, "Manager").KeptScans()));
        var other = await h.Desk(evening, h.ManagerOfC, "Manager").KeptScanPhoto(keptId);
        Assert.Equal(StatusCodes.Status403Forbidden, Status(other));
        Assert.Equal("OutOfScope", Error(other));

        // W's own manager (B): the row, the selfie offered and opened, the decision theirs — and the check-in selfie too.
        var row = Assert.Single(Rows(await h.Desk(evening, h.ManagerOfB, "Manager").KeptScans()));
        Assert.Equal((h.WorkerId, true, true), (Prop(row, "employeeId"), Prop(row, "hasPhoto"), Prop(row, "decidable")));
        var file = Assert.IsType<FileContentResult>(await h.Desk(evening, h.ManagerOfB, "Manager").KeptScanPhoto(keptId));
        Assert.Equal(Selfie, file.FileContents);
        Assert.Equal("image/jpeg", file.ContentType);
        Assert.IsType<OkObjectResult>(await h.Attendance(evening, h.ManagerOfB, "Manager").PhotoUrl(recordId));

        // The admin: the company's.
        var all = Assert.Single(Rows(await h.Desk(evening).KeptScans()));
        Assert.Equal(true, Prop(all, "hasPhoto"));
        Assert.IsType<FileContentResult>(await h.Desk(evening).KeptScanPhoto(keptId));

        // Nothing was decided or lost on the way.
        var kept = Assert.Single(h.Kept());
        Assert.Null(kept.ResolvedAtUtc);
        Assert.Equal(Selfie, kept.Photo);
    }

    [Fact]
    public async Task A_kept_scan_of_another_company_is_not_found()
    {
        using var h = new Branches();
        var (_, keptId) = await WorkerTapsAnotherBranchAfterTheirDayAsync(h);
        var tenant = new TenantContext();
        tenant.Resolve(Guid.NewGuid());
        // The same store, another company's desk: the tenant filter hides the row before any rule is asked.
        using var other = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(h.Store).Options, tenant);
        var desk = new AdminAttendanceController(other, new NoSummary(), new NoFaceQueue(), new RecordingPhotos(),
            NullLogger<AdminAttendanceController>.Instance, new AppOptions { TimeZone = "Asia/Baku" })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(Guid.NewGuid(), "Admin") } },
        };

        Assert.True(await h.Db.KeptScans.AnyAsync(k => k.Id == keptId));
        var photo = await desk.KeptScanPhoto(keptId);
        Assert.Equal(StatusCodes.Status404NotFound, Status(photo));
        Assert.Equal("PhotoNotFound", Error(photo));
    }

    // ─── the selfie needs the selfie right (AUD-02) ─────────────────────────────────────────────────

    private sealed class NoSink : IAuthzShadowSink
    {
        public Task RecordAsync(AppDbContext db, ShadowRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private static AppDbContext Decided(AccessWorld w, string? requestPermission = null)
    {
        var observer = new AuthzObserver(new NoSink(), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<AuthzObserver>.Instance, new OperatorAllowlist(new HashSet<Guid> { w.Operator }));
        if (requestPermission is not null)
            observer.AddRequestPermission(requestPermission);
        return w.Context(AccessWorld.TenantA, observer);
    }

    private static async Task SetModeAsync(AccessWorld w, AuthzMode mode)
    {
        using var db = w.Context(AccessWorld.TenantA);
        db.Tenants.Single(t => t.Id == AccessWorld.TenantA).AuthzMode = mode;
        await db.SaveChangesAsync();
    }

    private static async Task GiveAsync(AccessWorld w, Guid employee, string template, Guid? branch)
    {
        using var db = w.Context(AccessWorld.TenantA);
        var role = db.AccessRoles.Single(r => r.TemplateKey == template);
        db.RoleAssignments.Add(new RoleAssignment
        {
            TenantId = AccessWorld.TenantA, EmployeeId = employee, AccessRoleId = role.Id,
            Scope = branch is null ? AccessScopeType.Company : AccessScopeType.Branch,
            LocationId = branch, CreatedByEmployeeId = w.Admin1,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>One request to the kept-scan desk as the pipeline runs it in an Enforced company: the gate
    /// (PermissionGateHandler on the action's own [Authorize]/[Permission]), then AuthzEnforcedMiddleware, then the action.</summary>
    private static async Task<(bool GatePassed, IActionResult? Answer)> ThroughPipelineAsync(
        AccessWorld w, Guid caller, string tokenRole, string actionName, Func<AdminAttendanceController, Task<IActionResult>> call)
    {
        var action = typeof(AdminAttendanceController).GetMethod(actionName)!;
        var permission = AuthzShadowMiddleware.PermissionOf(action)!;

        using var db = Decided(w);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(db).BuildServiceProvider(),
            User = Principal(caller, tokenRole),
        };
        var metadata = AuthzShadowMiddleware.AuthorizeAttributesOf(action).Cast<object>().Append(permission).ToList();
        http.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), actionName));

        var gate = new AuthorizationHandlerContext([new RolesAuthorizationRequirement(["Admin", "Manager"])], http.User, http);
        await new PermissionGateHandler(NullLogger<PermissionGateHandler>.Instance).HandleAsync(gate);
        if (!gate.HasSucceeded)
            return (false, null);

        IActionResult? answer = null;
        await new AuthzEnforcedMiddleware(async ctx =>
        {
            var desk = new AdminAttendanceController(db, new NoSummary(), new NoFaceQueue(), new RecordingPhotos(),
                NullLogger<AdminAttendanceController>.Instance, new AppOptions { TimeZone = "Asia/Baku" })
            {
                ControllerContext = new ControllerContext { HttpContext = ctx },
            };
            answer = await call(desk);
        }).InvokeAsync(http, db);
        return (true, answer);
    }

    private static KeptScan KeptAt(Guid person, Guid takenAt, Guid? related = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = AccessWorld.TenantA, EmployeeId = person, LocationId = takenAt, AttendanceDate = D,
        ScanAtUtc = Utc(D, 19), ReceivedAtUtc = Utc(D, 19), Reason = KeptScanReason.AfterDayClosed,
        RelatedRecordId = related, Photo = Selfie,
    };

    [Fact]
    public async Task In_an_enforced_company_a_kept_selfie_needs_the_photo_right_and_the_list_offers_it_only_then()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        // E2 (plain staff, home B2) keeps B1's time; E4 (plain staff) observes the whole company. Neither role carries
        // the selfie right; both carry attendance.view.
        await GiveAsync(w, w.E2, AccessRoleTemplates.Timekeeper, w.B1);
        await GiveAsync(w, w.E4, AccessRoleTemplates.Observer, null);
        await SetModeAsync(w, AuthzMode.Enforced);
        foreach (var template in new[] { AccessRoleTemplates.TimekeeperTemplate, AccessRoleTemplates.ObserverTemplate })
        {
            Assert.Contains(AccessPermissions.AttendanceView, template.Permissions);
            Assert.DoesNotContain(AccessPermissions.AttendancePhotosView, template.Permissions);
        }
        Assert.Contains(AccessPermissions.AttendancePhotosView, AccessRoleTemplates.LegacyManagerTemplate.Permissions);

        // The endpoint asks for the selfie right itself.
        var photoAction = typeof(AdminAttendanceController).GetMethod(nameof(AdminAttendanceController.KeptScanPhoto))!;
        Assert.Equal(AccessPermissions.AttendancePhotosView, AuthzShadowMiddleware.PermissionOf(photoAction)!.Key);

        // E1 (works at B1): a kept scan at B1 carrying a selfie.
        var kept = KeptAt(w.E1, w.B1);
        using (var db = w.Context(AccessWorld.TenantA))
        {
            db.KeptScans.Add(kept);
            await db.SaveChangesAsync();
        }

        foreach (var who in new[] { w.E2, w.E4 })
        {
            // E1's day yes, E1's face no — and so the endpoint answers.
            var (photoGate, _) = await ThroughPipelineAsync(w, who, "Employee", nameof(AdminAttendanceController.KeptScanPhoto),
                d => d.KeptScanPhoto(kept.Id));
            Assert.False(photoGate, $"{w.Name(who)}: the selfie's gate");

            var (listGate, list) = await ThroughPipelineAsync(w, who, "Employee", nameof(AdminAttendanceController.KeptScans),
                d => d.KeptScans());
            Assert.True(listGate, $"{w.Name(who)}: the list's gate");
            var row = Assert.Single(Rows(list!));
            Assert.Equal(w.E1, Prop(row, "employeeId"));
            Assert.Equal(false, Prop(row, "hasPhoto"));
        }

        // Plain staff: stopped at the gate.
        Assert.False((await ThroughPipelineAsync(w, w.E3, "Employee", nameof(AdminAttendanceController.KeptScanPhoto),
            d => d.KeptScanPhoto(kept.Id))).GatePassed);

        // Today's manager of B1 (the legacy manager's role carries the selfie right): the face, and the list offers it.
        var (managerGate, answer) = await ThroughPipelineAsync(w, w.M1, "Manager", nameof(AdminAttendanceController.KeptScanPhoto),
            d => d.KeptScanPhoto(kept.Id));
        Assert.True(managerGate);
        Assert.Equal(Selfie, Assert.IsType<FileContentResult>(answer).FileContents);
        var (_, managerList) = await ThroughPipelineAsync(w, w.M1, "Manager", nameof(AdminAttendanceController.KeptScans),
            d => d.KeptScans());
        Assert.Equal(true, Prop(Assert.Single(Rows(managerList!)), "hasPhoto"));
    }

    // ─── the bell and the list: the same people (AUD-17) ────────────────────────────────────────────

    private static AdminNotificationsController Bell(AppDbContext db, Guid caller) =>
        new(new DeviceChangeService(db, new DeviceBindingOptions()), new ReportQueryService(db, new AppOptions { TimeZone = "UTC" }),
            db, new AppOptions { TimeZone = "UTC" })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(caller, "Manager") } },
        };

    private static string? ScanReview(IActionResult bell)
    {
        var ok = Assert.IsType<OkObjectResult>(bell);
        var items = (System.Collections.IEnumerable)Prop(ok.Value!, "items")!;
        return items.Cast<object>().Where(i => Prop(i, "type") as string == "ScanReview")
            .Select(i => Prop(i, "message") as string).SingleOrDefault();
    }

    [Fact]
    public async Task The_bell_counts_the_kept_scans_the_list_shows_by_the_persons_own_branch()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        await GiveAsync(w, w.E2, AccessRoleTemplates.Timekeeper, w.B1);
        using (var db = w.Context(AccessWorld.TenantA))
        {
            // E1 belongs to B1 and tapped B2's poster; E3 belongs to B3 and tapped B1's poster.
            db.KeptScans.Add(KeptAt(w.E1, w.B2));
            db.KeptScans.Add(KeptAt(w.E3, w.B1));
            await db.SaveChangesAsync();
        }
        await SetModeAsync(w, AuthzMode.Enforced);

        // B1's timekeeper and today's manager of B1 and B2: E1's scan, wherever it was taken; never E3's, although it
        // was taken at B1. The bell says the number the list shows.
        foreach (var (who, role) in new[] { (w.E2, "Employee"), (w.M1, "Manager") })
        {
            var (_, list) = await ThroughPipelineAsync(w, who, role, nameof(AdminAttendanceController.KeptScans), d => d.KeptScans());
            var row = Assert.Single(Rows(list!));
            Assert.Equal(w.E1, Prop(row, "employeeId"));
            using var db = Decided(w, AccessPermissions.DashboardView);
            Assert.Equal("1 skan yoxlama gözləyir", ScanReview(await Bell(db, who).Get()));
        }
    }

    // ─── «Gəliş idi — qeyddəki giriş çıxışdır» (AUD-14) ─────────────────────────────────────────────

    [Fact]
    public async Task An_arrival_the_live_exit_overtook_becomes_the_arrival_and_the_recorded_arrival_the_exit_in_one_decision()
    {
        // 08:55 the tap is queued (no signal). At 18:05 the live exit reaches the server first and, the day being empty,
        // is written as the arrival. Then the queued 08:55 arrives: nine hours before the stretch, it is kept.
        using var h = new Branches();
        Assert.Equal("CheckIn", Action(await h.Attendance(Utc(D, 18, 5)).Scan(h.Poster(accuracy: 30, mock: false))));
        Assert.True(IsKept(await h.Attendance(Utc(D, 18, 10)).Scan(h.Poster(takenUtc: Utc(D, 8, 55), photo: true))));
        var kept = Assert.Single(h.Kept());
        Assert.Equal(KeptScanReason.OutOfOrder, kept.Reason);
        var open = await h.Db.AttendanceRecords.SingleAsync(r => r.EmployeeId == h.WorkerId);
        open.CheckInPhotoKey = $"checkins/2026/10/06/{h.WorkerId}/{open.Id}.jpg";
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();
        var before = Assert.Single(h.Records());
        var queuedPhotos = h.Db.PendingPhotoUploads.Count();

        // Offered as this — not as the arrival alone (hours before it), not as the exit (it is before the stretch).
        var row = Assert.Single(Rows(await h.Desk(Utc(D, 18, 30)).KeptScans()));
        Assert.Equal((false, false, true), (Prop(row, "canCheckIn"), Prop(row, "canCheckOut"), Prop(row, "canCheckInAndOut")));

        var decided = await h.Desk(Utc(D, 18, 30)).KeptScanDecision(kept.Id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "08:55-də gəlib, internet yox idi"));
        Assert.IsType<OkObjectResult>(decided);

        var day = Assert.Single(h.Records());
        Assert.Equal(before.Id, day.Id);
        Assert.Equal((Utc(D, 8, 55), (DateTime?)Utc(D, 18, 5)), (day.CheckInAtUtc!.Value, day.CheckOutAtUtc));
        Assert.Null(day.VoidedAtUtc);
        Assert.Equal(h.AdminId, day.ManualByEmployeeId);
        // The stretch keeps its own photo, as «Giriş et» does; no second one is queued.
        Assert.Equal(before.CheckInPhotoKey, day.CheckInPhotoKey);
        Assert.Equal(queuedPhotos, h.Db.PendingPhotoUploads.Count());
        // The arrival is the kept scan: where it stood, how sure, sent from the queue.
        Assert.Equal((kept.Latitude, kept.Longitude), (day.CheckInLatitude!.Value, day.CheckInLongitude!.Value));
        Assert.Equal((kept.AccuracyMeters, kept.MockLocation), (day.CheckInAccuracyMeters, day.CheckInMockLocation));
        Assert.Equal((true, (DateTime?)kept.ReceivedAtUtc), (day.WasOffline, day.CheckInReceivedAtUtc));
        // The exit is the recorded arrival: what that live scan carried.
        Assert.Equal((30, (bool?)false), (day.CheckOutAccuracyMeters, day.CheckOutMockLocation));
        Assert.Equal((before.CheckInAccuracyMeters, before.CheckInMockLocation), (day.CheckOutAccuracyMeters, day.CheckOutMockLocation));
        Assert.Null(day.CheckOutReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.None, day.CheckOutOfflineFlags);

        var settled = Assert.Single(h.Kept());
        Assert.Equal((KeptScanResolution.CheckInAndOut, (Guid?)day.Id, (Guid?)h.AdminId),
            (settled.Resolution, settled.ResultRecordId, settled.ResolvedByEmployeeId));
        Assert.Null(settled.Photo);
        Assert.Single(h.Db.AuditLogs.AsNoTracking(), a => a.EventType == AuditEventType.RecordEditedByAdmin
                                                          && a.Reason!.Contains($"kept scan {kept.Id} → CheckInAndOut"));
        Assert.Empty(Rows(await h.Desk(Utc(D, 18, 31)).KeptScans()));

        // Decided once: a second decision finds it decided.
        var again = await h.Desk(Utc(D, 18, 31)).KeptScanDecision(kept.Id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "təkrar"));
        Assert.Equal(StatusCodes.Status409Conflict, Status(again));
        Assert.Equal("AlreadyResolved", Error(again));
    }

    [Fact]
    public async Task Across_a_night_the_evening_is_written_from_the_kept_arrival_and_the_morning_record_is_set_aside()
    {
        // A night worker (20:00–08:00). Their 19:58 arrival was queued; their 08:02 exit went live first and, nothing
        // being open, was written as the next morning's arrival. The 19:58 tap, sent at 08:10, is kept beside it.
        using var h = new Branches(new TimeOnly(20, 0), new TimeOnly(8, 0));
        var morning = h.AddRecord(D1, Utc(D1, 8, 2), accuracy: 25, mock: false);
        var kept = h.AddKept(D, Utc(D, 19, 58), KeptScanReason.OutOfOrder, morning.Id, receivedAt: Utc(D1, 8, 10),
            accuracy: 9, mock: false, flags: OfflineScanFlags.LateSync);

        var row = Assert.Single(Rows(await h.Desk(Utc(D1, 9)).KeptScans()));
        Assert.Equal((false, true), (Prop(row, "canCheckIn"), Prop(row, "canCheckInAndOut")));

        const string reason = "Axşam 19:58-də gəlib, səhər 08:02-də çıxıb";
        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 9)).KeptScanDecision(kept.Id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, reason)));

        var records = h.Records();
        Assert.Equal(2, records.Count);
        // The night, on the evening's day, from the kept arrival to the recorded one.
        var night = records.Single(r => r.Id != morning.Id);
        Assert.Equal((D, Utc(D, 19, 58), (DateTime?)Utc(D1, 8, 2)), (night.AttendanceDate, night.CheckInAtUtc!.Value, night.CheckOutAtUtc));
        Assert.Equal((h.BranchB, (Guid?)h.AdminId), (night.LocationId, night.ManualByEmployeeId));
        Assert.Null(night.VoidedAtUtc);
        Assert.Equal((9, (bool?)false, true), (night.CheckInAccuracyMeters, night.CheckInMockLocation, night.WasOffline));
        Assert.Equal(((DateTime?)Utc(D1, 8, 10), OfflineScanFlags.LateSync), (night.CheckInReceivedAtUtc, night.CheckInOfflineFlags));
        Assert.Equal((25, (bool?)false), (night.CheckOutAccuracyMeters, night.CheckOutMockLocation));
        Assert.Null(night.CheckOutReceivedAtUtc);
        // Its arrival selfie is the kept scan's, queued for the upload worker under the new stretch.
        var upload = Assert.Single(h.Db.PendingPhotoUploads.AsNoTracking());
        Assert.Equal((night.Id, h.WorkerId), (upload.RecordId, upload.EmployeeId));
        Assert.Equal(Selfie, upload.Bytes);

        // The morning record: set aside by the person deciding, with the decision's reason — closed at its own arrival
        // so it holds no open slot; its row and photo stay.
        var aside = records.Single(r => r.Id == morning.Id);
        Assert.NotNull(aside.VoidedAtUtc);
        Assert.Equal(((Guid?)h.AdminId, reason), (aside.VoidedByEmployeeId, aside.VoidReason));
        Assert.Equal(aside.CheckInAtUtc, aside.CheckOutAtUtc);
        Assert.Equal(morning.CheckInPhotoKey, aside.CheckInPhotoKey);

        var settled = Assert.Single(h.Kept());
        Assert.Equal((KeptScanResolution.CheckInAndOut, (Guid?)night.Id), (settled.Resolution, settled.ResultRecordId));
        Assert.Null(settled.Photo);
        // One audit line says both.
        var line = Assert.Single(h.Db.AuditLogs.AsNoTracking(), a => a.EventType == AuditEventType.RecordEditedByAdmin);
        Assert.Contains($"kept scan {kept.Id} → CheckInAndOut", line.Reason);
        Assert.Contains($"record {morning.Id} 2026-10-07", line.Reason);
        Assert.Contains("ləğv edildi", line.Reason);

        // That evening the person comes in again: a new night opens, nothing in the way.
        Assert.Equal("CheckIn", Action(await h.Attendance(Utc(D1, 19, 55)).Scan(h.Poster())));
        var live = h.Records().Where(r => r.VoidedAtUtc == null).ToList();
        Assert.Equal(2, live.Count);
        Assert.Equal((D1, (DateTime?)null), (live[1].AttendanceDate, live[1].CheckOutAtUtc));
    }

    [Fact]
    public async Task Check_in_and_out_is_refused_for_a_closed_stretch_and_the_kept_scan_waits()
    {
        using var h = new Branches();
        Assert.Equal("CheckIn", Action(await h.Attendance(Utc(D, 8)).Scan(h.Poster())));
        Assert.Equal("CheckOut", Action(await h.Attendance(Utc(D, 17)).Scan(h.Poster())));
        Assert.Equal("OutOfOrder", Error(await h.Attendance(Utc(D, 20)).Scan(h.Poster(takenUtc: Utc(D, 7, 40)))));
        var kept = Assert.Single(h.Kept());
        Assert.Equal(false, Prop(Assert.Single(Rows(await h.Desk(Utc(D, 21)).KeptScans())), "canCheckInAndOut"));

        await RefusedAsync(h, kept.Id, StatusCodes.Status409Conflict, "RecordNotOpen");
    }

    [Fact]
    public async Task Check_in_and_out_is_refused_for_a_scan_after_the_recorded_arrival()
    {
        using var h = new Branches();
        Assert.Equal("CheckIn", Action(await h.Attendance(Utc(D, 8)).Scan(h.Poster())));
        Assert.True(IsKept(await h.Attendance(Utc(D, 12)).Scan(h.Poster(takenUtc: Utc(D, 9, 30)))));
        var kept = Assert.Single(h.Kept());
        Assert.Equal(KeptScanReason.EarlyExitUnconfirmed, kept.Reason);
        Assert.Equal(false, Prop(Assert.Single(Rows(await h.Desk(Utc(D, 13)).KeptScans())), "canCheckInAndOut"));

        await RefusedAsync(h, kept.Id, StatusCodes.Status400BadRequest, "ScanNotBeforeArrival");
    }

    [Fact]
    public async Task Check_in_and_out_is_refused_beyond_one_stretchs_reach()
    {
        // 28 and a half hours from the kept scan to the recorded arrival: no stretch is that long.
        using var h = new Branches();
        var open = h.AddRecord(D1, Utc(D1, 13));
        var kept = h.AddKept(D, Utc(D, 8, 30), KeptScanReason.OutOfOrder, open.Id);
        Assert.Equal(false, Prop(Assert.Single(Rows(await h.Desk(Utc(D1, 14)).KeptScans())), "canCheckInAndOut"));

        await RefusedAsync(h, kept.Id, StatusCodes.Status400BadRequest, ManualTimeRules.SpanTooLong);
    }

    [Fact]
    public async Task Check_in_and_out_is_refused_for_a_voided_record_and_for_none()
    {
        using var h = new Branches();
        var voided = h.AddRecord(D, Utc(D, 18, 5));
        voided.VoidedAtUtc = Utc(D, 18, 20);
        voided.VoidReason = "Saxta";
        await h.Db.SaveChangesAsync();
        var beside = h.AddKept(D, Utc(D, 8, 55), KeptScanReason.OutOfOrder, voided.Id);
        await RefusedAsync(h, beside.Id, StatusCodes.Status409Conflict, "AlreadyVoided");

        var alone = h.AddKept(D, Utc(D, 9, 10), KeptScanReason.OutOfOrder, related: null);
        await RefusedAsync(h, alone.Id, StatusCodes.Status409Conflict, "RelatedRecordMissing");
    }

    /// <summary>The decision refused as said, and nothing moved: the kept scan still waits with what it carried, the records are
    /// as they were.</summary>
    private static async Task RefusedAsync(Branches h, Guid keptId, int status, string error)
    {
        var records = h.Records();
        var photo = h.Kept().Single(k => k.Id == keptId).Photo;
        var answer = await h.Desk(Utc(D1, 18)).KeptScanDecision(keptId,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "Gəliş idi"));
        Assert.Equal((status, error), (Status(answer)!.Value, Error(answer)!));
        var kept = h.Kept().Single(k => k.Id == keptId);
        Assert.Null(kept.ResolvedAtUtc);
        Assert.Equal(photo, kept.Photo);
        Assert.Equal(records.Select(r => (r.Id, r.CheckInAtUtc, r.CheckOutAtUtc, r.VoidedAtUtc)),
            h.Records().Select(r => (r.Id, r.CheckInAtUtc, r.CheckOutAtUtc, r.VoidedAtUtc)));
    }

    // ─── an exit decided from a scan carries the scan (AUD-22) ──────────────────────────────────────

    [Fact]
    public async Task An_exit_decided_from_a_kept_scan_carries_its_accuracy_mock_mark_and_offline_receipt()
    {
        using var h = new Branches();
        Assert.Equal("CheckIn", Action(await h.Attendance(Utc(D, 8)).Scan(h.Poster())));
        Assert.True(IsKept(await h.Attendance(Utc(D, 12)).Scan(h.Poster(takenUtc: Utc(D, 9, 30), accuracy: 40))));
        var kept = await h.Db.KeptScans.SingleAsync();
        // What an Android phone with a skewed clock would also have said about that tap.
        kept.MockLocation = true;
        kept.OfflineFlags = OfflineScanFlags.ClockSkew;
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 9)).KeptScanDecision(kept.Id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckOut, null, "Xəstələnib, 09:30-da çıxıb")));

        var day = Assert.Single(h.Records());
        Assert.Equal(Utc(D, 9, 30), day.CheckOutAtUtc);
        Assert.Equal((40, (bool?)true), (day.CheckOutAccuracyMeters, day.CheckOutMockLocation));
        Assert.Equal(((DateTime?)Utc(D, 12), OfflineScanFlags.ClockSkew, true),
            (day.CheckOutReceivedAtUtc, day.CheckOutOfflineFlags, day.WasOffline));
        // The arrival was live and stays so.
        Assert.Null(day.CheckInReceivedAtUtc);
    }

    /// <summary>A stretch from 08:00 whose exit was deferred: the first exit scan 17:05:42 (kept, offline, sure to 33 m,
    /// a mock mark, a skewed clock), a later one at 17:40 (kept beside it), and an unrelated tap in the same minute as the
    /// first, kept for another reason.</summary>
    private static (AttendanceRecord Record, KeptScan First, KeptScan Later, KeptScan Other) Deferred(Branches h)
    {
        var first = Utc(D, 17, 5).AddSeconds(42);
        var record = h.AddRecord(D, Utc(D, 8));
        record.ReviewReason = AttendanceReview.CheckOutDeferred;
        record.ProposedCheckOutAtUtc = first;
        h.Db.SaveChanges();
        var k1 = h.AddKept(D, first, KeptScanReason.CheckOutDeferred, record.Id, receivedAt: Utc(D, 18), accuracy: 33,
            mock: true, flags: OfflineScanFlags.ClockSkew);
        var k2 = h.AddKept(D, Utc(D, 17, 40), KeptScanReason.DeferredAgain, record.Id, offline: false, accuracy: 8);
        var k3 = h.AddKept(D, Utc(D, 17, 5).AddSeconds(10), KeptScanReason.InsideDay, record.Id, offline: false, accuracy: 5);
        h.Db.ChangeTracker.Clear();
        return (record, k1, k2, k3);
    }

    [Fact]
    public async Task A_deferred_exit_closed_at_its_kept_scans_minute_takes_what_the_scan_carried_and_settles_that_scan_only()
    {
        using var h = new Branches();
        var (record, first, later, other) = Deferred(h);

        // The review screen sends the time to the minute.
        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 9)).ResolveReview(record.Id,
            new ReviewDecisionRequest(ReviewDecisionRequest.CheckOut, Utc(D, 17, 5), "17:05-də çıxıb")));

        var day = Assert.Single(h.Records());
        Assert.Equal(Utc(D, 17, 5), day.CheckOutAtUtc);
        Assert.NotNull(day.ReviewResolvedAtUtc);
        Assert.Equal((33, (bool?)true), (day.CheckOutAccuracyMeters, day.CheckOutMockLocation));
        Assert.Equal(((DateTime?)Utc(D, 18), OfflineScanFlags.ClockSkew, true),
            (day.CheckOutReceivedAtUtc, day.CheckOutOfflineFlags, day.WasOffline));

        var kept = h.Kept().ToDictionary(k => k.Id);
        var settled = kept[first.Id];
        Assert.Equal((KeptScanResolution.CheckOut, (Guid?)record.Id, (Guid?)h.AdminId),
            (settled.Resolution, settled.ResultRecordId, settled.ResolvedByEmployeeId));
        Assert.NotNull(settled.ResolvedAtUtc);
        Assert.Null(settled.Photo);
        Assert.StartsWith("Qərar «Yoxlama gözləyən qeydlər»də verildi", settled.ResolutionNote);
        Assert.EndsWith("17:05-də çıxıb", settled.ResolutionNote);
        // The later exit and the unrelated tap still wait for a person, selfies and all.
        foreach (var id in new[] { later.Id, other.Id })
        {
            Assert.Null(kept[id].ResolvedAtUtc);
            Assert.Equal(Selfie, kept[id].Photo);
        }
        Assert.Equal(2, Rows(await h.Desk(Utc(D1, 9, 5)).KeptScans()).Count);
        Assert.Single(h.Db.AuditLogs.AsNoTracking(), a => a.EventType == AuditEventType.RecordEditedByAdmin
                                                          && a.Reason!.Contains($"kept scan {first.Id} → CheckOut"));
    }

    [Fact]
    public async Task A_deferred_exit_closed_at_a_later_kept_scan_takes_that_one()
    {
        using var h = new Branches();
        var (record, first, later, _) = Deferred(h);

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 9)).ResolveReview(record.Id,
            new ReviewDecisionRequest(ReviewDecisionRequest.CheckOut, Utc(D, 17, 40), "17:40-da çıxıb")));

        var day = Assert.Single(h.Records());
        Assert.Equal((8, (DateTime?)null, OfflineScanFlags.None), (day.CheckOutAccuracyMeters, day.CheckOutReceivedAtUtc, day.CheckOutOfflineFlags));
        var kept = h.Kept().ToDictionary(k => k.Id);
        Assert.Equal(KeptScanResolution.CheckOut, kept[later.Id].Resolution);
        Assert.Null(kept[first.Id].ResolvedAtUtc);
    }

    [Theory]
    [InlineData(ReviewDecisionRequest.CheckOut)]
    [InlineData(ReviewDecisionRequest.Dismiss)]
    public async Task A_deferred_exit_closed_at_another_time_or_dismissed_leaves_its_kept_scans_waiting(string outcome)
    {
        using var h = new Branches();
        var (record, _, _, _) = Deferred(h);

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 9)).ResolveReview(record.Id,
            new ReviewDecisionRequest(outcome, outcome == ReviewDecisionRequest.CheckOut ? Utc(D, 17, 20) : null, "Yoxlandı")));

        var day = Assert.Single(h.Records());
        Assert.Null(day.CheckOutAccuracyMeters);
        Assert.Null(day.CheckOutReceivedAtUtc);
        Assert.All(h.Kept(), k => Assert.Null(k.ResolvedAtUtc));
        Assert.Equal(3, Rows(await h.Desk(Utc(D1, 9, 5)).KeptScans()).Count);
    }

    // ─── stubs ────────────────────────────────────────────────────────────────────────────────────────

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class RecordingPhotos : IPhotoStorageService
    {
        public List<string> Deleted { get; } = [];

        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) =>
            Task.FromResult($"checkins/2026/10/06/{e}/{r}.jpg");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) =>
            Task.FromResult($"reference/{e}/{Guid.NewGuid():N}.jpg");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult($"avatars/{e}.jpg");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) =>
            Task.FromResult($"fieldwork/{t}/{v}.jpg");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult($"https://r2/{key}");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;

        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
        {
            Deleted.AddRange(keys);
            return Task.FromResult(keys.Count);
        }
    }

    private sealed class NoFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class NoFace : IFaceMatchService
    {
        public bool Enabled => false;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(-1);
    }
}
