using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.OperatorUnlock;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AttendanceQR.Api.Controllers;

// The operator console's break-glass sign-in (B1.1, part 2; the plan's §5 with the review's R-03, R-04, R-05, R-08, R-14,
// R-16). A locked-out operator types their PIN and the one-time «keçid kodu» the server command sent to the owner's
// Telegram. Built switched off: OperatorLogin calls this only while OperatorUnlock:Enabled is on and a code was typed.
public partial class AuthController
{
    /// <summary>
    /// The sign-in with a code — or null when the account is not locked, and the ordinary sign-in runs as if no code had
    /// been typed: the code only ever matters to a locked account.
    ///
    /// «Locked» is what the ordinary sign-in would answer 429 for: the console's lock on the typed identifier, or every
    /// account behind it out of budget. The code then lifts exactly two locks, for this one request (R-03): the account
    /// it was issued for, and the console's lock on the identifier typed with it. Never the address's cap, and never
    /// another account behind the same identifier — its PIN is not even looked at.
    ///
    /// Decided outside the identifier's lane (R-16). Somebody keeping the lane busy with a stream of requests for the
    /// operator's number would otherwise keep the owner of the code out as well; this path needs no lane, because no PIN is
    /// checked here without an attempt taken from the code first, in one SQL statement (R-05) — however many requests
    /// arrive together, a code allows three PIN checks.
    ///
    /// Nothing is cleared on success (no RecordSuccess, no refund to the address): the account's lock, its strikes and its
    /// 24 hours of failures stay as they were, for everybody else.
    /// </summary>
    private async Task<IActionResult?> BypassSignInAsync(OperatorLoginRequest request, string identifier, string lockoutKey,
        string ipKey, string ip, AppOptions options, TimeProvider clock)
    {
        var ct = HttpContext.RequestAborted;
        var phone = PhoneNumbers.Normalize(identifier);
        var candidates = identifier.Length == 0
            ? new List<Employee>()
            : await _db.Employees.IgnoreQueryFilters()
                .Where(e => e.Email == identifier || (phone != null && e.PhoneNumber == phone))
                .ToListAsync(ct);
        var (testable, spent) = SplitBySpentBudget(candidates);
        var locked = _lockoutStore.IsLockedOut(lockoutKey) || (spent.Count > 0 && !testable.Any(Budgeted));
        if (!locked)
            return null;

        // Its place under the address's cap, like any attempt — and kept, whatever comes of it: a wrong code costs the
        // address one attempt, and a right one gives nothing back.
        if (!LoginIpBudget.TryReserve(_cache, ipKey, lockoutKey, MaxOperatorLoginFailPerIp, OperatorLoginIpWindow))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "TooManyAttempts", minutes = (int)OperatorLoginIpWindow.TotalMinutes });

        var now = clock.GetUtcNow().UtcDateTime;
        var reserved = UnlockCode.TryNormalize(request.BypassCode, out var normalized)
            ? await OperatorUnlockCodes.ReserveAttemptAsync(_db, candidates.Select(c => c.Id).ToList(), UnlockCode.Hash(normalized), now, ct)
            : null;
        if (reserved is null)
        {
            // Not this account's code, or no longer good — nobody is told which (R-04).
            _logger.LogWarning("Operator sign-in: a break-glass code was refused");
            return BypassCodeInvalid();
        }

        var employee = candidates.Single(c => c.Id == reserved.EmployeeId);

        // The account must still be one the console lets in. A code issued for it does not outlive its place on the
        // allowlist, or its being switched off.
        if (!options.SuperAdminIdList().Contains(employee.Id) || !employee.IsActive || employee.ActivatedAtUtc is null
            || string.IsNullOrEmpty(employee.PasswordHash))
        {
            await OperatorUnlockCodes.RevokeAsync(_db, reserved.CodeId, now,
                UnlockAudit(employee, OperatorUnlockAudit.Failed, ip,
                    $"Keçid kodu {reserved.CodeId:N}: hesab artıq konsola girə bilmir (operator deyil və ya söndürülüb) — kod ləğv edildi."),
                CancellationToken.None);
            _logger.LogWarning("Operator sign-in: a break-glass code for {EmployeeId} named an account the console no longer admits", employee.Id);
            return BypassCodeInvalid();
        }

        if (!_passwordHasher.Verify(employee.PasswordHash, request.Password))
        {
            // A wrong PIN is a failure like any other, on the identifier's console lock and on the account (SEC-006).
            _lockoutStore.RecordFailure(lockoutKey);
            _lockoutStore.RecordAccountFailure(LoginLockout.AccountKey(employee.Id));
            var burnt = reserved.AttemptsLeft <= 0;
            _db.SuperAdminAuditLogs.Add(UnlockAudit(employee, OperatorUnlockAudit.Failed, ip,
                $"Keçid kodu {reserved.CodeId:N}: PIN yanlışdır; qalan cəhd: {reserved.AttemptsLeft}" + (burnt ? " — kod yandı." : ".")));
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogWarning("Operator sign-in: wrong PIN with a break-glass code for {EmployeeId}, {Left} attempt(s) left",
                employee.Id, reserved.AttemptsLeft);
            return Unauthorized(new { error = "InvalidCredentials", remaining = reserved.AttemptsLeft });
        }

        // The right PIN: the code is used up and the row written together — or, when another request used it a moment
        // earlier, this one gets nothing.
        var used = await OperatorUnlockCodes.ConsumeAsync(_db, reserved.CodeId, now,
            UnlockAudit(employee, OperatorUnlockAudit.Used, ip,
                $"Keçid kodu {reserved.CodeId:N} ilə operator konsoluna giriş. Hesabın kilidi və səhv tarixçəsi yerində qalır."),
            CancellationToken.None);
        if (!used)
            return BypassCodeInvalid();

        _logger.LogWarning("Operator sign-in: {EmployeeId} signed in to the console with a break-glass code", employee.Id);
        return Ok(new { token = _jwtService.GenerateOperatorToken(employee), employeeId = employee.Id });
    }

    /// <summary>The ONE answer for a code that opens nothing — unknown, mistyped, expired, used, revoked, burnt, someone
    /// else's — the same body and status every time, so it says nothing about the account or the code (R-04).</summary>
    private UnauthorizedObjectResult BypassCodeInvalid() => Unauthorized(new { error = "BypassCodeInvalid" });

    // A row of the operator audit log by the operator signing in — the actor is the account, the address is the request's.
    private static SuperAdminAuditLog UnlockAudit(Employee actor, string action, string ip, string details) => new()
    {
        ActorEmployeeId = actor.Id,
        ActorName = actor.FullName,
        Action = action,
        Details = details,
        IpAddress = ip,
    };
}
