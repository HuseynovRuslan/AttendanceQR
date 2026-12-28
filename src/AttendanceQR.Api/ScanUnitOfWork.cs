using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net.Sockets;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AttendanceQR.Api;

/// <summary>
/// One scan of a person at a time, and its result written in one commit (Faza 1, 04.12.2026; audit P2-b, P2-c, P2-d).
///
/// A scan READS the person's day and then WRITES what it decided. Two scans of the same person in that window — a double
/// tap, a live send racing its own queued copy, two phones — each decided from what the other had not written yet: two
/// check-outs of one day (two «checked out» lines, two notifications, the last writer's time), or a replayed scan
/// answered as new because its idempotency row had not landed. So from the moment the scan knows WHO is scanning, it
/// holds a transaction-scoped advisory lock on that person: the second scan of the same person waits until the first
/// has committed, then reads the day as it now is. Different people never wait for each other.
///
/// The transaction is also what makes the check-in, its idempotency row and its audit line one commit (see
/// AttendanceController.CheckInAsync): all of them or none. The controller commits it as soon as the record is saved,
/// before anything that may fail without changing the result (the photo's face check, the open-days count), and at the
/// end for an answer that saved no record (a refusal and its audit line).
///
/// The transaction lives on one connection, and so does the scan (26.12.2026): the scan's unit pins its context to that
/// connection (pinConnection, ScanConnectionGuard). If the connection goes under the transaction, EF Core is refused the
/// fresh one it would go on with, and the scan ends having written nothing — without the pin, whatever it saved from
/// then on would commit on its own, outside the transaction and outside the lock.
///
/// PostgreSQL only. The in-memory store the unit tests run on has neither transactions nor locks, and there this is a
/// no-op — the behaviour it adds is tested against a real PostgreSQL (tests/…/Postgres).
///
/// It also says, in the log, what became of a scan the API could not answer plainly (for example while the database's
/// disk stalls). The SCAN … lines below are read by ops/watchdog.sh — their wording is a contract, and all
/// of them are written here. They describe a scan, never a person: the phone's random id for the tap (scanId), the
/// request's trace id, timings and flags; no employee id, name, phone, position or photo. Writing one costs no database
/// round trip, and a line that cannot be written never changes what the scan answers.
///
/// And it knows, from memory alone, when a scan that failed can have written nothing (Mərhələ 3, 28.12.2026): its
/// connection went before the transaction held the lock (<see cref="ScanConnectionLostException"/>), or under the open
/// transaction with nothing gone on without it, or before its COMMIT could be sent (<see cref="LostWithNothingWritten"/>).
/// Those are answered 503 «ScanBusy», which the phone keeps and sends again with the same id; every other failure is
/// what it was.
/// </summary>
public sealed class ScanUnitOfWork : IAsyncDisposable
{
    /// <summary>The first key of the two-key advisory lock form: this lock's own namespace, so no other use of an
    /// advisory lock can ever collide with a scan's.</summary>
    private const int LockSpace = 0x5143_4E31;

    /// <summary>How long a scan waits (8 s) for another scan of the same person before giving up with «busy» — which the
    /// phone files as a server hiccup, keeps, and sends again. A scan holds the lock for tens of milliseconds.</summary>
    private const string SetLockTimeout = "SET LOCAL lock_timeout = '8s'";

    /// <summary>A COMMIT slower than this is logged (SCAN SLOW COMMIT): a healthy one takes a few milliseconds and a whole
    /// scan about forty, so a second means the database is slow to write — an early warning, long before the 20 s the
    /// phone waits or the 30 s a command may take.</summary>
    internal const int SlowCommitMs = 1000;

    private IDbContextTransaction? _tx;

    // The context the transaction runs on, and whether this unit has it pinned to the transaction's connection
    // (ScanConnectionGuard) — from BeginAsync until the transaction is committed or disposed.
    private readonly AppDbContext? _db;
    private bool _pinned;

    // What the markers need to say which scan this was. Null or empty for a unit of work begun without a logger.
    private readonly DatabaseFacade? _database;
    private readonly DbConnection? _connection;
    private readonly long _begun;
    private readonly ILogger? _log;
    private readonly string _scanId = None;
    private readonly bool _offline;
    private readonly string _traceId = None;
    private bool _lostNoted;
    private bool _reopenNoted;

    // What became of the COMMIT (Mərhələ 3): it went through, or it threw — and, when it threw where no COMMIT could have
    // been sent and nothing had gone on without the transaction (NOT SENT, reopened=False), the very exception it threw.
    private bool _committed;
    private bool _commitThrew;
    private Exception? _notSent;

    private const string None = "none";

    private ScanUnitOfWork(IDbContextTransaction? tx) => _tx = tx;

    private ScanUnitOfWork(
        IDbContextTransaction tx, AppDbContext db, long begun, ILogger? log, Guid? scanId, bool offline, string? traceId)
    {
        _tx = tx;
        _db = db;
        _database = db.Database;
        _connection = db.Database.GetDbConnection();
        _begun = begun;
        _log = log;
        _scanId = ScanIdOf(scanId);
        _offline = offline;
        _traceId = TraceIdOf(traceId);
    }

    /// <summary>True while the scan's transaction is open (nothing has been committed yet).</summary>
    public bool IsOpen => _tx is not null;

    /// <summary>
    /// True while the scan's transaction is open but can no longer commit: its connection broke (Npgsql reports a broken
    /// connection as Closed), or EF Core gave up on the transaction — which it does on its way to a fresh connection, when
    /// asked to use one that is no longer open (RelationalConnection.Open); for a pinned unit, ScanConnectionGuard refuses
    /// that connection. Read from memory only.
    /// </summary>
    public bool ConnectionLost => _tx is not null && Lost(out _);

    /// <summary>Where the scan stands, as its log lines name it: «before-commit» while its transaction is open, «commit»
    /// once its COMMIT has thrown, «after-commit» once its COMMIT has gone through.</summary>
    public string Step => _committed ? "after-commit" : _commitThrew ? "commit" : "before-commit";

    /// <summary>
    /// Where the scan's connection was lost, when <paramref name="ex"/> — what the scan ended in — is that loss and nothing
    /// of the scan can have been committed (Mərhələ 3, 28.12.2026). «before-commit»: the transaction is still open, its
    /// connection is gone, and nothing went on without it (reopened=False — EF Core was refused the fresh connection, or
    /// never reached for one), so all the scan wrote went with the transaction; <paramref name="ex"/> must be the
    /// connection's own failure (<see cref="IsConnectionFailure"/>). «commit»: <paramref name="ex"/> is the very exception
    /// of a COMMIT that could not be sent (NOT SENT, reopened=False).
    ///
    /// Null for everything else, which is answered as it always was: a scan whose COMMIT went through, whatever fails
    /// after it; a COMMIT that may have reached the server (UNCERTAIN); a transaction EF Core went on without
    /// (reopened=True), where a save may have committed on its own; a connection that is still there — a statement the
    /// database refused, a command timeout it cancelled — and any failure that is not the connection's, a bug that
    /// follows the loss among them. Read from memory only.
    /// </summary>
    public string? LostWithNothingWritten(Exception ex)
    {
        if (_committed)
            return null;
        if (_commitThrew)
            return _notSent is not null && ReferenceEquals(ex, _notSent) ? "commit" : null;
        if (_tx is null || !Lost(out var reopened) || reopened)
            return null;
        return IsConnectionFailure(ex) ? "before-commit" : null;
    }

    /// <summary>
    /// Is <paramref name="ex"/> the database connection going — and nothing else? Only these, anywhere in its chain: the
    /// guard's refusal of a fresh connection (<see cref="ScanTransactionLostException"/>); the transport failing under
    /// Npgsql — an IOException, a SocketException or a TimeoutException inside an NpgsqlException, which EF Core wraps as
    /// a «transient failure»; the server ending the session or refusing to start one (<see cref="SessionEnded"/>); and
    /// Npgsql refusing, with nothing inside its refusal, to use a transaction or connection that went with the
    /// connection — told by its own words for that (<see cref="ConnectionGoneWords"/>), so that its refusals of a misuse
    /// (a reader left open, a reader closed, two operations at once) are not taken for it. Not what the database answered
    /// on a live session — a constraint, a missing column, bad data, a lock timeout, a cancelled statement, a protocol
    /// violation — not an error of ours, and not the pool's «exhausted», which has its own reason («pool»). It decides
    /// nothing alone: a TimeoutException is also a command timeout on a connection that survives it. Only with the unit's
    /// own state (<see cref="LostWithNothingWritten"/>), or with the connection found no longer open before anything was
    /// written (<see cref="BeginAsync"/>).
    /// </summary>
    internal static bool IsConnectionFailure(Exception? ex)
    {
        if (ex is null || DbWaits.IsPoolExhausted(ex))
            return false;
        var underNpgsql = false;
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case ScanTransactionLostException:
                    return true;
                case PostgresException pg:
                    return SessionEnded(pg.SqlState);
                case NpgsqlException:
                    underNpgsql = true;
                    break;
                case IOException or SocketException or TimeoutException when underNpgsql:
                    return true;
                case InvalidOperationException when e.InnerException is null && e.Source == NpgsqlAssembly
                                                    && SaysTheConnectionWent(e.Message):
                    return true;
            }
        }
        return false;
    }

    private static readonly string? NpgsqlAssembly = typeof(NpgsqlConnection).Assembly.GetName().Name;

    /// <summary>
    /// How Npgsql (10.0) words its refusal to use a transaction or a connection that is gone: a statement on a transaction
    /// that ended with its connection, a connection no longer open, closed, or broken before. Matched from the start, in
    /// these words only: a later Npgsql that words them otherwise is not matched, and the scan is answered as it was before
    /// Mərhələ 3 — a 500 — which the break tests (ScanConnectionBreakPgTests) would show at once.
    /// </summary>
    private static readonly string[] ConnectionGoneWords =
    [
        "Transaction is already completed",
        "Connection is not open",
        "The connection is closed",
        "The connection was previously broken",
    ];

    private static bool SaysTheConnectionWent(string message)
    {
        foreach (var words in ConnectionGoneWords)
            if (message.StartsWith(words, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// The server ended the session, or would not start one: connection_exception (08000), connection_does_not_exist
    /// (08003), connection_failure (08006), and at connect sqlclient_unable_to_establish_sqlconnection (08001) and
    /// sqlserver_rejected_establishment_of_sqlconnection (08004); shut down or not yet up (57P01 admin_shutdown, 57P02
    /// crash_shutdown, 57P03 cannot_connect_now). Not the rest of class 08: a protocol violation (08P01) is a fault that
    /// would come back with every send of the scan, and transaction_resolution_unknown (08007) says a COMMIT may have
    /// landed — never «busy».
    /// </summary>
    private static bool SessionEnded(string sqlState) =>
        sqlState is PostgresErrorCodes.ConnectionException or PostgresErrorCodes.ConnectionDoesNotExist
            or PostgresErrorCodes.ConnectionFailure or PostgresErrorCodes.SqlClientUnableToEstablishSqlConnection
            or PostgresErrorCodes.SqlServerRejectedEstablishmentOfSqlConnection
            or PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow;

    /// <exception cref="ScanBusyException">Another scan of this person held the lock past the lock timeout.</exception>
    /// <exception cref="ScanConnectionLostException">The connection went before the lock was held — failed to open, or
    /// broke under the transaction's first statements — and the request was not cancelled: nothing was written.</exception>
    /// <param name="log">Where the SCAN markers go; none are written without it. The rest only label them: the phone's id
    /// for the tap, whether it came from the phone's queue, and the request's trace id.</param>
    /// <param name="pinConnection">Pins the context to the transaction's connection until the unit is committed or
    /// disposed (ScanConnectionGuard) — the scan's own unit does. Pinned once the lock is held, so a unit that never got
    /// it is never pinned.</param>
    public static async Task<ScanUnitOfWork> BeginAsync(AppDbContext db, Guid employeeId, CancellationToken ct,
        ILogger? log = null, Guid? scanId = null, bool offline = false, string? traceId = null, bool pinConnection = false)
    {
        if (!db.Database.IsNpgsql())
            return new ScanUnitOfWork(null);

        var begun = Stopwatch.GetTimestamp();
        IDbContextTransaction tx;
        try
        {
            tx = await db.Database.BeginTransactionAsync(ct);
        }
        catch (Exception ex) when (LostAtBegin(db, ex, ct))
        {
            // Mərhələ 3: the connection could not be had — the server not answering, restarting, gone mid-handshake.
            throw new ScanConnectionLostException(ex);
        }
        try
        {
            await db.Database.ExecuteSqlRawAsync(SetLockTimeout, ct);
            await db.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock({0}, {1})", [LockSpace, KeyOf(employeeId)], ct);
            var work = new ScanUnitOfWork(tx, db, begun, log, scanId, offline, traceId);
            if (pinConnection)
            {
                ScanConnectionGuard.Pin(db);
                work._pinned = true;
            }
            return work;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            await tx.DisposeAsync();
            throw new ScanBusyException();
        }
        catch (Exception ex)
        {
            // Read before the dispose: EF Core closes the connection it opened for the transaction as it lets it go. Lost
            // here — under the lock_timeout or the person's lock — the transaction had written nothing (Mərhələ 3).
            var lost = LostAtBegin(db, ex, ct);
            await tx.DisposeAsync();
            if (lost)
                throw new ScanConnectionLostException(ex);
            throw;
        }
    }

    /// <summary>The connection went before the scan wrote anything: it is not open, what was thrown is its going
    /// (<see cref="IsConnectionFailure"/>), and the request was not cancelled — a phone that hung up is not the database's
    /// doing, whatever its cancellation did to the connection. Read from memory only.</summary>
    private static bool LostAtBegin(AppDbContext db, Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested
        && db.Database.GetDbConnection().State != ConnectionState.Open
        && IsConnectionFailure(ex);

    /// <summary>
    /// Commits what the scan has written so far and ends the transaction (and the lock with it). Every save after this
    /// commits on its own, as it did before. Idempotent; not cancellable on purpose — a client that hangs up mid-commit
    /// must not leave the result unknown.
    ///
    /// A COMMIT that throws is logged, then thrown on exactly as before. NOT SENT only when it is known before the
    /// attempt that no COMMIT could go out — the connection was already gone, or EF Core had already given up on this
    /// transaction — so nothing of the transaction was written. reopened=True says EF Core had gone on with a fresh
    /// connection, where whatever was saved after that committed on its own: then the line does not say the unit wrote
    /// nothing (ops/watchdog.sh counts it with the uncertain ones). Only a unit that is not pinned can get there — a pinned
    /// one is refused that connection (ScanConnectionGuard) and says reopened=False. Anything else is UNCERTAIN: the
    /// COMMIT may have reached the server and committed even though its request failed; the
    /// ledger row for the scanId says which. A COMMIT that succeeds but took a second or more is SLOW.
    ///
    /// What became of it is kept, in memory, for the answer (<see cref="LostWithNothingWritten"/>): a NOT SENT with
    /// reopened=False wrote nothing, and is answered 503; anything else that throws here is answered as it always was.
    /// </summary>
    public async Task CommitAsync()
    {
        if (_tx is not { } tx)
            return;
        var known = Lost(out var reopened);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await tx.CommitAsync(CancellationToken.None);
            _committed = true;
            var commitMs = Ms(started);
            if (commitMs >= SlowCommitMs && _log is { } log)
                Mark(() => log.LogWarning(
                    "SCAN SLOW COMMIT commitMs={CommitMs} txMs={TxMs} scanId={ScanId} offline={Offline} traceId={TraceId}",
                    commitMs, Ms(_begun), _scanId, _offline, _traceId));
        }
        catch (Exception ex) when (!_committed)
        {
            _commitThrew = true;
            if (known && !reopened)
                _notSent = ex;
            if (_log is { } log)
            {
                var commitMs = Ms(started);
                if (known)
                    Mark(() => log.LogError(ex,
                        "SCAN COMMIT NOT SENT commitMs={CommitMs} txMs={TxMs} reopened={Reopened} scanId={ScanId} offline={Offline} traceId={TraceId}",
                        commitMs, Ms(_begun), reopened, _scanId, _offline, _traceId));
                else
                    Mark(() => log.LogError(ex,
                        "SCAN COMMIT UNCERTAIN commitMs={CommitMs} txMs={TxMs} scanId={ScanId} offline={Offline} traceId={TraceId}",
                        commitMs, Ms(_begun), _scanId, _offline, _traceId));
            }
            throw;
        }
        finally
        {
            // Ended either way (Faza 1.1, review N4): a commit that throws leaves nothing for a later dispose to guess at.
            // The context is free again: what the scan does after its commit opens connections as anything else does.
            _tx = null;
            Unpin();
            await tx.DisposeAsync();
        }
    }

    /// <summary>
    /// Runs a write that must never fail the scan on a savepoint of its own: when it throws, only the savepoint is
    /// rolled back and the scan's transaction goes on. (EF Core does this by itself for SaveChanges; raw SQL needs it
    /// spelled out.) Outside a transaction — committed already, or the in-memory store — it just runs, guarded.
    /// Returns the exception it swallowed, or null; the caller logs it.
    /// </summary>
    public async Task<Exception?> TryOnSavepointAsync(string name, Func<Task> work)
    {
        if (_tx is not { } tx)
        {
            try
            {
                await work();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        await tx.CreateSavepointAsync(name);
        try
        {
            await work();
            await tx.ReleaseSavepointAsync(name);
            return null;
        }
        catch (Exception ex)
        {
            await tx.RollbackToSavepointAsync(name);
            return ex;
        }
    }

    /// <summary>Ends a transaction that was never committed: everything the scan wrote is rolled back. Unpins the context
    /// either way.</summary>
    public async ValueTask DisposeAsync()
    {
        Unpin();
        if (_tx is not { } tx)
            return;
        _tx = null;
        await tx.DisposeAsync();
    }

    /// <summary>
    /// Says so in the log (SCAN TX LOST) when the transaction is still open but can no longer commit — see
    /// <see cref="ConnectionLost"/>. <paramref name="step"/> names where it was noticed: «photo-queue» after the selfie's
    /// queue row broke the connection (the scan then goes on to a COMMIT that cannot be sent), «before-commit» for a scan
    /// that ended in an exception with its transaction still open. reopened=True: EF Core went on with a fresh connection,
    /// outside this transaction — what it saved from then on committed on its own (a unit that is not pinned only; see
    /// ScanConnectionGuard). Once per scan, and once more if that happened after the first line (reopened turned True).
    /// <paramref name="stepStarted"/> (a <see cref="Stopwatch.GetTimestamp"/>) adds how long the step took.
    /// </summary>
    public void NoteIfLost(string step, long? stepStarted = null)
    {
        if (_log is not { } log || _tx is null || !Lost(out var reopened))
            return;
        if (_lostNoted && (_reopenNoted || !reopened))
            return;
        _lostNoted = true;
        _reopenNoted = reopened;
        if (stepStarted is long since)
            Mark(() => log.LogError(
                "SCAN TX LOST step={Step} stepMs={StepMs} txMs={TxMs} reopened={Reopened} scanId={ScanId} offline={Offline} traceId={TraceId}",
                step, Ms(since), Ms(_begun), reopened, _scanId, _offline, _traceId));
        else
            Mark(() => log.LogError(
                "SCAN TX LOST step={Step} txMs={TxMs} reopened={Reopened} scanId={ScanId} offline={Offline} traceId={TraceId}",
                step, Ms(_begun), reopened, _scanId, _offline, _traceId));
    }

    /// <summary>
    /// A scan answered 503 «ScanBusy» (SCAN BUSY): <paramref name="reason"/> is «advisory-lock» (another scan of the same
    /// person held its lock past the 8 s lock timeout), «lock-timeout» (a database lock, held past it) or «pool» (no free
    /// database connection). The phone keeps the tap and sends it again with the same id. <paramref name="scanStarted"/>
    /// is a <see cref="Stopwatch.GetTimestamp"/> taken when the scan began.
    /// </summary>
    public static void LogBusy(ILogger log, string reason, long scanStarted, Guid? scanId, bool offline, string? traceId,
        Exception? ex = null) =>
        Mark(() => log.LogWarning(ex,
            "SCAN BUSY reason={Reason} elapsedMs={ElapsedMs} scanId={ScanId} offline={Offline} traceId={TraceId}",
            reason, Ms(scanStarted), ScanIdOf(scanId), offline, TraceIdOf(traceId)));

    /// <summary>
    /// A scan answered 503 «ScanBusy» because its database connection went and nothing of it can have been written
    /// (Mərhələ 3, 28.12.2026): SCAN BUSY reason=connection-lost, with the <paramref name="step"/> it went at — «begin»
    /// (before the person's lock was held: <see cref="ScanConnectionLostException"/>), «before-commit» or «commit» (see
    /// <see cref="LostWithNothingWritten"/>). The failure itself rides with the line, as the other reasons' do. A scan lost
    /// at «before-commit» or «commit» has its TX LOST or NOT SENT line too: ops/watchdog.sh counts the two as one scan.
    /// </summary>
    public static void LogConnectionLost(ILogger log, string step, long scanStarted, Guid? scanId, bool offline,
        string? traceId, Exception ex) =>
        Mark(() => log.LogWarning(ex,
            "SCAN BUSY reason=connection-lost step={Step} elapsedMs={ElapsedMs} scanId={ScanId} offline={Offline} traceId={TraceId}",
            step, Ms(scanStarted), ScanIdOf(scanId), offline, TraceIdOf(traceId)));

    /// <summary>
    /// The phone hung up — the request was cancelled, by the phone's own 20 s or a closed app — and that is what the scan
    /// ended in (SCAN CANCELLED, Mərhələ 3). Never «busy» and never a lost connection, whatever the cancellation did to
    /// the connection on its way: the answer is thrown on as before, to nobody. <paramref name="step"/> is where it was:
    /// «begin», or the unit's <see cref="Step"/>. ops/watchdog.sh does not count it; it is here so that a TX LOST without
    /// a BUSY line beside it says why.
    /// </summary>
    public static void LogCancelled(ILogger log, string step, long scanStarted, Guid? scanId, bool offline, string? traceId) =>
        Mark(() => log.LogWarning(
            "SCAN CANCELLED step={Step} elapsedMs={ElapsedMs} scanId={ScanId} offline={Offline} traceId={TraceId}",
            step, Ms(scanStarted), ScanIdOf(scanId), offline, TraceIdOf(traceId)));

    private bool Lost(out bool reopened)
    {
        // EF Core, asked to run on a connection that is no longer open, disposes the transaction it held and forgets it
        // before it opens a fresh one: from then on its current transaction is no longer this one. For a pinned unit the
        // guard refuses that connection — lost, but nothing went on without the transaction. So reopened is «let go, and
        // nothing refused»: an unpinned unit, or a guard that is not in place. (Not «the connection is open again»: EF
        // Core closes a connection it opened as soon as the statement is done.)
        var dropped = _database is not null && !ReferenceEquals(_database.CurrentTransaction, _tx);
        reopened = dropped && !(_pinned && ScanConnectionGuard.Refused(_db!));
        return dropped || (_connection is not null && _connection.State != ConnectionState.Open);
    }

    private void Unpin()
    {
        if (!_pinned)
            return;
        _pinned = false;
        ScanConnectionGuard.Unpin(_db!);
    }

    private static long Ms(long since) => (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    /// <summary>The phone's id for the tap as the markers write it: a GUID in its one canonical form (it is typed as a
    /// Guid, so nothing else can reach the log through it), or «none».</summary>
    private static string ScanIdOf(Guid? scanId) => scanId is Guid id ? id.ToString("D") : None;

    /// <summary>The request's trace id as the markers write it. Normally the W3C id the 500 answer carries too, but a
    /// caller's Request-Id header can put text of its own choosing into it — so one word of letters, digits and
    /// <c>-._:|</c>, anything else written as <c>_</c>, at most 128 characters; «none» when there is none.</summary>
    internal static string TraceIdOf(string? traceId)
    {
        if (string.IsNullOrEmpty(traceId))
            return None;
        var length = Math.Min(traceId.Length, MaxTraceIdLength);
        return string.Create(length, traceId, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                var c = source[i];
                span[i] = char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or ':' or '|' ? c : '_';
            }
        });
    }

    private const int MaxTraceIdLength = 128;

    /// <summary>A marker is a log line and never a reason for the scan to answer differently: a logger that throws is
    /// ignored.</summary>
    private static void Mark(Action write)
    {
        try
        {
            write();
        }
        catch (Exception)
        {
            // Deliberately nothing: see above.
        }
    }

    private static int KeyOf(Guid employeeId)
    {
        Span<byte> b = stackalloc byte[16];
        employeeId.TryWriteBytes(b);
        return BitConverter.ToInt32(b[..4]) ^ BitConverter.ToInt32(b[4..8])
             ^ BitConverter.ToInt32(b[8..12]) ^ BitConverter.ToInt32(b[12..]);
    }
}

/// <summary>Another scan of the same person held the lock too long; answered 503 «ScanBusy», which the phone retries.</summary>
public sealed class ScanBusyException : Exception
{
    public ScanBusyException() : base("Another scan of this person is still being recorded.") { }
}

/// <summary>
/// The scan's database connection went before its transaction held the person's lock — it could not be opened, or it
/// broke under the transaction's first statements — so nothing of the scan was written (Mərhələ 3, 28.12.2026). Answered
/// 503 «ScanBusy», which the phone keeps and sends again with the same id. Carries the connection's own failure.
/// </summary>
public sealed class ScanConnectionLostException(Exception inner)
    : Exception("The scan's database connection went before it wrote anything.", inner);
