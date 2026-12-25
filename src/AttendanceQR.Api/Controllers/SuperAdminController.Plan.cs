using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

// Commercial plan, soft limits and per-tenant feature flags. Setting them is a super-admin action, so
// it is audited; reading the feature catalogue is not.
public partial class SuperAdminController
{
    // GET /api/super/features — the togglable feature catalogue (key + Azerbaijani label) so the panel
    // renders the right switches without hard-coding a list that could drift from the backend.
    [HttpGet("features")]
    public IActionResult Features()
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });
        return Ok(TenantFeatures.All.Select(f => new { key = f.Key, label = f.Label }));
    }

    // PUT /api/super/tenants/{id}/plan — set a company's plan, soft limits and disabled features in one
    // call. A null/blank plan clears it; a null or non-positive limit means unlimited; DisabledFeatures
    // is the opt-out list (unknown keys are dropped).
    [HttpPut("tenants/{id:guid}/plan")]
    public async Task<IActionResult> SetPlan(Guid id, [FromBody] TenantPlanRequest request)
    {
        if (!await CanAsync(OperatorPermission.ManageTenants, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var ct = HttpContext.RequestAborted;
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = "TenantNotFound" });

        // The plan is the billing package (Pricing.Packages) — it prices the company — so only a known one is
        // stored, and under its own spelling, whatever case it was sent in.
        string? plan = null;
        if (!string.IsNullOrWhiteSpace(request.Plan))
        {
            if (Pricing.FindPackage(request.Plan) is not { } package)
                return BadRequest(new { error = "PlanInvalid" });
            plan = package.Name;
        }
        // numeric(10,2), as the invoice amount: a price with nine digits before the point is a typo. Refused before
        // anything on the (tracked) tenant is touched, so nothing of the plan change is half-applied.
        if (request.MonthlyPriceOverride is decimal typed and >= 0m
            && FieldLimits.Check<Tenant>(_db, nameof(Tenant.MonthlyPriceOverride), typed) is { } tooLarge)
            return BadRequest(FieldLimitErrors.Body(tooLarge));

        tenant.Plan = plan;
        tenant.MaxEmployees = request.MaxEmployees is int me and > 0 ? me : null;
        tenant.MaxLocations = request.MaxLocations is int ml and > 0 ? ml : null;
        // >= 0 sets it (0 = a comped/free tenant); null or negative clears → billing uses the formula.
        // «Ödənişsiz» has no price to negotiate: one left behind would beat the package and bill the company.
        tenant.MonthlyPriceOverride = plan != Pricing.NonPayingPackage && request.MonthlyPriceOverride is decimal p and >= 0m
            ? FieldLimits.RoundToColumn<Tenant>(_db, nameof(Tenant.MonthlyPriceOverride), p)
            : null;
        tenant.DisabledFeatures = TenantFeatures.ToCsv(request.DisabledFeatures ?? Array.Empty<string>());
        // Extending or ending a demo is the same field, so "give them two more weeks" and "they are
        // paying now" are one control rather than two. A date in the past reads as an ended demo.
        tenant.TrialEndsAtUtc = request.TrialEndsAtUtc is DateTime t
            ? DateTime.SpecifyKind(t.Date, DateTimeKind.Utc)
            : null;
        await _db.SaveChangesAsync(ct);

        await AuditAsync("TenantPlanChanged", tenant.Id, tenant.Slug,
            $"plan={plan ?? "—"}, maxİşçi={tenant.MaxEmployees?.ToString() ?? "∞"}, " +
            $"maxFilial={tenant.MaxLocations?.ToString() ?? "∞"}, " +
            $"qiymət={(tenant.MonthlyPriceOverride is decimal pr ? $"{pr:0.##}₼" : "formul")}, " +
            $"demo={(tenant.TrialEndsAtUtc is DateTime td ? td.ToString("yyyy-MM-dd") : "—")}, " +
            $"bağlı=[{tenant.DisabledFeatures ?? ""}]", ct);

        return Ok(new
        {
            id = tenant.Id,
            plan = tenant.Plan,
            maxEmployees = tenant.MaxEmployees,
            maxLocations = tenant.MaxLocations,
            monthlyPriceOverride = tenant.MonthlyPriceOverride,
            trialEndsAtUtc = tenant.TrialEndsAtUtc,
            disabledFeatures = TenantFeatures.ParseDisabled(tenant.DisabledFeatures),
        });
    }
}
