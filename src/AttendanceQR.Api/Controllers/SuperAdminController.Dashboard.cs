using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

// Cross-tenant READ models for the platform back-office: the at-a-glance dashboard and one tenant's
// detail. Everything here is IgnoreQueryFilters on purpose — this is the one place meant to see across
// companies — and read-only, so nothing is audited.
public partial class SuperAdminController
{
    // GET /api/super/dashboard — the numbers that describe the whole platform at a glance, plus a short
    // "needs attention" list (disabled, head-less, or gone-silent companies).
    [HttpGet("dashboard")]
    public async Task<IActionResult> Dashboard()
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var ct = HttpContext.RequestAborted;
        var tz = TimeZoneInfo.FindSystemTimeZoneById(_appOptions.TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var staleBefore = today.AddDays(-7);

        var tenants = await _db.Tenants.ToListAsync(ct);

        var employeeCounts = await _db.Employees.IgnoreQueryFilters()
            .Where(e => e.IsActive)
            .GroupBy(e => e.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var adminCounts = await _db.Employees.IgnoreQueryFilters()
            .Where(e => e.IsActive && e.Role == EmployeeRole.Admin)
            .GroupBy(e => e.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var lastScan = await _db.AttendanceRecords.IgnoreQueryFilters()
            .GroupBy(r => r.TenantId)
            .Select(g => new { TenantId = g.Key, Last = g.Max(x => x.AttendanceDate) })
            .ToDictionaryAsync(x => x.TenantId, x => x.Last, ct);

        var checkInsToday = await _db.AttendanceRecords.IgnoreQueryFilters()
            .CountAsync(r => r.AttendanceDate == today && r.CheckInAtUtc != null, ct);
        var checkInsThisMonth = await _db.AttendanceRecords.IgnoreQueryFilters()
            .CountAsync(r => r.AttendanceDate >= monthStart && r.CheckInAtUtc != null, ct);

        // A company needs attention when it is disabled, headless (no active admin — nobody can manage
        // it), or has gone silent (active but no scan in a week / ever). This is the operator's to-do.
        var attention = new List<object>();
        foreach (var t in tenants)
        {
            var admins = adminCounts.GetValueOrDefault(t.Id, 0);
            var hasScan = lastScan.TryGetValue(t.Id, out var last);
            string? reason = null;
            if (!t.IsActive) reason = "Deaktiv";
            else if (admins == 0) reason = "Adminsiz";
            else if (!hasScan) reason = "Heç vaxt skan olmayıb";
            else if (last < staleBefore) reason = $"Susqun ({last:yyyy-MM-dd})";
            if (reason is not null)
                attention.Add(new { id = t.Id, slug = t.Slug, displayName = t.DisplayName, reason });
        }

        return Ok(new
        {
            totalTenants = tenants.Count,
            activeTenants = tenants.Count(t => t.IsActive),
            totalEmployees = employeeCounts.Values.Sum(),
            checkInsToday,
            checkInsThisMonth,
            attention,
        });
    }

    // GET /api/super/tenants/{id} — one company in depth: counts, its active admins, and the recent
    // platform actions taken on it (pulled from the audit trail).
    [HttpGet("tenants/{id:guid}")]
    public async Task<IActionResult> TenantDetail(Guid id)
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var ct = HttpContext.RequestAborted;
        var t = await _db.Tenants.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t is null)
            return NotFound(new { error = "TenantNotFound" });

        var tz = TimeZoneInfo.FindSystemTimeZoneById(_appOptions.TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));
        var monthStart = new DateOnly(today.Year, today.Month, 1);

        var employeeCount = await _db.Employees.IgnoreQueryFilters().CountAsync(e => e.TenantId == id && e.IsActive, ct);
        var locationCount = await _db.Locations.IgnoreQueryFilters().CountAsync(l => l.TenantId == id, ct);
        var checkInsThisMonth = await _db.AttendanceRecords.IgnoreQueryFilters()
            .CountAsync(r => r.TenantId == id && r.AttendanceDate >= monthStart && r.CheckInAtUtc != null, ct);
        var lastScan = await _db.AttendanceRecords.IgnoreQueryFilters()
            .Where(r => r.TenantId == id)
            .MaxAsync(r => (DateOnly?)r.AttendanceDate, ct);

        var admins = await _db.Employees.IgnoreQueryFilters()
            .Where(e => e.TenantId == id && e.Role == EmployeeRole.Admin && e.IsActive)
            .OrderBy(e => e.FullName)
            .Select(e => new { id = e.Id, name = e.FullName, phone = e.PhoneNumber })
            .ToListAsync(ct);

        // Corrections somebody made to their OWN day (the single-admin rule): the platform sees them too — a
        // company's only admin fixing their own pay is exactly what nobody inside that company can look over.
        var since = DateTime.UtcNow.AddDays(-90);
        var selfRows = await _db.AttendanceSelfCorrections.IgnoreQueryFilters()
            .Where(c => c.TenantId == id && c.AtUtc >= since && c.DecisionForId == null)
            .OrderByDescending(c => c.AtUtc)
            .Take(20)
            .Select(c => new
            {
                c.EmployeeId, c.AttendanceDate, c.Kind, c.CheckInBeforeUtc, c.CheckOutBeforeUtc,
                c.CheckInAfterUtc, c.CheckOutAfterUtc, c.Reason, c.AtUtc, c.AwaitsApproval,
            })
            .ToListAsync(ct);
        var selfCount = await _db.AttendanceSelfCorrections.IgnoreQueryFilters()
            .CountAsync(c => c.TenantId == id && c.AtUtc >= since && c.DecisionForId == null, ct);
        var selfPeople = selfRows.Select(r => r.EmployeeId).Distinct().ToList();
        var selfNames = await _db.Employees.IgnoreQueryFilters()
            .Where(e => e.TenantId == id && selfPeople.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);

        // The operator audit log and the business fields below are the platform's own (ViewBusiness) — «Qrup rəhbəri»,
        // the customer, does not read them; this detail handed him both, invoice lines with amounts included
        // (isolation review of 04.12.2026, audit P2-14). Blank for him, so the screen keeps its shape.
        var business = await CanAsync(OperatorPermission.ViewBusiness, ct);
        var recentActions = business
            ? await _db.SuperAdminAuditLogs
                .Where(a => a.TargetTenantId == id)
                .OrderByDescending(a => a.CreatedAtUtc)
                .Take(20)
                .Select(a => new { actorName = a.ActorName, action = a.Action, details = a.Details, createdAtUtc = a.CreatedAtUtc })
                .ToListAsync(ct)
            : [];

        // Same rule as the list's hasAdmin: an admin account somebody can actually sign in with.
        var hasAdmin = await _db.Employees.IgnoreQueryFilters()
            .AnyAsync(e => e.TenantId == id && e.IsActive && e.Role == EmployeeRole.Admin
                           && (e.PhoneNumber != null || e.Email != null), ct);
        // Whether the invited person has set their own PIN yet — «dəvət qəbul edilib». Read off the admin who
        // signs in with the contact address, so a company with no contact has no answer rather than a guess.
        var invitee = t.ContactEmail is null
            ? null
            : await _db.Employees.IgnoreQueryFilters()
                .Where(e => e.TenantId == id && e.IsActive && e.Role == EmployeeRole.Admin && e.Email == t.ContactEmail)
                .Select(e => new { e.MustChangePin })
                .FirstOrDefaultAsync(ct);

        return Ok(new
        {
            id = t.Id,
            slug = t.Slug,
            displayName = t.DisplayName,
            name = t.Name,
            color = t.Color,
            logoUrl = t.LogoKey,
            host = $"{t.Slug}.qrlog.az",
            isActive = t.IsActive,
            createdAtUtc = t.CreatedAtUtc,
            employeeCount,
            locationCount,
            checkInsThisMonth,
            lastScanDate = lastScan?.ToString("yyyy-MM-dd"),
            scannedToday = lastScan is DateOnly ls && ls >= today,
            hasAdmin,
            taxId = business ? t.TaxId : null,
            industry = business ? t.Industry : null,
            contactName = business ? t.ContactName : null,
            contactEmail = business ? t.ContactEmail : null,
            contactPhone = business ? t.ContactPhone : null,
            inviteSentAtUtc = business ? t.InviteSentAtUtc : null,
            inviteAccepted = invitee is null || !business ? (bool?)null : !invitee.MustChangePin,
            plan = business ? t.Plan : null,
            maxEmployees = business ? t.MaxEmployees : null,
            maxLocations = business ? t.MaxLocations : null,
            monthlyPriceOverride = business ? t.MonthlyPriceOverride : null,
            trialEndsAtUtc = business ? t.TrialEndsAtUtc : null,
            disabledFeatures = TenantFeatures.ParseDisabled(t.DisabledFeatures),
            // The opt-in features with this company's state — the «Funksiyalar» card's switches.
            optInFeatures = OptInFeaturesOf(t),
            admins,
            recentActions,
            selfCorrections = new
            {
                last90Days = selfCount,
                latest = selfRows.Select(r => new
                {
                    employeeName = selfNames.GetValueOrDefault(r.EmployeeId, "?"),
                    date = r.AttendanceDate,
                    kind = r.Kind,
                    checkInBeforeUtc = r.CheckInBeforeUtc,
                    checkOutBeforeUtc = r.CheckOutBeforeUtc,
                    checkInAfterUtc = r.CheckInAfterUtc,
                    checkOutAfterUtc = r.CheckOutAfterUtc,
                    reason = r.Reason,
                    atUtc = r.AtUtc,
                    awaitsApproval = r.AwaitsApproval,
                }),
            },
        });
    }
}
