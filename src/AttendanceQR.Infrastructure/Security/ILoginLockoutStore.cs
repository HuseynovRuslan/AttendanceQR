namespace AttendanceQR.Infrastructure.Security;

/// <summary>
/// Brute-force guard for login. A 4-digit PIN has only 10,000 combinations, so without this,
/// an unthrottled attacker could exhaust the whole space in seconds.
///
/// The <c>key</c> is an opaque bucket id — this store does not know what an account is, so it cannot
/// tell that two spellings of one phone number are the same person. The CALLER must pass a canonical,
/// tenant-scoped key (see <c>LoginIdentity.LockoutKey</c>); passing raw user input instead hands the
/// attacker a fresh budget per spelling and defeats the guard entirely.
/// </summary>
public interface ILoginLockoutStore
{
    /// <summary>How long a lockout lasts, in minutes — surfaced to the user so "wait" has a number.</summary>
    int LockoutMinutes { get; }

    /// <summary>The minutes left of this key's current lock — what «wait» should say now that a repeated lock lasts
    /// longer (MemoryCacheLoginLockoutStore). A store that does not escalate answers its one length.</summary>
    int MinutesLeft(string key) => LockoutMinutes;

    /// <summary>True if this key is currently locked out from too many recent failures.</summary>
    bool IsLockedOut(string key);

    /// <summary>Record a failed attempt; locks the key once the threshold is reached. Returns how many
    /// attempts remain before lockout (0 = this attempt just triggered the lock).</summary>
    int RecordFailure(string key);

    /// <summary>
    /// <see cref="RecordFailure"/> for a key that stands for an ACCOUNT (audit 06.12.2026, SEC-006): the failure also
    /// counts toward the account's day — a ceiling on failures in any 24 hours however they are paced, which the
    /// 15-minute window alone never was. Only accounts carry a day: what somebody TYPED may be any string at all, and
    /// keeping a day of history for every number a script sprays would cost memory for nothing — an unknown number has
    /// no account to protect.
    ///
    /// The default (test doubles) counts it as an ordinary failure.
    /// </summary>
    int RecordAccountFailure(string key) => RecordFailure(key);

    /// <summary>
    /// A successful sign-in (or the current PIN proven on a PIN change): clears the key's 15-minute failures, its lock and
    /// its strikes — the person typed their PIN, so their own typos stop counting toward a short lock.
    ///
    /// It does NOT clear an account's day (<see cref="RecordAccountFailure"/>). Failures made against the account in the
    /// last 24 hours — by anybody — keep counting until they are a day old, so the guesses one account can take stay at
    /// the day's budget however often its owner signs in. Clearing the day on success used to hand whoever was guessing a
    /// fresh budget with every sign-in of the real owner: «thirty a day» was «thirty between two sign-ins» (owner's
    /// decision 08.12.2026). Only time, or a PIN reset (<see cref="Forget"/>), clears the day.
    /// </summary>
    void RecordSuccess(string key);

    /// <summary>
    /// Clear EVERYTHING recorded against the key — failures, lock, strikes and the account's day. For the paths that hand
    /// out a new PIN (<c>LoginLockout.Forget</c>): a lock that outlived the reset would answer «too many attempts» to the
    /// new PIN, and guesses at the old PIN say nothing about the new one. Never for a sign-in: see <see cref="RecordSuccess"/>.
    ///
    /// The default (test doubles) is <see cref="RecordSuccess"/>.
    /// </summary>
    void Forget(string key) => RecordSuccess(key);
}
