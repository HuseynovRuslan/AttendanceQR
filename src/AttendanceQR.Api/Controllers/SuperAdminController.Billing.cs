using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.DailyReport;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AttendanceQR.Api.Controllers;

// Billing lives in the operator console, across tenants. Each company's monthly bill = its negotiated
// flat price if set, else the package formula (Pricing): the flat per-employee rate of the package the
// operator chose (Tenant.Plan — picked right here, or in «Plan və limitlər»), or of the head-count's
// package when none was chosen, + the package's per-location fee. Payment is tracked per (tenant, month) in
// TenantInvoice: a period with no row is unpaid and priced live; marking it writes a snapshot so a
// later head-count change never rewrites a settled bill.
public partial class SuperAdminController
{
    /// <summary>One company's bill for one month, as «Ödənişlər» shows it and as its workbook prints it.</summary>
    /// <param name="AutoPackage">What prices the company when no package is chosen, so «Avtomatik» can say which it is.</param>
    /// <param name="RatePerEmployee">With the two below: the live breakdown the package gives (what an untouched
    /// period is priced at).</param>
    /// <param name="LiveAmount">What a month not yet marked costs today. Differs from <paramref name="Amount"/> on a
    /// settled month after the package changed — the screen says the new price starts from the next month.</param>
    /// <param name="Exempt">The company does not pay yet and did not pay this month: shown, but in none of the totals —
    /// not in what is expected, not in what is owed, not among the companies counted. A month it DID pay is revenue
    /// and stays counted.</param>
    private sealed record BillingLine(
        Guid TenantId, string Slug, string DisplayName, string? Plan, string AutoPackage, decimal RatePerEmployee,
        int LocationCount, decimal LocationFee, decimal LiveAmount, bool IsActive, int EmployeeCount, decimal Amount,
        decimal? PriceOverride, bool IsPaid, DateTime? PaidAtUtc, string? Note, bool Settled, bool Exempt);

    /// <summary>The period asked for, or this month when it was left out or makes no sense.</summary>
    private static (int Year, int Month) BillingPeriod(int? year, int? month)
    {
        var now = DateTime.UtcNow;
        return (year is >= 2000 and <= 9999 ? year.Value : now.Year, month is >= 1 and <= 12 ? month.Value : now.Month);
    }

    // GET /api/super/billing?year=&month= — every active company's bill for a month + the totals.
    [HttpGet("billing")]
    public async Task<IActionResult> Billing([FromQuery] int? year, [FromQuery] int? month)
    {
        if (!await CanAsync(OperatorPermission.ViewBusiness, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var (y, m) = BillingPeriod(year, month);
        var rows = await BillingLinesAsync(y, m, HttpContext.RequestAborted);

        var billed = rows.Sum(r => r.Amount);
        var collected = rows.Where(r => r.IsPaid).Sum(r => r.Amount);

        return Ok(new
        {
            year = y,
            month = m,
            totals = new
            {
                billed,
                collected,
                outstanding = billed - collected,
                paidCount = rows.Count(r => r.IsPaid),
                // The companies that owe this month at all; the ones that do not pay yet are counted apart.
                totalCount = rows.Count(r => !r.Exempt),
                exemptCount = rows.Count(r => r.Exempt),
            },
            // The packages the picker offers — from Pricing itself, so the screen cannot offer a price the bill
            // would not charge.
            packages = Pricing.Packages.Select(p => new
            {
                name = p.Name,
                ratePerEmployee = p.RatePerEmployee,
                locationFee = p.ChargesLocations ? Pricing.LocationMonthlyFee : 0m,
                nonPaying = p.Name == Pricing.NonPayingPackage,
            }),
            rows,
        });
    }

    // GET /api/super/billing/export?year=&month=&ids=a,b — the same month as .xlsx, the largest bill first. No ids =
    // every company; ids = the ones the screen is narrowed to (search, «Gözləyir» / «Ödənilib»).
    [HttpGet("billing/export")]
    public async Task<IActionResult> ExportBilling(
        [FromQuery] int? year, [FromQuery] int? month, [FromQuery] string? ids = null)
    {
        if (!await CanAsync(OperatorPermission.ViewBusiness, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var (y, m) = BillingPeriod(year, month);
        var (rows, isSelection, today) = await BillingReportRowsAsync(y, m, ids, HttpContext.RequestAborted);

        return File(
            BillingSheet.Build(y, m, rows, isSelection, today),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"odenisler_{y}-{m:D2}.xlsx");
    }

    // GET /api/super/billing/report?year=&month=&ids=a,b — the same rows as an A4 page (PDF) to hand to management.
    [HttpGet("billing/report")]
    public async Task<IActionResult> BillingReport(
        [FromServices] IPdfRenderer pdf, [FromQuery] int? year, [FromQuery] int? month, [FromQuery] string? ids = null)
    {
        if (!await CanAsync(OperatorPermission.ViewBusiness, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var (y, m) = BillingPeriod(year, month);
        var (rows, isSelection, today) = await BillingReportRowsAsync(y, m, ids, HttpContext.RequestAborted);

        return File(
            await pdf.RenderAsync(BillingReportHtml.Render(y, m, rows, isSelection, today), HttpContext.RequestAborted),
            "application/pdf",
            $"QRLog-odenisler-{y}-{m:D2}.pdf");
    }

    /// <summary>The month's rows as both files print them, the largest bill first: every company, or the ones the
    /// screen is narrowed to.</summary>
    private async Task<(List<BillingSheet.Row> Rows, bool IsSelection, DateOnly Today)> BillingReportRowsAsync(
        int y, int m, string? ids, CancellationToken ct)
    {
        var wanted = (ids ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => Guid.TryParse(x, out var g) ? g : (Guid?)null)
            .OfType<Guid>()
            .ToHashSet();

        var lines = await BillingLinesAsync(y, m, ct);
        if (wanted.Count > 0)
            lines = lines.Where(l => wanted.Contains(l.TenantId)).ToList();

        var tz = TimeZoneInfo.FindSystemTimeZoneById(_appOptions.TimeZone);
        DateOnly LocalDay(DateTime utc) =>
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz));

        var rows = lines
            .OrderByDescending(l => l.Amount).ThenBy(l => l.DisplayName)
            .Select(l => new BillingSheet.Row(
                l.DisplayName, l.IsActive,
                l.PriceOverride is not null ? "Fərdi qiymət" : l.Plan ?? $"Avtomatik ({l.AutoPackage})",
                l.EmployeeCount, BillingBasis(l), l.Amount, l.IsPaid,
                l.PaidAtUtc is { } paid ? LocalDay(paid) : null, l.Note, l.Exempt))
            .ToList();
        return (rows, wanted.Count > 0, LocalDay(DateTime.UtcNow));
    }

    /// <summary>Why this amount, in the words of the screen: the sum only for a month still priced live on a package.</summary>
    private static string BillingBasis(BillingLine l)
    {
        if (l.Exempt) return "cəmə daxil deyil";
        if (l.Settled) return "qeyd olunmuş məbləğ";
        if (l.PriceOverride is not null) return "fərdi qiymət";
        if (l.EmployeeCount == 0) return string.Empty;
        var people = FormattableString.Invariant($"{l.EmployeeCount} × {l.RatePerEmployee:0.##} ₼");
        return l.LocationFee > 0 && l.LocationCount > 0
            ? FormattableString.Invariant($"{people} + {l.LocationCount} filial × {l.LocationFee:0.##} ₼")
            : people;
    }

    /// <summary>Every active company's bill for the month, plus any since switched off that has an invoice for it.
    /// The one place a month is priced for reading: the screen and its workbook cannot disagree.</summary>
    private async Task<List<BillingLine>> BillingLinesAsync(int y, int m, CancellationToken ct)
    {
        var tenants = await _db.Tenants.Where(t => t.IsActive).ToListAsync(ct);

        var empCounts = await _db.Employees.IgnoreQueryFilters()
            .Where(e => e.IsActive)
            .GroupBy(e => e.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        // The published model adds 5 AZN per active location, so the live price needs the count.
        var locCounts = await _db.Locations.IgnoreQueryFilters()
            .Where(l => l.IsActive)
            .GroupBy(l => l.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var invoices = await _db.TenantInvoices
            .Where(i => i.PeriodYear == y && i.PeriodMonth == m)
            .ToDictionaryAsync(i => i.TenantId, ct);

        // A tenant disabled AFTER settling a bill still counts toward that month's totals — its snapshot
        // is the record of paid revenue. Pull in any tenant that has an invoice for the period but has
        // since dropped off the active list, so churn never erases historical collected/billed.
        var activeIds = tenants.Select(t => t.Id).ToHashSet();
        var churnedWithInvoice = invoices.Keys.Where(k => !activeIds.Contains(k)).ToList();
        if (churnedWithInvoice.Count > 0)
            tenants.AddRange(await _db.Tenants.Where(t => churnedWithInvoice.Contains(t.Id)).ToListAsync(ct));

        return tenants
            .OrderBy(t => t.DisplayName)
            .Select(t =>
            {
                var liveEmp = empCounts.GetValueOrDefault(t.Id, 0);
                var liveLoc = locCounts.GetValueOrDefault(t.Id, 0);
                var liveAmount = t.MonthlyPriceOverride ?? Pricing.MonthlyAmount(t.Plan, liveEmp, liveLoc);
                invoices.TryGetValue(t.Id, out var inv);
                var exempt = Pricing.IsNonPaying(t.Plan, t.MonthlyPriceOverride) && inv is not { IsPaid: true };
                return new BillingLine(
                    t.Id, t.Slug, t.DisplayName, t.Plan,
                    AutoPackage: Pricing.PackageByHeadcount(liveEmp),
                    RatePerEmployee: Pricing.RatePerEmployee(t.Plan, liveEmp),
                    LocationCount: liveLoc,
                    LocationFee: Pricing.LocationFee(t.Plan),
                    LiveAmount: liveAmount,
                    IsActive: t.IsActive,
                    // A settled period reads back its snapshot; an untouched period is priced live. An unpaid snapshot
                    // of a company that does not pay yet is not owed — the row keeps it for when the company starts.
                    EmployeeCount: inv?.EmployeeCount ?? liveEmp,
                    Amount: exempt ? 0m : inv?.Amount ?? liveAmount,
                    PriceOverride: t.MonthlyPriceOverride,
                    IsPaid: inv?.IsPaid ?? false,
                    PaidAtUtc: inv?.PaidAtUtc,
                    Note: inv?.Note,
                    Settled: inv != null,
                    Exempt: exempt);
            }).ToList();
    }

    // POST /api/super/tenants/{id}/billing — mark a company's bill for a period paid/unpaid. Upserts the
    // invoice (unique per tenant+period) and snapshots the amount + head-count. Amount defaults to the
    // negotiated/ formula price but can be overridden for this one bill.
    [HttpPost("tenants/{id:guid}/billing")]
    public async Task<IActionResult> MarkBilling(Guid id, [FromBody] BillingMarkRequest request)
    {
        if (!await CanAsync(OperatorPermission.Billing, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var ct = HttpContext.RequestAborted;
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = "TenantNotFound" });

        // Writing money — require an explicit, in-range period rather than silently defaulting to "now",
        // so a mistaken/omitted period can never settle the wrong month's bill.
        if (request.Year is not (>= 2000 and <= 9999) || request.Month is not (>= 1 and <= 12))
            return BadRequest(new { error = "PeriodInvalid" });
        var y = request.Year.Value;
        var m = request.Month.Value;

        // numeric(10,2) holds at most 99 999 999.99. A pasted VÖEN or a few extra zeros is a typo, never a bill; say so
        // with the limit rather than let Postgres refuse it as an empty 500.
        if (request.Amount is decimal typed and >= 0m
            && FieldLimits.Check<TenantInvoice>(_db, nameof(TenantInvoice.Amount), typed) is { } tooLarge)
            return BadRequest(FieldLimitErrors.Body(tooLarge));

        var now = DateTime.UtcNow;
        var emp = await _db.Employees.IgnoreQueryFilters().CountAsync(e => e.TenantId == id && e.IsActive, ct);
        var loc = await _db.Locations.IgnoreQueryFilters().CountAsync(l => l.TenantId == id && l.IsActive, ct);
        // Rounded as the column will store it, so the answer below echoes the saved amount, not the one sent.
        var amount = request.Amount is decimal a and >= 0m
            ? FieldLimits.RoundToColumn<TenantInvoice>(_db, nameof(TenantInvoice.Amount), a)
            : tenant.MonthlyPriceOverride ?? Pricing.MonthlyAmount(tenant.Plan, emp, loc);
        var actor = User.EmployeeId();
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();

        void Apply(TenantInvoice iv)
        {
            iv.EmployeeCount = emp;
            iv.Amount = amount;
            iv.IsPaid = request.IsPaid;
            iv.PaidAtUtc = request.IsPaid ? now : null;
            iv.MarkedByEmployeeId = actor;
            iv.Note = note;
            iv.UpdatedAtUtc = now;
        }

        var inv = await _db.TenantInvoices
            .FirstOrDefaultAsync(i => i.TenantId == id && i.PeriodYear == y && i.PeriodMonth == m, ct);
        if (inv is null)
        {
            inv = new TenantInvoice { TenantId = id, PeriodYear = y, PeriodMonth = m, CreatedAtUtc = now };
            Apply(inv);
            _db.TenantInvoices.Add(inv);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Lost the race for this (tenant, period): the unique index rejected the insert because a
                // concurrent mark already created the row. Re-read it and re-apply idempotently — same
                // convention the scan/vote paths use for their unique-index races. Both markers compute the
                // identical amount, so whoever wins, the settled value is correct.
                //
                // ONLY a unique violation. This caught every DbUpdateException once, so any other refusal (a value
                // that does not fit its column, say) was taken for a lost race: the re-read below found no row,
                // threw «Sequence contains no elements», and the log pointed at a race that never happened.
                _db.ChangeTracker.Clear();
                inv = await _db.TenantInvoices
                    .FirstAsync(i => i.TenantId == id && i.PeriodYear == y && i.PeriodMonth == m, ct);
                Apply(inv);
                await _db.SaveChangesAsync(ct);
            }
        }
        else
        {
            Apply(inv);
            await _db.SaveChangesAsync(ct);
        }

        await AuditAsync(request.IsPaid ? "InvoicePaid" : "InvoiceUnpaid", tenant.Id, tenant.Slug,
            $"{y}-{m:D2}: {amount:0.##} AZN", ct);

        return Ok(new { tenantId = id, year = y, month = m, amount = inv.Amount, isPaid = inv.IsPaid, paidAtUtc = inv.PaidAtUtc });
    }

    // PUT /api/super/tenants/{id}/billing/package — how a company is priced, picked on «Ödənişlər»: a package
    // (Pricing.Packages, computed from the head-count), «Avtomatik» (blank — the head-count's package), or a fixed
    // monthly price typed by hand («Fərdi qiymət»). Choosing a package or «Avtomatik» removes a fixed price — the
    // owner's rule: the fixed price is the one typed, every other choice is calculated. The limits, features and demo
    // set in «Plan və limitlər» stay as they are. A settled period keeps its snapshot; every period not yet marked
    // is priced the new way from now on.
    [HttpPut("tenants/{id:guid}/billing/package")]
    public async Task<IActionResult> SetBillingPackage(Guid id, [FromBody] BillingPackageRequest request)
    {
        if (!await CanAsync(OperatorPermission.Billing, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var ct = HttpContext.RequestAborted;
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = "TenantNotFound" });

        static string Describe(Tenant t) =>
            t.MonthlyPriceOverride is decimal p ? $"fərdi {p:0.##}₼" : t.Plan ?? "avtomatik";
        var before = Describe(tenant);

        if (request.FixedPrice is decimal fixedPrice)
        {
            // Refused before the (tracked) tenant is touched, so nothing is half-applied.
            if (fixedPrice < 0m)
                return BadRequest(new { error = "PriceInvalid" });
            if (FieldLimits.Check<Tenant>(_db, nameof(Tenant.MonthlyPriceOverride), fixedPrice) is { } tooLarge)
                return BadRequest(FieldLimitErrors.Body(tooLarge));
            tenant.MonthlyPriceOverride = FieldLimits.RoundToColumn<Tenant>(_db, nameof(Tenant.MonthlyPriceOverride), fixedPrice);
            // A price was typed, so the company pays now: «Ödənişsiz» left underneath would tell the customer otherwise.
            if (Pricing.FindPackage(tenant.Plan)?.Name == Pricing.NonPayingPackage)
                tenant.Plan = null;
        }
        else
        {
            string? plan = null;
            if (!string.IsNullOrWhiteSpace(request.Plan))
            {
                if (Pricing.FindPackage(request.Plan) is not { } package)
                    return BadRequest(new { error = "PlanInvalid" });
                plan = package.Name;
            }
            tenant.Plan = plan;
            tenant.MonthlyPriceOverride = null;
        }

        await _db.SaveChangesAsync(ct);

        await AuditAsync("TenantPlanChanged", tenant.Id, tenant.Slug,
            $"qiymət: {before} → {Describe(tenant)} (Ödənişlər)", ct);

        return Ok(new { tenantId = id, plan = tenant.Plan, monthlyPriceOverride = tenant.MonthlyPriceOverride });
    }
}
