using AttendanceQR.Api;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Faza 1.1 review, F1: which database waits a scan answers «busy» (503, kept and resent by the phone) — a lock timeout and
/// an exhausted connection pool — and which it does not: a command timeout stays a 500, because a 503 holds the phone's
/// whole queue back and a command that keeps timing out would hold it for ever.
/// </summary>
public class DbWaitsTests
{
    private static PostgresException Postgres(string sqlState) => new("waited", "ERROR", "ERROR", sqlState);

    [Fact]
    public void A_lock_timeout_is_a_lock_timeout_however_deeply_it_is_wrapped()
    {
        Assert.True(DbWaits.IsLockTimeout(Postgres(PostgresErrorCodes.LockNotAvailable)));
        Assert.True(DbWaits.IsLockTimeout(new DbUpdateException("save failed", Postgres(PostgresErrorCodes.LockNotAvailable))));
        Assert.False(DbWaits.IsLockTimeout(Postgres(PostgresErrorCodes.UniqueViolation)));
        Assert.False(DbWaits.IsLockTimeout(null));
    }

    [Fact]
    public void An_exhausted_pool_is_recognised_and_a_command_timeout_is_not()
    {
        var pool = new NpgsqlException(
            "The connection pool has been exhausted, either raise 'Max Pool Size' (currently 50) or 'Timeout' (currently 15 seconds) in your connection string.",
            new TimeoutException());
        var command = new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"));

        Assert.True(DbWaits.IsPoolExhausted(pool));
        Assert.True(DbWaits.IsPoolExhausted(new InvalidOperationException("wrapped", pool)));
        Assert.False(DbWaits.IsPoolExhausted(command));
        Assert.False(DbWaits.IsLockTimeout(command));
    }
}
