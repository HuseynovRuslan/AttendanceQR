using System.Buffers.Binary;
using System.Security.Cryptography;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AttendanceQR.Api.Leaves;

/// <summary>
/// One change to a person's day leave at a time (HR Faza 0D, G1 and G2).
///
/// Filing READS what leave the person already has and then WRITES beside it; removing finds the leave and then deletes
/// it. Two requests in that window each decided from what the other had not committed yet: an admin and a manager
/// filing the same days at once both found them free and the person had two leaves over them (G1), and the second of
/// two removals of one leave deleted nothing and failed with a 500 (G2). Now each request holds a transaction-scoped
/// advisory lock on every person it is about to change, from before that read until its commit: a second request for
/// the same person waits, then reads what the first one committed.
///
/// The key is the company and the person, in a namespace of its own (<see cref="LockSpace"/>): a scan's, an hourly
/// leave's or any other advisory lock is never the same lock, and two different people — in one company or in two —
/// never wait for each other (but for a collision of their 32-bit keys, about one pair in four billion, which only makes
/// those two wait; it never lets anything through). A batch takes its people's locks in ascending key order, so two
/// batches over the same people named in a different order queue up instead of deadlocking.
///
/// The transaction is kept short on purpose: who the desk may file for is decided before it starts (the manager desk's
/// gate reads, and with the permission model in shadow writes, on its own), and the rebuild of the days runs after the
/// commit. A request that is cancelled while it waits stops waiting.
///
/// PostgreSQL only. The in-memory store the unit tests run on has neither transactions nor locks, and there this is a
/// no-op, as <see cref="ScanUnitOfWork"/> is — the behaviour it adds is tested against a real PostgreSQL.
/// </summary>
public sealed class LeaveRecordLocks : IAsyncDisposable
{
    /// <summary>"DLVE": day leave — beside HourlyLeaveRules.LockSpace "HLVE". The first key of the two-key lock form.</summary>
    internal const int LockSpace = 0x444C_5645;

    private IDbContextTransaction? _tx;

    private LeaveRecordLocks(IDbContextTransaction? tx) => _tx = tx;

    /// <summary>
    /// Begins the transaction and takes the lock of each of <paramref name="employeeIds"/> in the caller's company,
    /// lowest key first, waiting as long as another request holds one — or until <paramref name="ct"/> fires.
    /// </summary>
    public static async Task<LeaveRecordLocks> HoldAsync(AppDbContext db, IEnumerable<Guid> employeeIds, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return new LeaveRecordLocks(null);

        var tenant = db.CurrentTenantId;
        var keys = employeeIds.Select(id => KeyOf(tenant, id)).Distinct().Order().ToList();
        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            foreach (var key in keys)
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", [LockSpace, key], ct);
            return new LeaveRecordLocks(tx);
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Commits what was saved and ends the transaction, and the locks with it. Not cancellable on purpose, as
    /// <see cref="ScanUnitOfWork.CommitAsync"/>: a client that hangs up mid-commit must not leave the result unknown.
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
            _tx = null;
            await tx.DisposeAsync();
        }
    }

    /// <summary>Ends a transaction that was never committed: everything it wrote is rolled back, the locks released.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_tx is not { } tx)
            return;
        _tx = null;
        await tx.DisposeAsync();
    }

    /// <summary>The second key: the company and the person together, the same in every process and on every run.</summary>
    internal static int KeyOf(Guid tenantId, Guid employeeId)
    {
        Span<byte> pair = stackalloc byte[32];
        tenantId.TryWriteBytes(pair);
        employeeId.TryWriteBytes(pair[16..]);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(pair, hash);
        return BinaryPrimitives.ReadInt32LittleEndian(hash);
    }
}
