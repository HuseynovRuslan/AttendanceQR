using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Security;

namespace AttendanceQR.Api;

/// <summary>
/// The account's own attempt budget, and the one way every PIN reset clears an account's locks (audit 06.12.2026,
/// SEC-006).
///
/// A failed sign-in used to be counted only against what was TYPED, separately on each door: the company subdomain
/// (<see cref="LoginIdentity.LockoutKey"/> with the tenant), the app (<c>applogin:</c>) and the operator console
/// (<c>oplogin:</c>) — and the phone number and the e-mail of one account were different keys again. An operator who has
/// both answered on six independent budgets. Those keys stay, but every failure against an account is now ALSO counted
/// against <see cref="AccountKey"/>, which every door and every identifier of that account spends; whichever runs out
/// first locks the account.
/// </summary>
public static class LoginLockout
{
    /// <summary>One budget for the account, whichever door and whichever of its identifiers was used.</summary>
    public static string AccountKey(Guid employeeId) => $"acct:{employeeId:N}";

    /// <summary>
    /// Every lock that can stand between <paramref name="employee"/> and a sign-in, cleared: the account's own budget — its
    /// day included — and each door's budget for its e-mail and phone. Called by every path that hands out a new PIN — an
    /// admin's reset, a manager's, an operator's, the reset queue, the self-service reset — because a lock that outlives
    /// the reset turns «here is your new PIN» into «too many attempts». The only way, besides time, that an account's day
    /// is cleared: a successful sign-in keeps it (<see cref="ILoginLockoutStore.RecordSuccess"/>).
    /// </summary>
    public static void Forget(ILoginLockoutStore store, Employee employee)
    {
        store.Forget(AccountKey(employee.Id));
        foreach (var identifier in new[] { employee.Email, employee.PhoneNumber })
        {
            if (string.IsNullOrWhiteSpace(identifier))
                continue;
            store.Forget(LoginIdentity.LockoutKey(employee.TenantId, identifier));
            store.Forget($"applogin:{LoginIdentity.LockoutKey(Guid.Empty, identifier)}");
            store.Forget($"oplogin:{LoginIdentity.LockoutKey(Guid.Empty, identifier)}");
        }
    }
}
