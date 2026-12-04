using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// Faza 1 (04.12.2026): a scan is recorded once, its answer is true, and a failure of anything around it changes neither.
/// Driven through the real scan endpoint against a real PostgreSQL — the commit, the unique indexes and the locking are
/// the subject, and the in-memory store has none of them.
///
/// From the audit of 04.12.2026: P2-c (a check-in already saved could be answered 500 when the audit line or a count
/// after it failed), P2-b/P2-d (the idempotency row was its own commit after the record's; two check-outs at once both
/// closed the day; a replay was judged on its kiosk code's expiry before the ledger was asked; another employee's scan id
/// was taken for one's own).
/// </summary>
public class ScanIntegrityPgTests
{
    /// <summary>08:00 in Baku on a Tuesday.</summary>
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);

    /// <summary>17:00 in Baku the same day.</summary>
    private static readonly DateTime Evening = Morning.AddHours(9);

    private static bool Has(string sql, string what) => sql.Contains(what, StringComparison.Ordinal);

    private static bool OpenDaysCount(string sql) => Has(sql, "count(*)") && Has(sql, "\"AttendanceDate\" <");

    private static bool TodaysBlocks(string sql) =>
        Has(sql, "FROM \"AttendanceRecords\"") && Has(sql, "\"AttendanceDate\" = ") && Has(sql, "ORDER BY");

    private static async Task<(int Records, int Ledger, int CheckInLines, int CheckOutLines)> CountsAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        return (
            await db.AttendanceRecords.CountAsync(),
            await db.ProcessedScans.CountAsync(),
            await db.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckInSuccess),
            await db.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckOutSuccess));
    }

    private static async Task<AttendanceRecord> CheckedInAtMorningAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        var r = await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid()));
        Assert.Equal("CheckIn", Action(r));
        return await db.AttendanceRecords.SingleAsync();
    }

    // ── P2-c: after the commit, nothing turns a recorded check-in into an error ─────────────────────────────────────

    [PgFact]
    public async Task A_count_that_fails_after_the_check_in_is_saved_does_not_turn_it_into_an_error()
    {
        await using var rig = await CreateAsync();
        var fault = new FaultInjector(OpenDaysCount);
        await using var db = rig.Db(fault);

        var result = await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid()));

        Assert.Equal(1, fault.Fired);
        Assert.Equal("CheckIn", Action(result));
        Assert.Equal((1, 1, 1, 0), await CountsAsync(rig));
    }

    [PgFact]
    public async Task A_photo_that_cannot_be_queued_does_not_cost_the_check_in()
    {
        await using var rig = await CreateAsync();
        var fault = new FaultInjector(sql => Has(sql, "INSERT INTO \"PendingPhotoUploads\""));
        await using var db = rig.Db(fault);

        var result = await rig.Controller(db, Morning).Scan(
            rig.Scan(Guid.NewGuid(), photoBase64: Convert.ToBase64String(new byte[256])));

        Assert.Equal(1, fault.Fired);
        Assert.Equal("CheckIn", Action(result));
        Assert.Equal(false, Field(result, "photoStored"));
        Assert.Equal((1, 1, 1, 0), await CountsAsync(rig));
    }

    [PgFact]
    public async Task A_check_in_and_its_audit_line_are_saved_together_or_not_at_all()
    {
        // The audit line of a check-in used to be its own commit after the record's: when it failed, the person was
        // checked in and the phone was told «Serverdə xəta». Now the two stand or fall together — and when they fall,
        // the error is the truth: nothing was saved, and the tap can be made again.
        await using var rig = await CreateAsync();
        var fault = new FaultInjector(sql => Has(sql, "INSERT INTO \"AuditLogs\""));
        await using var db = rig.Db(fault);

        await Assert.ThrowsAnyAsync<Exception>(() => rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid())));

        Assert.Equal(1, fault.Fired);
        Assert.Equal((0, 0, 0, 0), await CountsAsync(rig));
    }

    [PgFact]
    public async Task A_database_failure_while_saving_the_check_in_saves_nothing_and_is_never_answered_as_success()
    {
        await using var rig = await CreateAsync();
        var fault = new FaultInjector(sql => Has(sql, "INSERT INTO \"AttendanceRecords\""));
        await using var db = rig.Db(fault);

        await Assert.ThrowsAnyAsync<Exception>(() => rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid())));

        Assert.Equal((0, 0, 0, 0), await CountsAsync(rig));
    }

    // ── P2-b / P2-d: one scan id, one record, one answer ───────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_scan_sent_again_is_answered_with_its_first_result_and_writes_nothing()
    {
        // The answer to the first send never reached the phone; its queue sends the same tap again, two hours later.
        // The queue sends what it kept: the same code, the same device, the same id — with the time it was taken.
        await using var rig = await CreateAsync();
        var scan = rig.Scan(Guid.NewGuid());
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(scan)));

        await using var later = rig.Db();
        var replay = await rig.Controller(later, Morning.AddHours(2))
            .Scan(scan with { Offline = true, ClientTimestampUtc = Morning });

        Assert.Equal("AlreadyRecorded", Action(replay));
        Assert.Equal("CheckIn", Field(replay, "recordedAction"));
        Assert.Equal(Morning, Field(replay, "recordedAtUtc"));
        Assert.Equal((1, 1, 1, 0), await CountsAsync(rig));
    }

    [PgFact]
    public async Task The_same_scan_sent_twice_at_once_is_recorded_once()
    {
        // A live send and its queued copy, or two retries, arriving together. Both read the day before either writes.
        await using var rig = await CreateAsync();
        var scan = rig.Scan(Guid.NewGuid());
        var meet = new RendezvousInjector(TodaysBlocks);
        await using var a = rig.Db(meet);
        await using var b = rig.Db(meet);

        var results = await Task.WhenAll(
            rig.Controller(a, Morning).Scan(scan),
            rig.Controller(b, Morning).Scan(scan));

        Assert.Equal(["AlreadyRecorded", "CheckIn"], results.Select(Action).OrderBy(x => x));
        Assert.Equal((1, 1, 1, 0), await CountsAsync(rig));
    }

    [PgFact]
    public async Task A_replay_after_its_kiosk_code_expired_is_still_answered_with_its_first_result()
    {
        // A kiosk code lives sixty seconds; the answer to the scan was lost and the queue sends it again later. The tap
        // WAS recorded — «TokenExpired» told the phone it was not, and the phone filed it as refused.
        await using var rig = await CreateAsync();
        var id = Guid.NewGuid();
        var token = rig.Qr.Generate(rig.LocationId, 1, ttlSeconds: 2);
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(rig.Scan(id, token: token))));

        await Task.Delay(TimeSpan.FromSeconds(3));
        await using var later = rig.Db();
        var replay = await rig.Controller(later, Morning.AddMinutes(10))
            .Scan(rig.Scan(id, offline: true, takenUtc: Morning, token: token));

        Assert.Equal("AlreadyRecorded", Action(replay));
        Assert.Equal((1, 1, 1, 0), await CountsAsync(rig));
    }

    [PgFact]
    public async Task A_ledger_row_that_cannot_be_written_never_lets_a_replay_become_a_check_out()
    {
        // The idempotency row was written in a commit of its own, after the record's. When that one failed, the record
        // stood without it — and the same tap replayed hours later found an open day and CLOSED it: a check-in turned
        // into a check-out. Now the two are one commit: if the row cannot be written, neither is the record.
        await using var rig = await CreateAsync();
        var scan = rig.Scan(Guid.NewGuid());
        var fault = new FaultInjector(sql => Has(sql, "INSERT INTO \"ProcessedScans\""));
        await using (var db = rig.Db(fault))
        {
            try { await rig.Controller(db, Morning).Scan(scan); } catch { /* the honest answer: not saved */ }
        }
        Assert.Equal(1, fault.Fired);

        await using var later = rig.Db();
        var replay = await rig.Controller(later, Morning.AddHours(3))
            .Scan(scan with { Offline = true, ClientTimestampUtc = Morning });

        Assert.NotEqual("CheckOut", Action(replay));
        var day = await later.AttendanceRecords.SingleAsync();
        Assert.Equal(Morning, day.CheckInAtUtc);
        Assert.Null(day.CheckOutAtUtc);
    }

    [PgFact]
    public async Task Another_employees_scan_id_is_never_taken_for_this_ones()
    {
        await using var rig = await CreateAsync();
        var id = Guid.NewGuid();
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(rig.Scan(id))));

        await using var other = rig.Db();
        var theirs = await rig.Controller(other, Morning.AddMinutes(1), rig.OtherEmployeeId)
            .Scan(rig.Scan(id, fingerprint: "device-fp-2"));

        // Refused by name — never «already recorded» for a tap that recorded nothing of theirs.
        Assert.Equal("ClientScanIdConflict", Error(theirs));
        Assert.Equal(0, await other.AttendanceRecords.CountAsync(r => r.EmployeeId == rig.OtherEmployeeId));
    }

    [PgFact]
    public async Task A_different_scan_reusing_a_scan_id_is_refused()
    {
        await using var rig = await CreateAsync();
        var id = Guid.NewGuid();
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(rig.Scan(id))));

        await using var later = rig.Db();
        var reused = await rig.Controller(later, Evening).Scan(rig.Scan(id, fingerprint: "device-fp-9"));

        Assert.Equal("ClientScanIdConflict", Error(reused));
        Assert.Null((await later.AttendanceRecords.SingleAsync()).CheckOutAtUtc);
    }

    [PgFact]
    public async Task A_scan_id_another_company_has_used_is_not_this_companys()
    {
        await using var rig = await CreateAsync();
        var id = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(rig.Database.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO \"ProcessedScans\" (\"Id\", \"TenantId\", \"ClientScanId\", \"EmployeeId\", \"ProcessedAtUtc\") " +
                "VALUES (@i, @t, @c, @e, now())", conn);
            cmd.Parameters.AddWithValue("i", Guid.NewGuid());
            cmd.Parameters.AddWithValue("t", OtherTenantId);
            cmd.Parameters.AddWithValue("c", id);
            cmd.Parameters.AddWithValue("e", Guid.NewGuid());
            await cmd.ExecuteNonQueryAsync();
        }

        await using var db = rig.Db();
        Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(rig.Scan(id))));
    }

    // ── Two requests for one person at once ───────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Two_check_outs_at_once_close_the_day_once()
    {
        // Both read the open day before either closes it. Without a lock both closed it: two «checked out» lines, two
        // notifications, and whichever wrote last decided the time.
        await using var rig = await CreateAsync();
        await CheckedInAtMorningAsync(rig);
        var meet = new RendezvousInjector(TodaysBlocks);
        await using var a = rig.Db(meet);
        await using var b = rig.Db(meet);

        var results = await Task.WhenAll(
            rig.Controller(a, Evening).Scan(rig.Scan(Guid.NewGuid())),
            rig.Controller(b, Evening.AddSeconds(5)).Scan(rig.Scan(Guid.NewGuid())));

        Assert.Single(results, r => Action(r) == "CheckOut");
        Assert.Equal((1, 1 + 1, 1, 1), await CountsAsync(rig));
    }

    [PgFact]
    public async Task A_check_in_and_a_second_tap_at_once_make_one_record()
    {
        await using var rig = await CreateAsync();
        var meet = new RendezvousInjector(TodaysBlocks);
        await using var a = rig.Db(meet);
        await using var b = rig.Db(meet);

        var results = await Task.WhenAll(
            rig.Controller(a, Morning).Scan(rig.Scan(Guid.NewGuid())),
            rig.Controller(b, Morning.AddSeconds(3)).Scan(rig.Scan(Guid.NewGuid())));

        Assert.Single(results, r => Action(r) == "CheckIn");
        var (records, _, checkIns, checkOuts) = await CountsAsync(rig);
        Assert.Equal((1, 1, 0), (records, checkIns, checkOuts));
    }
}
