using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Infrastructure.Multitenancy;
using Microsoft.Extensions.DependencyInjection;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The owner's rule of 08.12.2026 (round 2) — no real scan is lost in silence — under requests that arrive at the same
/// moment, on a real PostgreSQL: each request on a context, a connection, of its own, released together. What only a real
/// database decides: the person's advisory lock that serialises a scan with another scan and with a hand-written decision,
/// the ledger's unique scan id, the kept scans' own unique tap id, the «one open stretch a day» index.
/// </summary>
public class KeptScanPgTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    /// <summary>A Tuesday in the past, inside the offline window of every test run (the scans carry their own clock).</summary>
    private static readonly DateOnly Day = new(2026, 10, 6);

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    private static async Task<T[]> TogetherAsync<T>(params Func<Task<T>>[] requests)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = requests.Select(r => Task.Run(async () => { await gate.Task; return await r(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(running);
    }

    private static bool Kept(IActionResult r) => PgScanRig.Field(r, "kept") is true;

    /// <summary>08:00 in, 17:00 out on <see cref="Day"/>, every day a working day for the person (their own shift).</summary>
    private static async Task<Guid> FinishedDayAsync(PgScanRig rig, TimeOnly? start = null, TimeOnly? end = null)
    {
        await using (var db = rig.Db())
        {
            var schedule = new Schedule
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Növbə",
                ShiftStart = start ?? new TimeOnly(8, 0), ShiftEnd = end ?? new TimeOnly(17, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            db.Schedules.Add(schedule);
            (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = schedule.Id;
            var day = new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                AttendanceDate = Day, CheckInAtUtc = Utc(Day, 8), CheckOutAtUtc = Utc(Day, 17), Status = AttendanceStatus.OnTime,
            };
            db.AttendanceRecords.Add(day);
            await db.SaveChangesAsync();
            return day.Id;
        }
    }

    private static async Task<Guid> AddAdminAsync(PgScanRig rig)
    {
        var id = Guid.NewGuid();
        await using var db = rig.Db();
        db.Employees.Add(new Employee
        {
            Id = id, TenantId = PgScanRig.TenantId, FullName = "Admin", Email = $"{id:N}@t.local", LocationId = rig.LocationId,
            Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static AdminAttendanceController Desk(AppDbContext db, Guid adminId, DateTime nowUtc) =>
        new(db, new NoSummary(), new NoFaceQueue(), new NoPhotos(), NullLogger<AdminAttendanceController>.Instance,
            new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(nowUtc))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", adminId.ToString()), new Claim("role", "Admin")], "test")),
                },
            },
        };

    // ─── the same tap, twice at once ──────────────────────────────────────────────────────────────

    [PgFact]
    public async Task The_same_tap_sent_live_and_from_the_queue_at_once_is_kept_once_and_both_are_answered()
    {
        // The answer to a live send was lost; the phone queued the tap and drained it while the first send was still on
        // the server. One kept row, one ledger row — the second request answered «recorded», never kept twice, never 500.
        await using var rig = await PgScanRig.CreateAsync();
        await FinishedDayAsync(rig);
        var id = Guid.NewGuid();
        // The same poster code: it is the same tap (the ledger compares what the scan asked for).
        var token = rig.Qr.Generate(rig.LocationId, 1);

        await using var live = rig.Db();
        await using var queued = rig.Db();
        var answers = await TogetherAsync(
            () => rig.Controller(live, Utc(Day, 19)).Scan(rig.Scan(id, token: token)),
            () => rig.Controller(queued, Utc(Day, 19, 1)).Scan(rig.Scan(id, offline: true, takenUtc: Utc(Day, 19), token: token)));

        Assert.Equal(1, answers.Count(Kept));
        Assert.Equal(1, answers.Count(a => PgScanRig.Action(a) == "AlreadyRecorded"
                                           && PgScanRig.Field(a, "recordedAction") as string == AttendanceController.KeptForReview));
        await using var check = rig.Db();
        Assert.Equal(1, await check.KeptScans.CountAsync(k => k.EmployeeId == rig.EmployeeId));
        Assert.Equal(1, await check.ProcessedScans.CountAsync(p => p.ClientScanId == id));
        Assert.Equal(1, await check.AttendanceRecords.CountAsync(r => r.EmployeeId == rig.EmployeeId));
    }

    [PgFact]
    public async Task A_burst_of_taps_after_a_finished_day_is_kept_tap_by_tap_and_opens_nothing()
    {
        // Five taps at once (a frozen screen, a person pressing until something happens). Each is a new tap of its own, so
        // each is a kept row of its own with its own selfie (audit 09.12.2026, RQ-08 — it used to be one row and the rest
        // answered as its repeat); each on the ledger, none a stray day.
        await using var rig = await PgScanRig.CreateAsync();
        await FinishedDayAsync(rig);
        var dbs = Enumerable.Range(0, 5).Select(_ => rig.Db()).ToList();
        var ids = dbs.Select(_ => Guid.NewGuid()).ToList();
        try
        {
            var answers = await TogetherAsync(dbs.Select((db, i) => (Func<Task<IActionResult>>)(
                () => rig.Controller(db, Utc(Day, 19, 0)).Scan(rig.Scan(ids[i])))).ToArray());

            Assert.All(answers, a => Assert.True(Kept(a), $"answered {PgScanRig.Error(a) ?? PgScanRig.Action(a)} without kept"));
            Assert.Equal(5, answers.Select(a => PgScanRig.Field(a, "keptScanId")).Distinct().Count());
        }
        finally
        {
            foreach (var db in dbs) await db.DisposeAsync();
        }
        await using var check = rig.Db();
        Assert.Equal(5, await check.KeptScans.CountAsync(k => k.EmployeeId == rig.EmployeeId && ids.Contains(k.ClientScanId!.Value)));
        Assert.Equal(5, await check.ProcessedScans.CountAsync(p => ids.Contains(p.ClientScanId)));
        Assert.Equal(1, await check.AttendanceRecords.CountAsync(r => r.EmployeeId == rig.EmployeeId));
    }

    // ─── two decisions at once ───────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Two_admins_deciding_the_same_kept_scan_at_once_write_one_stretch()
    {
        // Both press «Yeni blok» for the same 19:00 scan. Under the person's lock the second finds it decided:
        // «AlreadyResolved», and exactly one stretch is written — never the evening paid twice. Several rounds.
        for (var round = 0; round < 4; round++)
        {
            await using var rig = await PgScanRig.CreateAsync();
            await FinishedDayAsync(rig);
            var adminA = await AddAdminAsync(rig);
            var adminB = await AddAdminAsync(rig);
            await using (var db = rig.Db())
                Assert.True(Kept(await rig.Controller(db, Utc(Day, 19)).Scan(rig.Scan(Guid.NewGuid()))));
            Guid kept;
            await using (var db = rig.Db())
                kept = (await db.KeptScans.SingleAsync()).Id;

            var next = Utc(Day.AddDays(1), 9);
            await using var a = rig.Db();
            await using var b = rig.Db();
            var answers = await TogetherAsync(
                () => Desk(a, adminA, next).KeptScanDecision(kept,
                    new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, Utc(Day, 22), "Axşam əlavə iş")),
                () => Desk(b, adminB, next).KeptScanDecision(kept,
                    new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, Utc(Day, 22), "Axşam əlavə iş")));

            Assert.Equal(1, answers.Count(x => x is OkObjectResult));
            Assert.Equal(1, answers.Count(x => PgScanRig.Error(x) == "AlreadyResolved"));
            await using var check = rig.Db();
            Assert.Equal(2, await check.AttendanceRecords.CountAsync(r => r.EmployeeId == rig.EmployeeId));
            Assert.NotNull((await check.KeptScans.SingleAsync()).ResolvedAtUtc);
        }
    }

    [PgFact]
    public async Task A_decision_and_the_persons_next_scan_at_once_never_overlap_and_lose_nothing()
    {
        // The admin makes the 19:00 kept scan a stretch left open, while the person taps at 21:00. Either order is whole:
        // decision first — the tap closes the new stretch (19:00–21:00); tap first — the day is still finished, so the tap
        // is kept too, and the decision opens 19:00 beside it. Never two open stretches, never a lost tap. Several rounds.
        for (var round = 0; round < 4; round++)
        {
            await using var rig = await PgScanRig.CreateAsync();
            await FinishedDayAsync(rig);
            var admin = await AddAdminAsync(rig);
            await using (var db = rig.Db())
                Assert.True(Kept(await rig.Controller(db, Utc(Day, 19)).Scan(rig.Scan(Guid.NewGuid()))));
            Guid kept;
            await using (var db = rig.Db())
                kept = (await db.KeptScans.SingleAsync()).Id;

            await using var desk = rig.Db();
            await using var scan = rig.Db();
            var answers = await TogetherAsync(
                () => Desk(desk, admin, Utc(Day, 21)).KeptScanDecision(kept,
                    new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, null, "Axşam qayıdıb")),
                () => rig.Controller(scan, Utc(Day, 21)).Scan(rig.Scan(Guid.NewGuid())));

            Assert.IsType<OkObjectResult>(answers[0]);
            await using var check = rig.Db();
            var records = await check.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId)
                .OrderBy(r => r.CheckInAtUtc).ToListAsync();
            Assert.Equal(2, records.Count);
            Assert.True(records.Count(r => r.CheckOutAtUtc == null) <= 1);
            if (PgScanRig.Action(answers[1]) == "CheckOut")
                Assert.Equal((Utc(Day, 19), (DateTime?)Utc(Day, 21)), (records[1].CheckInAtUtc!.Value, records[1].CheckOutAtUtc));
            else
            {
                Assert.True(Kept(answers[1]), $"the tap was answered {PgScanRig.Error(answers[1])}");
                Assert.Equal(2, await check.KeptScans.CountAsync());
            }
        }
    }

    // ─── an unconfirmed early exit and the real exit at once ─────────────────────────────────────────────

    [PgFact]
    public async Task An_early_tap_from_the_queue_and_the_real_exit_at_once_leave_one_exit_and_the_tap_kept_or_settled()
    {
        for (var round = 0; round < 4; round++)
        {
            await using var rig = await PgScanRig.CreateAsync();
            await using (var db = rig.Db())
            {
                var schedule = new Schedule
                {
                    Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Növbə",
                    ShiftStart = new TimeOnly(8, 0), ShiftEnd = new TimeOnly(17, 0), LateThresholdMinutes = 15,
                    WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                };
                db.Schedules.Add(schedule);
                (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = schedule.Id;
                db.AttendanceRecords.Add(new AttendanceRecord
                {
                    Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                    AttendanceDate = Day, CheckInAtUtc = Utc(Day, 8), Status = AttendanceStatus.OnTime,
                });
                await db.SaveChangesAsync();
            }

            await using var queue = rig.Db();
            await using var exit = rig.Db();
            var answers = await TogetherAsync(
                () => rig.Controller(queue, Utc(Day, 17)).Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Utc(Day, 9, 30))),
                () => rig.Controller(exit, Utc(Day, 17)).Scan(rig.Scan(Guid.NewGuid())));

            Assert.True(Kept(answers[0]), $"the queued tap was answered {PgScanRig.Error(answers[0])}");
            Assert.Equal("CheckOut", PgScanRig.Action(answers[1]));
            await using var check = rig.Db();
            var day = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.EmployeeId);
            Assert.Equal((Utc(Day, 8), (DateTime?)Utc(Day, 17)), (day.CheckInAtUtc!.Value, day.CheckOutAtUtc));
            var keptRow = await check.KeptScans.AsNoTracking().SingleAsync();
            // Kept before the exit: an unconfirmed early exit. Kept after: inside the finished day. Either way it waits for
            // a person — the exit settles nothing by itself (independent review, round 2).
            Assert.Null(keptRow.ResolvedAtUtc);
            Assert.Contains(keptRow.Reason, new[] { KeptScanReason.EarlyExitUnconfirmed, KeptScanReason.InsideDay });
        }
    }

    // ─── the night after a morning closed after noon (item 1), twice at once ───────────────────────────

    [PgFact]
    public async Task Two_evening_taps_at_once_after_a_morning_closed_after_noon_open_one_night()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await using (var db = rig.Db())
        {
            var night = new Schedule
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Gecə növbəsi",
                ShiftStart = new TimeOnly(20, 0), ShiftEnd = new TimeOnly(8, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            db.Schedules.Add(night);
            (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = night.Id;
            // The morning block: 09:00 → 13:00.
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                AttendanceDate = Day, CheckInAtUtc = Utc(Day, 9), CheckOutAtUtc = Utc(Day, 13), Status = AttendanceStatus.OnTime,
            });
            await db.SaveChangesAsync();
        }

        // 19:55, on two phones' queues at once (one live, one replayed).
        await using var first = rig.Db();
        await using var second = rig.Db();
        var answers = await TogetherAsync(
            () => rig.Controller(first, Utc(Day, 19, 55)).Scan(rig.Scan(Guid.NewGuid())),
            () => rig.Controller(second, Utc(Day, 20, 30)).Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Utc(Day, 19, 56))));

        Assert.Equal(1, answers.Count(a => PgScanRig.Action(a) == "CheckIn"));
        // The other falls inside the arrival's cool-off — never its exit. Since the audit of 09.12.2026 (RQ-01) such a tap
        // is kept for a person (TooSoonAfterArrival) rather than dropped; a duplicate arrival is still only refused.
        Assert.Equal(1, answers.Count(a => PgScanRig.Error(a) is "TooSoonToCheckOut" or "DuplicateCheckIn"));
        var tooSoon = answers.Count(a => PgScanRig.Error(a) == "TooSoonToCheckOut");
        Assert.All(answers.Where(a => PgScanRig.Error(a) == "TooSoonToCheckOut"), a => Assert.True(Kept(a)));
        await using var check = rig.Db();
        var records = await check.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId)
            .OrderBy(r => r.CheckInAtUtc).ToListAsync();
        Assert.Equal(2, records.Count);
        Assert.Null(records[1].CheckOutAtUtc);
        Assert.Equal(tooSoon, await check.KeptScans.CountAsync(k => k.Reason == KeptScanReason.TooSoonAfterArrival));
        Assert.Equal(tooSoon, await check.KeptScans.CountAsync());
    }

    // ─── retention: a kept scan's selfie lives no longer than a check-in's ─────────────────────────────

    [PgFact]
    public async Task A_kept_scans_selfie_goes_after_the_photo_retention_and_the_kept_scan_stays()
    {
        await using var rig = await PgScanRig.CreateAsync();
        KeptScan Kept(int daysAgo) => new()
        {
            TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId, AttendanceDate = Day,
            ScanAtUtc = DateTime.UtcNow.AddDays(-daysAgo), ReceivedAtUtc = DateTime.UtcNow.AddDays(-daysAgo),
            Reason = KeptScanReason.AfterDayClosed, Photo = [0xFF, 0xD8, 1, 2],
        };
        var old = Kept(100);
        var recent = Kept(10);
        await using (var db = rig.Db())
        {
            db.KeptScans.AddRange(old, recent);
            await db.SaveChangesAsync();
        }

        // The job as production runs it: a scope per company, the tenant resolved in it, the context on that tenant.
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped(sp => rig.Database.Context(sp.GetRequiredService<TenantContext>()));
        await using var provider = services.BuildServiceProvider();
        var job = new DataRetentionJob(provider.GetRequiredService<IServiceScopeFactory>(),
            new AppOptions { TimeZone = "Asia/Baku" }, NullLogger<DataRetentionJob>.Instance);

        await job.RunOnceAsync(CancellationToken.None);

        await using var check = rig.Db();
        var rows = await check.KeptScans.AsNoTracking().ToDictionaryAsync(k => k.Id);
        Assert.Equal(2, rows.Count);                       // the kept scans themselves stay
        Assert.Null(rows[old.Id].Photo);                   // past the 90 days: the selfie is gone
        Assert.Equal(new byte[] { 0xFF, 0xD8, 1, 2 }, rows[recent.Id].Photo);
    }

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

    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("f");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }
}
