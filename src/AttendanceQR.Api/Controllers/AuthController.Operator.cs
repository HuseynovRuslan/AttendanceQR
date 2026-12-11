using AttendanceQR.Api.Contracts;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Api.Controllers;

// Login for the platform operator console (admin.qrlog.az). The operator has no company subdomain, so —
// exactly like app-login — the account is found across every tenant by email/phone and the PIN is
// verified. The ONE extra gate is the super-admin allowlist. Kept as its own endpoint (not app-login +
// a client check) so a normal admin can never even reach the operator shell: the gate is server-side.
// And it is the only door that hands out the console's session (OperatorSession, SEC-005): a token from
// app-login or a company sign-in of the very same account does not open /api/super.
public partial class AuthController
{
    // Separate throttle namespace from app-login/web-login. A real operator login almost never fails, so
    // a run of failures from one source is a spray — cap it before the expensive cross-tenant verify.
    private const int MaxOperatorLoginFailPerIp = 20;
    private static readonly TimeSpan OperatorLoginIpWindow = TimeSpan.FromMinutes(15);

    [HttpPost("operator-login")]
    public async Task<IActionResult> OperatorLogin([FromBody] OperatorLoginRequest request, [FromServices] AppOptions options,
        [FromServices] OperatorUnlockOptions? unlock = null, [FromServices] TimeProvider? clock = null)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var ipKey = $"oplogin-ip:{ip}";
        if (LoginIpBudget.IsSpent(_cache, ipKey, MaxOperatorLoginFailPerIp))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "TooManyAttempts", minutes = (int)OperatorLoginIpWindow.TotalMinutes });

        // Longer than any account's identifier can be: refused before it is stored anywhere, as on the other doors.
        if ((request.Email?.Length ?? 0) > MaxIdentifierLength)
            return Unauthorized(new { error = "InvalidCredentials" });

        var identifier = request.Email?.Trim() ?? string.Empty;
        var lockoutKey = $"oplogin:{LoginIdentity.LockoutKey(Guid.Empty, identifier)}";

        // B1.1: the break-glass code, only while it is switched on and only for a locked account (AuthController.OperatorUnlock).
        // Switched off, or no code typed, nothing below changes.
        if (unlock is { Enabled: true } && !string.IsNullOrWhiteSpace(request.BypassCode)
            && await BypassSignInAsync(request, identifier, lockoutKey, ipKey, ip, options, clock ?? TimeProvider.System) is { } answer)
            return answer;

        if (_lockoutStore.IsLockedOut(lockoutKey))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "TooManyAttempts", minutes = _lockoutStore.MinutesLeft(lockoutKey) });

        // One attempt at a time for this identifier, as on the other doors (SEC-024).
        using var lane = await LoginLanes.EnterAsync(identifier, HttpContext.RequestAborted);
        if (lane is null)
            return LaneBusy();
        if (_lockoutStore.IsLockedOut(lockoutKey))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "TooManyAttempts", minutes = _lockoutStore.MinutesLeft(lockoutKey) });

        var phone = PhoneNumbers.Normalize(identifier);
        var decoy = _decoyHash ??= _passwordHasher.Hash("decoy-password-for-timing-parity");

        // Candidates across every tenant — same email/phone columns the web login matches on.
        var candidates = identifier.Length == 0
            ? new List<Employee>()
            : await _db.Employees.IgnoreQueryFilters()
                .Where(e => e.Email == identifier || (phone != null && e.PhoneNumber == phone))
                .ToListAsync();

        // The operator's account budget is the one their app and company sign-ins spend too (SEC-006): this door used to
        // add a budget of its own on top of theirs, so guessing at an operator had three doors' worth of attempts. A spent
        // account is not tested at all (SplitBySpentBudget).
        var (testable, spent) = SplitBySpentBudget(candidates);
        if (spent.Count > 0 && !testable.Any(Budgeted))
            return TooManyAttempts(spent);

        // This attempt's place under the address's cap, before the PIN check (SEC-024).
        if (!LoginIpBudget.TryReserve(_cache, ipKey, lockoutKey, MaxOperatorLoginFailPerIp, OperatorLoginIpWindow))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "TooManyAttempts", minutes = (int)OperatorLoginIpWindow.TotalMinutes });

        // Verify against each candidate (or a decoy when there are none) so timing never leaks account
        // existence. Success needs EXACTLY ONE active, activated, PIN-matching account.
        Employee? matched = null;
        var matches = 0;
        var wrongFor = new List<Employee>();
        if (testable.Count == 0)
        {
            _passwordHasher.Verify(decoy, request.Password);
        }
        else
        {
            foreach (var c in testable)
            {
                var hash = string.IsNullOrEmpty(c.PasswordHash) ? decoy : c.PasswordHash;
                var pinOk = _passwordHasher.Verify(hash, request.Password);
                var ok = pinOk && c.IsActive && c.ActivatedAtUtc is not null && !string.IsNullOrEmpty(c.PasswordHash);
                if (ok) { matched = c; matches++; }
                if (!pinOk && Budgeted(c)) wrongFor.Add(c);
            }
        }

        // The operator gate. A fully-verified account that is NOT on the allowlist fails IDENTICALLY to a
        // wrong PIN (same body, same failure accounting) — so this endpoint can't be turned into an
        // "is this account an operator?" oracle, and a normal admin who wanders onto admin.qrlog.az with
        // correct credentials simply cannot get in.
        var operatorIds = options.SuperAdminIdList();
        var isOperator = matched is not null && operatorIds.Contains(matched.Id);

        // The failure was counted against the address when its place was taken above.
        if (matched is null || matches != 1 || !isOperator)
            return FailedSignIn(lockoutKey, AccountKeysOf(testable));

        // The other accounts answering to this identifier were tested with a PIN that is not theirs — as in app-login.
        foreach (var other in wrongFor)
            _lockoutStore.RecordAccountFailure(LoginLockout.AccountKey(other.Id));

        _lockoutStore.RecordSuccess(lockoutKey);
        _lockoutStore.RecordSuccess(LoginLockout.AccountKey(matched.Id));
        LoginIpBudget.Refund(_cache, ipKey, lockoutKey, OperatorLoginIpWindow);
        // The console's own session (SEC-005): marked as one, and short-lived. The ordinary token this person gets
        // anywhere else does not open the console.
        return Ok(new { token = _jwtService.GenerateOperatorToken(matched), employeeId = matched.Id });
    }
}
