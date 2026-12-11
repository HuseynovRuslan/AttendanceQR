using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// SEC-003 on a real PostgreSQL, with every migration applied (the template database), so the new columns, indexes and
/// the «was the phone online meanwhile?» lookup are what production runs.
///
/// What only a real database can show: the mark and its audit line land in the scan's own commit — all of it or none —
/// and the lookup is OPTIONAL. It runs inside the scan's transaction; on Postgres one failed statement poisons the whole
/// transaction unless it ran on a savepoint, and then the arrival would be lost to a check that only marks. A check-in is
/// never blocked by anything optional (CLAUDE.md).
/// </summary>
public class OfflineBackdatePgTests
{
    /// <summary>17:30 in Baku on Tuesday 10.11.2026 — when the queue reaches the server.</summary>
    private static readonly DateTime Received = new(2026, 11, 10, 13, 30, 0, DateTimeKind.Utc);

    /// <summary>09:30 in Baku the same day — the tap, eight hours before it arrived.</summary>
    private static readonly DateTime Tapped = new(2026, 11, 10, 5, 30, 0, DateTimeKind.Utc);

    private static async Task SeedOnlineScanAsync(PgScanRig rig, DateTime receivedUtc)
    {
        await using var db = rig.Db();
        db.ProcessedScans.Add(new ProcessedScan
        {
            TenantId = TenantId, ClientScanId = Guid.NewGuid(), EmployeeId = rig.EmployeeId,
            ProcessedAtUtc = receivedUtc, RecordedAction = "CheckIn", RecordedAtUtc = receivedUtc,
        });
        await db.SaveChangesAsync();
    }

    private static Api.Contracts.ScanRequest Queued(PgScanRig rig, DateTime tappedUtc, DateTime? seenUtc) =>
        rig.Scan(Guid.NewGuid(), offline: true, takenUtc: tappedUtc) with
        {
            ClientSentAtUtc = Received.AddSeconds(3), LastServerTimeUtc = seenUtc,
        };

    [PgFact]
    public async Task A_backdated_scan_is_recorded_with_its_mark_and_audit_line_in_one_commit()
    {
        await using var rig = await CreateAsync();
        var twoDaysLater = Received.AddDays(2);
        await using var db = rig.Db();

        var result = await rig.Controller(db, twoDaysLater).Scan(
            rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Tapped) with
            {
                ClientSentAtUtc = twoDaysLater, LastServerTimeUtc = twoDaysLater.AddMinutes(-40),
            });

        Assert.Equal("CheckIn", Action(result));
        await using var check = rig.Db();
        var record = await check.AttendanceRecords.SingleAsync();
        Assert.Equal(Tapped, record.CheckInAtUtc);
        Assert.Equal(twoDaysLater, record.CheckInReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.LateSync | OfflineScanFlags.ClockBehindServer, record.CheckInOfflineFlags);
        Assert.Null(record.OfflineReviewedAtUtc);
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.OfflineScanSuspicious));
        Assert.Equal(1, await check.ProcessedScans.CountAsync());
        // The list's filter is the partial index's, word for word — it must find the row on Postgres.
        Assert.Equal(1, await check.AttendanceRecords.CountAsync(r =>
            (r.CheckInOfflineFlags != OfflineScanFlags.None || r.CheckOutOfflineFlags != OfflineScanFlags.None)
            && r.OfflineReviewedAtUtc == null && r.VoidedAtUtc == null));
    }

    [PgFact]
    public async Task The_migration_creates_the_review_index_and_the_ledger_index()
    {
        await using var rig = await CreateAsync();
        await using var db = rig.Db();

        var names = await db.Database
            .SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE indexname IN "
                                 + "('IX_AttendanceRecords_OfflineToReview', 'IX_ProcessedScans_Employee_ProcessedAt')")
            .ToListAsync();

        Assert.Equal(["IX_AttendanceRecords_OfflineToReview", "IX_ProcessedScans_Employee_ProcessedAt"], names.Order());
    }

    [PgFact]
    public async Task Another_scan_received_online_meanwhile_marks_the_late_one()
    {
        await using var rig = await CreateAsync();
        await SeedOnlineScanAsync(rig, Received.AddHours(-5));   // 12:30 — the phone was online then
        await using var db = rig.Db();

        var result = await rig.Controller(db, Received).Scan(Queued(rig, Tapped, seenUtc: Tapped.AddMinutes(-30)));

        Assert.Equal("CheckIn", Action(result));
        await using var check = rig.Db();
        Assert.Equal(OfflineScanFlags.OnlineSinceScan, (await check.AttendanceRecords.SingleAsync()).CheckInOfflineFlags);
    }

    [PgFact]
    public async Task A_scan_from_the_same_queue_that_arrived_earlier_is_not_evidence()
    {
        // Timed by the phone at 08:30, received at 12:30: a queued scan, not the phone being online at 12:30.
        await using var rig = await CreateAsync();
        await using (var seed = rig.Db())
        {
            seed.ProcessedScans.Add(new ProcessedScan
            {
                TenantId = TenantId, ClientScanId = Guid.NewGuid(), EmployeeId = rig.EmployeeId,
                ProcessedAtUtc = Received.AddHours(-5), RecordedAction = "CheckIn", RecordedAtUtc = Tapped.AddHours(-1),
            });
            await seed.SaveChangesAsync();
        }
        await using var db = rig.Db();

        Assert.Equal("CheckIn", Action(await rig.Controller(db, Received).Scan(Queued(rig, Tapped, seenUtc: Tapped.AddMinutes(-30)))));

        await using var check = rig.Db();
        Assert.Equal(OfflineScanFlags.None, (await check.AttendanceRecords.SingleAsync()).CheckInOfflineFlags);
    }

    // ─── «Yoxlanıldı» under concurrency — the bulk «Hamısı yoxlanıldı» is one of these per record ─────────────────────

    private static readonly DateTime TwoDaysLater = Received.AddDays(2);

    /// <summary>A doubtful offline check-in on 10.11, received two days later — the record the admins will check.</summary>
    private static async Task<AttendanceRecord> SeedDoubtfulDayAsync(PgScanRig rig)
    {
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, TwoDaysLater).Scan(
                rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Tapped) with
                {
                    ClientSentAtUtc = TwoDaysLater, LastServerTimeUtc = TwoDaysLater.AddMinutes(-40),
                })));
        await using var check = rig.Db();
        var record = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.NotEqual(OfflineScanFlags.None, record.CheckInOfflineFlags);
        return record;
    }

    private static async Task<Guid> SeedAdminAsync(PgScanRig rig, string name)
    {
        var id = Guid.NewGuid();
        await using var db = rig.Db();
        db.Employees.Add(new Employee
        {
            Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@t.local", LocationId = rig.LocationId,
            Role = EmployeeRole.Admin, IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static AdminAttendanceController Admin(AppDbContext db, Guid adminId) =>
        new(db, new NoSummary(), new NoFaceQueue(), new NoPhoto(), NullLogger<AdminAttendanceController>.Instance,
            new AppOptions { TimeZone = "Asia/Baku" })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", adminId.ToString()), new Claim("role", nameof(EmployeeRole.Admin))], "test")),
                },
            },
        };

    private static Api.Contracts.OfflineReviewRequest Seen(AttendanceRecord r) =>
        new(null, OfflineScanRules.Names(r.CheckInOfflineFlags), OfflineScanRules.Names(r.CheckOutOfflineFlags));

    /// <summary>The conditional mark — the one statement that writes the review.</summary>
    private static bool IsTheMark(string sql) =>
        sql.StartsWith("UPDATE \"AttendanceRecords\"", StringComparison.Ordinal)
        && sql.Contains("\"OfflineReviewedAtUtc\" = ", StringComparison.Ordinal);

    private static Task<int> ReviewLinesAsync(AppDbContext db) =>
        db.AuditLogs.CountAsync(a => a.EventType == AuditEventType.RecordEditedByAdmin
                                     && a.Reason!.StartsWith("Offline time reviewed"));

    private static object? Value(IActionResult r, string name) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;

    [PgFact]
    public async Task Two_admins_checking_the_same_record_at_once_write_one_mark_and_one_audit_line()
    {
        await using var rig = await CreateAsync();
        var record = await SeedDoubtfulDayAsync(rig);
        var first = await SeedAdminAsync(rig, "Birinci Admin");
        var second = await SeedAdminAsync(rig, "İkinci Admin");

        // The second admin's press lands, whole, in the gap between the first one's checks and its write.
        IActionResult? secondResult = null;
        var meanwhile = new BeforeStatementInjector(IsTheMark, async () =>
        {
            await using var other = rig.Db();
            secondResult = await Admin(other, second).OfflineReview(record.Id, Seen(record));
        });
        await using var db = rig.Db(meanwhile);
        var firstResult = await Admin(db, first).OfflineReview(record.Id, Seen(record));

        Assert.True(meanwhile.Ran);
        Assert.Equal(false, Value(secondResult!, "already"));
        // The first press is told it was already done — not an error, and not a second mark.
        Assert.IsType<OkObjectResult>(firstResult);
        Assert.Equal(true, Value(firstResult, "already"));
        await using var check = rig.Db();
        var after = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Equal(second, after.OfflineReviewedByEmployeeId);
        Assert.Equal(1, await ReviewLinesAsync(check));
    }

    [PgFact]
    public async Task A_doubtful_check_out_synced_while_the_admin_presses_is_not_covered_by_the_press()
    {
        await using var rig = await CreateAsync();
        var record = await SeedDoubtfulDayAsync(rig);
        var admin = await SeedAdminAsync(rig, "Admin");

        // The queue delivers the evening's check-out — also doubtful — after the admin's screen was drawn and the request
        // checked it, before the mark is written.
        var meanwhile = new BeforeStatementInjector(IsTheMark, async () =>
        {
            await using var other = rig.Db();
            Assert.Equal("CheckOut", Action(await rig.Controller(other, TwoDaysLater.AddMinutes(1)).Scan(
                rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Tapped.AddHours(8)) with
                {
                    ClientSentAtUtc = TwoDaysLater.AddMinutes(1), LastServerTimeUtc = TwoDaysLater.AddMinutes(-40),
                })));
        });
        await using var db = rig.Db(meanwhile);
        var result = await Admin(db, admin).OfflineReview(record.Id, Seen(record));

        Assert.True(meanwhile.Ran);
        Assert.Equal(409, (result as ObjectResult)?.StatusCode);
        Assert.Equal("Changed", Error(result));
        await using var check = rig.Db();
        var after = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Null(after.OfflineReviewedAtUtc);                        // still on the list, with both sides to look at
        Assert.NotEqual(OfflineScanFlags.None, after.CheckOutOfflineFlags);
        Assert.Equal(0, await ReviewLinesAsync(check));                // and no line claims a review that did not happen
    }

    [PgFact]
    public async Task A_record_voided_while_the_admin_presses_stays_voided_and_unreviewed()
    {
        await using var rig = await CreateAsync();
        var record = await SeedDoubtfulDayAsync(rig);
        var admin = await SeedAdminAsync(rig, "Admin");

        var meanwhile = new BeforeStatementInjector(IsTheMark, async () =>
        {
            await using var other = rig.Db();
            var row = await other.AttendanceRecords.SingleAsync(r => r.Id == record.Id);
            row.VoidedAtUtc = DateTime.UtcNow;
            row.VoidReason = "Oflayn vaxt saxtadır";
            await other.SaveChangesAsync();
        });
        await using var db = rig.Db(meanwhile);
        var result = await Admin(db, admin).OfflineReview(record.Id, Seen(record));

        Assert.Equal("AlreadyVoided", Error(result));
        await using var check = rig.Db();
        Assert.Null((await check.AttendanceRecords.AsNoTracking().SingleAsync()).OfflineReviewedAtUtc);
        Assert.Equal(0, await ReviewLinesAsync(check));
    }

    [PgFact]
    public async Task An_uncontested_press_marks_and_writes_its_line_in_one_commit()
    {
        await using var rig = await CreateAsync();
        var record = await SeedDoubtfulDayAsync(rig);
        var admin = await SeedAdminAsync(rig, "Admin");
        await using var db = rig.Db();

        var result = await Admin(db, admin).OfflineReview(record.Id, Seen(record) with { Reason = "Briqada bütün həftə siqnalsız idi" });

        Assert.Equal(false, Value(result, "already"));
        await using var check = rig.Db();
        var after = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Equal(admin, after.OfflineReviewedByEmployeeId);
        Assert.Equal(record.CheckInOfflineFlags, after.CheckInOfflineFlags);   // the reasons stay for whoever reads later
        var line = await check.AuditLogs.SingleAsync(a => a.EventType == AuditEventType.RecordEditedByAdmin);
        Assert.Contains("Səbəb: Briqada bütün həftə siqnalsız idi", line.Reason);
        Assert.Equal(record.EmployeeId, line.EmployeeId);
    }

    [PgFact]
    public async Task A_lookup_that_fails_on_the_server_never_costs_the_check_in()
    {
        await using var rig = await CreateAsync();
        await SeedOnlineScanAsync(rig, Received.AddHours(-5));
        // Only the «online meanwhile?» read: it is the one ProcessedScans query that orders by the time received.
        var fault = new ServerFaultInjector(sql =>
            sql.Contains("FROM \"ProcessedScans\"", StringComparison.Ordinal)
            && sql.Contains("ORDER BY", StringComparison.Ordinal)
            && sql.Contains("\"ProcessedAtUtc\"", StringComparison.Ordinal));
        await using var db = rig.Db(fault);

        var result = await rig.Controller(db, Received).Scan(Queued(rig, Tapped, seenUtc: Tapped.AddMinutes(-30)));

        Assert.Equal(1, fault.Fired);
        Assert.Equal("CheckIn", Action(result));
        await using var check = rig.Db();
        var record = await check.AttendanceRecords.SingleAsync();
        Assert.Equal(Tapped, record.CheckInAtUtc);
        Assert.Equal(Received, record.CheckInReceivedAtUtc);
        // Not marked for what could not be looked up — and nothing else was lost with it.
        Assert.Equal(OfflineScanFlags.None, record.CheckInOfflineFlags);
        Assert.Equal(2, await check.ProcessedScans.CountAsync());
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

    private sealed class NoPhoto : IPhotoStorageService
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
