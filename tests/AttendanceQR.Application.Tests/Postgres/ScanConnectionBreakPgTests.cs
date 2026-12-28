using System.Data.Common;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Notifications;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;
using static AttendanceQR.Application.Tests.Postgres.ScanCommitMarkersPgTests;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// 26.12.2026: once the scan's connection is broken, can anything of the scan still be written — on another connection,
/// outside its transaction? No: its context is pinned to the transaction's connection (ScanConnectionGuard).
///
/// EF Core 10 with Npgsql 10, on a context that is not pinned — as every context but a scan's is (the first five tests).
/// After a break, a statement that needs the dead transaction is refused before it is sent: Npgsql will not attach a
/// completed transaction to a command («Transaction is already completed») — EF Core's own savepoint before a save, a
/// savepoint of ours or a rollback to one, raw SQL — and the COMMIT throws ObjectDisposedException. A READ is not refused:
/// EF Core opens a fresh connection, drops the transaction without a word and runs it there, and from then on every save
/// and every raw statement commits on its own, outside the transaction its caller still thinks it is in. So does a save
/// straight after the break once EF Core's automatic savepoints are off. And a break while EF Core RELEASES the savepoint
/// it took for a save is no error at all: EF Core logs it (BatchExecutorFailedToReleaseSavepoint) and the save returns as
/// saved — for rows that went with the transaction. That is what the guard is for.
///
/// The scan (the rest), broken at each step that can meet a broken connection: it opens no connection but its
/// transaction's, and leaves the database exactly as it found it, every table. Where a failure is swallowed — by the scan,
/// or by EF Core itself at a save's savepoint release (a new phone's binding, then the shift's read; the check-in's own
/// save, then the selfie's queue) — the next call that would need a fresh connection is refused. The scan ends in that
/// refusal, or, where a catch swallows the refusal too, in its COMMIT, which cannot be sent; either way it writes nothing,
/// and the log says what became of it (TX LOST or NOT SENT, reopened=False). Since Mərhələ 3 (28.12.2026) that is answered
/// 503 «ScanBusy» — live or from the phone's queue — with a SCAN BUSY reason=connection-lost line carrying the failure;
/// it was a 500, which the phone set aside for a live tap. Sent again as the phone sends it (SentAgain: the same id, the
/// time it was tapped, the same selfie), the tap is recorded once, in full; sent once more, it is answered from the ledger.
///
/// The break is real: the connection's server process is ended from outside just before the chosen statement
/// (BreakConnectionInjector), or just before EF Core releases a save's savepoint (BreakAtSavepointRelease), so it meets a
/// connection that is gone, as it does when the database stops answering — not a server-side error, which a savepoint can
/// undo (ScanServerFaultsPgTests).
/// </summary>
public class ScanConnectionBreakPgTests(ITestOutputHelper output)
{
    /// <summary>08:00 in Baku on a Tuesday, inside the rig's 07:00–17:00 shift.</summary>
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);

    /// <summary>17:30 in Baku the same day — after the shift's end.</summary>
    private static readonly DateTime Evening = new(2026, 11, 10, 13, 30, 0, DateTimeKind.Utc);

    private static readonly DateOnly Today = new(2026, 11, 10);

    // ─── EF Core after a break, whatever the caller ─────────────────────────────────────────────────

    [PgFact]
    public async Task After_a_break_a_save_is_refused_before_it_is_sent_and_writes_nothing()
    {
        await using var rig = await CreateAsync();
        await using var db = rig.Db();
        await using var tx = await db.Database.BeginTransactionAsync();
        await ConnectionBreaks.TerminateAsync(db);

        db.AuditLogs.Add(new AuditLog { EmployeeId = rig.EmployeeId, EventType = AuditEventType.CheckInSuccess, Reason = "probe-a" });
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());

        output.WriteLine($"(a) save after a break: {thrown}");
        // EF Core opened a fresh connection for the save and dropped the transaction on the way — but its savepoint before
        // the save is on the transaction it had already taken in hand, the dead one, and that is refused before anything
        // is sent.
        AssertRefusedOnTheDeadTransaction(thrown);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(0, await AuditProbesAsync(rig, "probe-a"));
    }

    [PgFact]
    public async Task After_a_break_a_read_reopens_the_connection_and_the_next_save_commits_outside_the_transaction()
    {
        await using var rig = await CreateAsync();
        await using var db = rig.Db();
        await using var tx = await db.Database.BeginTransactionAsync();
        await ConnectionBreaks.TerminateAsync(db);

        // THE HAZARD, at EF Core's level: a read after the break does not fail. EF Core opens a fresh connection, drops the
        // transaction it can no longer use — silently — and the save after it commits on its own, outside the transaction
        // the caller still thinks it is in. The caller's COMMIT then fails; the row stays.
        var tenants = await db.Tenants.IgnoreQueryFilters().CountAsync();
        Assert.True(tenants > 0);
        Assert.Null(db.Database.CurrentTransaction);
        db.AuditLogs.Add(new AuditLog { EmployeeId = rig.EmployeeId, EventType = AuditEventType.CheckInSuccess, Reason = "probe-b" });
        await db.SaveChangesAsync();
        var commit = await Assert.ThrowsAnyAsync<Exception>(() => tx.CommitAsync());

        output.WriteLine($"(b) read, then save after a break: the save succeeded; the COMMIT threw {commit.GetType().Name}");
        Assert.IsType<ObjectDisposedException>(commit);
        Assert.Equal(1, await AuditProbesAsync(rig, "probe-b"));
    }

    [PgFact]
    public async Task After_a_break_raw_sql_is_refused_until_a_read_has_reopened_the_connection_and_then_commits_outside()
    {
        await using var rig = await CreateAsync();
        await using var db = rig.Db();
        await using var tx = await db.Database.BeginTransactionAsync();
        await ConnectionBreaks.TerminateAsync(db);

        // Straight after the break, raw SQL is refused as the save is: the transaction is still EF Core's, and dead.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => NoteRebuildAsync(db, new DateOnly(2026, 11, 8)));
        output.WriteLine($"(c) raw SQL after a break: {refused.GetType().Name}: {refused.Message}");
        AssertRefusedOnTheDeadTransaction(refused);

        // After a read it is not: the read reopened the connection outside the transaction, and the SQL runs there.
        await db.Tenants.IgnoreQueryFilters().CountAsync();
        await NoteRebuildAsync(db, new DateOnly(2026, 11, 9));
        Assert.Null(db.Database.CurrentTransaction);
        await using var check = rig.Db();
        Assert.Equal([new DateOnly(2026, 11, 9)], await check.PendingSummaryRebuilds.Select(r => r.Date).ToListAsync());
    }

    [PgFact]
    public async Task With_automatic_savepoints_off_a_save_straight_after_a_break_commits_outside_the_transaction()
    {
        // What makes a save straight after a break safe is EF Core's own savepoint before it (test (a)), which is on by
        // default and on in production. Without it nothing in the save needs the dead transaction any more.
        await using var rig = await CreateAsync();
        await using var db = rig.Db();
        db.Database.AutoSavepointsEnabled = false;
        await using var tx = await db.Database.BeginTransactionAsync();
        await ConnectionBreaks.TerminateAsync(db);

        db.AuditLogs.Add(new AuditLog { EmployeeId = rig.EmployeeId, EventType = AuditEventType.CheckInSuccess, Reason = "probe-d" });
        await db.SaveChangesAsync();

        output.WriteLine("(d) save after a break, automatic savepoints off: it succeeded, outside the transaction");
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(1, await AuditProbesAsync(rig, "probe-d"));
    }

    [PgFact]
    public async Task A_break_while_EF_Core_releases_the_savepoint_of_a_save_is_swallowed_and_the_save_reports_rows_that_are_gone()
    {
        // A failure EF Core swallows itself: the RELEASE of the savepoint it took for a save. It is logged
        // (RelationalEventId.BatchExecutorFailedToReleaseSavepoint) and the save returns as saved — for rows that went with
        // the transaction. The caller cannot tell; a read after it reopens outside the transaction, as in (b).
        await using var rig = await CreateAsync();
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"AuditLogs\"", StringComparison.Ordinal));
        await using var db = rig.Db(brk.Interceptors);
        await using var tx = await db.Database.BeginTransactionAsync();

        db.AuditLogs.Add(new AuditLog { EmployeeId = rig.EmployeeId, EventType = AuditEventType.CheckInSuccess, Reason = "probe-e" });
        var saved = await db.SaveChangesAsync();

        output.WriteLine($"(e) broken at the save's RELEASE SAVEPOINT: SaveChanges returned {saved}; connection {db.Database.GetDbConnection().State}");
        Assert.Equal(1, brk.Fired);
        Assert.Equal(1, saved);
        Assert.NotEqual(System.Data.ConnectionState.Open, db.Database.GetDbConnection().State);
        Assert.Equal(0, await AuditProbesAsync(rig, "probe-e"));

        await db.Tenants.IgnoreQueryFilters().CountAsync();
        Assert.Null(db.Database.CurrentTransaction);
        db.AuditLogs.Add(new AuditLog { EmployeeId = rig.EmployeeId, EventType = AuditEventType.CheckInSuccess, Reason = "probe-f" });
        await db.SaveChangesAsync();
        Assert.Equal(1, await AuditProbesAsync(rig, "probe-f"));
        Assert.IsType<ObjectDisposedException>(await Assert.ThrowsAnyAsync<Exception>(() => tx.CommitAsync()));
    }

    // ─── the scan, broken at each step that can meet it ─────────────────────────────────────────────
    //
    // Each point live — the tap as the person makes it — and, where a tap can be either, from the phone's queue: the
    // same tap sent a couple of minutes later, offline, with the time it was tapped. Every one is answered 503 «ScanBusy»
    // with nothing of it written (Mərhələ 3), and sent again as the phone sends it, it is recorded once, at the time it
    // was tapped, under its id, with its selfie; sent once more, it is answered from the ledger.

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_in_broken_at_the_notification_lookup_writes_nothing_is_busy_and_is_recorded_once_sent_again(bool queued)
    {
        // The one step where the scan swallows a break BEFORE the check-in's save (NotificationOutbox.StageAsync catches what
        // its guarded read throws): the save is then the first EF Core call after the break, and EF Core reaches for a fresh
        // connection for it — refused. Nothing is written, and nothing was tried on another connection.
        await using var rig = await CreateAsync();
        await WantNotificationsAsync(rig);
        var (tap, tappedAt) = Tap(rig, Morning, queued);

        var (thrown, log, _, connections) = await BreakScanAsync(
            rig, "FROM \"NotificationPreferences\"", Morning, tap, "before-commit", Outbox());

        Assert.IsType<ScanTransactionLostException>(thrown);
        Assert.Equal(1, connections.Refused);
        await AssertNothingOfTheCheckInAsync(rig, tap.ClientScanId!.Value);
        AssertLostBeforeCommit(log, tap);
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning, Outbox());
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_in_broken_at_its_own_save_writes_nothing_is_busy_and_is_recorded_once_sent_again(bool queued)
    {
        await using var rig = await CreateAsync();
        var (tap, tappedAt) = Tap(rig, Morning, queued);

        var (thrown, log, _) = await BreakScanAsync(rig, "INSERT INTO \"AttendanceRecords\"", Morning, tap, "before-commit");

        AssertTransientBreak(thrown);
        Assert.Contains(Chain(thrown), e => e is DbUpdateException);
        await AssertNothingOfTheCheckInAsync(rig, tap.ClientScanId!.Value);
        AssertLostBeforeCommit(log, tap);
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_in_with_a_notification_broken_at_its_own_save_is_not_saved_again_writes_nothing_and_is_busy(bool queued)
    {
        // A save that failed with a notification event in it is tried once more without the event (CheckInAsync) — but only
        // for a DbUpdateException, and a broken connection reaches it as EF Core's «transient failure» instead: the scan
        // fails at once, as it did. (Tried again, the save would have been refused on the dead transaction and thrown
        // that refusal instead of this.)
        await using var rig = await CreateAsync();
        await WantNotificationsAsync(rig);
        var (tap, tappedAt) = Tap(rig, Morning, queued);

        var (thrown, log, _) = await BreakScanAsync(
            rig, "INSERT INTO \"AttendanceRecords\"", Morning, tap, "before-commit", Outbox());

        AssertTransientBreak(thrown);
        Assert.Contains(Chain(thrown), e => e is DbUpdateException);
        Assert.DoesNotContain(log.Entries, e => e.Template == "Check-in {RecordId}: saved without its notification event");
        await AssertNothingOfTheCheckInAsync(rig, tap.ClientScanId!.Value);
        AssertLostBeforeCommit(log, tap);
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning, Outbox());
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_in_broken_at_the_selfie_queue_writes_nothing_its_commit_is_never_sent_and_it_is_busy(bool queued)
    {
        await using var rig = await CreateAsync();
        var (tap, tappedAt) = Tap(rig, Morning, queued, photo: Selfie);

        var (thrown, log, _) = await BreakScanAsync(rig, "INSERT INTO \"PendingPhotoUploads\"", Morning, tap, "commit");

        // The photo's failure is swallowed, as it always was; nothing reads after it, and the COMMIT cannot go out. The
        // answer is made of that COMMIT's own failure — the very exception NOT SENT was logged with.
        Assert.IsType<ObjectDisposedException>(thrown);
        Assert.Contains(Chain(thrown), e => e is NpgsqlException);
        await AssertNothingOfTheCheckInAsync(rig, tap.ClientScanId!.Value);
        Assert.Collection(log.Scan,
            lost => Assert.Matches(
                $"^SCAN TX LOST step=photo-queue stepMs=\\d+ txMs=\\d+ reopened=False scanId={tap.ClientScanId:D} offline={queued} traceId=\\S+$", lost.Message),
            notSent =>
            {
                Assert.Matches(
                    $"^SCAN COMMIT NOT SENT commitMs=\\d+ txMs=\\d+ reopened=False scanId={tap.ClientScanId:D} offline={queued} traceId=\\S+$", notSent.Message);
                Assert.Same(thrown, notSent.Exception);
            },
            busy => Assert.StartsWith("SCAN BUSY reason=connection-lost step=commit ", busy.Message));
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning);
    }

    [PgFact]
    public async Task A_past_days_check_in_broken_at_the_selfie_queue_stops_at_its_stale_day_note_writes_nothing_and_is_busy()
    {
        // An offline replay of yesterday: after the photo, the stale-day note's savepoint is the next step, and it is
        // refused on the dead transaction before any COMMIT is tried — one TX LOST, no COMMIT line.
        await using var rig = await CreateAsync();
        var tappedAt = Morning.AddDays(-1);
        var tap = rig.Scan(Guid.NewGuid(), offline: true, takenUtc: tappedAt, photoBase64: Selfie);

        var (thrown, log, _) = await BreakScanAsync(rig, "INSERT INTO \"PendingPhotoUploads\"", Morning, tap, "before-commit");

        AssertRefusedOnTheDeadTransaction(thrown);
        await AssertNothingOfTheCheckInAsync(rig, tap.ClientScanId!.Value);
        Assert.Collection(log.Scan,
            lost => Assert.Matches(
                $"^SCAN TX LOST step=photo-queue stepMs=\\d+ txMs=\\d+ reopened=False scanId={tap.ClientScanId:D} offline=True traceId=\\S+$", lost.Message),
            busy => Assert.StartsWith("SCAN BUSY reason=connection-lost step=before-commit ", busy.Message));
        // Sent again, the past day is recorded — and noted for its summary once.
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning);
        await using var check = rig.Db();
        Assert.Equal([Today.AddDays(-1)], await check.PendingSummaryRebuilds.Select(r => r.Date).ToListAsync());
    }

    [PgFact]
    public async Task A_past_days_check_in_broken_at_its_stale_day_note_writes_nothing_and_is_busy()
    {
        await using var rig = await CreateAsync();
        var tappedAt = Morning.AddDays(-1);
        var tap = rig.Scan(Guid.NewGuid(), offline: true, takenUtc: tappedAt);

        var (thrown, log, _) = await BreakScanAsync(rig, "INSERT INTO \"PendingSummaryRebuilds\"", Morning, tap, "before-commit");

        // The note's own failure would be swallowed (a savepoint of its own) — but the rollback to that savepoint is
        // refused on the dead transaction, and that refusal is what the scan fails with.
        AssertRefusedOnTheDeadTransaction(thrown);
        await AssertNothingOfTheCheckInAsync(rig, tap.ClientScanId!.Value);
        AssertLostBeforeCommit(log, tap);
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning);
        await using var check = rig.Db();
        Assert.Equal([Today.AddDays(-1)], await check.PendingSummaryRebuilds.Select(r => r.Date).ToListAsync());
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_in_beside_a_voided_session_broken_as_it_closes_that_session_writes_nothing_and_is_busy_not_a_duplicate(bool queued)
    {
        // A flexible shift's arrival beside a session an admin voided: the one-open-row-per-day index refuses the insert
        // with a real 23505 inside the scan's transaction, and the scan closes the voided session and saves again
        // (SaveCheckInAsync). That second save catches a DbUpdateException as «another tap took the slot» and answers the
        // scan «DuplicateCheckIn» — which a phone files as recorded, and drops. Broken there, the scan is answered «busy»
        // instead: EF Core reports the break as its «transient failure», which that catch does not take (and had it taken
        // it, the ledger read that follows would have been refused on the dead transaction). Nothing is written; sent
        // again, the voided session is closed at the tap and the arrival recorded beside it, once.
        await using var rig = await CreateAsync();
        Guid voided;
        await using (var setup = rig.Db())
        {
            var flexible = new Schedule
            {
                Id = Guid.NewGuid(), TenantId = TenantId, LocationId = rig.LocationId, Name = "Elastik qrafik",
                ShiftStart = new TimeOnly(0, 0), ShiftEnd = new TimeOnly(23, 59), IsFlexible = true, WorkDaysMask = 127,
            };
            setup.Schedules.Add(flexible);
            (await setup.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = flexible.Id;
            var session = new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                AttendanceDate = Today, CheckInAtUtc = Morning.AddHours(-3), Status = AttendanceStatus.OnTime,
                VoidedAtUtc = Morning.AddHours(-2),
            };
            setup.AttendanceRecords.Add(session);
            await setup.SaveChangesAsync();
            voided = session.Id;
        }
        var (tap, tappedAt) = Tap(rig, Morning, queued);

        // A check-in updates no record of its own before its COMMIT: the one UPDATE is the voided session's closing.
        var (thrown, log, brk) = await BreakScanAsync(rig, "UPDATE \"AttendanceRecords\"", Morning, tap, "before-commit");

        Assert.Contains("UPDATE \"AttendanceRecords\"", brk.FiredOn, StringComparison.Ordinal);
        AssertTransientBreak(thrown);
        Assert.Contains(Chain(thrown), e => e is DbUpdateException);
        AssertLostBeforeCommit(log, tap);
        await using (var check = rig.Db())
        {
            Assert.Null((await check.AttendanceRecords.AsNoTracking().SingleAsync()).CheckOutAtUtc);
            Assert.Equal(0, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckInRejected));
        }

        var again = await SendAgainAsync(rig, tap, tappedAt, Morning, "CheckIn", outbox: null);
        await using (var check = rig.Db())
        {
            var days = await check.AttendanceRecords.AsNoTracking().OrderBy(r => r.CheckInAtUtc).ToListAsync();
            Assert.Equal(2, days.Count);
            Assert.Equal(voided, days[0].Id);
            Assert.Equal(tappedAt, days[0].CheckOutAtUtc);
            Assert.Equal(tappedAt, days[1].CheckInAtUtc);
            Assert.Null(days[1].CheckOutAtUtc);
            Assert.Equal(1, await check.ProcessedScans.CountAsync(p => p.ClientScanId == again.ClientScanId));
            Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.Reason == $"VoidedSessionClosed|{voided}"));
            Assert.Equal(2, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckInSuccess));
            Assert.Equal(0, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckInRejected));
        }
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_in_whose_command_timeout_goes_unanswered_loses_its_connection_writes_nothing_and_is_busy(bool queued)
    {
        // Before the COMMIT: the check-in's row waits — on a lock held elsewhere here, as it would on a stalled disk —
        // past its command timeout, and Npgsql gives the connection up instead of waiting for the cancellation's
        // answer. No connection was ended from outside: Npgsql ended it itself. The transaction went
        // with it, so nothing was written: «busy». A command timeout the connection survives — its cancellation answered —
        // stays a 500 (ScanBusyClassificationPgTests.A_command_timeout_the_connection_survives_stays_a_500).
        await using var rig = await CreateAsync();
        var (tap, tappedAt) = Tap(rig, Morning, queued);
        var timeout = new CommandTimeoutInjector(sql => sql.Contains("INSERT INTO \"AttendanceRecords\"", StringComparison.Ordinal), 1);
        var connections = new ConnectionOpenings();
        var log = new CapturedScanLog();
        var before = await DatabaseContents.ReadAsync(rig);

        IActionResult answer;
        await using (var blocker = new NpgsqlConnection(rig.Database.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var hold = await blocker.BeginTransactionAsync();
            await using (var lockIt = new NpgsqlCommand("""LOCK TABLE "AttendanceRecords" IN SHARE MODE""", blocker, hold))
                await lockIt.ExecuteNonQueryAsync();
            await using (var db = NoCancellationWait(rig, connections, timeout))
            {
                answer = await rig.Controller(db, Morning, logger: log).Scan(tap);
                Assert.False(ScanConnectionGuard.IsPinned(db));
            }
            await hold.RollbackAsync();
        }

        output.WriteLine($"answered: {(answer as ObjectResult)?.StatusCode} {Error(answer) ?? Action(answer)}");
        var thrown = AssertAnsweredBusy(answer, log, tap, "before-commit");
        output.WriteLine($"thrown: {Describe(thrown)}");
        output.WriteLine($"connections opened {connections.Opened}, refused {connections.Refused}");
        foreach (var line in log.Scan)
            output.WriteLine("  " + line.Message);
        Assert.Equal(1, timeout.Fired);
        Assert.Contains(Chain(thrown), e => e is TimeoutException);
        Assert.DoesNotContain(Chain(thrown), e => e is PostgresException);
        AssertLostBeforeCommit(log, tap);
        Assert.Equal(1, connections.Opened);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
        AssertWellFormed(log);
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_out_broken_at_the_company_switch_read_writes_nothing_and_is_busy(bool queued)
    {
        await using var rig = await CreateAsync();
        var open = await SeedOpenDayAsync(rig);
        var (tap, tappedAt) = Tap(rig, Evening, queued);

        var (thrown, log, brk) = await BreakScanAsync(rig, "\"EnabledFeatures\"", Evening, tap, "before-commit");

        Assert.StartsWith("SELECT t.\"EnabledFeatures\"", brk.FiredOn);
        AssertRefusedOnTheDeadTransaction(thrown);
        await AssertNothingOfTheCheckOutAsync(rig, open, tap.ClientScanId!.Value);
        AssertLostBeforeCommit(log, tap);
        await AssertCheckOutRecordedOnceSentAgainAsync(rig, open, tap, tappedAt, Evening);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_out_broken_at_its_own_save_writes_nothing_and_is_busy(bool queued)
    {
        await using var rig = await CreateAsync();
        var open = await SeedOpenDayAsync(rig);
        var (tap, tappedAt) = Tap(rig, Evening, queued);

        var (thrown, log, _) = await BreakScanAsync(rig, "UPDATE \"AttendanceRecords\"", Evening, tap, "before-commit");

        AssertTransientBreak(thrown);
        Assert.Contains(Chain(thrown), e => e is DbUpdateException);
        await AssertNothingOfTheCheckOutAsync(rig, open, tap.ClientScanId!.Value);
        AssertLostBeforeCommit(log, tap);
        await AssertCheckOutRecordedOnceSentAgainAsync(rig, open, tap, tappedAt, Evening);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_out_with_a_notification_broken_at_its_own_save_is_not_saved_again_writes_nothing_and_is_busy(bool queued)
    {
        await using var rig = await CreateAsync();
        await WantNotificationsAsync(rig);
        var open = await SeedOpenDayAsync(rig);
        var (tap, tappedAt) = Tap(rig, Evening, queued);

        var (thrown, log, _) = await BreakScanAsync(rig, "UPDATE \"AttendanceRecords\"", Evening, tap, "before-commit", Outbox());

        // As the check-in's: the retry without the event is for a DbUpdateException, which this is not.
        AssertTransientBreak(thrown);
        Assert.Contains(Chain(thrown), e => e is DbUpdateException);
        Assert.DoesNotContain(log.Entries, e => e.Template == "Check-out {RecordId}: saved without its notification event");
        await AssertNothingOfTheCheckOutAsync(rig, open, tap.ClientScanId!.Value);
        AssertLostBeforeCommit(log, tap);
        await AssertCheckOutRecordedOnceSentAgainAsync(rig, open, tap, tappedAt, Evening, Outbox());
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_out_broken_at_the_exit_selfie_queue_writes_nothing_and_is_busy(bool queued)
    {
        // The check-out's row is already saved inside the transaction when its exit selfie is queued: a break there must
        // take the saved check-out with it — never leave it standing without its ledger row or its audit line.
        await using var rig = await CreateAsync();
        await using (var setup = rig.Db())
        {
            (await setup.Tenants.SingleAsync(t => t.Id == TenantId)).EnabledFeatures = TenantFeatures.ExitFaceCheck;
            await setup.SaveChangesAsync();
        }
        var open = await SeedOpenDayAsync(rig);
        var (tap, tappedAt) = Tap(rig, Evening, queued, photo: Selfie);

        var (thrown, log, _) = await BreakScanAsync(rig, "\"PendingCheckOutPhotos\"", Evening, tap, "before-commit");

        AssertRefusedOnTheDeadTransaction(thrown);
        await AssertNothingOfTheCheckOutAsync(rig, open, tap.ClientScanId!.Value);
        await using (var check = rig.Db())
            Assert.Equal(0, await check.PendingCheckOutPhotos.CountAsync());
        AssertLostBeforeCommit(log, tap);

        // Sent again: the check-out, and its exit selfie — the very photo the phone kept — queued for the check.
        await AssertCheckOutRecordedOnceSentAgainAsync(rig, open, tap, tappedAt, Evening);
        await using (var check = rig.Db())
        {
            var exit = await check.PendingCheckOutPhotos.AsNoTracking().SingleAsync();
            Assert.Equal(open, exit.RecordId);
            Assert.Equal(Convert.FromBase64String(Selfie), exit.Bytes);
        }
    }

    [PgFact]
    public async Task Check_in_from_a_new_phone_broken_while_EF_Core_releases_the_binding_savepoint_writes_nothing_is_busy_and_its_replay_binds_the_phone_once()
    {
        // A failure EF Core swallows itself (test (e)), on the scan's path: a phone seen for the first time is bound in a
        // save of its own (ResolveDeviceAsync); broken while EF Core releases that save's savepoint, the save returns as
        // saved and the scan goes on to READ the shift (ResolveShiftAsync) — for which EF Core reaches for a fresh
        // connection, outside the transaction and the person's lock. Refused: the scan ends there, answered «busy». Not a
        // row of it is anywhere — no arrival, no ledger row, no audit line, no binding — and nothing was tried on another
        // connection.
        await using var rig = await CreateAsync();
        var id = Guid.NewGuid();
        var tap = rig.Scan(id, fingerprint: "device-fp-new");
        var before = await DatabaseContents.ReadAsync(rig);
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal));
        var connections = new ConnectionOpenings();
        var log = new CapturedScanLog();
        IActionResult answer;
        await using (var db = rig.Db([connections, .. brk.Interceptors]))
        {
            answer = await rig.Controller(db, Morning, logger: log).Scan(tap);
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }

        var thrown = AssertAnsweredBusy(answer, log, tap, "before-commit");
        output.WriteLine($"thrown: {Describe(thrown)}");
        output.WriteLine($"connections opened {connections.Opened}, refused {connections.Refused}");
        foreach (var line in log.Scan)
            output.WriteLine("  " + line.Message);
        Assert.Equal(1, brk.Fired);
        Assert.IsType<ScanTransactionLostException>(thrown);
        // One connection all along — the transaction's; the one EF Core reached for after the break was refused.
        Assert.Equal((1, 1), (connections.Opened, connections.Refused));
        AssertLostBeforeCommit(log, tap);
        AssertWellFormed(log);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));

        // The same tap again, as the phone sends it: nothing of it was recorded, so it is recorded now — once, and in full,
        // the phone's binding with it. Sent once more, it is answered from the ledger.
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, Morning, Morning);
        await using var check = rig.Db();
        Assert.Equal(1, await check.DeviceBindings.CountAsync(d => d.DeviceFingerprint == "device-fp-new" && d.IsActive));
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.DeviceAutoBound));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_in_with_a_selfie_broken_while_EF_Core_releases_its_own_saves_savepoint_writes_nothing_and_is_busy_though_the_selfie_queue_swallows_the_refusal(bool queued)
    {
        // The same failure EF Core swallows, at the check-in's own save — the record, its ledger row and its audit line: the
        // save returns as saved. The next call that needs a connection is the selfie's queue: EF Core lets the transaction
        // go on its way to a fresh connection for that save, the guard refuses it (ScanConnectionGuard), and the queue's
        // catch swallows the refusal as it swallows any failure of its own. The scan goes on to its COMMIT, which cannot be
        // sent, and writes nothing anywhere — on one connection, the log saying so (reopened=False) — and is answered «busy»
        // for that COMMIT's failure. Its replay is recorded once, selfie and all.
        await using var rig = await CreateAsync();
        var (tap, tappedAt) = Tap(rig, Morning, queued, photo: Selfie);
        var before = await DatabaseContents.ReadAsync(rig);
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"AttendanceRecords\"", StringComparison.Ordinal));
        var connections = new ConnectionOpenings();
        var log = new CapturedScanLog();
        IActionResult answer;
        await using (var db = rig.Db([connections, .. brk.Interceptors]))
        {
            answer = await rig.Controller(db, Morning, logger: log).Scan(tap);
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }

        var thrown = AssertAnsweredBusy(answer, log, tap, "commit");
        output.WriteLine($"thrown: {Describe(thrown)}");
        output.WriteLine($"connections opened {connections.Opened}, refused {connections.Refused}");
        foreach (var line in log.Scan)
            output.WriteLine("  " + line.Message);
        Assert.Equal(1, brk.Fired);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
        Assert.IsType<ObjectDisposedException>(thrown); // the COMMIT's: the refusal itself was swallowed
        Assert.Equal((1, 1), (connections.Opened, connections.Refused));
        Assert.Collection(log.Scan,
            lost => Assert.Matches(
                $"^SCAN TX LOST step=photo-queue stepMs=\\d+ txMs=\\d+ reopened=False scanId={tap.ClientScanId:D} offline={queued} traceId=\\S+$", lost.Message),
            notSent =>
            {
                Assert.Matches(
                    $"^SCAN COMMIT NOT SENT commitMs=\\d+ txMs=\\d+ reopened=False scanId={tap.ClientScanId:D} offline={queued} traceId=\\S+$", notSent.Message);
                Assert.Same(thrown, notSent.Exception);
            },
            busy => Assert.StartsWith("SCAN BUSY reason=connection-lost step=commit ", busy.Message));
        AssertWellFormed(log);

        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_out_broken_while_EF_Core_releases_its_own_saves_savepoint_writes_nothing_its_commit_is_never_sent_and_it_is_busy(bool queued)
    {
        // The check-out's own save — the day's exit, its ledger row, its audit line — and the break as EF Core releases
        // that save's savepoint: swallowed, the save returns as saved. Nothing needs the connection after it (no exit
        // selfie, and today's day leaves no note), so the next to is the COMMIT, which cannot be sent: NOT SENT with
        // reopened=False, nothing written, answered «busy» for that COMMIT's own failure. The check-out at the commit step,
        // as the check-in's above; sent again, it is recorded once, at the time it was tapped.
        await using var rig = await CreateAsync();
        var open = await SeedOpenDayAsync(rig);
        var (tap, tappedAt) = Tap(rig, Evening, queued);
        var before = await DatabaseContents.ReadAsync(rig);
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("UPDATE \"AttendanceRecords\"", StringComparison.Ordinal));
        var connections = new ConnectionOpenings();
        var log = new CapturedScanLog();
        IActionResult answer;
        await using (var db = rig.Db([connections, .. brk.Interceptors]))
        {
            answer = await rig.Controller(db, Evening, logger: log).Scan(tap);
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }

        var thrown = AssertAnsweredBusy(answer, log, tap, "commit");
        output.WriteLine($"thrown: {Describe(thrown)}");
        output.WriteLine($"connections opened {connections.Opened}, refused {connections.Refused}");
        foreach (var line in log.Scan)
            output.WriteLine("  " + line.Message);
        Assert.Equal(1, brk.Fired);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
        Assert.IsType<ObjectDisposedException>(thrown);
        Assert.Equal((1, 0), (connections.Opened, connections.Refused));
        Assert.Collection(log.Scan,
            notSent =>
            {
                Assert.Matches(
                    $"^SCAN COMMIT NOT SENT commitMs=\\d+ txMs=\\d+ reopened=False scanId={tap.ClientScanId:D} offline={queued} traceId=\\S+$", notSent.Message);
                Assert.Same(thrown, notSent.Exception);
            },
            busy => Assert.StartsWith("SCAN BUSY reason=connection-lost step=commit ", busy.Message));
        AssertWellFormed(log);
        await AssertNothingOfTheCheckOutAsync(rig, open, tap.ClientScanId!.Value);

        await AssertCheckOutRecordedOnceSentAgainAsync(rig, open, tap, tappedAt, Evening);
    }

    [PgFact]
    public async Task A_queued_check_in_from_a_new_phone_broken_at_the_binding_release_is_busy_and_recorded_once_by_its_replay()
    {
        // The phone's queue keeps a scan answered 503 and sends it again as it was, with its id (offlineSync). Its first send
        // broke where the scan above broke and wrote nothing; the replay is recorded as the tap it was — at the tap's time,
        // offline, its selfie queued — with the phone bound once; a third send is answered from the ledger.
        await using var rig = await CreateAsync();
        var tappedAt = Morning.AddMinutes(-3);
        var tap = rig.Scan(Guid.NewGuid(), offline: true, takenUtc: tappedAt, fingerprint: "device-fp-new", photoBase64: Selfie);
        var before = await DatabaseContents.ReadAsync(rig);
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal));
        var log = new CapturedScanLog();
        await using (var db = rig.Db(brk.Interceptors))
            Assert.IsType<ScanTransactionLostException>(
                AssertAnsweredBusy(await rig.Controller(db, Morning, logger: log).Scan(tap), log, tap, "before-commit"));
        Assert.Equal(1, brk.Fired);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));

        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, tappedAt, Morning);
        await using var check = rig.Db();
        Assert.Equal(1, await check.DeviceBindings.CountAsync(d => d.DeviceFingerprint == "device-fp-new" && d.IsActive));
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.DeviceAutoBound));
    }

    [PgFact]
    public async Task A_new_phone_lost_with_its_scan_spends_none_of_the_binding_allowance_and_the_limit_still_holds()
    {
        // Three automatic bindings in thirty days (DeviceBindingOptions.MaxBindsPer30Days), counted from their audit lines
        // (DeviceBindingAllowance); two are spent. The third phone's first scan breaks at its binding, is answered «busy» and
        // writes nothing, so it spends nothing. Its replay binds the phone — the third binding — and the phone is known from
        // then on; a fourth phone is refused for the limit.
        await using var rig = await CreateAsync();
        await using (var setup = rig.Db())
        {
            for (var i = 0; i < 2; i++)
                setup.AuditLogs.Add(new AuditLog
                {
                    EmployeeId = rig.EmployeeId, EventType = AuditEventType.DeviceAutoBound, Reason = $"earlier phone {i}",
                    CreatedAtUtc = Morning.AddDays(-3 - i),
                });
            await setup.SaveChangesAsync();
        }
        var tap = rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-third");
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal));
        var log = new CapturedScanLog();
        await using (var db = rig.Db(brk.Interceptors))
            Assert.IsType<ScanTransactionLostException>(
                AssertAnsweredBusy(await rig.Controller(db, Morning, logger: log).Scan(tap), log, tap, "before-commit"));
        Assert.Equal(1, brk.Fired);
        Assert.Equal(2, await AutoBindingsAsync(rig));

        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning.AddSeconds(30)).Scan(SentAgain(tap, Morning))));
        Assert.Equal(3, await AutoBindingsAsync(rig));
        await using (var db = rig.Db())
            Assert.Equal("CheckOut", Action(await rig.Controller(db, Evening).Scan(rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-third"))));
        Assert.Equal(3, await AutoBindingsAsync(rig));

        IActionResult refused;
        await using (var db = rig.Db())
            refused = await rig.Controller(db, Morning.AddDays(1)).Scan(rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-fourth"));
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<ObjectResult>(refused).StatusCode);
        Assert.Equal("DeviceMismatch", Error(refused));
        Assert.Equal("DeviceBindLimit", Field(refused, "cause"));
        Assert.Equal(3, await AutoBindingsAsync(rig));
        await using var check = rig.Db();
        Assert.Equal(1, await check.DeviceBindings.CountAsync(d => d.DeviceFingerprint == "device-fp-third" && d.IsActive));
        Assert.Equal(0, await check.DeviceBindings.CountAsync(d => d.DeviceFingerprint == "device-fp-fourth"));
    }

    // ─── helpers ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The scan, its connection broken just before the first statement whose SQL contains <paramref name="statement"/>:
    /// answered «busy» for its lost connection at <paramref name="step"/> (AssertAnsweredBusy), and what it ended in — the
    /// failure that rides with its SCAN BUSY line — is returned, with its log and where it broke; all three go to the
    /// test's output. Whatever the step, the scan opened no connection but its transaction's, and the database is left
    /// exactly as it was — every row of every table.
    /// </summary>
    private async Task<BrokenScan> BreakScanAsync(
        PgScanRig rig, string statement, DateTime now, ScanRequest tap, string step, NotificationOutbox? outbox = null)
    {
        var brk = new BreakConnectionInjector(sql => sql.Contains(statement, StringComparison.Ordinal));
        var connections = new ConnectionOpenings();
        var log = new CapturedScanLog();
        var before = await DatabaseContents.ReadAsync(rig);
        IActionResult answer;
        await using (var db = rig.Db(connections, brk))
        {
            answer = await rig.Controller(db, now, outbox: outbox, logger: log).Scan(tap);
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }
        output.WriteLine($"broke before «{brk.FiredOn?.Split('\n')[0]}»");
        output.WriteLine($"answered: {(answer as ObjectResult)?.StatusCode} {Error(answer) ?? Action(answer)}");
        var thrown = AssertAnsweredBusy(answer, log, tap, step);
        output.WriteLine($"thrown: {Describe(thrown)}");
        output.WriteLine($"connections opened {connections.Opened}, refused {connections.Refused}");
        foreach (var line in log.Scan)
            output.WriteLine("  " + line.Message);
        Assert.Equal(1, brk.Fired);
        Assert.Equal(1, connections.Opened);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
        AssertWellFormed(log);
        return new BrokenScan(thrown, log, brk, connections);
    }

    /// <summary>What a broken scan ended in and logged, where it broke, and what its context did about connections.</summary>
    private sealed record BrokenScan(Exception Thrown, CapturedScanLog Log, BreakConnectionInjector Break, ConnectionOpenings Connections)
    {
        public void Deconstruct(out Exception thrown, out CapturedScanLog log, out BreakConnectionInjector brk) =>
            (thrown, log, brk) = (Thrown, Log, Break);
    }

    /// <summary>A tap at <paramref name="now"/> as the person makes it — or, <paramref name="queued"/>, as the phone's
    /// queue sends it a couple of minutes later: offline, with the time it was tapped. Returns the tap and that time.</summary>
    private static (ScanRequest Tap, DateTime TappedAt) Tap(PgScanRig rig, DateTime now, bool queued, string? photo = null)
    {
        var tappedAt = queued ? now.AddMinutes(-2) : now;
        return (rig.Scan(Guid.NewGuid(), offline: queued, takenUtc: queued ? tappedAt : null, photoBase64: photo), tappedAt);
    }

    /// <summary>A scan's two lines, in this order: its transaction found lost as it ended (TX LOST step=before-commit,
    /// reopened=False), and its answer (SCAN BUSY reason=connection-lost step=before-commit).</summary>
    private static void AssertLostBeforeCommit(CapturedScanLog log, ScanRequest tap) =>
        Assert.Collection(log.Scan,
            lost => Assert.Matches(
                $"^SCAN TX LOST step=before-commit txMs=\\d+ reopened=False scanId={tap.ClientScanId:D} offline={tap.Offline} traceId=\\S+$",
                lost.Message),
            busy => Assert.StartsWith("SCAN BUSY reason=connection-lost step=before-commit ", busy.Message));

    /// <summary>
    /// The tap, answered «busy», sent again as the phone sends it (SentAgain), <paramref name="now"/> plus 40 s: recorded
    /// as <paramref name="action"/>. Sent once more 50 s later: answered from the ledger as that action. Returns what was
    /// sent.
    /// </summary>
    private static async Task<ScanRequest> SendAgainAsync(
        PgScanRig rig, ScanRequest tap, DateTime tappedAt, DateTime now, string action, NotificationOutbox? outbox)
    {
        var again = SentAgain(tap, tappedAt);
        Assert.Equal(tap.ClientScanId, again.ClientScanId);
        Assert.Equal(tap.PhotoBase64, again.PhotoBase64);
        Assert.True(again.Offline);
        Assert.Equal(tappedAt, again.ClientTimestampUtc);
        await using (var db = rig.Db())
            Assert.Equal(action, Action(await rig.Controller(db, now.AddSeconds(40), outbox: outbox).Scan(again)));
        await using (var db = rig.Db())
        {
            var third = await rig.Controller(db, now.AddSeconds(90), outbox: outbox).Scan(again);
            Assert.Equal("AlreadyRecorded", Action(third));
            Assert.Equal(action, Field(third, "recordedAction"));
        }
        return again;
    }

    /// <summary>
    /// Sent again (SendAgainAsync), the tap is the day's one check-in — once, in full: its record at the time it was
    /// tapped, its ledger row under its id, its audit line; its selfie, the very bytes the phone kept, queued once; its
    /// notification event, where somebody wants one.
    /// </summary>
    private static async Task AssertCheckInRecordedOnceSentAgainAsync(
        PgScanRig rig, ScanRequest tap, DateTime tappedAt, DateTime now, NotificationOutbox? outbox = null)
    {
        var again = await SendAgainAsync(rig, tap, tappedAt, now, "CheckIn", outbox);
        await using var check = rig.Db();
        Assert.Equal((1, 1, 1), await CheckInsWrittenAsync(check, again.ClientScanId!.Value));
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Equal(tappedAt, day.CheckInAtUtc);
        Assert.True(day.WasOffline);
        var photos = await check.PendingPhotoUploads.AsNoTracking().ToListAsync();
        if (tap.PhotoBase64 is { } selfie)
        {
            var photo = Assert.Single(photos);
            Assert.Equal(day.Id, photo.RecordId);
            Assert.Equal(Convert.FromBase64String(selfie), photo.Bytes);
        }
        else
        {
            Assert.Empty(photos);
        }
        Assert.Equal(outbox is null ? 0 : 1, await check.NotificationEvents.CountAsync());
    }

    /// <summary>Sent again (SendAgainAsync), the tap closes the open day — once, at the time it was tapped, with its
    /// ledger row under its id and its audit line, and its notification event where somebody wants one.</summary>
    private static async Task AssertCheckOutRecordedOnceSentAgainAsync(
        PgScanRig rig, Guid openDay, ScanRequest tap, DateTime tappedAt, DateTime now, NotificationOutbox? outbox = null)
    {
        var again = await SendAgainAsync(rig, tap, tappedAt, now, "CheckOut", outbox);
        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Equal(openDay, day.Id);
        Assert.Equal(tappedAt, day.CheckOutAtUtc);
        Assert.Equal(1, await check.ProcessedScans.CountAsync(p => p.ClientScanId == again.ClientScanId));
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckOutSuccess));
        Assert.Equal(outbox is null ? 0 : 1, await check.NotificationEvents.CountAsync());
    }

    /// <summary>An exception and the ones inside it, with where each was thrown — what the test's output shows.</summary>
    internal static string Describe(Exception thrown) =>
        string.Join(" ← ", Chain(thrown).Select(e => $"{e.GetType().Name} [{e.Source}] «{e.Message.Split('\n')[0]}»"));

    private static NotificationOutbox Outbox() =>
        new(new MemoryCache(new MemoryCacheOptions()), NullLogger<NotificationOutbox>.Instance);

    /// <summary>The statement the break hit, as EF Core reports a failure it takes for transient — its default execution
    /// strategy (no retries) wraps it: an InvalidOperationException with the broken connection inside.</summary>
    private static void AssertTransientBreak(Exception thrown)
    {
        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains(Chain(thrown), e => e is NpgsqlException);
    }

    /// <summary>A statement on the dead transaction, refused before it was sent: Npgsql will not attach a completed
    /// transaction to a command (EF Core 10 sends a savepoint, and a rollback to one, as commands of their own).</summary>
    private static void AssertRefusedOnTheDeadTransaction(Exception thrown)
    {
        var refused = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Null(refused.InnerException);
        Assert.Contains("completed", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>Nothing of the check-in: no record, no ledger row, no audit line, and none of what rides with them.</summary>
    private static async Task AssertNothingOfTheCheckInAsync(PgScanRig rig, Guid scanId)
    {
        await using var check = rig.Db();
        Assert.Equal((0, 0, 0), await CheckInsWrittenAsync(check, scanId));
        Assert.Equal(0, await check.NotificationEvents.CountAsync());
        Assert.Equal(0, await check.PendingPhotoUploads.CountAsync());
        Assert.Equal(0, await check.PendingSummaryRebuilds.CountAsync());
    }

    /// <summary>Nothing of the check-out: the day still open and untouched, no ledger row, no audit line.</summary>
    private static async Task AssertNothingOfTheCheckOutAsync(PgScanRig rig, Guid openDay, Guid scanId)
    {
        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Equal(openDay, day.Id);
        Assert.Null(day.CheckOutAtUtc);
        Assert.Null(day.CheckOutPhotoMissing);
        Assert.Equal(0, await check.ProcessedScans.CountAsync(p => p.ClientScanId == scanId));
        Assert.Equal(0, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckOutSuccess));
        Assert.Equal(0, await check.NotificationEvents.CountAsync());
    }

    private static async Task<Guid> SeedOpenDayAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        var record = new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
            AttendanceDate = Today, CheckInAtUtc = Morning, Status = AttendanceStatus.OnTime,
        };
        db.AttendanceRecords.Add(record);
        await db.SaveChangesAsync();
        return record.Id;
    }

    /// <summary>The stale-day note's own statement (AttendanceController.NoteStaleDayAsync), as raw SQL.</summary>
    private static Task<int> NoteRebuildAsync(Microsoft.EntityFrameworkCore.DbContext db, DateOnly date) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "PendingSummaryRebuilds" ("Id", "TenantId", "Date", "RequestedAtUtc", "Attempts")
            VALUES ({Guid.NewGuid()}, {TenantId}, {date}, {DateTime.UtcNow}, 0)
            """);

    private static async Task<int> AuditProbesAsync(PgScanRig rig, string reason)
    {
        await using var check = rig.Db();
        return await check.AuditLogs.CountAsync(a => a.Reason == reason);
    }

    /// <summary>The first employee's automatic bindings — what DeviceBindingAllowance counts.</summary>
    private static async Task<int> AutoBindingsAsync(PgScanRig rig)
    {
        await using var check = rig.Db();
        return await check.AuditLogs.CountAsync(a => a.EmployeeId == rig.EmployeeId && a.EventType == AuditEventType.DeviceAutoBound);
    }
}

/// <summary>
/// For the context it is given to: how many connections EF Core opened, and how many it was refused on the way
/// (ScanConnectionGuard) — EF Core reports a refused opening as a failed one, with the guard's exception.
/// </summary>
internal sealed class ConnectionOpenings : DbConnectionInterceptor
{
    private int _opened;
    private int _refused;

    public int Opened => Volatile.Read(ref _opened);

    public int Refused => Volatile.Read(ref _refused);

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        Interlocked.Increment(ref _opened);

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _opened);
        return Task.CompletedTask;
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData)
    {
        if (eventData.Exception is ScanTransactionLostException)
            Interlocked.Increment(ref _refused);
    }

    public override Task ConnectionFailedAsync(
        DbConnection connection, ConnectionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        ConnectionFailed(connection, eventData);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Every row of every table in the rig's database, one digest per table: what «nothing was written» is checked against —
/// not the rows a test thought of, but all of them, an UPDATE as much as an INSERT. Read on a connection of its own.
/// </summary>
internal static class DatabaseContents
{
    public static async Task<IReadOnlyList<string>> ReadAsync(PgScanRig rig)
    {
        await using var conn = new NpgsqlConnection(rig.Database.ConnectionString);
        await conn.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
                         "SELECT tablename FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename", conn))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
        var contents = new List<string>(tables.Count);
        foreach (var table in tables)
        {
            await using var digest = new NpgsqlCommand(
                $"SELECT count(*) || ' ' || coalesce(md5(string_agg(t::text, '|' ORDER BY t::text)), '-') FROM \"{table}\" t", conn);
            contents.Add($"{table} {await digest.ExecuteScalarAsync()}");
        }
        Assert.True(contents.Count > 20, "the schema's tables were read");
        return contents;
    }
}

/// <summary>
/// Ends the connection's server process just before EF Core releases the savepoint it took for the first save whose SQL
/// contains the statement <paramref name="after"/> picks out — a statement interceptor cannot reach it: EF Core sends a
/// savepoint's commands itself. <see cref="Interceptors"/> is the pair to give the context.
/// </summary>
internal sealed class BreakAtSavepointRelease(Func<string, bool> after)
{
    private int _armed;
    private int _left = 1;

    public int Fired => 1 - _left;

    public IInterceptor[] Interceptors => [new Arm(this), new Release(this)];

    private void Saw(string sql)
    {
        if (after(sql))
            Volatile.Write(ref _armed, 1);
    }

    private sealed class Arm(BreakAtSavepointRelease owner) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            owner.Saw(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            owner.Saw(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class Release(BreakAtSavepointRelease owner) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> ReleasingSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref owner._armed) == 1 && Interlocked.Exchange(ref owner._left, 0) == 1)
                await ConnectionBreaks.KillAsync(((NpgsqlConnection)transaction.Connection!).ProcessID, cancellationToken);
            return result;
        }
    }
}
