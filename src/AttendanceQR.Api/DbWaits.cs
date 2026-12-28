using Npgsql;

namespace AttendanceQR.Api;

/// <summary>
/// The two database waits a scan is answered «busy» for (Faza 1.1): the phone keeps a 503 ScanBusy and sends the same scan
/// again with the same id, and the ledger answers it if it did commit after all. A command timeout the connection survives,
/// or any other failure on a live connection, stays a 500, which the phone sets aside per scan instead of holding its
/// whole queue back. The one other «busy» is a connection that went with nothing of the scan written — a command timeout
/// that took the connection with it among them (Mərhələ 3, ScanUnitOfWork.LostWithNothingWritten).
/// </summary>
public static class DbWaits
{
    /// <summary>PostgreSQL gave up waiting for a lock: the scan's <c>SET LOCAL lock_timeout</c> (55P03).</summary>
    public static bool IsLockTimeout(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
                return true;
        return false;
    }

    /// <summary>
    /// Npgsql found no free connection in the pool within its Timeout — the crowded 08:00 case. Matched on Npgsql's own
    /// message, which names exactly this; a command timeout is a different NpgsqlException and is not matched.
    /// </summary>
    public static bool IsPoolExhausted(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is NpgsqlException && e.Message.Contains("connection pool has been exhausted", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
