using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AttendanceQR.Api;

/// <summary>
/// Keeps a scan on the one connection its transaction holds (26.12.2026).
///
/// A scan's work — the person's advisory lock, the record, its ledger row, its audit line, a new phone's binding — is
/// one transaction on one connection: committed together, or not at all (ScanUnitOfWork). While that transaction is
/// open, EF Core never needs to open a connection for the scan's context: the transaction keeps its own open. It opens
/// one only when that connection has gone under the transaction — and to do so it lets the transaction go first, so
/// whatever the scan did next would run on the fresh connection, each save committing on its own, outside the
/// transaction and outside the lock. So a scan's context is pinned (<see cref="Pin"/>) from the moment its transaction
/// holds the lock until it is committed or disposed, and every connection EF Core is about to open for a pinned context
/// is refused here (<see cref="ScanTransactionLostException"/>). The scan ends in that refusal — or, where a catch on its
/// path swallows it (the selfie's queue), in its COMMIT, which cannot be sent — having written nothing anywhere.
///
/// Registered for every context (Program.cs), it does nothing for one that is not pinned: the rest of the API — and an
/// unpinned unit of work — opens connections as it always did. It sends no SQL, and a healthy scan never reaches it while
/// pinned. Sync and async opening alike. The pins are kept per context instance, so two requests never share one, in a
/// table that does not keep a context alive. Covers connections EF Core opens; nothing on the scan's path opens one by
/// itself (GetDbConnection().Open()).
/// </summary>
internal sealed class ScanConnectionGuard : DbConnectionInterceptor
{
    public static ScanConnectionGuard Instance { get; } = new();

    private static readonly ConditionalWeakTable<DbContext, PinState> Pins = new();

    private ScanConnectionGuard()
    {
    }

    /// <summary>From now on no connection is opened for <paramref name="db"/>.</summary>
    public static void Pin(DbContext db) => Pins.AddOrUpdate(db, new PinState());

    /// <summary>Connections are opened for <paramref name="db"/> again, as for any context. Harmless if it is not pinned.</summary>
    public static void Unpin(DbContext db) => Pins.Remove(db);

    public static bool IsPinned(DbContext db) => Pins.TryGetValue(db, out _);

    /// <summary>True once a connection for <paramref name="db"/> has been refused since it was pinned — the scan's
    /// transaction is lost, and nothing went on without it.</summary>
    public static bool Refused(DbContext db) => Pins.TryGetValue(db, out var pin) && Volatile.Read(ref pin.Refusals) > 0;

    public override InterceptionResult ConnectionOpening(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        RefuseIfPinned(eventData);
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        RefuseIfPinned(eventData);
        return ValueTask.FromResult(result);
    }

    private static void RefuseIfPinned(ConnectionEventData eventData)
    {
        if (eventData.Context is { } db && Pins.TryGetValue(db, out var pin))
        {
            Interlocked.Increment(ref pin.Refusals);
            throw new ScanTransactionLostException();
        }
    }

    private sealed class PinState
    {
        public int Refusals;
    }
}

/// <summary>The scan's connection went with its transaction, and nothing of the scan is written on another one
/// (<see cref="ScanConnectionGuard"/>). Answered as any unexpected failure is.</summary>
public sealed class ScanTransactionLostException : Exception
{
    public ScanTransactionLostException()
        : base("The scan's transaction ended with its connection; nothing of it is written on another one.")
    {
    }
}
