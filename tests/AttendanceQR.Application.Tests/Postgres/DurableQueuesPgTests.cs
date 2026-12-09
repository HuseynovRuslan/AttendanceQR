using AttendanceQR.Api;
using AttendanceQR.Application.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// Faza 1 (04.12.2026, audit P2-h): a scan that lands on an already-summarised day leaves a note that survives a
/// restart. The request to rebuild that day lived only in memory, and a deploy or a watchdog restart in the seconds
/// before its rebuild lost it — the day stayed Qayıb with the record on the books, until somebody rebuilt it by hand.
/// </summary>
public class DurableQueuesPgTests
{
    /// <summary>08:00 in Baku on a Tuesday; the replayed scans below were taken the day before.</summary>
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);

    private static readonly DateOnly Yesterday = new(2026, 11, 9);

    private sealed class CountingSummaries : IDailySummaryService
    {
        public List<DateOnly> Built { get; } = [];

        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default)
        {
            Built.Add(date);
            return Task.FromResult(1);
        }
    }

    [PgFact]
    public async Task A_scan_on_a_past_day_leaves_its_rebuild_note_in_its_own_commit()
    {
        await using var rig = await CreateAsync();
        await using var db = rig.Db();

        var result = await rig.Controller(db, Morning)
            .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1)));

        Assert.Equal("CheckIn", Action(result));
        await using var check = rig.Db();
        var note = await check.PendingSummaryRebuilds.SingleAsync();
        Assert.Equal(Yesterday, note.Date);
        Assert.Equal(TenantId, note.TenantId);
    }

    [PgFact]
    public async Task A_note_that_cannot_be_written_never_costs_the_scan()
    {
        await using var rig = await CreateAsync();
        var fault = new FaultInjector(sql => sql.Contains("INSERT INTO \"PendingSummaryRebuilds\"", StringComparison.Ordinal));
        await using var db = rig.Db(fault);

        var result = await rig.Controller(db, Morning)
            .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1)));

        Assert.Equal(1, fault.Fired);
        Assert.Equal("CheckIn", Action(result));
        await using var check = rig.Db();
        Assert.Equal(1, await check.AttendanceRecords.CountAsync());
        Assert.Equal(1, await check.ProcessedScans.CountAsync());
        Assert.Equal(0, await check.PendingSummaryRebuilds.CountAsync());
    }

    [PgFact]
    public async Task Two_scans_on_the_same_past_day_leave_one_note_touched_by_the_later()
    {
        await using var rig = await CreateAsync();
        await using (var a = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(a, Morning)
                .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1)))));
        await using (var b = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(b, Morning.AddHours(1), rig.OtherEmployeeId)
                .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1).AddMinutes(5), fingerprint: "device-fp-2"))));

        await using var check = rig.Db();
        var note = await check.PendingSummaryRebuilds.SingleAsync();
        Assert.Equal(Morning.AddHours(1), note.RequestedAtUtc);
    }

    [PgFact]
    public async Task After_a_restart_the_worker_finds_the_note_rebuilds_the_day_and_clears_it()
    {
        // The in-memory request is gone with the process; the note is what is left. A new process's worker sweeps it.
        await using var rig = await CreateAsync();
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning)
                .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1)))));

        await using var fresh = rig.Db();
        var waiting = await PlanRebuilds.WaitingAsync(fresh, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal([Yesterday], waiting);

        var summaries = new CountingSummaries();
        var (rebuilt, pending) = await PlanRebuilds.RunAsync(fresh, summaries, waiting, NullLogger.Instance, CancellationToken.None);

        Assert.Equal((1, 0), (rebuilt, pending));
        Assert.Equal([Yesterday], summaries.Built);
        Assert.Equal(0, await fresh.PendingSummaryRebuilds.CountAsync());
    }

    [PgFact]
    public async Task A_rebuild_that_read_the_day_before_a_scan_committed_never_clears_that_scans_note()
    {
        // Faza 1.1, review S1. A late scan touches yesterday's note in its own transaction and has not committed yet; a
        // rebuild starts meanwhile and reads the day without that scan's record. The rebuild must not clear the note the
        // scan touched — it used to, deleting by key once the scan's lock let go, and the day lost its only durable reason
        // to be rebuilt (a restart in the next seconds then left it stale).
        await using var rig = await CreateAsync();
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning)
                .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1)))));

        // The second late scan, mid-transaction: the note is touched, nothing is committed.
        var touched = Morning.AddMinutes(30);
        await using var scan = rig.Db();
        await using var tx = await scan.Database.BeginTransactionAsync();
        await scan.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "PendingSummaryRebuilds" SET "RequestedAtUtc" = {touched} WHERE "TenantId" = {TenantId} AND "Date" = {Yesterday}""");

        await using var worker = rig.Db();
        var run = PlanRebuilds.RunAsync(worker, new CountingSummaries(), [Yesterday], NullLogger.Instance, CancellationToken.None);
        await WaitUntilWaitingOnALockAsync(rig, "DELETE FROM \"PendingSummaryRebuilds\"");
        await tx.CommitAsync();
        Assert.Equal((1, 0), await run);

        await using var check = rig.Db();
        var note = await check.PendingSummaryRebuilds.SingleAsync();
        Assert.Equal(touched, note.RequestedAtUtc);
    }

    [PgFact]
    public async Task A_rebuild_clears_the_note_it_saw_when_nothing_touched_it_meanwhile()
    {
        // The control for the test above: the compare-and-delete still clears an untouched note.
        await using var rig = await CreateAsync();
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning)
                .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1)))));

        await using var worker = rig.Db();
        Assert.Equal((1, 0), await PlanRebuilds.RunAsync(worker, new CountingSummaries(), [Yesterday], NullLogger.Instance, CancellationToken.None));

        await using var check = rig.Db();
        Assert.Equal(0, await check.PendingSummaryRebuilds.CountAsync());
    }

    [PgFact]
    public async Task A_late_scan_touches_the_note_but_keeps_its_attempt_count()
    {
        // Faza 1.1, review N6: the scan's upsert used to reset Attempts to 0, so a day whose rebuild always fails never
        // reached the «GAVE UP» alarm as long as late scans kept landing on it.
        await using var rig = await CreateAsync();
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning)
                .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1)))));
        await using (var db = rig.Db())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "PendingSummaryRebuilds" SET "Attempts" = 7 WHERE "TenantId" = {TenantId}""");

        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning.AddHours(1), rig.OtherEmployeeId)
                .Scan(rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Morning.AddDays(-1).AddMinutes(5), fingerprint: "device-fp-2"))));

        await using var check = rig.Db();
        var note = await check.PendingSummaryRebuilds.SingleAsync();
        Assert.Equal(Morning.AddHours(1), note.RequestedAtUtc);
        Assert.Equal(7, note.Attempts);
    }

    /// <summary>Waits until another connection of this test's database is blocked on a lock while running SQL that contains
    /// <paramref name="sql"/> — so the test orders «the delete waits» before «the scan commits» instead of guessing a delay.</summary>
    private static async Task WaitUntilWaitingOnALockAsync(PgScanRig rig, string sql)
    {
        await using var probe = rig.Db();
        var like = "%" + sql + "%";
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            var waiting = await probe.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE {like}
                """).SingleAsync();
            if (waiting > 0)
                return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"nothing ever waited on a lock while running {sql}");
    }
}
