using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Infrastructure.Persistence;

/// <summary>
/// Applies the pending migrations at start-up with a bound on how long any of them may WAIT for a lock.
///
/// An ALTER TABLE takes ACCESS EXCLUSIVE on its table and holds it to COMMIT; while it waits for that lock (behind a long
/// report, the nightly pg_dump) every later query on the table queues behind it — scans included. With a lock_timeout the
/// migration gives up instead, whole (each migration is one transaction: nothing is half-applied), and the start-up
/// loop tries again (Program.cs, 10 attempts, 3 s apart). Measured for SEC-003 (docs/sec003-oflayn-migration.md).
///
/// It used to be a <c>migrationBuilder.Sql("SET LOCAL lock_timeout …")</c> line inside one migration. That made the
/// migration non-additive in the eyes of the release helper (ops/prod-release.sh reads every operation and refuses any it
/// cannot prove a code rollback survives — a raw SQL statement is one), so the automated release would have stopped on
/// it. Set here instead, it is a property of HOW migrations are run, not of any one of them: every migration gets it,
/// and each migration file stays something the helper can check, its safety check unchanged.
/// </summary>
public static class StartupMigrations
{
    /// <summary>How long a start-up migration may wait for a lock before it gives up and is retried.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    public static void Migrate(DbContext db, TimeSpan? lockTimeout = null)
    {
        var timeout = lockTimeout ?? LockTimeout;
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lockTimeout), "A lock timeout of zero means «wait for ever» in PostgreSQL.");

        // One connection for the whole run: a session setting reaches every migration's transaction only on the
        // connection it was set on, and EF keeps using a connection the caller opened (it never closes one it did not open).
        db.Database.OpenConnection();
        try
        {
            var milliseconds = (long)Math.Ceiling(timeout.TotalMilliseconds);
            // A number from this method, not from input; SET takes no bind parameters.
#pragma warning disable EF1002
            db.Database.ExecuteSqlRaw($"SET lock_timeout = '{milliseconds}ms'");
#pragma warning restore EF1002
            db.Database.Migrate();
        }
        finally
        {
            // Back to the server's default before the connection returns to the pool, so no request ever inherits it.
            try { db.Database.ExecuteSqlRaw("RESET lock_timeout"); }
            catch { /* a broken connection is discarded by the pool anyway */ }
            db.Database.CloseConnection();
        }
    }
}
