using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Infrastructure.Security;

/// <summary>
/// In-memory login lockout. Sufficient for a single server; a distributed cache would be needed
/// behind multiple instances. State resets on process restart — an accepted trade-off for staying
/// dependency-free, since restarts are infrequent and this only needs to blunt scripted brute force,
/// not survive a determined, patient attacker.
///
/// Every moment it judges comes from <see cref="TimeProvider"/> — the counters carry their own times rather
/// than leaning on cache expiry alone — so the rules can be proven against a clock a test moves.
/// </summary>
public sealed class MemoryCacheLoginLockoutStore : ILoginLockoutStore
{
    private const string FailurePrefix = "login-fail:";
    private const string LockPrefix = "login-lock:";
    private const string StrikePrefix = "login-strikes:";
    private const string DayPrefix = "login-day:";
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

    /// <summary>
    /// At most this many failures on one ACCOUNT in any 24 hours, however they are paced (audit 06.12.2026, SEC-006).
    ///
    /// The doubling above only starts at a LOCK, and a lock only comes with the 8th failure inside 15 minutes. Seven,
    /// then a pause past the window, never locked at all: 7 × 96 = 672 guesses a day on one key, the whole PIN space in
    /// days, forever. Now every failure against an account (<see cref="RecordAccountFailure"/>) also lands in a sliding
    /// day; the 30th within 24 hours locks the account until the oldest of them is a day old, and each failure after that
    /// keeps it there — thirty guesses a day at the very most. Somebody who mistypes their own PIN never comes near it:
    /// by thirty they have sat out three escalating locks. Cleared only by time or a PIN reset (<see cref="Forget"/>) —
    /// NOT by a successful sign-in (<see cref="RecordSuccess"/>), or every sign-in of the real owner would hand whoever
    /// is guessing a fresh thirty (owner's decision 08.12.2026).
    ///
    /// Accounts only: a day of history for every string a script types would be memory spent on numbers that open nothing.
    /// </summary>
    public const int MaxFailuresPerDay = 30;

    /// <summary>The sliding window <see cref="MaxFailuresPerDay"/> counts over.</summary>
    public static readonly TimeSpan DayWindow = TimeSpan.FromHours(24);

    private sealed record Failures(int Count, DateTime LastUtc);
    private sealed record Strikes(int Count, DateTime ForgetAtUtc);

    /// <summary>The times of the key's failures inside <see cref="DayWindow"/>, oldest first — never more than
    /// <see cref="MaxFailuresPerDay"/> of them, the most a lock decision ever needs. Mutated only under the gate.</summary>
    private sealed class DayLog
    {
        public Queue<DateTime> Times { get; } = new();
    }

    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    public MemoryCacheLoginLockoutStore(IMemoryCache cache, TimeProvider? time = null)
    {
        _cache = cache;
        _time = time ?? TimeProvider.System;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public int LockoutMinutes => (int)LockoutDuration.TotalMinutes;

    public bool IsLockedOut(string key)
    {
        lock (_gate)
        {
            var now = Now;
            return LockedUntil(key, now) > now;
        }
    }

    public int MinutesLeft(string key)
    {
        lock (_gate)
        {
            var now = Now;
            var until = LockedUntil(key, now);
            return until > now
                ? Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes))
                : LockoutMinutes;
        }
    }

    /// <summary>How long the n-th lock in a row lasts: 5, 10, 20, 40 … minutes, never more than a day.</summary>
    public static TimeSpan LockFor(int strike) =>
        strike <= 1 ? LockoutDuration
        : strike >= 20 ? MaxLockout
        : TimeSpan.FromTicks(Math.Min(MaxLockout.Ticks, LockoutDuration.Ticks << (strike - 1)));

    public int RecordFailure(string key) => Record(key, countTheDay: false);

    public int RecordAccountFailure(string key) => Record(key, countTheDay: true);

    private int Record(string key, bool countTheDay)
    {
        lock (_gate)
        {
            var now = Now;
            var today = countTheDay ? AddToDay(key, now) : 0;

            var failureKey = FailureKey(key);
            var count = (_cache.TryGetValue(failureKey, out Failures? recent) && recent is not null
                         && recent.LastUtc + FailureWindow > now ? recent.Count : 0) + 1;

            if (count >= MaxAttempts)
            {
                var strikes = _cache.TryGetValue(StrikeKey(key), out Strikes? earlier) && earlier is not null
                              && earlier.ForgetAtUtc > now ? earlier.Count : 0;
                var strike = strikes + 1;
                var duration = LockFor(strike);
                _cache.Set(LockKey(key), now + duration, duration);
                _cache.Set(StrikeKey(key), new Strikes(strike, now + duration + StrikeMemory), duration + StrikeMemory);
                _cache.Remove(failureKey);
                return 0; // just locked
            }
            _cache.Set(failureKey, new Failures(count, now), FailureWindow);

            if (!countTheDay)
                return MaxAttempts - count; // attempts left before lockout
            // The day's budget is spent: IsLockedOut answers true until the oldest of these failures is a day old.
            if (today >= MaxFailuresPerDay)
                return 0;
            return Math.Min(MaxAttempts - count, MaxFailuresPerDay - today); // attempts left before a lock
        }
    }

    // A sign-in: the 15-minute count, the lock and the strikes go; the account's day stays (ILoginLockoutStore.RecordSuccess).
    public void RecordSuccess(string key)
    {
        lock (_gate)
        {
            _cache.Remove(FailureKey(key));
            _cache.Remove(LockKey(key));
            _cache.Remove(StrikeKey(key));
        }
    }

    // A new PIN: everything goes, the day included (ILoginLockoutStore.Forget).
    public void Forget(string key)
    {
        lock (_gate)
        {
            _cache.Remove(FailureKey(key));
            _cache.Remove(LockKey(key));
            _cache.Remove(StrikeKey(key));
            _cache.Remove(DayKey(key));
        }
    }

    // Callers hold the gate.
    private DateTime LockedUntil(string key, DateTime now)
    {
        var shortLock = _cache.TryGetValue(LockKey(key), out DateTime until) ? until : DateTime.MinValue;
        var dayLock = DayLockedUntil(key, now);
        return shortLock > dayLock ? shortLock : dayLock;
    }

    // Callers hold the gate. When the last 24 hours already hold the day's budget of failures, the key is shut until
    // the oldest of them leaves the window.
    private DateTime DayLockedUntil(string key, DateTime now)
    {
        if (!_cache.TryGetValue(DayKey(key), out DayLog? log) || log is null)
            return DateTime.MinValue;
        Prune(log, now);
        return log.Times.Count >= MaxFailuresPerDay ? log.Times.Peek() + DayWindow : DateTime.MinValue;
    }

    // Callers hold the gate. Adds this failure to the key's day and answers how many the day now holds.
    private int AddToDay(string key, DateTime now)
    {
        var log = _cache.TryGetValue(DayKey(key), out DayLog? existing) && existing is not null ? existing : new DayLog();
        Prune(log, now);
        log.Times.Enqueue(now);
        while (log.Times.Count > MaxFailuresPerDay)
            log.Times.Dequeue();
        _cache.Set(DayKey(key), log, DayWindow);
        return log.Times.Count;
    }

    private static void Prune(DayLog log, DateTime now)
    {
        while (log.Times.Count > 0 && log.Times.Peek() + DayWindow <= now)
            log.Times.Dequeue();
    }

    // Defensive only — the caller is responsible for canonicalizing the account identity (see the
    // interface docs). Lowercasing here cannot merge "0501234567" and "+994 50 123 45 67".
    private static string Normalize(string key) => key.Trim().ToLowerInvariant();
    private static string FailureKey(string key) => FailurePrefix + Normalize(key);
    private static string LockKey(string key) => LockPrefix + Normalize(key);
    private static string StrikeKey(string key) => StrikePrefix + Normalize(key);
    private static string DayKey(string key) => DayPrefix + Normalize(key);
}
