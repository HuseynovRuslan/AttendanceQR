using System.Data.Common;
using System.Diagnostics;
using AttendanceQR.Api.Leaves;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// Stops a request at one exact point of its way through the database and runs <see cref="Then"/> there, once — right
/// after the command <c>at</c> picks has executed. It also writes down the key of every day-leave lock
/// (<see cref="LeaveRecordLocks"/>) the request takes, in the order it takes them.
/// </summary>
internal sealed class PauseAt(Func<DbCommand, PauseAt, bool> at) : DbCommandInterceptor
{
    public Func<Task>? Then { get; set; }
    public bool Fired { get; private set; }
    public List<int> LockKeys { get; } = [];

    /// <summary>Right after the request holds its first day-leave lock — inside its transaction.</summary>
    public static PauseAt FirstLeaveLock() => new((command, _) => IsLeaveLock(command));

    /// <summary>Right after the first read of <paramref name="table"/> once the request holds a day-leave lock.</summary>
    public static PauseAt FirstReadAfterLock(string table) =>
        new((command, pause) => pause.LockKeys.Count > 0 && command.CommandText.Contains($"FROM \"{table}\"", StringComparison.Ordinal));

    /// <summary>Never stops: only writes the locks down.</summary>
    public static PauseAt Never() => new((_, _) => false);

    public static bool IsLeaveLock(DbCommand command) =>
        command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)
        && command.Parameters.Count == 2
        && Equals(command.Parameters[0].Value, LeaveRecordLocks.LockSpace);

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await OnAsync(command);
        return result;
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        await OnAsync(command);
        return result;
    }

    public override async ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        await OnAsync(command);
        return result;
    }

    private async Task OnAsync(DbCommand command)
    {
        if (IsLeaveLock(command))
            LockKeys.Add((int)command.Parameters[1].Value!);
        if (!Fired && Then is not null && at(command, this))
        {
            Fired = true;
            await Then();
        }
    }
}

/// <summary>What the database showed while a request waited: the day-leave lock it waited for, and how many day-leave
/// locks were held in that moment.</summary>
internal sealed record LockWait(long Key, long Held);

/// <summary>
/// HR Faza 0D — two requests about the same person made to meet without any timing. The first is stopped where a
/// <see cref="PauseAt"/> says (holding its lock); the second is started there; and the first goes on only once the
/// DATABASE shows the second one waiting for a day-leave lock (pg_locks, <c>granted = false</c>) — or the second has
/// finished without ever waiting. What a test then asserts is what happens every time two requests meet that way. Each
/// test has a database of its own, and advisory locks belong to one database, so tests never see each other's locks.
/// </summary>
internal static class LeaveLockProbe
{
    /// <summary>The lock key as pg_locks shows it (objid is an unsigned 32-bit oid).</summary>
    public static long Shown(Guid tenantId, Guid employeeId) => (uint)LeaveRecordLocks.KeyOf(tenantId, employeeId);

    public static long Shown(int key) => (uint)key;

    /// <summary>
    /// Runs <paramref name="first"/>; at <paramref name="pause"/> starts <paramref name="second"/> and waits until it is
    /// shown waiting for a day-leave lock (or has finished without waiting); runs <paramref name="whileWaiting"/> then,
    /// if given; and lets the first go on. Returns the first's answer, the second's still-running task, and the wait seen.
    /// </summary>
    public static async Task<(TFirst First, Task<TSecond> Second, LockWait? Wait)> MeetAsync<TFirst, TSecond>(
        PgDatabase pg, PauseAt pause, Func<Task<TFirst>> first, Func<Task<TSecond>> second,
        Func<LockWait?, Task<TSecond>, Task>? whileWaiting = null)
    {
        Task<TSecond>? started = null;
        LockWait? wait = null;
        pause.Then = async () =>
        {
            started = Task.Run(second);
            wait = await UntilWaitingAsync(pg, started);
            if (whileWaiting is not null)
                await whileWaiting(wait, started);
        };

        var answer = await first();

        Assert.True(pause.Fired, "the first request never reached the point where the second was to meet it");
        return (answer, started!, wait);
    }

    /// <summary>
    /// Polls pg_locks of this test's database until a request is waiting for a day-leave lock, and returns which and how
    /// many were held; null when <paramref name="request"/> finished without ever waiting. A loop on the database's own
    /// answer, never a timer: it ends as soon as the state is there, and only a broken test reaches its 20-second bound.
    /// </summary>
    public static async Task<LockWait?> UntilWaitingAsync(PgDatabase pg, Task request)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var (waiting, held) = await SnapshotAsync(connection);
            if (waiting is { } key)
                return new LockWait(key, held);
            if (request.IsCompleted)
                return null;
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("the second request neither waited for a day-leave lock nor finished");
        }
    }

    /// <summary>Day-leave locks held right now in this test's database.</summary>
    public static async Task<long> HeldAsync(PgDatabase pg)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        return (await SnapshotAsync(connection)).Held;
    }

    /// <summary>Requests waiting for a day-leave lock right now in this test's database.</summary>
    public static async Task<bool> AnyWaitingAsync(PgDatabase pg)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        return (await SnapshotAsync(connection)).Waiting is not null;
    }

    private static async Task<(long? Waiting, long Held)> SnapshotAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT l.objid::bigint FROM pg_locks l
                    WHERE l.locktype = 'advisory' AND l.database = d.oid AND l.classid = @space::oid AND l.objsubid = 2
                      AND NOT l.granted
                    LIMIT 1),
                   (SELECT count(*) FROM pg_locks l
                    WHERE l.locktype = 'advisory' AND l.database = d.oid AND l.classid = @space::oid AND l.objsubid = 2
                      AND l.granted)
            FROM pg_database d WHERE d.datname = current_database()
            """, connection);
        command.Parameters.AddWithValue("space", LeaveRecordLocks.LockSpace);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>
    /// The audit agrees with the leave table, whatever requests met: no leave filed or removed twice in the log; every
    /// leave there has its one «created» row (or was <paramref name="seeded"/> by the test itself); every «deleted» row
    /// names a leave that was there and is gone; and every filed leave that is gone has its «deleted» row.
    /// </summary>
    public static async Task AssertAuditMatchesLeavesAsync(AppDbContext db, params Guid[] seeded)
    {
        var leaves = await db.LeaveRecords.AsNoTracking().Select(l => l.Id).ToListAsync();
        var rows = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.LeaveRecordCreated || a.EventType == AuditEventType.LeaveRecordDeleted)
            .ToListAsync();
        var created = rows.Where(r => r.EventType == AuditEventType.LeaveRecordCreated)
            .Select(r => LeaveRecordAudit.Parse(r.Reason)!.Leave).ToList();
        var deleted = rows.Where(r => r.EventType == AuditEventType.LeaveRecordDeleted)
            .Select(r => LeaveRecordAudit.Parse(r.Reason)!.Leave).ToList();

        Assert.Equal(created.Count, created.Distinct().Count());
        Assert.Equal(deleted.Count, deleted.Distinct().Count());
        var known = created.Concat(seeded).ToHashSet();
        Assert.All(leaves, id => Assert.Contains(id, known));
        Assert.All(deleted, id => Assert.Contains(id, known));
        Assert.All(deleted, id => Assert.DoesNotContain(id, leaves));
        Assert.Equal(known.Except(leaves).Order(), deleted.Order());
    }
}
