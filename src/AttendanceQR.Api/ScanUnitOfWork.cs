using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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
/// PostgreSQL only. The in-memory store the unit tests run on has neither transactions nor locks, and there this is a
/// no-op — the behaviour it adds is tested against a real PostgreSQL (tests/…/Postgres).
/// </summary>
public sealed class ScanUnitOfWork : IAsyncDisposable
{
    /// <summary>The first key of the two-key advisory lock form: this lock's own namespace, so no other use of an
    /// advisory lock can ever collide with a scan's.</summary>
    private const int LockSpace = 0x5143_4E31;

    /// <summary>How long a scan waits (8 s) for another scan of the same person before giving up with «busy» — which the
    /// phone files as a server hiccup, keeps, and sends again. A scan holds the lock for tens of milliseconds.</summary>
    private const string SetLockTimeout = "SET LOCAL lock_timeout = '8s'";

    private IDbContextTransaction? _tx;

    private ScanUnitOfWork(IDbContextTransaction? tx) => _tx = tx;

    /// <summary>True while the scan's transaction is open (nothing has been committed yet).</summary>
    public bool IsOpen => _tx is not null;

    /// <exception cref="ScanBusyException">Another scan of this person held the lock past the lock timeout.</exception>
    public static async Task<ScanUnitOfWork> BeginAsync(AppDbContext db, Guid employeeId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return new ScanUnitOfWork(null);

        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync(SetLockTimeout, ct);
            await db.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock({0}, {1})", [LockSpace, KeyOf(employeeId)], ct);
            return new ScanUnitOfWork(tx);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            await tx.DisposeAsync();
            throw new ScanBusyException();
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Commits what the scan has written so far and ends the transaction (and the lock with it). Every save after this
    /// commits on its own, as it did before. Idempotent; not cancellable on purpose — a client that hangs up mid-commit
    /// must not leave the result unknown.
    /// </summary>
    public async Task CommitAsync()
    {
        if (_tx is not { } tx)
            return;
        try
        {
            await tx.CommitAsync(CancellationToken.None);
        }
        finally
        {
            // Ended either way (Faza 1.1, review N4): a commit that throws leaves nothing for a later dispose to guess at.
            _tx = null;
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

    /// <summary>Ends a transaction that was never committed: everything the scan wrote is rolled back.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_tx is not { } tx)
            return;
        _tx = null;
        await tx.DisposeAsync();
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
