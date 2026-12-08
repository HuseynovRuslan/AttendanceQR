using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

// Opt-in company features (TenantFeatures.OptIn): new capabilities only some companies get, switched on by the
// operator one company and one feature at a time. Kept apart from the plan endpoint on purpose — that one replaces
// the whole plan in one go, so an older console that does not know these keys would quietly switch them off.
public partial class SuperAdminController
{
    // A lock space of its own, so this never waits on a scan's per-person lock or the team lock.
    private const int FeatureLockSpace = 0x4645_4154; // "FEAT"

    // PUT /api/super/tenants/{id}/features/{key} — switch one opt-in feature on or off for one company.
    //
    // • ManageTenants only: switching what a customer's people can do is a company-management act.
    // • Idempotent: asking for the state it is already in changes nothing and audits nothing.
    // • Two audit rows in ONE save with the change: the operator console's own, and one in the COMPANY's audit
    //   (CompanyFeatureChanged), so the customer can see what the platform changed in their account — a change
    //   with no row, or a row for a change that rolled back, cannot happen.
    // • Switching off deletes nothing: the feature's screens hide and its endpoints refuse, every row stays, and
    //   the reports that already counted it keep counting it.
    [HttpPut("tenants/{id:guid}/features/{key}")]
    public async Task<IActionResult> SetFeature(Guid id, string key, [FromBody] TenantFeatureRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (!await CanAsync(OperatorPermission.ManageTenants, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });
        if (string.IsNullOrWhiteSpace(key) || !TenantFeatures.IsOptIn(key))
            return BadRequest(new { error = "FeatureUnknown" });
        key = key.Trim().ToLowerInvariant();

        // The stored list is read, changed and written back, so two operators switching two features of the same
        // company at the same instant would each write a list without the other's change. Serialize the writers of
        // ONE company's list on a transaction-scoped advisory lock (relational only; the in-memory test store has
        // no transactions and no concurrency to speak of).
        await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        if (tx is not null)
            await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})",
                [FeatureLockSpace, LockKeyOf(id)], ct);

        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = "TenantNotFound" });

        var current = TenantFeatures.ParseEnabled(tenant.EnabledFeatures);
        var wasOn = current.Contains(key);
        if (wasOn == request.Enabled)
            return Ok(FeatureState(tenant, key, changed: false));

        tenant.EnabledFeatures = TenantFeatures.ToEnabledCsv(
            request.Enabled ? current.Append(key) : current.Where(k => k != key));

        var label = TenantFeatures.LabelOf(key);
        var actorId = User.EmployeeId();
        // The company's own audit. TenantId is set by hand: the row belongs to the TARGET company, not to whichever
        // tenant the operator's own employee row lives in. EmployeeId stays null — the operator is not one of the
        // company's people, and naming one of them would say they did it.
        _db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenant.Id,
            EmployeeId = null,
            EventType = AuditEventType.CompanyFeatureChanged,
            Reason = $"{label}: {(request.Enabled ? "açıldı" : "bağlandı")} · platforma operatoru {actorId}",
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });
        // AuditAsync saves the context, which carries the tenant change and the company's row with it — one save.
        await AuditAsync("TenantFeatureChanged", tenant.Id, tenant.Slug,
            $"{label} ({key}): {(wasOn ? "açıq" : "bağlı")} → {(request.Enabled ? "açıq" : "bağlı")}", ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        // The check-out keeps a company's «off» for 30 s, never an «on» (CompanySwitches): dropped here, after the commit,
        // so a switch turned on is seen by this server's next check-out. Another server's kept «off» runs out within the
        // 30 s; a switch turned off needs nothing dropped anywhere — no server keeps the «on» it would have to forget.
        if (_cache is not null)
            CompanySwitches.Forget(_cache, tenant.Id);

        return Ok(FeatureState(tenant, key, changed: true));
    }

    private static object FeatureState(Tenant tenant, string key, bool changed) => new
    {
        id = tenant.Id,
        key,
        enabled = TenantFeatures.ParseEnabled(tenant.EnabledFeatures).Contains(key),
        enabledFeatures = TenantFeatures.ParseEnabled(tenant.EnabledFeatures),
        changed,
    };

    /// <summary>The opt-in catalogue with this company's state — what the console's «Funksiyalar» card draws.</summary>
    private static object[] OptInFeaturesOf(Tenant tenant)
    {
        var on = TenantFeatures.ParseEnabled(tenant.EnabledFeatures);
        return TenantFeatures.OptIn
            .Select(f => (object)new { key = f.Key, label = f.Label, description = f.Description, enabled = on.Contains(f.Key) })
            .ToArray();
    }

    private static int LockKeyOf(Guid id)
    {
        Span<byte> b = stackalloc byte[16];
        id.TryWriteBytes(b);
        return BitConverter.ToInt32(b[..4]) ^ BitConverter.ToInt32(b[4..8])
             ^ BitConverter.ToInt32(b[8..12]) ^ BitConverter.ToInt32(b[12..]);
    }
}
