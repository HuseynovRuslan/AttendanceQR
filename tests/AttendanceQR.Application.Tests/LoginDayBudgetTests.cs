using AttendanceQR.Api;
using AttendanceQR.Infrastructure.Security;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// SEC-006 (audit 06.12.2026): a slow guesser never met the lock. The doubling lock only started at a LOCK, a lock only
/// came with the 8th failure inside 15 minutes — so seven guesses, a pause past the window, seven more, for ever: 672 a day
/// on one key, the whole PIN space in days. Every failure against an ACCOUNT now also lands in a sliding day; the 30th
/// inside 24 hours shuts the account until the oldest of them is a day old. (The doors' sign-ins spend the account's budget
/// on every attempt — LoginAccountBudgetTests runs the same paced script through them.)
///
/// Against a clock the test moves (the store reads <see cref="TimeProvider"/>), not against cache timers.
/// </summary>
public class LoginDayBudgetTests
{
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 7, 5, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static (MemoryCacheLoginLockoutStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock();
        return (new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions()), clock), clock);
    }

    private static readonly string Key = LoginLockout.AccountKey(Guid.Parse("00000000-0000-0000-0000-00000000d006"));

    [Fact]
    public void What_was_typed_carries_no_day_only_an_account_does()
    {
        // A door's key for a typed identifier keeps the 15-minute rule and nothing more: a script spraying numbers that
        // belong to nobody must not leave a day of history behind for each of them. The account behind a real number is
        // where the day is kept, and every door charges it.
        var (store, clock) = NewStore();
        var typed = LoginIdentity.LockoutKey(Guid.Empty, "0501234567");
        for (var window = 0; window < 20; window++)
        {
            for (var i = 0; i < 7; i++) store.RecordFailure(typed);
            clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        }
        Assert.False(store.IsLockedOut(typed));
    }

    [Fact]
    public void Seven_guesses_every_fifteen_minutes_now_lock_within_the_day()
    {
        // The audit's reproduction, turned round. The script waits out every lock it meets, exactly as a patient one
        // would; over a whole day it gets the day's budget and not one guess more.
        var (store, clock) = NewStore();
        var guesses = 0;
        int? shutAtWindow = null;
        for (var window = 0; window < 95; window++)            // 95 windows of 15 minutes: just short of a day
        {
            for (var i = 0; i < 7; i++)
            {
                if (store.IsLockedOut(Key))
                {
                    shutAtWindow ??= window;
                    break;                                       // the door is shut: nothing to guess with
                }
                store.RecordAccountFailure(Key);
                guesses++;
            }
            clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        }

        Assert.Equal(MemoryCacheLoginLockoutStore.MaxFailuresPerDay, guesses);   // 30, not 665
        Assert.Equal(4, shutAtWindow);                                           // shut in the fifth window, about an hour in
        Assert.True(store.IsLockedOut(Key));                                     // and still shut nearly a day later
    }

    [Fact]
    public void The_control_eight_in_a_row_still_lock_for_five_minutes_then_ten()
    {
        var (store, _) = NewStore();
        for (var i = 0; i < 8; i++) store.RecordAccountFailure(Key);
        Assert.True(store.IsLockedOut(Key));
        Assert.Equal(5, store.MinutesLeft(Key));

        for (var i = 0; i < 8; i++) store.RecordAccountFailure(Key);
        Assert.Equal(10, store.MinutesLeft(Key));
    }

    [Fact]
    public void The_day_lock_lasts_until_the_oldest_failure_is_a_day_old_and_says_how_long()
    {
        var (store, clock) = NewStore();
        // One failure every 16 minutes: the 15-minute counter starts afresh each time, so only the day can stop it.
        for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay; i++)
        {
            Assert.False(store.IsLockedOut(Key));
            store.RecordAccountFailure(Key);
            if (i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay - 1)
                clock.Advance(TimeSpan.FromMinutes(16));
        }

        // The 30th came 464 minutes after the first: the door opens 24 hours after the first.
        Assert.True(store.IsLockedOut(Key));
        Assert.Equal(24 * 60 - 464, store.MinutesLeft(Key));

        clock.Advance(TimeSpan.FromMinutes(24 * 60 - 464) - TimeSpan.FromSeconds(1));
        Assert.True(store.IsLockedOut(Key));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(store.IsLockedOut(Key));

        // One more guess fills the day again — 29 of the earlier ones are still inside it — and shuts the door until the
        // second-oldest is a day old: sixteen minutes, about.
        Assert.Equal(0, store.RecordAccountFailure(Key));
        Assert.True(store.IsLockedOut(Key));
        Assert.InRange(store.MinutesLeft(Key), 15, 16);
    }

    [Fact]
    public void Attempts_left_are_the_fewer_of_the_two_budgets()
    {
        var (store, clock) = NewStore();
        for (var i = 0; i < 26; i++)
        {
            store.RecordAccountFailure(Key);
            clock.Advance(TimeSpan.FromMinutes(20));            // never two inside one 15-minute window
        }
        // The 27th: the window has room for 7 more, the day for only 3.
        Assert.Equal(3, store.RecordAccountFailure(Key));
    }

    [Fact]
    public void A_PIN_reset_clears_the_day_too()
    {
        // A new PIN (LoginLockout.Forget) clears the day; a successful sign-in does not — LoginDayKeptOnSuccessTests.
        var (store, clock) = NewStore();
        for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay - 1; i++)
        {
            store.RecordAccountFailure(Key);
            clock.Advance(TimeSpan.FromMinutes(16));            // never two inside one 15-minute window
        }
        store.Forget(Key);

        // Without the clear, 29 + 7 would be over the day's 30.
        for (var i = 0; i < 7; i++) store.RecordAccountFailure(Key);
        Assert.False(store.IsLockedOut(Key));
    }

    [Fact]
    public void Somebody_who_mistypes_now_and_then_never_meets_it()
    {
        // Three typos a day, every day for a month, then the right PIN: no day lock ever.
        var (store, clock) = NewStore();
        for (var day = 0; day < 30; day++)
        {
            for (var i = 0; i < 3; i++)
            {
                Assert.False(store.IsLockedOut(Key));
                store.RecordAccountFailure(Key);
            }
            store.RecordSuccess(Key);
            clock.Advance(TimeSpan.FromHours(24));
        }
    }

    [Fact]
    public void A_week_of_paced_guessing_gets_thirty_a_day_at_most()
    {
        // Run the patient script for seven days: at most 30 guesses in any day, so at most 210 — the 10,000 PINs now take
        // close to a year, against about a week before.
        var (store, clock) = NewStore();
        var guesses = 0;
        for (var minute = 0; minute < 7 * 24 * 60; minute += 15)
        {
            for (var i = 0; i < 7 && !store.IsLockedOut(Key); i++)
            {
                store.RecordAccountFailure(Key);
                guesses++;
            }
            clock.Advance(TimeSpan.FromMinutes(15));
        }
        Assert.InRange(guesses, 7 * MemoryCacheLoginLockoutStore.MaxFailuresPerDay - 30, 7 * MemoryCacheLoginLockoutStore.MaxFailuresPerDay + 30);
    }
}
