using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The kept scans after the independent audit of 09.12.2026, on a real PostgreSQL — what only a real database decides:
/// the tenant filter between two companies on one server, the foreign keys a company's deletion meets, the person's
/// advisory lock between two decisions and between a decision and a scan, the «one open stretch a day» index a decision
/// across a night must leave room under, and the queries as Npgsql translates them. Company T is the rig's; company U is
/// <see cref="PgScanRig.OtherTenantId"/>.
/// </summary>
public class AuditFixKeptPgTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    /// <summary>A Tuesday in the past, and the day after (the scans carry their own clock).</summary>
    private static readonly DateOnly Day = new(2026, 10, 6);
    private static readonly DateOnly Next = Day.AddDays(1);
    private static readonly byte[] Selfie = [0xFF, 0xD8, 0xFF, 0xE0, 4, 4, 4, 4];

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode ?? (r as StatusCodeResult)?.StatusCode;

    private static List<object> Rows(IActionResult r) =>
        Assert.IsAssignableFrom<System.Collections.IEnumerable>(Assert.IsType<OkObjectResult>(r).Value!).Cast<object>().ToList();

    private static async Task<T[]> TogetherAsync<T>(params Func<Task<T>>[] requests)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = requests.Select(r => Task.Run(async () => { await gate.Task; return await r(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(running);
    }

    private static AppDbContext OtherDb(PgScanRig rig)
    {
        var tenant = new TenantContext();
        tenant.Resolve(PgScanRig.OtherTenantId);
        return rig.Database.Context(tenant);
    }

    private static async Task<Guid> AddPersonAsync(PgScanRig rig, EmployeeRole role, params Guid[] managed)
    {
        var id = Guid.NewGuid();
        await using var db = rig.Db();
        db.Employees.Add(new Employee
        {
            Id = id, TenantId = PgScanRig.TenantId, FullName = role.ToString(), Email = $"{id:N}@t.local",
            LocationId = rig.LocationId, Role = role, IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow,
        });
        foreach (var branch in managed)
            db.ManagedLocations.Add(new ManagedLocation { TenantId = PgScanRig.TenantId, EmployeeId = id, LocationId = branch });
        await db.SaveChangesAsync();
        return id;
    }

    private static Task<Guid> AddAdminAsync(PgScanRig rig) => AddPersonAsync(rig, EmployeeRole.Admin);

    /// <summary>The rig's person on a shift of their own, every day a working day.</summary>
    private static async Task ShiftAsync(PgScanRig rig, TimeOnly start, TimeOnly end)
    {
        await using var db = rig.Db();
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Növbə", ShiftStart = start, ShiftEnd = end,
            LateThresholdMinutes = 15, WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Schedules.Add(schedule);
        (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = schedule.Id;
        await db.SaveChangesAsync();
    }

    private static async Task<AttendanceRecord> AddRecordAsync(PgScanRig rig, DateOnly date, DateTime checkIn,
        DateTime? checkOut = null, int? accuracy = 20, Action<AttendanceRecord>? also = null)
    {
        var record = new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
            AttendanceDate = date, CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut, Status = AttendanceStatus.OnTime,
            CheckInLatitude = PgScanRig.Lat, CheckInLongitude = PgScanRig.Lng, CheckInAccuracyMeters = accuracy,
        };
        also?.Invoke(record);
        await using var db = rig.Db();
        db.AttendanceRecords.Add(record);
        await db.SaveChangesAsync();
        return record;
    }

    private static async Task<KeptScan> AddKeptAsync(PgScanRig rig, DateOnly date, DateTime scanAt, string reason, Guid? related,
        bool offline = true, DateTime? receivedAt = null, int? accuracy = 12, bool? mock = null,
        OfflineScanFlags flags = OfflineScanFlags.None)
    {
        var kept = new KeptScan
        {
            TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId, AttendanceDate = date,
            ScanAtUtc = scanAt, ReceivedAtUtc = receivedAt ?? scanAt, Offline = offline, OfflineFlags = flags,
            Latitude = PgScanRig.Lat, Longitude = PgScanRig.Lng, AccuracyMeters = accuracy, MockLocation = mock,
            Reason = reason, RelatedRecordId = related, Photo = Selfie,
        };
        await using var db = rig.Db();
        db.KeptScans.Add(kept);
        await db.SaveChangesAsync();
        return kept;
    }

    /// <summary>Company U: a branch, a person, and one kept scan carrying a selfie, received <paramref name="daysAgo"/> ago.</summary>
    private static async Task<(Guid EmployeeId, Guid LocationId, Guid KeptId)> OtherCompanyKeptScanAsync(PgScanRig rig, int daysAgo = 1)
    {
        await using var u = OtherDb(rig);
        var location = new Location
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.OtherTenantId, Name = "U-filial", Latitude = PgScanRig.Lat,
            Longitude = PgScanRig.Lng, RadiusMeters = 150, ShiftStart = new TimeOnly(8, 0), ShiftEnd = new TimeOnly(17, 0),
            LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
        };
        var person = new Employee
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.OtherTenantId, FullName = "U işçisi", Email = $"{Guid.NewGuid():N}@u.local",
            LocationId = location.Id, Role = EmployeeRole.Employee, IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow,
        };
        var kept = new KeptScan
        {
            EmployeeId = person.Id, LocationId = location.Id, AttendanceDate = Day,
            ScanAtUtc = DateTime.UtcNow.AddDays(-daysAgo), ReceivedAtUtc = DateTime.UtcNow.AddDays(-daysAgo),
            Reason = KeptScanReason.AfterDayClosed, Photo = Selfie,
        };
        u.Locations.Add(location);
        u.Employees.Add(person);
        u.KeptScans.Add(kept);                                  // TenantId stamped from U's context
        await u.SaveChangesAsync();
        Assert.Equal(PgScanRig.OtherTenantId, kept.TenantId);
        return (person.Id, location.Id, kept.Id);
    }

    private static AdminAttendanceController Desk(AppDbContext db, Guid callerId, DateTime nowUtc, string role = "Admin") =>
        new(db, new NoSummary(), new NoFaceQueue(), new RecordingPhotos(), NullLogger<AdminAttendanceController>.Instance,
            new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(nowUtc))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", callerId.ToString()), new Claim("role", role)], "test")),
                },
            },
        };

    // ─── another company's kept scans ───────────────────────────────────────────────────────────────

    [PgFact]
    public async Task PG_a_kept_scan_of_another_company_is_unreachable_from_this_companys_desk()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var adminId = await AddAdminAsync(rig);
        var managerId = await AddPersonAsync(rig, EmployeeRole.Manager, rig.LocationId);
        var other = await OtherCompanyKeptScanAsync(rig);
        var now = DateTime.UtcNow;

        await using (var db = rig.Db())
        {
            // Not found before any rule is asked — the same answer as a selfie that is not there.
            var photo = await Desk(db, adminId, now).KeptScanPhoto(other.KeptId);
            Assert.Equal(StatusCodes.Status404NotFound, Status(photo));
            Assert.Equal("PhotoNotFound", PgScanRig.Error(photo));
        }
        await using (var db = rig.Db())
        {
            var decision = await Desk(db, adminId, now)
                .KeptScanDecision(other.KeptId, new KeptScanDecisionRequest("NewStretch", now.AddMinutes(-5), "başqa şirkət"));
            Assert.Equal(StatusCodes.Status404NotFound, Status(decision));
            Assert.Equal("KeptScanNotFound", PgScanRig.Error(decision));
        }
        await using (var db = rig.Db())
        {
            Assert.Empty(Rows(await Desk(db, adminId, now).KeptScans()));
            Assert.False(await db.KeptScans.AnyAsync(k => k.Id == other.KeptId));
        }
        await using (var db = rig.Db())
            Assert.Empty(Rows(await Desk(db, managerId, now, "Manager").KeptScans()));
        await using (var u = OtherDb(rig))
        {
            var kept = await u.KeptScans.AsNoTracking().SingleAsync();
            Assert.Null(kept.ResolvedAtUtc);
            Assert.Equal(Selfie, kept.Photo);
        }
    }

    [PgFact]
    public async Task PG_the_kept_photo_purge_in_one_companys_scope_leaves_the_others_and_the_job_clears_each()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var other = await OtherCompanyKeptScanAsync(rig, daysAgo: 100);
        await AddKeptAsync(rig, Day, DateTime.UtcNow.AddDays(-100), KeptScanReason.AfterDayClosed, null, offline: false);

        // The job's own statement, in T's scope (DataRetentionJob: Photo != null && ReceivedAtUtc < now - 90 d).
        await using (var db = rig.Db())
        {
            var cleared = await db.KeptScans
                .Where(k => k.Photo != null && k.ReceivedAtUtc < DateTime.UtcNow.AddDays(-90))
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.Photo, (byte[]?)null));
            Assert.Equal(1, cleared);
        }
        await using (var u = OtherDb(rig))
            Assert.Equal(Selfie, (await u.KeptScans.AsNoTracking().SingleAsync(k => k.Id == other.KeptId)).Photo);

        // The job, as production runs it (a scope per company): U's old selfie goes too.
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped(sp => rig.Database.Context(sp.GetRequiredService<TenantContext>()));
        await using var provider = services.BuildServiceProvider();
        await new DataRetentionJob(provider.GetRequiredService<IServiceScopeFactory>(),
            new AppOptions { TimeZone = "Asia/Baku" }, NullLogger<DataRetentionJob>.Instance).RunOnceAsync(CancellationToken.None);
        await using (var u = OtherDb(rig))
            Assert.Null((await u.KeptScans.AsNoTracking().SingleAsync(k => k.Id == other.KeptId)).Photo);
    }

    [PgFact]
    public async Task PG_a_new_stretch_queues_the_kept_selfie_under_the_same_company_person_and_record()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var adminId = await AddAdminAsync(rig);
        await ShiftAsync(rig, new TimeOnly(8, 0), new TimeOnly(17, 0));
        await AddRecordAsync(rig, Day, Utc(Day, 8), Utc(Day, 17));
        await using (var db = rig.Db())
        {
            var answer = await rig.Controller(db, Utc(Day, 19))
                .Scan(rig.Scan(Guid.NewGuid(), photoBase64: "data:image/jpeg;base64," + Convert.ToBase64String(Selfie)));
            Assert.Equal(true, PgScanRig.Field(answer, "kept"));
        }
        Guid keptId;
        await using (var db = rig.Db())
            keptId = (await db.KeptScans.SingleAsync()).Id;

        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, adminId, Utc(Next, 9))
                .KeptScanDecision(keptId, new KeptScanDecisionRequest("NewStretch", Utc(Day, 22), "Axşam növbəsi")));

        await using var check = rig.Db();
        var kept = await check.KeptScans.AsNoTracking().SingleAsync();
        Assert.Null(kept.Photo);
        var record = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == kept.ResultRecordId);
        var pending = await check.PendingPhotoUploads.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal((PgScanRig.TenantId, rig.EmployeeId, record.Id), (pending.TenantId, pending.EmployeeId, pending.RecordId));
        Assert.Equal((PgScanRig.TenantId, rig.EmployeeId), (record.TenantId, record.EmployeeId));
        Assert.Equal(Selfie, pending.Bytes);
    }

    // ─── a company whose only history is kept scans (AUD-08) ─────────────────────────────────────────

    private sealed class Jwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid by, bool readOnly = false) => "imp";
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    [PgFact]
    public async Task PG_a_company_whose_only_history_is_kept_scans_is_refused_by_the_console_and_keeps_everything()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var operatorId = await AddAdminAsync(rig);                    // the operator's own row lives in company T
        var other = await OtherCompanyKeptScanAsync(rig);
        await using (var db = rig.Db())
        {
            (await db.Tenants.SingleAsync(t => t.Id == PgScanRig.OtherTenantId)).IsActive = false;   // «Söndür» first
            await db.SaveChangesAsync();
        }

        var tenant = new TenantContext();
        tenant.Resolve(PgScanRig.TenantId);
        await using var console = rig.Database.Context(tenant);
        var photos = new RecordingPhotos();
        var controller = new SuperAdminController(console, tenant, new Hasher(), new Jwt(),
            new AppOptions
            {
                TimeZone = "Asia/Baku",
                SuperAdminEmployeeIds = operatorId.ToString(),
                FullOperatorEmployeeIds = operatorId.ToString(),
            },
            photos)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("sub", operatorId.ToString()),
                        new Claim("role", nameof(EmployeeRole.Admin)),
                        new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue),
                    ], "test")),
                },
            },
        };

        // What the console shows before the button: not deletable, history — the kept scan counted with the scans.
        var preview = Assert.IsType<OkObjectResult>(await controller.TenantDeletable(PgScanRig.OtherTenantId)).Value!;
        Assert.Equal(false, preview.GetType().GetProperty("canDelete")!.GetValue(preview));
        Assert.Equal("TenantHasHistory", preview.GetType().GetProperty("reason")!.GetValue(preview));
        var usage = preview.GetType().GetProperty("usage")!.GetValue(preview)!;
        Assert.Equal(1, usage.GetType().GetProperty("records")!.GetValue(usage));

        var result = await controller.DeleteTenant(PgScanRig.OtherTenantId, new DeleteTenantRequest("U"));
        Assert.Equal(StatusCodes.Status409Conflict, Status(result));
        Assert.Equal("TenantHasHistory", PgScanRig.Error(result));

        // Nothing went: the kept scan with its selfie, the person, the company; no photo removed from storage.
        await using (var u = OtherDb(rig))
        {
            var kept = await u.KeptScans.AsNoTracking().SingleAsync(k => k.Id == other.KeptId);
            Assert.Equal(Selfie, kept.Photo);
            Assert.True(await u.Employees.AnyAsync(e => e.Id == other.EmployeeId));
        }
        await using (var check = rig.Db())
            Assert.True(await check.Tenants.AnyAsync(t => t.Id == PgScanRig.OtherTenantId));
        Assert.Empty(photos.Deleted);
    }

    // ─── «Gəliş idi — qeyddəki giriş çıxışdır» under the lock (AUD-14) ──────────────────────────────

    [PgFact]
    public async Task PG_two_admins_deciding_check_in_and_out_at_once_write_it_once()
    {
        // The 18:05 live exit was written as the arrival; the queued 08:55 arrival is kept beside it. Both admins press
        // «Gəliş idi» at once: under the person's lock the second finds it decided. Several rounds.
        for (var round = 0; round < 4; round++)
        {
            await using var rig = await PgScanRig.CreateAsync();
            var adminA = await AddAdminAsync(rig);
            var adminB = await AddAdminAsync(rig);
            var open = await AddRecordAsync(rig, Day, Utc(Day, 18, 5), accuracy: 30);
            var kept = await AddKeptAsync(rig, Day, Utc(Day, 8, 55), KeptScanReason.OutOfOrder, open.Id,
                receivedAt: Utc(Day, 18, 10));

            var at = Utc(Day, 18, 30);
            await using var a = rig.Db();
            await using var b = rig.Db();
            var answers = await TogetherAsync(
                () => Desk(a, adminA, at).KeptScanDecision(kept.Id,
                    new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "08:55-də gəlib")),
                () => Desk(b, adminB, at).KeptScanDecision(kept.Id,
                    new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "08:55-də gəlib")));

            Assert.Equal(1, answers.Count(x => x is OkObjectResult));
            Assert.Equal(1, answers.Count(x => PgScanRig.Error(x) == "AlreadyResolved"));
            await using var check = rig.Db();
            var day = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.EmployeeId);
            Assert.Equal((Utc(Day, 8, 55), (DateTime?)Utc(Day, 18, 5)), (day.CheckInAtUtc!.Value, day.CheckOutAtUtc));
            Assert.Equal((12, 30), (day.CheckInAccuracyMeters, day.CheckOutAccuracyMeters));
            var settled = await check.KeptScans.AsNoTracking().SingleAsync();
            Assert.Equal((KeptScanResolution.CheckInAndOut, (Guid?)day.Id), (settled.Resolution, settled.ResultRecordId));
            Assert.Equal(1, await check.AuditLogs.CountAsync(l => l.EventType == AuditEventType.RecordEditedByAdmin));
        }
    }

    [PgFact]
    public async Task PG_across_a_night_the_decision_leaves_the_day_one_open_slot_and_the_evening_opens_a_new_night()
    {
        // A night worker (20:00–08:00): the 08:02 exit went live first and was written as the next morning's arrival;
        // the 19:58 arrival, queued, is kept beside it. «Gəliş idi»: the evening's stretch on its day, the morning set
        // aside — closed, so the «one open stretch a day» index has room for tonight's arrival.
        await using var rig = await PgScanRig.CreateAsync();
        var admin = await AddAdminAsync(rig);
        await ShiftAsync(rig, new TimeOnly(20, 0), new TimeOnly(8, 0));
        var morning = await AddRecordAsync(rig, Next, Utc(Next, 8, 2), accuracy: 25);
        var kept = await AddKeptAsync(rig, Day, Utc(Day, 19, 58), KeptScanReason.OutOfOrder, morning.Id,
            receivedAt: Utc(Next, 8, 10), accuracy: 9, flags: OfflineScanFlags.LateSync);

        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, admin, Utc(Next, 9)).KeptScanDecision(kept.Id,
                new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "Axşam gəlib, səhər çıxıb")));

        await using (var check = rig.Db())
        {
            var records = await check.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId).ToListAsync();
            Assert.Equal(2, records.Count);
            var night = records.Single(r => r.Id != morning.Id);
            Assert.Equal((Day, Utc(Day, 19, 58), (DateTime?)Utc(Next, 8, 2)),
                (night.AttendanceDate, night.CheckInAtUtc!.Value, night.CheckOutAtUtc));
            Assert.Equal((9, 25, OfflineScanFlags.LateSync), (night.CheckInAccuracyMeters, night.CheckOutAccuracyMeters, night.CheckInOfflineFlags));
            var aside = records.Single(r => r.Id == morning.Id);
            Assert.Equal(((Guid?)admin, aside.CheckInAtUtc), (aside.VoidedByEmployeeId, aside.CheckOutAtUtc));
            Assert.NotNull(aside.VoidedAtUtc);
            var pending = await check.PendingPhotoUploads.IgnoreQueryFilters().AsNoTracking().SingleAsync();
            Assert.Equal((PgScanRig.TenantId, rig.EmployeeId, night.Id), (pending.TenantId, pending.EmployeeId, pending.RecordId));
            Assert.Equal((KeptScanResolution.CheckInAndOut, (Guid?)night.Id),
                (await check.KeptScans.AsNoTracking().Select(k => new { k.Resolution, k.ResultRecordId }).SingleAsync()) is var s
                    ? (s.Resolution, s.ResultRecordId) : default);
        }

        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(Next, 19, 55)).Scan(rig.Scan(Guid.NewGuid()))));
        await using (var check = rig.Db())
        {
            var open = await check.AttendanceRecords.AsNoTracking()
                .Where(r => r.EmployeeId == rig.EmployeeId && r.CheckOutAtUtc == null).ToListAsync();
            var tonight = Assert.Single(open);
            Assert.Equal((Next, (DateTime?)null), (tonight.AttendanceDate, tonight.VoidedAtUtc));
        }
    }

    [PgFact]
    public async Task PG_a_decision_across_a_night_and_the_persons_evening_scan_at_once_never_leave_two_open_and_lose_nothing()
    {
        // The admin decides «Gəliş idi» at 19:55 while the person taps in for tonight. Either order is whole: the
        // decision first — the morning is set aside and the tap opens tonight; the tap first — what the scan path did with
        // the open morning stands, and the decision is refused by name with the kept scan still waiting. Never two open
        // stretches on a day, never the tap lost. Several rounds.
        for (var round = 0; round < 4; round++)
        {
            await using var rig = await PgScanRig.CreateAsync();
            var admin = await AddAdminAsync(rig);
            await ShiftAsync(rig, new TimeOnly(20, 0), new TimeOnly(8, 0));
            var morning = await AddRecordAsync(rig, Next, Utc(Next, 8, 2), accuracy: 25);
            var kept = await AddKeptAsync(rig, Day, Utc(Day, 19, 58), KeptScanReason.OutOfOrder, morning.Id,
                receivedAt: Utc(Next, 8, 10));

            await using var desk = rig.Db();
            await using var phone = rig.Db();
            var answers = await TogetherAsync(
                () => Desk(desk, admin, Utc(Next, 19, 55)).KeptScanDecision(kept.Id,
                    new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "Axşam gəlib, səhər çıxıb")),
                () => rig.Controller(phone, Utc(Next, 19, 55)).Scan(rig.Scan(Guid.NewGuid())));

            await using var check = rig.Db();
            var records = await check.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId).ToListAsync();
            Assert.All(records.GroupBy(r => r.AttendanceDate), g => Assert.True(g.Count(r => r.CheckOutAtUtc == null) <= 1));
            Assert.True(records.Count(r => r.CheckOutAtUtc == null && r.VoidedAtUtc == null) <= 1);
            var tap = answers[1];
            Assert.True(PgScanRig.Action(tap) is "CheckIn" or "CheckOut" || PgScanRig.Field(tap, "kept") is true,
                $"the tap was answered {PgScanRig.Action(tap)} / {PgScanRig.Error(tap)}");
            var settled = await check.KeptScans.AsNoTracking().SingleAsync(k => k.Id == kept.Id);
            if (answers[0] is OkObjectResult)
            {
                Assert.Equal(KeptScanResolution.CheckInAndOut, settled.Resolution);
                var night = records.Single(r => r.Id == settled.ResultRecordId);
                Assert.Equal((Day, (DateTime?)Utc(Next, 8, 2)), (night.AttendanceDate, night.CheckOutAtUtc));
                Assert.NotNull(records.Single(r => r.Id == morning.Id).VoidedAtUtc);
            }
            else
            {
                Assert.Contains(PgScanRig.Error(answers[0]), new[] { "AlreadyVoided", "RecordNotOpen", "ScanNotBeforeArrival" });
                Assert.Null(settled.ResolvedAtUtc);
                Assert.Equal(Selfie, settled.Photo);
            }
        }
    }

    // ─── a deferred exit closed through its review (AUD-22) ──────────────────────────────────────────

    [PgFact]
    public async Task PG_a_deferred_exit_closed_at_its_kept_scans_minute_settles_that_scan_and_no_other()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var admin = await AddAdminAsync(rig);
        var first = Utc(Day, 17, 5).AddSeconds(42);
        var record = await AddRecordAsync(rig, Day, Utc(Day, 8), also: r =>
        {
            r.ReviewReason = AttendanceReview.CheckOutDeferred;
            r.ProposedCheckOutAtUtc = first;
        });
        var k1 = await AddKeptAsync(rig, Day, first, KeptScanReason.CheckOutDeferred, record.Id, receivedAt: Utc(Day, 18),
            accuracy: 33, mock: true, flags: OfflineScanFlags.ClockSkew);
        var k2 = await AddKeptAsync(rig, Day, Utc(Day, 17, 40), KeptScanReason.DeferredAgain, record.Id, offline: false, accuracy: 8);
        var k3 = await AddKeptAsync(rig, Day, Utc(Day, 17, 5).AddSeconds(10), KeptScanReason.InsideDay, record.Id, offline: false);

        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, admin, Utc(Next, 9)).ResolveReview(record.Id,
                new ReviewDecisionRequest(ReviewDecisionRequest.CheckOut, Utc(Day, 17, 5), "17:05-də çıxıb")));

        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == record.Id);
        Assert.Equal(Utc(Day, 17, 5), day.CheckOutAtUtc);
        Assert.Equal((33, (bool?)true, (DateTime?)Utc(Day, 18), OfflineScanFlags.ClockSkew),
            (day.CheckOutAccuracyMeters, day.CheckOutMockLocation, day.CheckOutReceivedAtUtc, day.CheckOutOfflineFlags));
        var kept = await check.KeptScans.AsNoTracking().ToDictionaryAsync(k => k.Id);
        Assert.Equal((KeptScanResolution.CheckOut, (Guid?)record.Id), (kept[k1.Id].Resolution, kept[k1.Id].ResultRecordId));
        Assert.Null(kept[k1.Id].Photo);
        Assert.Null(kept[k2.Id].ResolvedAtUtc);
        Assert.Null(kept[k3.Id].ResolvedAtUtc);
        Assert.Equal(Selfie, kept[k2.Id].Photo);
    }

    // ─── end to end: the scan path keeps it, the desk decides it (both halves of the fixes together) ─────────────

    private const string ScanSelfie = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDA==";

    private static object? Hint(object row, string name) => row.GetType().GetProperty(name)!.GetValue(row);

    [PgFact]
    public async Task S16_end_to_end_the_overtaken_night_arrival_is_kept_and_one_decision_makes_the_night_whole()
    {
        // The auditor's S16 through the real scan path and the real desk: a night worker (20:00–08:00) whose 19:50
        // arrival waited in the phone's queue while the 08:05 exit went out live.
        await using var rig = await PgScanRig.CreateAsync();
        var admin = await AddAdminAsync(rig);
        await ShiftAsync(rig, new TimeOnly(20, 0), new TimeOnly(8, 0));

        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(Next, 8, 5)).Scan(rig.Scan(Guid.NewGuid()))));
        IActionResult queued;
        await using (var db = rig.Db())
            queued = await rig.Controller(db, Utc(Next, 8, 6)).Scan(
                rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Utc(Day, 19, 50), photoBase64: ScanSelfie));
        Assert.Equal((409, "OutOfOrder", (object?)true, (object?)KeptScanReason.OutOfOrder),
            (Status(queued), PgScanRig.Error(queued), PgScanRig.Field(queued, "kept"), PgScanRig.Field(queued, "keptReason")));
        Guid morningId;
        await using (var check = rig.Db())
            morningId = (await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.EmployeeId)).Id;

        // The desk offers the one-click decision — and not «move the arrival», twelve hours away.
        object row;
        await using (var db = rig.Db())
            row = Assert.Single(Rows(await Desk(db, admin, Utc(Next, 9)).KeptScans()));
        Assert.Equal((true, false, (object?)morningId),
            ((bool)Hint(row, "canCheckInAndOut")!, (bool)Hint(row, "canCheckIn")!, Hint(Hint(row, "related")!, "recordId")));

        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, admin, Utc(Next, 9)).KeptScanDecision((Guid)Hint(row, "keptScanId")!,
                new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "Axşam gəlib, səhər çıxıb")));

        Guid nightId;
        await using (var check = rig.Db())
        {
            var records = await check.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId).ToListAsync();
            var night = Assert.Single(records, r => r.VoidedAtUtc == null);
            nightId = night.Id;
            Assert.Equal((Day, (DateTime?)Utc(Day, 19, 50), (DateTime?)Utc(Next, 8, 5)),
                (night.AttendanceDate, night.CheckInAtUtc, night.CheckOutAtUtc));
            var aside = Assert.Single(records, r => r.VoidedAtUtc != null);
            Assert.Equal((morningId, (Guid?)admin), (aside.Id, aside.VoidedByEmployeeId));
            var kept = await check.KeptScans.AsNoTracking().SingleAsync();
            Assert.Equal((KeptScanResolution.CheckInAndOut, (Guid?)night.Id), (kept.Resolution, kept.ResultRecordId));
            Assert.Equal(night.Id, (await check.PendingPhotoUploads.IgnoreQueryFilters().AsNoTracking().SingleAsync()).RecordId);
        }

        // That evening the next night starts as any night does, and closes in the morning.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(Next, 19, 55)).Scan(rig.Scan(Guid.NewGuid()))));
        await using (var db = rig.Db())
            Assert.Equal("CheckOut", PgScanRig.Action(await rig.Controller(db, Utc(Next.AddDays(1), 8, 2)).Scan(rig.Scan(Guid.NewGuid()))));
        await using (var check = rig.Db())
        {
            var live = await check.AttendanceRecords.AsNoTracking()
                .Where(r => r.EmployeeId == rig.EmployeeId && r.VoidedAtUtc == null).OrderBy(r => r.CheckInAtUtc).ToListAsync();
            Assert.Equal(new[] { nightId, live[1].Id }, live.Select(r => r.Id).ToArray());
            Assert.Equal((Next, (DateTime?)Utc(Next.AddDays(1), 8, 2)), (live[1].AttendanceDate, live[1].CheckOutAtUtc));
        }
    }

    [PgFact]
    public async Task AUD22_end_to_end_the_first_deferred_exit_chosen_on_the_review_carries_its_accuracy_and_mock_mark()
    {
        // A 24-hour duty 08:00–07:59 on a one-on, two-off rotation from Day; the scan the next day after noon is past the
        // handover margin, so the scan path defers it (AfterHandover) — and now keeps what it carried (AUD-22).
        await using var rig = await PgScanRig.CreateAsync();
        var admin = await AddAdminAsync(rig);
        await using (var db = rig.Db())
        {
            var location = await db.Locations.SingleAsync(l => l.Id == rig.LocationId);
            (location.ShiftStart, location.ShiftEnd, location.WorkDaysMask) = (new TimeOnly(8, 0), new TimeOnly(7, 59), 127);
            var e = await db.Employees.SingleAsync(x => x.Id == rig.EmployeeId);
            (e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor) = (3, 1, Day);
            await db.SaveChangesAsync();
        }
        // 08:45 — so the chosen 12:30 next day stays inside the 28 hours a hand-typed stretch may run (ManualTimeRules).
        var record = await AddRecordAsync(rig, Day, Utc(Day, 8, 45));

        await using (var db = rig.Db())
            Assert.Equal(AttendanceReview.CheckOutDeferred, PgScanRig.Action(await rig.Controller(db, Utc(Next, 12, 30)).Scan(
                rig.Scan(Guid.NewGuid(), photoBase64: ScanSelfie) with { Accuracy = 12, MockLocation = true })));
        await using (var db = rig.Db())
            Assert.Equal(AttendanceReview.CheckOutDeferred, PgScanRig.Action(await rig.Controller(db, Utc(Next, 12, 50)).Scan(
                rig.Scan(Guid.NewGuid()) with { Accuracy = 40 })));

        // The review: the first time proposed is chosen.
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, admin, Utc(Next, 14)).ResolveReview(record.Id,
                new ReviewDecisionRequest(ReviewDecisionRequest.CheckOut, Utc(Next, 12, 30), "12:30-da çıxıb")));

        await using (var check = rig.Db())
        {
            var closed = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == record.Id);
            Assert.Equal(((DateTime?)Utc(Next, 12, 30), (int?)12, (bool?)true),
                (closed.CheckOutAtUtc, closed.CheckOutAccuracyMeters, closed.CheckOutMockLocation));
            Assert.NotNull(closed.ReviewResolvedAtUtc);
            var kept = await check.KeptScans.AsNoTracking().OrderBy(k => k.ScanAtUtc).ToListAsync();
            Assert.Equal(2, kept.Count);
            Assert.Equal((KeptScanReason.CheckOutDeferred, KeptScanResolution.CheckOut, (Guid?)record.Id),
                (kept[0].Reason, kept[0].Resolution, kept[0].ResultRecordId));
            Assert.Null(kept[0].Photo);
            // The later candidate is still in front of a person, with its own evidence.
            Assert.Equal((KeptScanReason.DeferredAgain, (DateTime?)null, (int?)40),
                (kept[1].Reason, kept[1].ResolvedAtUtc, kept[1].AccuracyMeters));
        }
    }

    // ─── independent review of 10.12.2026 ────────────────────────────────────────────────────────────

    private static async Task<IActionResult> ScanAsync(PgScanRig rig, DateTime serverUtc, DateTime? takenUtc = null)
    {
        await using var db = rig.Db();
        return await rig.Controller(db, serverUtc).Scan(
            rig.Scan(Guid.NewGuid(), offline: takenUtc is not null, takenUtc: takenUtc));
    }

    [PgFact]
    public async Task An_after_midnight_arrival_the_live_exit_overtook_is_kept_under_last_night_and_decided_into_it()
    {
        // 22:00–06:00. The 00:30 arrival waits in the phone's queue; the 06:10 exit goes out live, finds no night open and,
        // in the night's second half, opens the morning. Sent in order the 00:30 was last night's arrival — so it is kept
        // under last night, and «Gəliş idi» writes last night, not a stretch on the morning after (Qayıb on the night).
        await using var rig = await PgScanRig.CreateAsync();
        var admin = await AddAdminAsync(rig);
        await ShiftAsync(rig, new TimeOnly(22, 0), new TimeOnly(6, 0));

        Assert.Equal("CheckIn", PgScanRig.Action(await ScanAsync(rig, Utc(Next, 6, 10))));
        var queued = await ScanAsync(rig, Utc(Next, 6, 11), Utc(Next, 0, 30));
        Assert.Equal(("OutOfOrder", (object?)true), (PgScanRig.Error(queued), PgScanRig.Field(queued, "kept")));
        await using (var check = rig.Db())
        {
            var kept = await check.KeptScans.AsNoTracking().SingleAsync();
            Assert.Equal((KeptScanReason.OutOfOrder, Day, Utc(Next, 0, 30)), (kept.Reason, kept.AttendanceDate, kept.ScanAtUtc));
        }

        object row;
        await using (var db = rig.Db())
            row = Assert.Single(Rows(await Desk(db, admin, Utc(Next, 9)).KeptScans()));
        Assert.True((bool)Hint(row, "canCheckInAndOut")!);
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, admin, Utc(Next, 9)).KeptScanDecision((Guid)Hint(row, "keptScanId")!,
                new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckInAndOut, null, "Gecə 00:30-da gəlib")));

        await using (var check = rig.Db())
        {
            var records = await check.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId).ToListAsync();
            var night = Assert.Single(records, r => r.VoidedAtUtc == null);
            Assert.Equal((Day, (DateTime?)Utc(Next, 0, 30), (DateTime?)Utc(Next, 6, 10)),
                (night.AttendanceDate, night.CheckInAtUtc, night.CheckOutAtUtc));
            Assert.Equal(Next, Assert.Single(records, r => r.VoidedAtUtc != null).AttendanceDate);
        }
    }

    [PgFact]
    public async Task A_queued_evening_arrival_on_a_day_with_an_open_stretch_and_an_open_morning_after_closes_nothing()
    {
        // 20:00–08:00. The day already holds an open stretch (a morning written from a night's exit, not decided yet) and
        // the next morning holds an open one too. The queued 19:50 arrival sent after that next morning is kept beside it —
        // it no longer closes the day's open stretch as «08:05 → 19:50».
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, new TimeOnly(20, 0), new TimeOnly(8, 0));
        var stray = await AddRecordAsync(rig, Day, Utc(Day, 8, 5));
        var morning = await AddRecordAsync(rig, Next, Utc(Next, 8, 5));

        var queued = await ScanAsync(rig, Utc(Next, 8, 6), Utc(Day, 19, 50));

        Assert.Equal(("OutOfOrder", (object?)KeptScanReason.OutOfOrder), (PgScanRig.Error(queued), PgScanRig.Field(queued, "keptReason")));
        await using var check = rig.Db();
        var records = await check.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId).ToListAsync();
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Null(r.CheckOutAtUtc));
        Assert.Contains(records, r => r.Id == stray.Id);
        Assert.Equal(morning.Id, (await check.KeptScans.AsNoTracking().SingleAsync()).RelatedRecordId);
    }

    [PgFact]
    public async Task The_one_click_arrival_and_exit_is_not_offered_for_a_scan_within_the_hour_before_the_arrival()
    {
        // 07:55 queued, 08:10 live: the 07:55 is most likely the arrival itself — «Giriş et» is offered, not «Gəliş idi»,
        // whose one click would close the live stretch at 08:10.
        await using var rig = await PgScanRig.CreateAsync();
        var admin = await AddAdminAsync(rig);
        await ShiftAsync(rig, new TimeOnly(9, 0), new TimeOnly(18, 0));
        Assert.Equal("CheckIn", PgScanRig.Action(await ScanAsync(rig, Utc(Day, 8, 10))));
        Assert.Equal("OutOfOrder", PgScanRig.Error(await ScanAsync(rig, Utc(Day, 8, 20), Utc(Day, 7, 55))));

        await using var db = rig.Db();
        var row = Assert.Single(Rows(await Desk(db, admin, Utc(Day, 9)).KeptScans()));
        Assert.Equal((true, false), ((bool)Hint(row, "canCheckIn")!, (bool)Hint(row, "canCheckInAndOut")!));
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

    private sealed class NoFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class RecordingPhotos : IPhotoStorageService
    {
        public List<string> Deleted { get; } = [];
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult($"checkins/x/{e}/{r}.jpg");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult($"reference/{e}/x.jpg");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult($"avatars/{e}.jpg");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult($"fieldwork/{t}/{v}.jpg");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult($"https://r2/{key}");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
        {
            Deleted.AddRange(keys);
            return Task.FromResult(keys.Count);
        }
    }
}
