using System.Diagnostics;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The start-up runner bounds how long a migration may WAIT for a lock (StartupMigrations). It replaced a
/// <c>SET LOCAL lock_timeout</c> line inside SEC-003's migration, which the release helper refuses as raw SQL. These check,
/// on a real PostgreSQL, that the bound still holds where it now lives: a migration queued behind a long reader gives up
/// whole instead of holding the scans up behind it, applies once the reader is gone, and leaves no setting behind on the
/// pooled connection.
/// </summary>
public class StartupMigrationsPgTests
{
    private const string BeforeSec003 = "20261204140126_ScanLedgerResult";
    private const string Sec003 = "20261207123615_OfflineScanTimes";
    private const string Dat003 = "20261207134714_AddEmploymentDates";

    private static AppDbContext Db(PgDatabase pg) => pg.Context(new TenantContext());

    [PgFact]
    public async Task A_migration_queued_behind_a_long_reader_gives_up_whole_and_applies_once_the_reader_is_gone()
    {
        await using var pg = await PgDatabase.CreateAsync();
        await using (var db = Db(pg))
            await db.GetService<IMigrator>().MigrateAsync(BeforeSec003);   // the schema production runs before SEC-003
        Assert.False(await ColumnExistsAsync(pg, "AttendanceRecords", "CheckInOfflineFlags"));

        // A long report holding AttendanceRecords: ACCESS SHARE is enough to make the ALTER's ACCESS EXCLUSIVE wait.
        await using var reader = new NpgsqlConnection(pg.ConnectionString);
        await reader.OpenAsync();
        await using var readerTx = await reader.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("LOCK TABLE \"AttendanceRecords\" IN ACCESS SHARE MODE", reader, readerTx))
            await hold.ExecuteNonQueryAsync();

        var clock = Stopwatch.StartNew();
        await using (var db = Db(pg))
        {
            var run = Task.Run(() => StartupMigrations.Migrate(db, TimeSpan.FromSeconds(1)));
            var first = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(first == run, "the migration waited for the lock without a bound");
            var error = await Assert.ThrowsAnyAsync<Exception>(() => run);
            Assert.True(IsLockTimeout(error), $"expected a lock timeout (55P03), got: {error}");
        }
        clock.Stop();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"gave up after {clock.Elapsed}, not about a second");

        // Nothing half-applied: no column, no history row — the start-up loop can simply try again.
        Assert.False(await ColumnExistsAsync(pg, "AttendanceRecords", "CheckInOfflineFlags"));
        Assert.False(await HistoryHasAsync(pg, Sec003));

        // The reader finishes; the retry applies both pending migrations.
        await readerTx.RollbackAsync();
        await using (var db = Db(pg))
            StartupMigrations.Migrate(db, TimeSpan.FromSeconds(1));
        Assert.True(await HistoryHasAsync(pg, Sec003));
        Assert.True(await HistoryHasAsync(pg, Dat003));
        Assert.True(await ColumnExistsAsync(pg, "AttendanceRecords", "CheckInOfflineFlags"));
        Assert.True(await ColumnExistsAsync(pg, "Employees", "HireDate"));
    }

    [PgFact]
    public async Task Writers_queued_behind_the_waiting_migration_are_released_when_it_gives_up()
    {
        // The reason for the bound: while an ALTER WAITS for its lock, every later query on the table queues behind it.
        // With the bound, a scan's insert waits at most about the timeout, not for as long as the long reader runs.
        await using var pg = await PgDatabase.CreateAsync();
        await using (var db = Db(pg))
            await db.GetService<IMigrator>().MigrateAsync(BeforeSec003);

        await using var reader = new NpgsqlConnection(pg.ConnectionString);
        await reader.OpenAsync();
        var readerTx = await reader.BeginTransactionAsync();
        try
        {
            await using (var hold = new NpgsqlCommand("LOCK TABLE \"AttendanceRecords\" IN ACCESS SHARE MODE", reader, readerTx))
                await hold.ExecuteNonQueryAsync();

            await using var db2 = Db(pg);
            var migration = Task.Run(() => StartupMigrations.Migrate(db2, TimeSpan.FromSeconds(2)));
            await Task.Delay(300);   // the ALTER is now waiting for its lock

            // Another query on the table arriving now — compatible with the reader, but queued behind the waiting ALTER
            // (PostgreSQL serves its lock queue in order). Its own 12 s statement_timeout turns «waits for as long as the
            // reader runs» into a clean failure instead of a hung test.
            var clock = Stopwatch.StartNew();
            await using (var other = new NpgsqlConnection(pg.ConnectionString))
            {
                await other.OpenAsync();
                await using (var limit = new NpgsqlCommand("SET statement_timeout = '12s'", other))
                    await limit.ExecuteNonQueryAsync();
                await using var probe = new NpgsqlCommand("SELECT count(*) FROM \"AttendanceRecords\"", other);
                await probe.ExecuteScalarAsync();
            }
            clock.Stop();

            var done = await Task.WhenAny(migration, Task.Delay(TimeSpan.FromSeconds(20)));
            Assert.True(done == migration, "the migration is still waiting for the lock");
            await Assert.ThrowsAnyAsync<Exception>(() => migration);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10),
                $"a query behind the waiting migration waited {clock.Elapsed}; the bound should have released it within ~2 s");
        }
        finally
        {
            await readerTx.RollbackAsync();   // never leave the migration (or a failed assertion) waiting on the reader
            await readerTx.DisposeAsync();
        }
    }

    [PgFact]
    public async Task The_timeout_is_not_left_behind_on_the_pooled_connection()
    {
        await using var pg = await PgDatabase.CreateAsync();
        await using (var db = Db(pg))
            StartupMigrations.Migrate(db, TimeSpan.FromSeconds(3));   // nothing pending: the setting is set and reset

        await using var next = new NpgsqlConnection(pg.ConnectionString);
        await next.OpenAsync();
        await using var show = new NpgsqlCommand("SHOW lock_timeout", next);
        Assert.Equal("0", (string?)await show.ExecuteScalarAsync());
    }

    [Fact]
    public void The_bound_is_five_seconds_and_never_wait_for_ever()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), StartupMigrations.LockTimeout);
        // 0 means «no timeout» in PostgreSQL — the one value this must never send.
        Assert.Throws<ArgumentOutOfRangeException>(() => StartupMigrations.Migrate(null!, TimeSpan.Zero));
    }

    private static bool IsLockTimeout(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
                return true;
        return false;
    }

    private static async Task<bool> ColumnExistsAsync(PgDatabase pg, string table, string column)
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT 1 FROM information_schema.columns WHERE table_name = @t AND column_name = @c", conn);
        cmd.Parameters.AddWithValue("t", table);
        cmd.Parameters.AddWithValue("c", column);
        return await cmd.ExecuteScalarAsync() is not null;
    }

    private static async Task<bool> HistoryHasAsync(PgDatabase pg, string migration)
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = @m", conn);
        cmd.Parameters.AddWithValue("m", migration);
        return await cmd.ExecuteScalarAsync() is not null;
    }
}
