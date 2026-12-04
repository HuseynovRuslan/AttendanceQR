using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Infrastructure.Security;

/// <summary>
/// In-memory login lockout. Sufficient for a single server; a distributed cache would be needed
/// behind multiple instances. State resets on process restart — an accepted trade-off for staying
/// dependency-free, since restarts are infrequent and this only needs to blunt scripted brute force,
/// not survive a determined, patient attacker.
/// </summary>
public sealed class MemoryCacheLoginLockoutStore : ILoginLockoutStore
{
    private const string FailurePrefix = "login-fail:";
    private const string LockPrefix = "login-lock:";
    private const string StrikePrefix = "login-strikes:";
    // Deliberately forgiving: real employees fat-finger a 4-digit PIN. 8 tries then a short 5-minute
    // cool-off still throttles scripted brute force to a crawl, without a 15-minute wall for someone
    // who simply mistyped — the annoyance that turns into a support call.
    private const int MaxAttempts = 8;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Each lock that follows another doubles, up to a day (audit 03.12.2026, P2-6 — brute force). A flat five
    /// minutes let a script try 8 PINs every 5 minutes for as long as it liked: the 10,000 four-digit PINs in about
    /// four days — two where an account answers on two login paths with separate budgets (the company subdomain and
    /// the app). Doubling leaves somebody who mistyped exactly where they were, one lock of five minutes, and turns a
    /// patient script into years. Forgotten a day after the last lock; cleared by a success or a PIN reset.
    /// </summary>
    private static readonly TimeSpan MaxLockout = TimeSpan.FromHours(24);
    private static readonly TimeSpan StrikeMemory = TimeSpan.FromHours(24);

    private readonly IMemoryCache _cache;
    private readonly object _gate = new();

    public MemoryCacheLoginLockoutStore(IMemoryCache cache) => _cache = cache;

    public int LockoutMinutes => (int)LockoutDuration.TotalMinutes;

    public bool IsLockedOut(string key) => _cache.TryGetValue(LockKey(key), out _);

    public int MinutesLeft(string key) =>
        _cache.TryGetValue(LockKey(key), out DateTime until)
            ? Math.Max(1, (int)Math.Ceiling((until - DateTime.UtcNow).TotalMinutes))
            : LockoutMinutes;

    /// <summary>How long the n-th lock in a row lasts: 5, 10, 20, 40 … minutes, never more than a day.</summary>
    public static TimeSpan LockFor(int strike) =>
        strike <= 1 ? LockoutDuration
        : strike >= 20 ? MaxLockout
        : TimeSpan.FromTicks(Math.Min(MaxLockout.Ticks, LockoutDuration.Ticks << (strike - 1)));

    public int RecordFailure(string key)
    {
        lock (_gate)
        {
            var failureKey = FailureKey(key);
            var count = (_cache.TryGetValue(failureKey, out int existing) ? existing : 0) + 1;

            if (count >= MaxAttempts)
            {
                var strike = (_cache.TryGetValue(StrikeKey(key), out int strikes) ? strikes : 0) + 1;
                var duration = LockFor(strike);
                _cache.Set(LockKey(key), DateTime.UtcNow + duration, duration);
                _cache.Set(StrikeKey(key), strike, duration + StrikeMemory);
                _cache.Remove(failureKey);
                return 0; // just locked
            }
            _cache.Set(failureKey, count, FailureWindow);
            return MaxAttempts - count; // attempts left before lockout
        }
    }

    public void RecordSuccess(string key)
    {
        _cache.Remove(FailureKey(key));
        _cache.Remove(LockKey(key));
        _cache.Remove(StrikeKey(key));
    }

    // Defensive only — the caller is responsible for canonicalizing the account identity (see the
    // interface docs). Lowercasing here cannot merge "0501234567" and "+994 50 123 45 67".
    private static string Normalize(string key) => key.Trim().ToLowerInvariant();
    private static string FailureKey(string key) => FailurePrefix + Normalize(key);
    private static string LockKey(string key) => LockPrefix + Normalize(key);
    private static string StrikeKey(string key) => StrikePrefix + Normalize(key);
}
