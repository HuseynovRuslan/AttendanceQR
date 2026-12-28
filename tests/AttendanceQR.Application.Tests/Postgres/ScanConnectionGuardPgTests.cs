using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using AttendanceQR.Api;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;
using static AttendanceQR.Application.Tests.Postgres.ScanCommitMarkersPgTests;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// 26.12.2026: ScanConnectionGuard. A pinned context — a scan's, from its lock to its commit — is refused every connection,
/// sync or async, and nothing else is: another context, a pinned one's own after its commit, a unit of work begun without
/// the pin, a module's own transaction all open connections as they always did. The pin is the context's, so parallel
/// requests never share one and a pooled connection carries none to the next request; it is gone however the scan ends —
/// committed, refused, failed, cancelled, rolled back; and a healthy scan sends not one statement more for it.
/// ScanConnectionBreakPgTests breaks the scan at each of its steps.
/// </summary>
public class ScanConnectionGuardPgTests(ITestOutputHelper output)
{
    /// <summary>08:00 in Baku on a Tuesday, inside the rig's 07:00–17:00 shift.</summary>
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);

    /// <summary>17:30 in Baku the same day — after the shift's end.</summary>
    private static readonly DateTime Evening = new(2026, 11, 10, 13, 30, 0, DateTimeKind.Utc);

    // ─── the guard itself ───────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_pinned_context_is_refused_every_connection_sync_or_async_and_another_context_is_not()
    {
        await using var rig = await CreateAsync();
        await using var pinned = rig.Db();
        await using var other = rig.Db();
        ScanConnectionGuard.Pin(pinned);
        try
        {
            // A read, a save, raw SQL, an explicit open — async and sync: none of them reaches a connection.
            await Assert.ThrowsAsync<ScanTransactionLostException>(() => pinned.Tenants.IgnoreQueryFilters().CountAsync());
            Assert.Throws<ScanTransactionLostException>(() => pinned.Tenants.IgnoreQueryFilters().Count());
            pinned.AuditLogs.Add(Probe(rig, "pinned"));
            await Assert.ThrowsAsync<ScanTransactionLostException>(() => pinned.SaveChangesAsync());
            Assert.Throws<ScanTransactionLostException>(() => pinned.SaveChanges());
            await Assert.ThrowsAsync<ScanTransactionLostException>(() => pinned.Database.ExecuteSqlRawAsync("SELECT 1"));
            Assert.Throws<ScanTransactionLostException>(() => pinned.Database.ExecuteSqlRaw("SELECT 1"));
            await Assert.ThrowsAsync<ScanTransactionLostException>(() => pinned.Database.OpenConnectionAsync());
            Assert.Throws<ScanTransactionLostException>(() => pinned.Database.OpenConnection());
            Assert.True(ScanConnectionGuard.Refused(pinned));

            // The other context — the same database, the same pool — reads and writes as ever, meanwhile.
            Assert.False(ScanConnectionGuard.IsPinned(other));
            Assert.True(await other.Tenants.IgnoreQueryFilters().CountAsync() > 0);
            Assert.True(other.Tenants.IgnoreQueryFilters().Count() > 0);
            other.AuditLogs.Add(Probe(rig, "other"));
            await other.SaveChangesAsync();
        }
        finally
        {
            ScanConnectionGuard.Unpin(pinned);
        }

        // Unpinned, the first is any context again: the save it was refused goes through.
        Assert.False(ScanConnectionGuard.IsPinned(pinned));
        Assert.False(ScanConnectionGuard.Refused(pinned));
        await pinned.SaveChangesAsync();
        Assert.Equal(1, await ProbesAsync(rig, "pinned"));
        Assert.Equal(1, await ProbesAsync(rig, "other"));
    }

    [PgFact]
    public async Task A_pinned_unit_after_a_break_EF_Core_swallows_writes_nothing_on_another_connection()
    {
        // EF Core's own swallow (ScanConnectionBreakPgTests (e)) inside a pinned unit: the save returns as saved, and every
        // way on from there — a read, a save, raw SQL, sync or async — is refused before it reaches a connection; the
        // COMMIT cannot go out. Nothing of the transaction is anywhere.
        await using var rig = await CreateAsync();
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"AuditLogs\"", StringComparison.Ordinal));
        var connections = new ConnectionOpenings();
        var before = await DatabaseContents.ReadAsync(rig);
        await using var db = rig.Db([connections, .. brk.Interceptors]);
        var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);

        db.AuditLogs.Add(Probe(rig, "in-the-transaction"));
        Assert.Equal(1, await db.SaveChangesAsync());
        Assert.Equal(1, brk.Fired);
        Assert.True(work.ConnectionLost);

        await Assert.ThrowsAsync<ScanTransactionLostException>(() => db.Tenants.IgnoreQueryFilters().CountAsync());
        Assert.Throws<ScanTransactionLostException>(() => db.Tenants.IgnoreQueryFilters().Count());
        db.AuditLogs.Add(Probe(rig, "after-the-break"));
        await Assert.ThrowsAsync<ScanTransactionLostException>(() => db.SaveChangesAsync());
        Assert.Throws<ScanTransactionLostException>(() => db.SaveChanges());
        await Assert.ThrowsAsync<ScanTransactionLostException>(() => NoteRebuildAsync(db));
        Assert.Throws<ScanTransactionLostException>(() => db.Database.ExecuteSqlRaw("SELECT 1"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => work.CommitAsync());
        await work.DisposeAsync();

        output.WriteLine($"connections opened {connections.Opened}, refused {connections.Refused}");
        Assert.Equal(1, connections.Opened);
        Assert.Equal(6, connections.Refused);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));

        // Disposed, the context is free again: it reads, on a connection of its own.
        Assert.False(ScanConnectionGuard.IsPinned(db));
        Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
    }

    [PgFact]
    public async Task A_pinned_unit_after_a_break_with_raw_sql_first_writes_nothing_either()
    {
        // Raw SQL as the first thing after the break never even reaches for a connection: Npgsql refuses it on the dead
        // transaction (ScanConnectionBreakPgTests (c)). And what follows it is refused by the guard.
        await using var rig = await CreateAsync();
        var connections = new ConnectionOpenings();
        var before = await DatabaseContents.ReadAsync(rig);
        await using var db = rig.Db(connections);
        await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);

        await ConnectionBreaks.TerminateAsync(db);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => NoteRebuildAsync(db));
        Assert.Contains("completed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, connections.Refused);
        await Assert.ThrowsAsync<ScanTransactionLostException>(() => db.Tenants.IgnoreQueryFilters().CountAsync());
        await Assert.ThrowsAsync<ScanTransactionLostException>(() => NoteRebuildAsync(db));

        Assert.Equal((1, 2), (connections.Opened, connections.Refused));
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
    }

    // ─── everything that is not pinned ──────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Contexts_and_units_that_are_not_pinned_go_on_after_a_break_exactly_as_before()
    {
        // Registered for every context, the guard changes nothing for one that is not pinned — the admin screens, the
        // workers, a module's own transaction, a unit of work begun without pinConnection. After a break EF Core goes on
        // with a fresh connection as it always did, sync or async (the probes in ScanConnectionBreakPgTests run on the
        // same registration, and the rest of the PostgreSQL tests with it).
        await using var rig = await CreateAsync();

        // A module's own transaction, read synchronously after the break: reopened, and the save after it commits on its own.
        await using (var db = rig.Db())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await ConnectionBreaks.TerminateAsync(db);
            Assert.True(db.Tenants.IgnoreQueryFilters().Count() > 0);
            Assert.Null(db.Database.CurrentTransaction);
            db.AuditLogs.Add(Probe(rig, "a-module"));
            db.SaveChanges();
        }
        Assert.Equal(1, await ProbesAsync(rig, "a-module"));

        // A unit of work begun without pinConnection: the same, and its log says so — reopened=True, the safety net.
        var log = new CapturedScanLog();
        await using (var db = rig.Db())
        {
            await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, log, Guid.NewGuid());
            Assert.False(ScanConnectionGuard.IsPinned(db));
            await ConnectionBreaks.TerminateAsync(db);
            Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
            work.NoteIfLost("before-commit");
        }
        Assert.Matches("^SCAN TX LOST step=before-commit txMs=\\d+ reopened=True ", Assert.Single(log.Scan).Message);
    }

    // ─── the pin, released whatever the scan ends in ────────────────────────────────────────────────

    [PgFact]
    public async Task A_unit_of_work_unpins_at_its_commit_a_failed_commit_and_its_dispose_and_pins_only_once_it_holds_the_lock()
    {
        await using var rig = await CreateAsync();

        // Committed: unpinned at the COMMIT, so what follows it opens connections again.
        await using (var db = rig.Db())
        {
            await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);
            Assert.True(ScanConnectionGuard.IsPinned(db));
            await work.CommitAsync();
            Assert.False(ScanConnectionGuard.IsPinned(db));
            Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
        }

        // A COMMIT that throws: unpinned all the same.
        await using (var db = rig.Db(new CommitInjector(CommitInjector.Fault.Before)))
        {
            await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => work.CommitAsync());
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }

        // Rolled back — disposed without a commit, twice: unpinned, and nothing of it written.
        await using (var db = rig.Db())
        {
            var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);
            db.AuditLogs.Add(Probe(rig, "rolled-back"));
            await db.SaveChangesAsync();
            await work.DisposeAsync();
            await work.DisposeAsync();
            Assert.False(ScanConnectionGuard.IsPinned(db));
            Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
        }
        Assert.Equal(0, await ProbesAsync(rig, "rolled-back"));

        // Not asked to: never pinned.
        await using (var db = rig.Db())
        {
            await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None);
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }

        // Cancelled while it waits for the person's lock (another scan of theirs holds it): never pinned — and the other,
        // which holds the lock, still is.
        await using (var holderDb = rig.Db())
        {
            await using var holder = await ScanUnitOfWork.BeginAsync(holderDb, rig.EmployeeId, CancellationToken.None, pinConnection: true);
            await using var db = rig.Db();
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, cancel.Token, pinConnection: true));
            Assert.False(ScanConnectionGuard.IsPinned(db));
            Assert.True(ScanConnectionGuard.IsPinned(holderDb));
            Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
        }
    }

    [PgFact]
    public async Task A_scan_leaves_its_context_unpinned_whatever_it_ends_in()
    {
        await using var rig = await CreateAsync();

        // The same context, used again after the scan: not pinned, and it reads.
        static async Task AfterwardsAsync(AppDbContext db)
        {
            Assert.False(ScanConnectionGuard.IsPinned(db));
            Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
        }

        // Recorded.
        await using (var db = rig.Db())
        {
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid()))));
            await AfterwardsAsync(db);
        }

        // Refused, its audit line committed.
        await using (var db = rig.Db())
        {
            Assert.NotNull(Error(await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid(), token: "not-a-poster"))));
            await AfterwardsAsync(db);
        }

        // Failed: the check-out's save throws.
        await using (var db = rig.Db(new FaultInjector(sql => sql.Contains("UPDATE \"AttendanceRecords\"", StringComparison.Ordinal))))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => rig.Controller(db, Evening).Scan(rig.Scan(Guid.NewGuid())));
            await AfterwardsAsync(db);
        }

        // Cancelled mid-scan — the phone hung up once the scan had its lock; the shift's read is the first to notice.
        using var hangUp = new CancellationTokenSource();
        var hangUpAtTheLedger = new BeforeStatementInjector(
            sql => sql.Contains("FROM \"ProcessedScans\"", StringComparison.Ordinal),
            () =>
            {
                hangUp.Cancel();
                return Task.CompletedTask;
            });
        await using (var db = rig.Db(hangUpAtTheLedger))
        {
            var endpoint = rig.Controller(db, Evening);
            endpoint.HttpContext.RequestAborted = hangUp.Token;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => endpoint.Scan(rig.Scan(Guid.NewGuid())));
            Assert.True(hangUpAtTheLedger.Ran);
            await AfterwardsAsync(db);
        }

        // Cancelled before it had the lock.
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        await using (var db = rig.Db())
        {
            var endpoint = rig.Controller(db, Evening);
            endpoint.HttpContext.RequestAborted = gone.Token;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => endpoint.Scan(rig.Scan(Guid.NewGuid())));
            await AfterwardsAsync(db);
        }

        // Only the check-in was recorded; the failed and cancelled check-outs left the day open.
        await using var check = rig.Db();
        Assert.Null((await check.AttendanceRecords.AsNoTracking().SingleAsync()).CheckOutAtUtc);
    }

    [PgFact]
    public async Task After_its_commit_a_scan_opens_connections_for_its_after_steps_as_before()
    {
        // The check-in's card counts the days the person left open — a read AFTER the commit, on a connection opened for it.
        // Still pinned there, it would be refused, and the card would quietly lose the count (the after-steps never fail an
        // arrival that is recorded). It is not: the count is there, and nothing was refused.
        await using var rig = await CreateAsync();
        var connections = new ConnectionOpenings();
        var log = new CapturedScanLog();

        IActionResult answer;
        await using (var db = rig.Db(connections))
            answer = await rig.Controller(db, Morning, logger: log).Scan(rig.Scan(Guid.NewGuid(), photoBase64: Selfie));

        Assert.Equal("CheckIn", Action(answer));
        Assert.Equal(0, Field(answer, "openDays"));
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal((2, 0), (connections.Opened, connections.Refused)); // the transaction's, and the after-step's
    }

    // ─── parallel requests ──────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Scans_of_different_people_at_once_with_one_broken_record_all_the_others_and_nothing_of_the_broken_one()
    {
        // Twelve people at the poster at once, all twelve inside their transactions together (they meet at their ledger
        // lookups); one of them on a new phone whose binding's savepoint release breaks. The pin is per context: eleven
        // are recorded, none of them refused anything, and nothing of the twelfth is anywhere — it is answered «busy»
        // (Mərhələ 3), and nobody else is.
        const int People = 12;
        await using var rig = await CreateAsync();
        var people = await SeedPeopleAsync(rig, People);
        var broken = people[5].Id;
        var meet = new RendezvousInjector(
            sql => sql.Contains("FROM \"ProcessedScans\"", StringComparison.Ordinal), parties: People, patience: TimeSpan.FromSeconds(20));
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal));
        var connections = people.ToDictionary(p => p.Id, _ => new ConnectionOpenings());

        var outcomes = await Task.WhenAll(people.Select(async p =>
        {
            var isBroken = p.Id == broken;
            IInterceptor[] mine = isBroken ? [connections[p.Id], meet, .. brk.Interceptors] : [connections[p.Id], meet];
            await using var db = rig.Db(mine);
            var tap = rig.Scan(Guid.NewGuid(), fingerprint: isBroken ? "crowd-fp-new" : p.Fingerprint);
            var log = new CapturedScanLog();
            try
            {
                var answer = await rig.Controller(db, Morning, p.Id, logger: log).Scan(tap);
                return (p.Id, Answer: (IActionResult?)answer, Thrown: (Exception?)null, Pinned: ScanConnectionGuard.IsPinned(db), Tap: tap, Log: log);
            }
            catch (Exception ex)
            {
                return (p.Id, Answer: (IActionResult?)null, Thrown: (Exception?)ex, Pinned: ScanConnectionGuard.IsPinned(db), Tap: tap, Log: log);
            }
        }));

        Assert.Equal(People, meet.Met);
        Assert.Equal(1, brk.Fired);
        foreach (var o in outcomes)
        {
            output.WriteLine($"{(o.Id == broken ? "broken" : "healthy")}: " +
                             $"{(o.Answer is { } a ? Action(a) ?? Error(a) : o.Thrown?.GetType().Name)}; " +
                             $"connections opened {connections[o.Id].Opened}, refused {connections[o.Id].Refused}");
            Assert.False(o.Pinned);
            Assert.Null(o.Thrown);
            if (o.Id == broken)
            {
                Assert.IsType<ScanTransactionLostException>(AssertAnsweredBusy(o.Answer!, o.Log, o.Tap, "before-commit"));
                Assert.Equal((1, 1), (connections[o.Id].Opened, connections[o.Id].Refused));
            }
            else
            {
                Assert.Equal("CheckIn", Action(o.Answer!));
                Assert.DoesNotContain(o.Log.Scan, l => l.Message.StartsWith("SCAN BUSY ", StringComparison.Ordinal));
                Assert.Equal(0, connections[o.Id].Refused);
            }
        }
        await using var check = rig.Db();
        Assert.Equal(People - 1, await check.AttendanceRecords.CountAsync());
        Assert.Equal(0, await check.AttendanceRecords.CountAsync(r => r.EmployeeId == broken));
        Assert.Equal(People - 1, await check.ProcessedScans.CountAsync());
        Assert.Equal(People - 1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckInSuccess));
        Assert.Equal(0, await check.DeviceBindings.CountAsync(d => d.DeviceFingerprint == "crowd-fp-new"));
        Assert.Equal(0, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.DeviceAutoBound));
    }

    [PgFact]
    public async Task Two_scans_of_one_person_with_the_first_broken_under_its_lock_record_the_day_once()
    {
        // The person's lock lives with the first scan's transaction: when its connection breaks, the lock goes with it, and
        // the second scan — waiting on that lock — goes on. Had the first gone on as well, on a fresh connection, the two
        // would have written the same day side by side, neither of them under the lock. It does not: the day is recorded
        // once, by the second, and nothing of the first is anywhere — the first is answered «busy» (Mərhələ 3).
        await using var rig = await CreateAsync();
        var first = rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-new");
        var second = rig.Scan(Guid.NewGuid());
        var firstLog = new CapturedScanLog();
        Task<IActionResult>? secondScan = null;
        AppDbContext? secondDb = null;
        // Just before the first scan writes its new phone's binding — the person's lock held — the second is sent, and
        // left waiting on that lock.
        var sendTheSecond = new BeforeStatementInjector(
            sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal),
            async () =>
            {
                secondDb = rig.Db();
                secondScan = rig.Controller(secondDb, Morning.AddSeconds(2)).Scan(second);
                await WaitForALockWaiterAsync(rig);
            });
        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal));
        IActionResult firstAnswer;
        IActionResult answer;
        try
        {
            await using (var db = rig.Db([sendTheSecond, .. brk.Interceptors]))
                firstAnswer = await rig.Controller(db, Morning, logger: firstLog).Scan(first);
            answer = await secondScan!;
        }
        finally
        {
            // Should the first scan end otherwise than expected, the second is still let finish before its context goes:
            // a context disposed under a scan still reading on it leaves the test waiting on that read, not failing.
            if (secondScan is not null)
                try { await secondScan; } catch { /* the second scan's own failure is the first assertion to see it */ }
            if (secondDb is not null)
                await secondDb.DisposeAsync();
        }

        Assert.True(sendTheSecond.Ran);
        Assert.Equal(1, brk.Fired);
        Assert.IsType<ScanTransactionLostException>(AssertAnsweredBusy(firstAnswer, firstLog, first, "before-commit"));
        Assert.Equal("CheckIn", Action(answer));
        await using var check = rig.Db();
        Assert.Equal(1, await check.AttendanceRecords.CountAsync());
        Assert.Equal(0, await check.ProcessedScans.CountAsync(p => p.ClientScanId == first.ClientScanId));
        Assert.Equal(1, await check.ProcessedScans.CountAsync(p => p.ClientScanId == second.ClientScanId));
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckInSuccess));
        Assert.Equal(0, await check.DeviceBindings.CountAsync(d => d.DeviceFingerprint == "device-fp-new"));
        Assert.Equal(0, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.DeviceAutoBound));
    }

    // ─── a pooled connection ────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_pooled_connection_carries_nothing_of_a_pinned_scan_to_the_next_request()
    {
        // The pin belongs to the request's context, not to the connection under it. A pool of one connection, so every
        // request below is handed that very connection: after a scan that committed, the next request reads and the next
        // scan is recorded on it. Then a scan the guard refuses — a new phone's, broken while EF Core releases the
        // binding's savepoint: the pool's one slot is free the moment the connection breaks, and without the guard EF Core
        // would take it and go on outside the transaction. Refused, the scan takes nothing from the pool and writes
        // nothing, and the next request is handed the slot — a fresh connection — and records as any other.
        // The pool is a data source of the test's own: a connection string's pool is global, and another test's
        // NpgsqlConnection.ClearAllPools (PgDatabase.DisposeAsync) would empty it halfway through.
        await using var rig = await CreateAsync();
        await using var onePool = NpgsqlDataSource.Create(TinyPool(rig));
        var backends = new BackendIds();

        await using (var db = OnThePool(onePool, [backends]))
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid()))));
        await using (var db = OnThePool(onePool, [backends]))
            Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
        await using (var db = OnThePool(onePool, [backends]))
            Assert.Equal("CheckOut", Action(await rig.Controller(db, Evening).Scan(rig.Scan(Guid.NewGuid()))));
        Assert.Single(backends.Seen);

        var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal));
        var connections = new ConnectionOpenings();
        var before = await DatabaseContents.ReadAsync(rig);
        var log = new CapturedScanLog();
        var refusedTap = rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-new");
        await using (var db = OnThePool(onePool, [connections, backends, .. brk.Interceptors]))
        {
            Assert.IsType<ScanTransactionLostException>(AssertAnsweredBusy(
                await rig.Controller(db, Morning.AddDays(1), logger: log).Scan(refusedTap), log, refusedTap, "before-commit"));
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }
        Assert.Equal(1, brk.Fired);
        Assert.Equal((1, 1), (connections.Opened, connections.Refused));
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
        await using (var db = OnThePool(onePool, [backends]))
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning.AddDays(1).AddMinutes(1)).Scan(rig.Scan(Guid.NewGuid()))));
        Assert.Equal(2, backends.Seen.Count);
    }

    [PgFact]
    public async Task A_scan_broken_while_the_pool_has_no_free_connection_is_busy_with_the_guard_as_it_was_without_it()
    {
        // The one answer the guard changed in Mərhələ 1.5, and Mərhələ 3 changes back. A new phone's check-in breaks at
        // its binding's savepoint release — the case the guard is for — while the pool's only connection has been
        // promised to someone else. Without the guard, EF Core asks the pool for a fresh connection, waits out the pool's
        // Timeout and fails with Npgsql's «connection pool has been exhausted», which ServerErrors answers 503
        // «ScanBusy»: the phone keeps the tap. With the guard nothing is asked of the pool: ScanTransactionLostException
        // at once — in 1.5 a 500, so a live tap was not kept. Now the scan itself answers it 503 «ScanBusy», logged as
        // the connection it lost, not as the pool it never asked: the phone keeps the tap either way, and nothing of the
        // scan is written either way.
        await using var rig = await CreateAsync();
        await using var onePool = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(TinyPool(rig)) { Timeout = 3 }.ConnectionString);
        var before = await DatabaseContents.ReadAsync(rig);

        foreach (var guarded in new[] { false, true })
        {
            // As the scan writes the new phone's binding — the pool's one connection its own — someone else asks the
            // pool for a connection, and waits.
            Task<NpgsqlConnection>? someoneElses = null;
            var someoneElse = new BeforeStatementInjector(
                sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal),
                () =>
                {
                    someoneElses = onePool.OpenConnectionAsync().AsTask();
                    return Task.CompletedTask;
                });
            var brk = new BreakAtSavepointRelease(sql => sql.Contains("INSERT INTO \"DeviceBindings\"", StringComparison.Ordinal));
            var log = new CapturedScanLog();
            var tap = rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-new");
            var started = Stopwatch.GetTimestamp();
            IActionResult? answer = null;
            Exception? thrown = null;
            await using (var db = OnThePool(onePool, [someoneElse, .. brk.Interceptors], guarded))
            {
                try { answer = await rig.Controller(db, Morning, logger: log).Scan(tap); }
                catch (Exception ex) { thrown = ex; }
            }
            var tookMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            await using (var taken = await someoneElses!)
                Assert.Equal(System.Data.ConnectionState.Open, taken.State);

            output.WriteLine($"{(guarded ? "with the guard" : "without it")} after {tookMs:0} ms: " +
                             (answer is not null ? $"answered {Error(answer)}" : $"{thrown?.GetType().Name}, " +
                              $"pool exhausted (ServerErrors → 503): {DbWaits.IsPoolExhausted(thrown!)}"));
            Assert.Equal(1, brk.Fired);
            Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
            if (guarded)
            {
                Assert.Null(thrown);
                var cause = AssertAnsweredBusy(answer!, log, tap, "before-commit");
                Assert.IsType<ScanTransactionLostException>(cause);
                Assert.False(DbWaits.IsPoolExhausted(cause));
            }
            else
            {
                // Unguarded, the scan never got the connection it asked for: thrown, and left to ServerErrors, as before.
                Assert.Null(answer);
                Assert.True(DbWaits.IsPoolExhausted(thrown!));
                Assert.DoesNotContain(log.Scan, l => l.Message.StartsWith("SCAN BUSY ", StringComparison.Ordinal));
            }
        }
    }

    // ─── what it costs a healthy scan ───────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_guarded_scan_sends_exactly_the_statements_an_unguarded_one_sends()
    {
        // A check-in with a selfie and a check-out, through contexts set up as the API's (guard registered, the scan
        // pinned) and, on a twin database, through contexts with no guard at all: the same statements in the same order,
        // and the same transactions and savepoints.
        await using var guardedRig = await CreateAsync();
        await using var bareRig = await CreateAsync();
        var guarded = new StatementLog();
        var bare = new StatementLog();
        var guardedConnections = new ConnectionOpenings();

        await using (var db = guardedRig.Db([guardedConnections, .. guarded.Interceptors]))
            Assert.Equal("CheckIn", Action(await guardedRig.Controller(db, Morning).Scan(guardedRig.Scan(Guid.NewGuid(), photoBase64: Selfie))));
        await using (var db = guardedRig.Db([guardedConnections, .. guarded.Interceptors]))
            Assert.Equal("CheckOut", Action(await guardedRig.Controller(db, Evening).Scan(guardedRig.Scan(Guid.NewGuid()))));
        await using (var db = Unguarded(bareRig, bare.Interceptors))
            Assert.Equal("CheckIn", Action(await bareRig.Controller(db, Morning).Scan(bareRig.Scan(Guid.NewGuid(), photoBase64: Selfie))));
        await using (var db = Unguarded(bareRig, bare.Interceptors))
            Assert.Equal("CheckOut", Action(await bareRig.Controller(db, Evening).Scan(bareRig.Scan(Guid.NewGuid()))));

        output.WriteLine($"guarded: {guarded.Entries.Count} entries, {guarded.Entries.Count(e => !e.StartsWith('['))} statements; " +
                         $"unguarded: {bare.Entries.Count} entries");
        Assert.Equal(bare.Entries, guarded.Entries);
        Assert.Equal(0, guardedConnections.Refused);
    }

    // ─── what the server log shows ──────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_refused_connection_is_logged_by_EF_Core_as_a_connection_error()
    {
        // What the server log shows besides the SCAN line, once per refusal: EF Core's own «error using the connection»
        // (Microsoft.EntityFrameworkCore.Database.Connection — a line with no exception of its own), and the failed
        // operation's line with the guard's exception; for a read, «an exception occurred while iterating over the
        // results of a query». ops/watchdog.sh counts none of EF Core's lines; its 500s are ASP.NET's «unhandled
        // exception» line.
        await using var rig = await CreateAsync();
        var efLog = new CapturedEfLog();
        using var logs = LoggerFactory.Create(b => b.AddProvider(efLog).SetMinimumLevel(LogLevel.Trace));
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(rig.Database.ConnectionString)
            .AddInterceptors(PgDatabase.AsTheApiDoes([]))
            .UseLoggerFactory(logs)
            .Options, tenant);

        ScanConnectionGuard.Pin(db);
        try
        {
            await Assert.ThrowsAsync<ScanTransactionLostException>(() => db.Tenants.IgnoreQueryFilters().CountAsync());
        }
        finally
        {
            ScanConnectionGuard.Unpin(db);
        }

        var errors = efLog.Entries.Where(e => e.Level >= LogLevel.Warning).ToList();
        foreach (var e in errors)
            output.WriteLine($"{e.Level} {e.Category} [{e.EventId.Id}] exception={e.Exception?.GetType().Name ?? "none"}: " +
                             e.Message.Split('\n')[0]);
        Assert.Equal(2, errors.Count);
        var connection = Assert.Single(errors, e => e.Category == "Microsoft.EntityFrameworkCore.Database.Connection");
        Assert.Equal(LogLevel.Error, connection.Level);
        Assert.Equal(RelationalEventId.ConnectionError.Id, connection.EventId.Id);
        Assert.Null(connection.Exception);
        var query = Assert.Single(errors, e => e.Category == "Microsoft.EntityFrameworkCore.Query");
        Assert.Equal(LogLevel.Error, query.Level);
        Assert.Equal(CoreEventId.QueryIterationFailed.Id, query.EventId.Id);
        Assert.IsType<ScanTransactionLostException>(query.Exception);
    }

    // ─── helpers ────────────────────────────────────────────────────────────────────────────────────

    private static AuditLog Probe(PgScanRig rig, string reason) =>
        new() { EmployeeId = rig.EmployeeId, EventType = AuditEventType.CheckInSuccess, Reason = reason };

    private static async Task<int> ProbesAsync(PgScanRig rig, string reason)
    {
        await using var check = rig.Db();
        return await check.AuditLogs.CountAsync(a => a.Reason == reason);
    }

    /// <summary>A raw statement, as the scan's stale-day note is one (NoteStaleDayAsync).</summary>
    private static Task<int> NoteRebuildAsync(AppDbContext db) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "PendingSummaryRebuilds" ("Id", "TenantId", "Date", "RequestedAtUtc", "Attempts")
            VALUES ({Guid.NewGuid()}, {TenantId}, {new DateOnly(2026, 11, 9)}, {DateTime.UtcNow}, 0)
            """);

    /// <summary>A context with no guard at all — what the API's contexts were before it.</summary>
    private static AppDbContext Unguarded(PgScanRig rig, IInterceptor[] interceptors)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(rig.Database.ConnectionString).AddInterceptors(interceptors).Options, tenant);
    }

    /// <summary>A context on <paramref name="pool"/>, set up as the API's own are (PgDatabase.Context) — or, with
    /// <paramref name="guarded"/> false, as they were before the guard.</summary>
    private static AppDbContext OnThePool(NpgsqlDataSource pool, IInterceptor[] interceptors, bool guarded = true)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(pool).AddInterceptors(guarded ? PgDatabase.AsTheApiDoes(interceptors) : interceptors).Options, tenant);
    }

    private static async Task<List<(Guid Id, string Fingerprint)>> SeedPeopleAsync(PgScanRig rig, int count)
    {
        var people = new List<(Guid Id, string Fingerprint)>();
        await using var db = rig.Db();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            var fingerprint = $"crowd-fp-{i}";
            db.Employees.Add(new Employee
            {
                Id = id, TenantId = TenantId, FullName = $"Paralel İşçi {i}", Email = $"{id:N}@t.local",
                LocationId = rig.LocationId, Role = EmployeeRole.Employee, IsActive = true,
                ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
            });
            db.DeviceBindings.Add(new DeviceBinding
            {
                TenantId = TenantId, EmployeeId = id, DeviceFingerprint = fingerprint,
                BoundAtUtc = DateTime.UtcNow, LastSeenAtUtc = DateTime.UtcNow, IsActive = true,
            });
            people.Add((id, fingerprint));
        }
        await db.SaveChangesAsync();
        return people;
    }

    /// <summary>Waits until some scan in the rig's database is waiting for a person's advisory lock.</summary>
    private static async Task WaitForALockWaiterAsync(PgScanRig rig)
    {
        var database = new NpgsqlConnectionStringBuilder(rig.Database.ConnectionString).Database!;
        await using var conn = new NpgsqlConnection(PgDatabase.Server);
        await conn.OpenAsync();
        for (var i = 0; i < 400; i++)
        {
            await using var waiting = new NpgsqlCommand("""
                SELECT count(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database
                WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = @db
                """, conn);
            waiting.Parameters.AddWithValue("db", database);
            if ((long)(await waiting.ExecuteScalarAsync())! > 0)
                return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("the second scan never waited for the person's lock");
    }
}

/// <summary>The server processes behind the connections EF Core opened — one per physical connection.</summary>
internal sealed class BackendIds : DbConnectionInterceptor
{
    private readonly ConcurrentDictionary<int, bool> _seen = new();

    public IReadOnlyCollection<int> Seen => _seen.Keys.ToArray();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        _seen.TryAdd(((NpgsqlConnection)connection).ProcessID, true);

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        ConnectionOpened(connection, eventData);
        return Task.CompletedTask;
    }
}

/// <summary>Every statement a context sent (its SQL, without values) and every transaction step, in order.</summary>
internal sealed class StatementLog
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyList<string> Entries => _entries.ToArray();

    public IInterceptor[] Interceptors => [new Commands(this), new Transactions(this)];

    private sealed class Commands(StatementLog log) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class Transactions(StatementLog log) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue("[BEGIN]");
            return base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue("[COMMIT]");
            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue("[ROLLBACK]");
            return base.TransactionRollingBackAsync(transaction, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue("[SAVEPOINT]");
            return base.CreatingSavepointAsync(transaction, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult> ReleasingSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue("[RELEASE]");
            return base.ReleasingSavepointAsync(transaction, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            log._entries.Enqueue("[ROLLBACK TO]");
            return base.RollingBackToSavepointAsync(transaction, eventData, result, cancellationToken);
        }
    }
}

/// <summary>Everything EF Core logged: category, event, level, text, exception.</summary>
internal sealed class CapturedEfLog : ILoggerProvider
{
    public sealed record Entry(string Category, EventId EventId, LogLevel Level, string Message, Exception? Exception);

    private readonly ConcurrentQueue<Entry> _entries = new();

    public IReadOnlyList<Entry> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturedEfLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            owner._entries.Enqueue(new Entry(category, eventId, logLevel, formatter(state, exception), exception));
    }
}
