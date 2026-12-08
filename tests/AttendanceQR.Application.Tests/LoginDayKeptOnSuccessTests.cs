using AttendanceQR.Api;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Owner's decision, 08.12.2026: a successful sign-in no longer clears the account's 24-hour failure history.
///
/// The day (SEC-006) caps the guesses one account can take at thirty in any 24 hours. It used to be cleared by every
/// successful sign-in, so the real cap was «thirty between two sign-ins»: an operator who opens the console twice a day
/// handed whoever was guessing at their PIN a fresh thirty each time. Now a sign-in clears only the 15-minute count, the
/// lock and the strikes — the person's own typos — and the day is cleared by time, or by a new PIN
/// (<see cref="LoginLockout.Forget"/>), and by nothing else.
///
/// Against a clock the test moves (the store reads <see cref="TimeProvider"/>), not against cache timers.
/// </summary>
public class LoginDayKeptOnSuccessTests
{
    private const string Pin = "5273";      // the seeded accounts' PIN in LoginAccountBudgetTests.World
    private const string Wrong = "0000";
    private static readonly TimeSpan Paced = TimeSpan.FromMinutes(16);   // past every 15-minute window: only the day counts

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 8, 5, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly string Key = LoginLockout.AccountKey(Guid.Parse("00000000-0000-0000-0000-0000000d0800"));

    private static (MemoryCacheLoginLockoutStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock();
        return (new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions()), clock), clock);
    }

    private static int StatusOf(IActionResult r) => r is ObjectResult o ? o.StatusCode ?? 200 : 200;

    private static string TempPinOf(IActionResult r)
    {
        var ok = Assert.IsType<OkObjectResult>(r);
        return (string)ok.Value!.GetType().GetProperty("tempPin")!.GetValue(ok.Value)!;
    }

    // ─── the store ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_success_keeps_the_day()
    {
        var (store, clock) = NewStore();
        for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay - 1; i++)
        {
            store.RecordAccountFailure(Key);
            clock.Advance(Paced);
        }

        store.RecordSuccess(Key);                                   // the owner signs in
        Assert.False(store.IsLockedOut(Key));                       // ...and was let in: 29 is under the day's 30

        // The next failure is the day's thirtieth: shut, as it would have been without the sign-in.
        Assert.Equal(0, store.RecordAccountFailure(Key));
        Assert.True(store.IsLockedOut(Key));
    }

    [Fact]
    public void A_success_still_clears_the_15_minute_count_the_lock_and_the_strikes()
    {
        var (store, _) = NewStore();
        for (var i = 0; i < 7; i++) store.RecordAccountFailure(Key);     // 7 of the window's 8
        store.RecordSuccess(Key);
        for (var i = 0; i < 7; i++) store.RecordAccountFailure(Key);     // 7 more: the window starts afresh
        Assert.False(store.IsLockedOut(Key));

        // A strike is forgotten too: the next lock is the first one, five minutes, not the second one's ten.
        var (fresh, _) = NewStore();
        for (var i = 0; i < 8; i++) fresh.RecordAccountFailure(Key);
        Assert.Equal(5, fresh.MinutesLeft(Key));
        fresh.RecordSuccess(Key);                                         // (as after the lock ran out and the PIN was right)
        for (var i = 0; i < 8; i++) fresh.RecordAccountFailure(Key);
        Assert.Equal(5, fresh.MinutesLeft(Key));
    }

    [Fact]
    public void Only_a_new_PIN_clears_the_day()
    {
        var (store, clock) = NewStore();
        for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay; i++)
        {
            store.RecordAccountFailure(Key);
            clock.Advance(Paced);
        }
        Assert.True(store.IsLockedOut(Key));

        store.RecordSuccess(Key);                                   // a sign-in cannot open a shut day...
        Assert.True(store.IsLockedOut(Key));

        store.Forget(Key);                                          // ...a new PIN does
        Assert.False(store.IsLockedOut(Key));
        Assert.True(store.RecordAccountFailure(Key) > 0);
    }

    [Fact]
    public void The_owner_signing_in_twice_a_day_no_longer_buys_the_guesser_more_than_thirty()
    {
        // A patient guesser, one wrong PIN every 16 minutes, round the clock; the real owner signs in at 08:00 and at
        // 20:00 whenever the door is open. Before: each sign-in emptied the day, and the guesser had about sixty.
        var (store, clock) = NewStore();
        var guesses = 0;
        for (var minute = 0; minute < 24 * 60; minute += 16)
        {
            if (!store.IsLockedOut(Key))
            {
                store.RecordAccountFailure(Key);
                guesses++;
            }
            if ((minute >= 8 * 60 && minute < 8 * 60 + 16) || (minute >= 20 * 60 && minute < 20 * 60 + 16))
            {
                if (!store.IsLockedOut(Key))
                    store.RecordSuccess(Key);
            }
            clock.Advance(Paced);
        }
        Assert.Equal(MemoryCacheLoginLockoutStore.MaxFailuresPerDay, guesses);
    }

    [Fact]
    public void Old_failures_still_age_out_of_the_day()
    {
        // Kept is not kept for ever: a failure is a day old after 24 hours, success or not.
        var (store, clock) = NewStore();
        for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay - 1; i++)
        {
            store.RecordAccountFailure(Key);
            clock.Advance(Paced);
        }
        store.RecordSuccess(Key);
        clock.Advance(TimeSpan.FromHours(24));
        for (var i = 0; i < 7; i++) store.RecordAccountFailure(Key);
        Assert.False(store.IsLockedOut(Key));
    }

    // ─── through the doors ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_operators_own_sign_in_no_longer_hands_the_guesser_a_fresh_day()
    {
        var clock = new ManualClock();
        using var w = new LoginAccountBudgetTests.World(clock);

        // Somebody who knows the operator's number guesses through the app's door, one PIN every 16 minutes.
        for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay - 1; i++)
        {
            Assert.Equal(401, StatusOf(await w.AppLogin(LoginAccountBudgetTests.World.OperatorPhone, Wrong)));
            clock.Advance(Paced);
        }

        // The operator opens the console with the right PIN: still works.
        Assert.Equal(200, StatusOf(await w.OperatorLogin(LoginAccountBudgetTests.World.OperatorPhone, Pin)));

        // The guesser's next wrong PIN is the day's thirtieth, the sign-in in between notwithstanding: the account shuts.
        Assert.Equal(429, StatusOf(await w.AppLogin(LoginAccountBudgetTests.World.OperatorPhone, Wrong)));
        Assert.Equal(429, StatusOf(await w.OperatorLogin(LoginAccountBudgetTests.World.OperatorPhone, Pin)));
        Assert.Equal(MemoryCacheLoginLockoutStore.MaxFailuresPerDay + 1, w.Hasher.Checks);   // 30 wrong + 1 right, no more
    }

    [Fact]
    public async Task A_PIN_reset_still_opens_an_account_the_day_has_shut()
    {
        var clock = new ManualClock();
        using var w = new LoginAccountBudgetTests.World(clock);
        for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay; i++)
        {
            await w.AppLogin(LoginAccountBudgetTests.World.Phone, Wrong);
            clock.Advance(Paced);
        }
        Assert.Equal(429, StatusOf(await w.AppLogin(LoginAccountBudgetTests.World.Phone, Pin)));

        var pin = TempPinOf(await w.Admin().ResetPin(w.PersonId));

        Assert.Equal(200, StatusOf(await w.AppLogin(LoginAccountBudgetTests.World.Phone, pin)));
    }
}
