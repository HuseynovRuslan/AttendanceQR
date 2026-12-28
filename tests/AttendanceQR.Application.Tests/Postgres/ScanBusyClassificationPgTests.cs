using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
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
/// Mərhələ 3 (28.12.2026): which failures of a scan are answered 503 «ScanBusy» because its database connection went with
/// nothing of it written — and which are answered exactly as before. ScanConnectionBreakPgTests breaks the scan at each of
/// its steps once it holds the person's lock; here the connection goes BEFORE it does (BeginAsync: the server cannot be
/// reached, the connection breaks under the transaction's first statement, or while it waits for the person's lock), the
/// phone hangs up (SCAN CANCELLED — thrown on, never «busy»: before the scan began, while it waited for a lock, mid-scan,
/// after its COMMIT; the database answers the cancellation 57014 and the connection stays), and
/// the failures that stay a 500 however much they look like a lost connection: the database refusing a statement on a
/// live connection, a command timeout the connection survives, a COMMIT that may have landed, anything after a COMMIT that
/// went through, a bug after the loss, a transaction EF Core went on without.
/// </summary>
public class ScanBusyClassificationPgTests(ITestOutputHelper output)
{
    /// <summary>08:00 in Baku on a Tuesday, inside the rig's 07:00–17:00 shift.</summary>
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);

    /// <summary>15:00 in Baku the same day — before the shift's end: a check-out then asks for the day's hourly leaves
    /// (EarlyDepartureAsync), after its COMMIT.</summary>
    private static readonly DateTime Afternoon = new(2026, 11, 10, 11, 0, 0, DateTimeKind.Utc);

    private static readonly DateOnly Today = new(2026, 11, 10);

    // ─── the connection goes before the scan holds the person's lock: busy, at «begin» ──────────────

    [PgFact]
    public async Task A_scan_that_cannot_reach_the_database_is_busy_and_is_recorded_once_sent_again()
    {
        await using var rig = await CreateAsync();
        var nowhere = new NpgsqlConnectionStringBuilder(rig.Database.ConnectionString) { Port = 1, Timeout = 10 }.ConnectionString;
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());

        IActionResult answer;
        await using (var db = TenantContextOn(nowhere))
            answer = await rig.Controller(db, Morning, logger: log).Scan(tap);

        var thrown = AssertAnsweredBusy(answer, log, tap, "begin");
        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.IsType<ScanConnectionLostException>(thrown);
        Assert.Contains(Chain(thrown), e => e is NpgsqlException);
        Assert.Single(log.Scan); // no transaction was ever open: nothing else to say
        AssertWellFormed(log);
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, Morning);
    }

    [PgFact]
    public async Task A_scan_whose_connection_breaks_at_its_first_statement_is_busy_and_writes_nothing()
    {
        // BEGIN goes out with the transaction's first statement, the lock timeout: broken just before it.
        await using var rig = await CreateAsync();
        var brk = new BreakConnectionInjector(sql => sql.Contains("SET LOCAL lock_timeout", StringComparison.Ordinal));
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());
        var before = await DatabaseContents.ReadAsync(rig);

        IActionResult answer;
        await using (var db = rig.Db(brk))
        {
            answer = await rig.Controller(db, Morning, logger: log).Scan(tap);
            Assert.False(ScanConnectionGuard.IsPinned(db));
        }

        Assert.Equal(1, brk.Fired);
        var thrown = AssertAnsweredBusy(answer, log, tap, "begin");
        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.IsType<ScanConnectionLostException>(thrown);
        Assert.True(ScanUnitOfWork.IsConnectionFailure(thrown.InnerException));
        Assert.Single(log.Scan);
        AssertWellFormed(log);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, Morning);
    }

    [PgFact]
    public async Task A_scan_whose_connection_breaks_while_it_waits_for_the_persons_lock_is_busy_and_writes_nothing()
    {
        // Another scan of the same person holds the lock; this one waits for it, and its connection is ended there.
        await using var rig = await CreateAsync();
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());
        var before = await DatabaseContents.ReadAsync(rig);

        IActionResult answer;
        await using (var holderDb = rig.Db())
        {
            var holder = await ScanUnitOfWork.BeginAsync(holderDb, rig.EmployeeId, CancellationToken.None);
            await using (var db = rig.Db())
            {
                var scan = rig.Controller(db, Morning, logger: log).Scan(tap);
                await ConnectionBreaks.KillAsync(await LockWaiterAsync(rig, "advisory"));
                answer = await scan;
            }
            await holder.DisposeAsync();
        }

        var thrown = AssertAnsweredBusy(answer, log, tap, "begin");
        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.IsType<ScanConnectionLostException>(thrown);
        Assert.Single(log.Scan);
        AssertWellFormed(log);
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
        await AssertCheckInRecordedOnceSentAgainAsync(rig, tap, Morning);
    }

    [PgFact]
    public async Task A_scan_on_a_database_that_is_not_there_stays_a_500()
    {
        // Not a connection that went: a server that answered «no such database» — a configuration fault, not a moment's
        // trouble. Answered as it always was.
        await using var rig = await CreateAsync();
        var missing = new NpgsqlConnectionStringBuilder(rig.Database.ConnectionString) { Database = "qrlog_it_no_such_database" }.ConnectionString;
        var log = new CapturedScanLog();

        Exception thrown;
        await using (var db = TenantContextOn(missing))
            thrown = await Assert.ThrowsAnyAsync<Exception>(() => rig.Controller(db, Morning, logger: log).Scan(rig.Scan(Guid.NewGuid())));

        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.Contains(Chain(thrown), e => e is PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName });
        Assert.Empty(log.Scan);
    }

    // ─── the phone hangs up: thrown on, never «busy» ────────────────────────────────────────────────

    [PgFact]
    public async Task A_phone_that_hung_up_before_its_scan_began_is_cancelled_not_busy()
    {
        await using var rig = await CreateAsync();
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();

        await using (var db = rig.Db())
        {
            var endpoint = rig.Controller(db, Morning, logger: log);
            endpoint.HttpContext.RequestAborted = gone.Token;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => endpoint.Scan(tap));
        }

        AssertCancelledOnly(log, tap, "begin");
        await AssertNothingOfTheCheckInAsync(rig, tap);
    }

    [PgFact]
    public async Task A_phone_that_hangs_up_while_its_scan_waits_for_the_persons_lock_is_cancelled_not_busy()
    {
        // The phone hangs up while its scan waits for the person's lock, held by another scan of the same person. Npgsql
        // asks the database to cancel the wait; the database answers it — 57014, on the scan's own connection, which stays.
        // The phone is gone, not the database: CANCELLED at «begin», thrown on, nothing written.
        await using var rig = await CreateAsync();
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());
        using var hangUp = new CancellationTokenSource();

        Exception thrown;
        await using (var holderDb = rig.Db())
        {
            var holder = await ScanUnitOfWork.BeginAsync(holderDb, rig.EmployeeId, CancellationToken.None);
            await using (var db = rig.Db())
            {
                var endpoint = rig.Controller(db, Morning, logger: log);
                endpoint.HttpContext.RequestAborted = hangUp.Token;
                var scan = endpoint.Scan(tap);
                await LockWaiterAsync(rig, "advisory");
                await hangUp.CancelAsync();
                thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
            }
            await holder.DisposeAsync();
        }

        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.Contains(Chain(thrown), e => e is PostgresException { SqlState: "57014" });
        Assert.False(ScanUnitOfWork.IsConnectionFailure(thrown));
        AssertCancelledOnly(log, tap, "begin");
        await AssertNothingOfTheCheckInAsync(rig, tap);
    }

    [PgFact]
    public async Task A_phone_that_hangs_up_mid_scan_is_cancelled_not_busy_and_nothing_is_written()
    {
        // The shift's read is the scan's first statement that carries the request's token: the phone hangs up there.
        await using var rig = await CreateAsync();
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());
        using var hangUp = new CancellationTokenSource();
        var atTheShift = new BeforeStatementInjector(
            sql => sql.Contains("FROM \"Schedules\"", StringComparison.Ordinal), () => hangUp.CancelAsync());

        await using (var db = rig.Db(atTheShift))
        {
            var endpoint = rig.Controller(db, Morning, logger: log);
            endpoint.HttpContext.RequestAborted = hangUp.Token;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => endpoint.Scan(tap));
        }

        Assert.True(atTheShift.Ran);
        AssertCancelledOnly(log, tap, "before-commit");
        await AssertNothingOfTheCheckInAsync(rig, tap);
    }

    [PgFact]
    public async Task A_phone_that_hangs_up_while_its_scan_waits_on_a_table_lock_is_cancelled_not_busy_and_nothing_is_written()
    {
        // The shift's read — the scan's first statement that carries the request's token — waits on a lock held elsewhere,
        // inside the scan's transaction, the person's lock held; the phone hangs up. The database cancels the read (57014)
        // and the connection stays: no transaction lost, nothing written, CANCELLED before-commit and thrown on — where the
        // mid-scan test above is cancelled before its statement is sent, this one is cancelled by the database itself.
        await using var rig = await CreateAsync();
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());
        using var hangUp = new CancellationTokenSource();
        var before = await DatabaseContents.ReadAsync(rig);

        Exception thrown;
        await using (var blocker = new NpgsqlConnection(rig.Database.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var hold = await blocker.BeginTransactionAsync();
            await using (var lockIt = new NpgsqlCommand("""LOCK TABLE "Schedules" IN ACCESS EXCLUSIVE MODE""", blocker, hold))
                await lockIt.ExecuteNonQueryAsync();
            await using (var db = rig.Db())
            {
                var endpoint = rig.Controller(db, Morning, logger: log);
                endpoint.HttpContext.RequestAborted = hangUp.Token;
                var scan = endpoint.Scan(tap);
                await LockWaiterAsync(rig, "relation");
                await hangUp.CancelAsync();
                thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
            }
            await hold.RollbackAsync();
        }

        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        foreach (var line in log.Scan)
            output.WriteLine("  " + line.Message);
        Assert.Contains(Chain(thrown), e => e is PostgresException { SqlState: "57014" });
        Assert.False(ScanUnitOfWork.IsConnectionFailure(thrown));
        AssertCancelledOnly(log, tap, "before-commit");
        Assert.Equal(before, await DatabaseContents.ReadAsync(rig));
    }

    [PgFact]
    public async Task A_phone_that_hangs_up_after_its_check_out_was_committed_is_cancelled_and_the_check_out_stands()
    {
        // A check-out two hours before the shift's end asks for the day's hourly leaves after its COMMIT — with the request's
        // token. The phone hangs up there: thrown on, CANCELLED after-commit, and the check-out is recorded.
        await using var rig = await CreateAsync();
        var open = await SeedOpenDayAsync(rig);
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());
        using var hangUp = new CancellationTokenSource();
        var atTheLeaves = new BeforeStatementInjector(
            sql => sql.Contains("FROM \"HourlyLeaves\"", StringComparison.Ordinal), () => hangUp.CancelAsync());

        await using (var db = rig.Db(atTheLeaves))
        {
            var endpoint = rig.Controller(db, Afternoon, logger: log);
            endpoint.HttpContext.RequestAborted = hangUp.Token;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => endpoint.Scan(tap));
        }

        Assert.True(atTheLeaves.Ran);
        AssertCancelledOnly(log, tap, "after-commit");
        await AssertCheckOutStandsAsync(rig, open, tap, Afternoon);
    }

    // ─── what stays a 500 ───────────────────────────────────────────────────────────────────────────

    [PgTheory]
    [InlineData("in", "SELECT 1/0", "22012")]
    [InlineData("in", "DO $$ BEGIN RAISE foreign_key_violation USING MESSAGE = 'injected (test)'; END $$", "23503")]
    [InlineData("in", "SELECT * FROM \"NoSuchTable\"", "42P01")]
    [InlineData("in", "SELECT 'not a number'::int", "22P02")]
    [InlineData("out", "DO $$ BEGIN RAISE unique_violation USING MESSAGE = 'injected (test)'; END $$", "23505")]
    public async Task A_statement_the_database_refuses_on_a_live_connection_stays_a_500(string scan, string sql, string sqlState)
    {
        // The database answered, on a connection that is still there: a server fault, a constraint, a schema that does not
        // match, bad data. Not the connection — answered as it always was, and nothing is written.
        await using var rig = await CreateAsync();
        var open = scan == "out" ? await SeedOpenDayAsync(rig) : Guid.Empty;
        var refuse = new ReplaceStatementInjector(
            s => s.Contains(scan == "in" ? "INSERT INTO \"AttendanceRecords\"" : "UPDATE \"AttendanceRecords\"", StringComparison.Ordinal), sql);
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());

        Exception thrown;
        await using (var db = rig.Db(refuse))
            thrown = await Assert.ThrowsAnyAsync<Exception>(
                () => rig.Controller(db, scan == "in" ? Morning : Afternoon, logger: log).Scan(tap));

        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.Equal(1, refuse.Fired);
        Assert.Contains(Chain(thrown), e => e is PostgresException pg && pg.SqlState == sqlState);
        Assert.False(ScanUnitOfWork.IsConnectionFailure(thrown));
        Assert.Empty(log.Scan);
        if (scan == "in")
            await AssertNothingOfTheCheckInAsync(rig, tap);
        else
            await AssertDayStillOpenAsync(rig, open);
    }

    [PgFact]
    public async Task A_failure_of_our_own_on_a_live_connection_stays_a_500()
    {
        await using var rig = await CreateAsync();
        var fault = new FaultInjector(sql => sql.Contains("INSERT INTO \"AttendanceRecords\"", StringComparison.Ordinal));
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());

        Exception thrown;
        await using (var db = rig.Db(fault))
            thrown = await Assert.ThrowsAnyAsync<Exception>(() => rig.Controller(db, Morning, logger: log).Scan(tap));

        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.Equal(1, fault.Fired);
        Assert.False(ScanUnitOfWork.IsConnectionFailure(thrown));
        Assert.Empty(log.Scan);
        await AssertNothingOfTheCheckInAsync(rig, tap);
    }

    [PgFact]
    public async Task A_command_timeout_the_connection_survives_stays_a_500()
    {
        // The check-in's row waits on a lock held elsewhere past its command timeout; Npgsql cancels the statement and the
        // connection lives on (the cancellation's answer is waited for, as in production). By its exception alone this
        // looks like a connection that went — a timeout inside Npgsql's — but the transaction is still there: a 500.
        await using var rig = await CreateAsync();
        var timeout = new CommandTimeoutInjector(sql => sql.Contains("INSERT INTO \"AttendanceRecords\"", StringComparison.Ordinal), 1);
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());

        Exception thrown;
        await using (var blocker = new NpgsqlConnection(rig.Database.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var hold = await blocker.BeginTransactionAsync();
            await using (var lockIt = new NpgsqlCommand("""LOCK TABLE "AttendanceRecords" IN SHARE MODE""", blocker, hold))
                await lockIt.ExecuteNonQueryAsync();
            await using (var db = rig.Db(timeout))
                thrown = await Assert.ThrowsAnyAsync<Exception>(() => rig.Controller(db, Morning, logger: log).Scan(tap));
            await hold.RollbackAsync();
        }

        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}; " +
                         $"a connection failure by its chain alone: {ScanUnitOfWork.IsConnectionFailure(thrown)}");
        Assert.Equal(1, timeout.Fired);
        Assert.Contains(Chain(thrown), e => e is TimeoutException || e is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled });
        // Npgsql's own timeout under its NpgsqlException: by the chain alone a connection that went (PG16, Npgsql 10). What
        // keeps it a 500 is the connection itself, still open — the one check every «busy» answer is made behind. No TX
        // LOST line says the same: the transaction was there to the end.
        Assert.True(ScanUnitOfWork.IsConnectionFailure(thrown));
        Assert.Empty(log.Scan);
        await AssertNothingOfTheCheckInAsync(rig, tap);
    }

    [PgFact]
    public async Task A_connection_that_breaks_after_the_check_out_was_committed_stays_a_500_and_the_check_out_stands()
    {
        // EarlyDepartureAsync reads after the COMMIT (left as it is — a task of its own): broken there, the scan fails as it
        // always did, though its check-out is recorded. Not «busy»: the phone would send again what is already written —
        // harmless, the ledger answers it, but a 503 must mean «nothing of it was written».
        await using var rig = await CreateAsync();
        var open = await SeedOpenDayAsync(rig);
        var brk = new BreakConnectionInjector(sql => sql.Contains("FROM \"HourlyLeaves\"", StringComparison.Ordinal));
        var log = new CapturedScanLog();
        var tap = rig.Scan(Guid.NewGuid());

        Exception thrown;
        await using (var db = rig.Db(brk))
            thrown = await Assert.ThrowsAnyAsync<Exception>(() => rig.Controller(db, Afternoon, logger: log).Scan(tap));

        output.WriteLine($"thrown: {ScanConnectionBreakPgTests.Describe(thrown)}");
        Assert.Equal(1, brk.Fired);
        Assert.True(ScanUnitOfWork.IsConnectionFailure(thrown));
        Assert.Empty(log.Scan);
        await AssertCheckOutStandsAsync(rig, open, tap, Afternoon);
    }

    // ─── what LostWithNothingWritten reads ──────────────────────────────────────────────────────────

    [PgFact]
    public async Task Only_the_loss_itself_is_busy_not_a_failure_that_follows_it_and_at_the_commit_only_the_commits_own()
    {
        await using var rig = await CreateAsync();
        await using var db = rig.Db();
        var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);
        try
        {
            // A live transaction has lost nothing, whatever the scan ended in.
            Assert.Null(work.LostWithNothingWritten(new ScanTransactionLostException()));
            Assert.Equal("before-commit", work.Step);

            await ConnectionBreaks.TerminateAsync(db);
            var refused = await Assert.ThrowsAsync<ScanTransactionLostException>(() => db.Tenants.IgnoreQueryFilters().CountAsync());
            Assert.Equal("before-commit", work.LostWithNothingWritten(refused));

            // After the loss, a failure that is not the connection's — a bug, the database's refusal, a fault of ours — is
            // answered as ever: the loss is not an excuse for what follows it.
            Assert.Null(work.LostWithNothingWritten(new NullReferenceException()));
            Assert.Null(work.LostWithNothingWritten(new InvalidOperationException("ours")));
            Assert.Null(work.LostWithNothingWritten(
                new DbUpdateException("refused", new PostgresException("duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation))));

            // The COMMIT cannot go out (NOT SENT, reopened=False): that exception — and only that one — is «commit».
            var notSent = await Assert.ThrowsAsync<ObjectDisposedException>(() => work.CommitAsync());
            Assert.Equal("commit", work.Step);
            Assert.Equal("commit", work.LostWithNothingWritten(notSent));
            Assert.Null(work.LostWithNothingWritten(refused));
            Assert.Null(work.LostWithNothingWritten(new ObjectDisposedException("NpgsqlTransaction")));
        }
        finally
        {
            await work.DisposeAsync();
        }
    }

    [PgFact]
    public async Task A_commit_that_may_have_landed_or_did_land_is_never_busy()
    {
        await using var rig = await CreateAsync();

        // UNCERTAIN: a COMMIT that throws on a live connection.
        await using (var db = rig.Db(new CommitInjector(CommitInjector.Fault.Before)))
        {
            var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);
            var uncertain = await Assert.ThrowsAsync<InvalidOperationException>(() => work.CommitAsync());
            Assert.Equal("commit", work.Step);
            Assert.Null(work.LostWithNothingWritten(uncertain));
            await work.DisposeAsync();
        }

        // Committed: nothing after it is the scan's loss.
        await using (var db = rig.Db())
        {
            var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, pinConnection: true);
            await work.CommitAsync();
            Assert.Equal("after-commit", work.Step);
            Assert.Null(work.LostWithNothingWritten(new ScanTransactionLostException()));
            Assert.Null(work.LostWithNothingWritten(new NpgsqlException("read", new IOException("gone"))));
            await work.DisposeAsync();
        }
    }

    [PgFact]
    public async Task A_transaction_EF_Core_went_on_without_is_never_busy()
    {
        // A unit that is not pinned (any but the scan's own): after the break, a read reopens outside the transaction, and
        // from then on a save would have committed on its own — reopened=True, which may have written something.
        await using var rig = await CreateAsync();
        await using var db = rig.Db();
        var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None);
        try
        {
            await ConnectionBreaks.KillAsync(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            var broke = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("SELECT 1"));
            Assert.True(ScanUnitOfWork.IsConnectionFailure(broke));
            Assert.Equal("before-commit", work.LostWithNothingWritten(broke)); // gone, and nothing went on without it yet

            await db.Tenants.IgnoreQueryFilters().CountAsync();
            Assert.Null(work.LostWithNothingWritten(broke));
        }
        finally
        {
            await work.DisposeAsync();
        }
    }

    [Fact]
    public void A_connection_failure_is_told_from_what_the_database_answered_and_from_our_own_errors()
    {
        static Exception OfNpgsql(Exception e)
        {
            e.Source = "Npgsql";
            return e;
        }

        static PostgresException Pg(string sqlState) => new("injected (test)", "ERROR", "ERROR", sqlState);

        var going = new (string Case, Exception Ex)[]
        {
            ("the guard's refusal of a fresh connection", new ScanTransactionLostException()),
            ("the transport failing under Npgsql", new NpgsqlException("Exception while writing to stream", new IOException("forcibly closed"))),
            ("a socket refusing under Npgsql", new NpgsqlException("Failed to connect", new SocketException(10061))),
            ("the stream ending under Npgsql, as EF Core wraps it",
                new InvalidOperationException("transient", new DbUpdateException("save", new NpgsqlException("read", new EndOfStreamException())))),
            ("a timeout under Npgsql (decides nothing alone)", new NpgsqlException("read", new TimeoutException())),
            ("the server ending the session (57P01)", Pg(PostgresErrorCodes.AdminShutdown)),
            ("the server crashing (57P02)", Pg(PostgresErrorCodes.CrashShutdown)),
            ("the server starting up (57P03)", Pg(PostgresErrorCodes.CannotConnectNow)),
            ("a connection failure (08006)", Pg(PostgresErrorCodes.ConnectionFailure)),
            ("a connection exception (08000)", Pg(PostgresErrorCodes.ConnectionException)),
            ("a connection that does not exist (08003)", Pg(PostgresErrorCodes.ConnectionDoesNotExist)),
            ("a connection that could not be made (08001)", Pg(PostgresErrorCodes.SqlClientUnableToEstablishSqlConnection)),
            ("a connection the server would not make (08004)", Pg(PostgresErrorCodes.SqlServerRejectedEstablishmentOfSqlConnection)),
            ("Npgsql refusing a completed transaction", OfNpgsql(new InvalidOperationException("Transaction is already completed"))),
            ("Npgsql refusing a connection not open", OfNpgsql(new InvalidOperationException("Connection is not open"))),
            ("Npgsql refusing a closed connection", OfNpgsql(new InvalidOperationException("The connection is closed"))),
            ("Npgsql refusing a connection broken before",
                OfNpgsql(new InvalidOperationException("The connection was previously broken because of the following exception"))),
            ("Npgsql's disposed transaction with the break inside it (the COMMIT's own)",
                OfNpgsql(new ObjectDisposedException("Cannot access a disposed object.",
                    new NpgsqlException("Exception while reading from stream", new IOException("forcibly closed"))))),
        };
        var notGoing = new (string Case, Exception? Ex)[]
        {
            ("nothing", null),
            ("the pool exhausted (its own reason)", new NpgsqlException(
                "The connection pool has been exhausted, either raise 'Max Pool Size' (currently 1) or 'Timeout' (currently 1 seconds) in your connection string.",
                new TimeoutException())),
            ("a unique violation", new DbUpdateException("save", Pg(PostgresErrorCodes.UniqueViolation))),
            ("a foreign key", Pg(PostgresErrorCodes.ForeignKeyViolation)),
            ("a missing table", Pg(PostgresErrorCodes.UndefinedTable)),
            ("a missing column", Pg(PostgresErrorCodes.UndefinedColumn)),
            ("bad data", Pg(PostgresErrorCodes.InvalidTextRepresentation)),
            ("division by zero", Pg(PostgresErrorCodes.DivisionByZero)),
            ("a lock timeout (its own reason)", Pg(PostgresErrorCodes.LockNotAvailable)),
            ("a statement cancelled", Pg(PostgresErrorCodes.QueryCanceled)),
            ("a deadlock", Pg(PostgresErrorCodes.DeadlockDetected)),
            ("too many connections", Pg(PostgresErrorCodes.TooManyConnections)),
            ("a wrong password", Pg(PostgresErrorCodes.InvalidPassword)),
            ("no such database", Pg(PostgresErrorCodes.InvalidCatalogName)),
            ("a disk full", Pg(PostgresErrorCodes.DiskFull)),
            ("a protocol violation (08P01): a fault, not a loss", Pg(PostgresErrorCodes.ProtocolViolation)),
            ("a COMMIT whose outcome is unknown (08007)", Pg(PostgresErrorCodes.TransactionResolutionUnknown)),
            ("our own bug", new NullReferenceException()),
            ("our own refusal", new InvalidOperationException("ours")),
            ("Npgsql's words for a gone connection, but not Npgsql's", new InvalidOperationException("Connection is not open")),
            ("Npgsql's own error with a cause inside it", OfNpgsql(new InvalidOperationException("misuse", new FormatException()))),
            ("Npgsql refusing a reader left open", OfNpgsql(new InvalidOperationException("An open data reader exists for this command."))),
            ("Npgsql refusing a closed reader", OfNpgsql(new InvalidOperationException("The reader is closed"))),
            ("Npgsql refusing a read with no result", OfNpgsql(new InvalidOperationException("No resultset is currently being traversed"))),
            ("Npgsql refusing two operations at once", OfNpgsql(new InvalidOperationException(
                "Invalid concurrent use or PgWriter was not committed properly, PgWriter still has uncommitted bytes."))),
            ("Npgsql's disposed transaction with nothing inside it (a misuse)", OfNpgsql(new ObjectDisposedException("NpgsqlTransaction"))),
            ("an IOException not under Npgsql", new IOException("a file")),
            ("a cancellation", new TaskCanceledException()),
        };

        foreach (var (what, ex) in going)
            Assert.True(ScanUnitOfWork.IsConnectionFailure(ex), what);
        foreach (var (what, ex) in notGoing)
            Assert.False(ScanUnitOfWork.IsConnectionFailure(ex), what);
    }

    [PgFact]
    public async Task Npgsqls_own_refusals_are_told_apart_as_it_throws_them()
    {
        // What the list above builds by hand, thrown by Npgsql itself: its refusal of a connection that is not open is
        // taken for a connection gone (the unit's own state decides the rest); its refusals of a misuse are not.
        await using var rig = await CreateAsync();

        await using (var never = new NpgsqlConnection(rig.Database.ConnectionString))
        await using (var command = new NpgsqlCommand("SELECT 1", never))
        {
            var notOpen = await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteScalarAsync());
            output.WriteLine($"not open: {ScanConnectionBreakPgTests.Describe(notOpen)}");
            Assert.Equal("Npgsql", notOpen.Source);
            Assert.True(ScanUnitOfWork.IsConnectionFailure(notOpen));
        }

        await using (var connection = new NpgsqlConnection(rig.Database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT 1", connection);
            var reader = await command.ExecuteReaderAsync();
            await reader.CloseAsync();
            var closed = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync());
            output.WriteLine($"reader closed: {ScanConnectionBreakPgTests.Describe(closed)}");
            Assert.Equal("Npgsql", closed.Source);
            Assert.False(ScanUnitOfWork.IsConnectionFailure(closed));

            await using var open = await command.ExecuteReaderAsync();
            await using var second = new NpgsqlCommand("SELECT 2", connection);
            var busy = await Assert.ThrowsAnyAsync<Exception>(() => second.ExecuteScalarAsync());
            output.WriteLine($"a second command while a reader is open: {ScanConnectionBreakPgTests.Describe(busy)}");
            Assert.False(ScanUnitOfWork.IsConnectionFailure(busy));
            Assert.Equal(ConnectionState.Open, connection.State);
        }
    }

    // ─── helpers ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The only SCAN line is SCAN CANCELLED at <paramref name="step"/>, for this tap: no BUSY, no TX LOST.</summary>
    private static void AssertCancelledOnly(CapturedScanLog log, ScanRequest tap, string step)
    {
        var line = Assert.Single(log.Scan);
        Assert.Matches(
            $"^SCAN CANCELLED step={step} elapsedMs=\\d+ scanId={tap.ClientScanId:D} offline={tap.Offline} traceId=\\S+$", line.Message);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        AssertWellFormed(log);
    }

    /// <summary>The tap answered «busy», sent again as the phone sends it: recorded once, at the time it was tapped; sent
    /// once more, answered from the ledger.</summary>
    private static async Task AssertCheckInRecordedOnceSentAgainAsync(PgScanRig rig, ScanRequest tap, DateTime tappedAt)
    {
        var again = SentAgain(tap, tappedAt);
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, tappedAt.AddSeconds(40)).Scan(again)));
        await using (var db = rig.Db())
            Assert.Equal("AlreadyRecorded", Action(await rig.Controller(db, tappedAt.AddSeconds(90)).Scan(again)));
        await using var check = rig.Db();
        Assert.Equal((1, 1, 1), await CheckInsWrittenAsync(check, tap.ClientScanId!.Value));
        Assert.Equal(tappedAt, (await check.AttendanceRecords.AsNoTracking().SingleAsync()).CheckInAtUtc);
    }

    private static async Task AssertNothingOfTheCheckInAsync(PgScanRig rig, ScanRequest tap)
    {
        await using var check = rig.Db();
        Assert.Equal((0, 0, 0), await CheckInsWrittenAsync(check, tap.ClientScanId!.Value));
    }

    private static async Task AssertDayStillOpenAsync(PgScanRig rig, Guid openDay)
    {
        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Equal(openDay, day.Id);
        Assert.Null(day.CheckOutAtUtc);
        Assert.Equal(0, await check.ProcessedScans.CountAsync());
        Assert.Equal(0, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckOutSuccess));
    }

    /// <summary>The check-out was committed — the day closed at <paramref name="at"/>, its ledger row and audit line there —
    /// and the phone's retry of it is answered from the ledger.</summary>
    private static async Task AssertCheckOutStandsAsync(PgScanRig rig, Guid openDay, ScanRequest tap, DateTime at)
    {
        await using (var check = rig.Db())
        {
            var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
            Assert.Equal(openDay, day.Id);
            Assert.Equal(at, day.CheckOutAtUtc);
            Assert.Equal(1, await check.ProcessedScans.CountAsync(p => p.ClientScanId == tap.ClientScanId));
            Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckOutSuccess));
        }
        await using (var db = rig.Db())
        {
            var again = await rig.Controller(db, at.AddSeconds(40)).Scan(SentAgain(tap, at));
            Assert.Equal("AlreadyRecorded", Action(again));
            Assert.Equal("CheckOut", Field(again, "recordedAction"));
        }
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

    /// <summary>The server process of a session in the rig's database that waits for a lock of <paramref name="lockType"/>
    /// («advisory» — a person's; «relation» — a table's).</summary>
    private static async Task<int> LockWaiterAsync(PgScanRig rig, string lockType)
    {
        var database = new NpgsqlConnectionStringBuilder(rig.Database.ConnectionString).Database!;
        await using var conn = new NpgsqlConnection(PgDatabase.Server);
        await conn.OpenAsync();
        for (var i = 0; i < 400; i++)
        {
            await using var waiting = new NpgsqlCommand("""
                SELECT l.pid FROM pg_locks l JOIN pg_database d ON d.oid = l.database
                WHERE l.locktype = @type AND NOT l.granted AND d.datname = @db
                LIMIT 1
                """, conn);
            waiting.Parameters.AddWithValue("type", lockType);
            waiting.Parameters.AddWithValue("db", database);
            if (await waiting.ExecuteScalarAsync() is int pid)
                return pid;
            await Task.Delay(20);
        }
        throw new InvalidOperationException($"nobody waited for a {lockType} lock");
    }
}

/// <summary>
/// Sends <paramref name="sql"/> in place of the first statement whose SQL matches <paramref name="when"/>: the database
/// itself refuses it — with whatever SQLSTATE that SQL raises — on a connection that stays up.
/// </summary>
internal sealed class ReplaceStatementInjector(Func<string, bool> when, string sql) : DbCommandInterceptor
{
    private int _left = 1;

    public int Fired => 1 - _left;

    private void Maybe(DbCommand command)
    {
        if (when(command.CommandText) && Interlocked.Exchange(ref _left, 0) == 1)
        {
            command.CommandText = sql;
            command.Parameters.Clear();
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
