using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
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
}
