using AttendanceQR.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Regression tests from the independent audit of 09.12.2026, through the real app-login endpoint with every request from
/// ONE address (DefaultHttpContext has no RemoteIpAddress, so every attempt shares «applogin-ip:unknown», as a branch
/// behind one NAT router does).
///   • AUD-27: one number on two accounts — signing in to one again and again no longer locks the other, and the other's
///     owner gets in with their own PIN;
///   • a guess at the other account's PIN still costs it: each guess needs a PIN this account has not proven before, and
///     every such proof is charged, so the other account still locks after eight;
///   • the address and account budgets the audit measured stay as they were (60 people behind one address at 08:00; the
///     eighth mistype locks five minutes).
/// </summary>
public class AuditFixLoginTests
{
    private const string Pin = "5273";
    private const string Wrong = "0000";
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-00000000a006");
    private static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-00000000b006");

    private static int Status(IActionResult r) => r is ObjectResult o ? o.StatusCode ?? 200 : 200;
    private static object? Field(IActionResult r, string name) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;
    private static int IpFailures(MemoryCache cache) => cache.TryGetValue("applogin-ip:unknown", out int n) ? n : 0;

    [Fact]
    public async Task A_branch_of_60_behind_one_address_at_0800_with_typos_and_quitters_is_never_refused()
    {
        using var w = new LoginAccountBudgetTests.World();
        var phones = Enumerable.Range(0, 60).Select(i => $"+99450{8000000 + i}").ToList();
        foreach (var p in phones) w.AddPerson(TenantA, p, Pin);

        var refused = 0;
        // 40 mistype twice, then get in; 20 mistype three times and give up (a quitter's failures are never refunded).
        for (var i = 0; i < 60; i++)
        {
            var tries = i < 40 ? new[] { Wrong, Wrong, Pin } : new[] { Wrong, Wrong, Wrong };
            foreach (var pin in tries)
            {
                var r = await w.AppLogin(phones[i], pin);
                if (Status(r) == 429) refused++;
                if (pin == Pin) Assert.Equal(200, Status(r));
            }
        }
        Assert.Equal(0, refused);
        Assert.Equal(60, IpFailures(w.Cache)); // only the quitters' 3 × 20 stay; the 40 who got in gave theirs back
    }

    [Fact]
    public async Task A_person_who_mistypes_seven_times_gets_in_and_the_eighth_mistype_locks_five_minutes()
    {
        using var w = new LoginAccountBudgetTests.World();
        const string phone = "+994507771234";
        w.AddPerson(TenantA, phone, Pin);

        for (var i = 0; i < 7; i++) await w.AppLogin(phone, Wrong);
        Assert.Equal(200, Status(await w.AppLogin(phone, Pin)));

        IActionResult last = null!;
        for (var i = 0; i < 8; i++) last = await w.AppLogin(phone, Wrong);
        Assert.Equal(429, Status(last));
        Assert.Equal(5, Field(last, "minutes"));
    }

    [Fact]
    public async Task Signing_in_to_one_account_again_and_again_does_not_lock_the_other_account_on_the_same_number()
    {
        // The same phone in tenant A (PIN 5273) and tenant B (PIN 1111) — a person on two companies' books.
        using var w = new LoginAccountBudgetTests.World();
        const string phone = "+994507775555";
        w.AddPerson(TenantA, phone, Pin);
        var b = w.AddPerson(TenantB, phone, "1111");

        for (var i = 0; i < 20; i++)
            Assert.Equal(200, Status(await w.AppLogin(phone, Pin)));

        Assert.False(w.Lockout.IsLockedOut(LoginLockout.AccountKey(b)));
        var toB = await w.AppLogin(phone, "1111");
        Assert.Equal(200, Status(toB));
        Assert.Equal(b, Field(toB, "employeeId"));
    }

    [Fact]
    public async Task Proving_a_new_PIN_each_time_still_charges_the_other_account_and_locks_it_after_eight()
    {
        // The guess the charge exists for: an account the guesser controls, answering to the same number, its PIN set to
        // each guess in turn — «signed in» against «refused» would tell whether the guess is the other account's PIN.
        using var w = new LoginAccountBudgetTests.World();
        const string phone = "+994507776666";
        var mine = w.AddPerson(TenantA, phone, "2000");
        var victim = w.AddPerson(TenantB, phone, "9999");
        var key = LoginLockout.AccountKey(victim);

        for (var guess = 2000; guess < 2008; guess++)
        {
            w.SetPin(mine, guess.ToString());
            Assert.Equal(200, Status(await w.AppLogin(phone, guess.ToString())));
        }

        Assert.True(w.Lockout.IsLockedOut(key));
    }

    [Fact]
    public async Task The_same_PIN_set_again_is_a_new_proof_when_its_stored_hash_differs()
    {
        // A real hash is salted afresh each time a PIN is set; the test hasher is not, so a different hash is simulated by
        // a different PIN and the same one set back — the first proof of each charges once, a repeat charges nothing.
        using var w = new LoginAccountBudgetTests.World();
        const string phone = "+994507777777";
        var mine = w.AddPerson(TenantA, phone, "3000");
        var other = w.AddPerson(TenantB, phone, "8888");
        var key = LoginLockout.AccountKey(other);

        for (var i = 0; i < 7; i++)
            Assert.Equal(200, Status(await w.AppLogin(phone, "3000")));   // one charge: the first proof
        w.SetPin(mine, "3001");
        Assert.Equal(200, Status(await w.AppLogin(phone, "3001")));       // a second charge
        Assert.False(w.Lockout.IsLockedOut(key));
        Assert.Equal(200, Status(await w.AppLogin(phone, "8888")));       // the other account's owner gets in
    }
}
