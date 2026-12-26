using System.Security.Claims;
using System.Text.Json;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The package picker on «Ödənişlər»: the operator puts a company on one of qrlog.az's packages, on the
/// special offer (0.99 ₼ per employee, no location fee), or on a fixed price typed by hand, and the bill follows
/// it. What must hold: the bill shown is the bill that gets snapshotted when it is marked paid, a settled month is
/// never re-priced, choosing a package means the price is calculated (a fixed price goes), and only a known
/// package can be stored — the plan prices a company now, so a typo would be a wrong invoice.
/// </summary>
public class BillingPackageTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000c7");

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class Jwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid by, bool readOnly = false) => "imp";
    }

    /// <summary>One active company with <paramref name="employees"/> active people and <paramref name="locations"/>
    /// active branches.</summary>
    private static AppDbContext NewDb(int employees = 20, int locations = 3, decimal? priceOverride = null)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"billing-package-{Guid.NewGuid()}").Options,
            tenant);
        db.Tenants.Add(new Tenant
        {
            Id = TenantId, Name = "T", Slug = "t", DisplayName = "Şirkət T", IsActive = true,
            MonthlyPriceOverride = priceOverride,
        });
        for (var i = 0; i < employees; i++)
            db.Employees.Add(new Employee
            {
                Id = Guid.NewGuid(), TenantId = TenantId, FullName = $"İşçi {i}",
                Role = EmployeeRole.Employee, IsActive = true, PasswordHash = "h", LocationId = Guid.NewGuid(),
            });
        for (var i = 0; i < locations; i++)
            db.Locations.Add(new Location { Id = Guid.NewGuid(), TenantId = TenantId, Name = $"Filial {i}", IsActive = true });
        db.SaveChanges();
        return db;
    }

    /// <summary>The operator console as an allowlisted operator.</summary>
    private static SuperAdminController Operator(AppDbContext db)
    {
        var operatorId = Guid.NewGuid();
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return new SuperAdminController(db, tenant, new Hasher(), new Jwt(),
            // The owner named Full in configuration (SEC-032: nobody is Full by default).
            new AppOptions { SuperAdminEmployeeIds = operatorId.ToString(), FullOperatorEmployeeIds = operatorId.ToString() })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("sub", operatorId.ToString()),
                        new Claim("role", nameof(EmployeeRole.Admin)),
                        new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue), // operator-login's session
                    ], "test")),
                },
            },
        };
    }

    private static JsonElement Body(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>The company's row on «Ödənişlər» for November 2026.</summary>
    private static async Task<JsonElement> Row(AppDbContext db)
    {
        var body = Body(await Operator(db).Billing(2026, 11));
        return body.GetProperty("rows").EnumerateArray().Single();
    }

    private static string? StoredPlan(AppDbContext db) => db.Tenants.AsNoTracking().Single().Plan;

    [Fact]
    public async Task The_special_package_bills_0_99_per_employee_and_no_location_fee()
    {
        using var db = NewDb(employees: 20, locations: 3);

        var result = await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Xüsusi"));

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("Xüsusi", StoredPlan(db));
        var row = await Row(db);
        Assert.Equal(19.80m, row.GetProperty("amount").GetDecimal());   // 20 × 0.99, the 3 branches cost nothing
        Assert.Equal(0.99m, row.GetProperty("ratePerEmployee").GetDecimal());
        Assert.Equal(0m, row.GetProperty("locationFee").GetDecimal());
        Assert.Equal("Xüsusi", row.GetProperty("plan").GetString());
    }

    [Fact]
    public async Task The_screen_is_offered_exactly_the_packages_the_bill_prices_with()
    {
        using var db = NewDb();
        var body = Body(await Operator(db).Billing(2026, 11));

        var offered = body.GetProperty("packages").EnumerateArray()
            .Select(p => (p.GetProperty("name").GetString(), p.GetProperty("ratePerEmployee").GetDecimal(),
                p.GetProperty("locationFee").GetDecimal()))
            .ToList();

        Assert.Equal(
            Pricing.Packages.Select(p => ((string?)p.Name, p.RatePerEmployee, p.ChargesLocations ? 5m : 0m)),
            offered);
        Assert.Contains(("Xüsusi", 0.99m, 0m), offered);
    }

    [Fact]
    public async Task A_chosen_package_s_rate_applies_instead_of_the_head_count_s()
    {
        using var db = NewDb(employees: 20, locations: 3);
        Assert.Equal(20 * 3.5m + 3 * 5m, (await Row(db)).GetProperty("amount").GetDecimal());   // head-count: Biznes

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Start"));

        Assert.Equal(20 * 4.0m + 3 * 5m, (await Row(db)).GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task A_package_is_stored_under_its_own_spelling_whatever_case_it_was_sent_in()
    {
        using var db = NewDb();
        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("  xüsusi "));
        Assert.Equal("Xüsusi", StoredPlan(db));
    }

    [Fact]
    public async Task An_unknown_package_is_refused_and_the_plan_stays()
    {
        using var db = NewDb();
        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Biznes"));

        var result = await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Gold"));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("PlanInvalid", Body(result).GetProperty("error").GetString());
        Assert.Equal("Biznes", StoredPlan(db));
    }

    [Fact]
    public async Task A_blank_package_goes_back_to_pricing_by_head_count()
    {
        using var db = NewDb(employees: 20, locations: 3);
        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Xüsusi"));

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(null));

        Assert.Null(StoredPlan(db));
        var row = await Row(db);
        Assert.Equal(Pricing.MonthlyAmount(20, 3), row.GetProperty("amount").GetDecimal());
        Assert.Equal("Biznes", row.GetProperty("autoPackage").GetString());
    }

    [Fact]
    public async Task Marking_paid_without_an_amount_snapshots_the_package_s_price()
    {
        using var db = NewDb(employees: 20, locations: 3);
        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Xüsusi"));

        var result = await Operator(db).MarkBilling(TenantId, new BillingMarkRequest(2026, 11, true));

        Assert.Equal(19.80m, Body(result).GetProperty("amount").GetDecimal());
        Assert.Equal(19.80m, db.TenantInvoices.Single().Amount);
    }

    [Fact]
    public async Task A_settled_month_keeps_its_amount_when_the_package_changes_later()
    {
        using var db = NewDb(employees: 20, locations: 3);
        await Operator(db).MarkBilling(TenantId, new BillingMarkRequest(2026, 11, true));   // 85 ₼ on Biznes

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Xüsusi"));

        var row = await Row(db);
        Assert.Equal(85m, row.GetProperty("amount").GetDecimal());
        Assert.True(row.GetProperty("isPaid").GetBoolean());
        // …and the screen can say what the next month will cost.
        Assert.Equal(19.80m, row.GetProperty("liveAmount").GetDecimal());
    }

    // --- «Fərdi qiymət»: typed by hand; every other choice is calculated ----------------------------------------

    [Fact]
    public async Task A_fixed_price_is_typed_by_hand_and_billed_as_it_is()
    {
        using var db = NewDb(employees: 20, locations: 3);
        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Biznes"));

        var result = await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(FixedPrice: 300.005m));

        Assert.IsType<OkObjectResult>(result);
        var t = db.Tenants.AsNoTracking().Single();
        Assert.Equal(300.01m, t.MonthlyPriceOverride);     // as the column rounds it
        Assert.Equal("Biznes", t.Plan);                     // the package is left as it was
        Assert.Equal(300.01m, (await Row(db)).GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task Choosing_a_package_removes_the_fixed_price_and_the_package_prices_the_company()
    {
        // The owner's rule: the fixed price is the one typed by hand; choosing any package means «calculate it».
        using var db = NewDb(employees: 20, locations: 3, priceOverride: 50m);

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Xüsusi"));

        Assert.Null(db.Tenants.AsNoTracking().Single().MonthlyPriceOverride);
        Assert.Equal(19.80m, (await Row(db)).GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task Choosing_automatic_removes_the_fixed_price_too()
    {
        using var db = NewDb(employees: 20, locations: 3, priceOverride: 50m);

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(null));

        Assert.Null(db.Tenants.AsNoTracking().Single().MonthlyPriceOverride);
        Assert.Equal(85m, (await Row(db)).GetProperty("amount").GetDecimal());   // 20 × 3.5 + 3 × 5
    }

    [Fact]
    public async Task A_negative_fixed_price_is_refused_and_nothing_changes()
    {
        using var db = NewDb(priceOverride: 50m);

        var result = await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(FixedPrice: -1m));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("PriceInvalid", Body(result).GetProperty("error").GetString());
        Assert.Equal(50m, db.Tenants.AsNoTracking().Single().MonthlyPriceOverride);
    }

    [Fact]
    public async Task A_fixed_price_too_large_for_its_column_is_refused_and_nothing_changes()
    {
        using var db = NewDb(priceOverride: 50m);

        var result = await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(FixedPrice: 1_000_000_000m));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("NumberTooLarge", Body(result).GetProperty("error").GetString());
        Assert.Equal(50m, db.Tenants.AsNoTracking().Single().MonthlyPriceOverride);
    }

    [Fact]
    public async Task A_settled_month_keeps_its_amount_when_a_fixed_price_is_typed_later()
    {
        using var db = NewDb(employees: 20, locations: 3);
        await Operator(db).MarkBilling(TenantId, new BillingMarkRequest(2026, 11, true));   // 85 ₼ on Biznes

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(FixedPrice: 120m));

        var row = await Row(db);
        Assert.Equal(85m, row.GetProperty("amount").GetDecimal());
        Assert.Equal(120m, row.GetProperty("liveAmount").GetDecimal());
    }

    [Fact]
    public async Task Changing_the_package_only_changes_the_package()
    {
        // «Plan və limitlər» owns the limits, the switched-off features and the demo date; the picker on
        // «Ödənişlər» must not wipe them on the way past.
        using var db = NewDb();
        await Operator(db).SetPlan(TenantId, new TenantPlanRequest(Plan: "Start", MaxEmployees: 40, MaxLocations: 4,
            TrialEndsAtUtc: new DateTime(2027, 1, 15)));

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Xüsusi"));

        var t = db.Tenants.AsNoTracking().Single();
        Assert.Equal("Xüsusi", t.Plan);
        Assert.Equal(40, t.MaxEmployees);
        Assert.Equal(4, t.MaxLocations);
        Assert.Equal(new DateTime(2027, 1, 15), t.TrialEndsAtUtc);
    }

    [Fact]
    public async Task Plan_and_limits_accepts_the_special_package_too()
    {
        using var db = NewDb();
        var result = await Operator(db).SetPlan(TenantId, new TenantPlanRequest(Plan: "xüsusi"));

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("Xüsusi", StoredPlan(db));
    }

    // --- «Hələ ödəniş etmir»: shown, but in none of the totals ---------------------------------------------------

    /// <summary>A second company that pays by head-count: 5 people, no branch — 20 ₼.</summary>
    private static readonly Guid PayerId = Guid.Parse("00000000-0000-0000-0000-0000000000c8");

    private static void AddPayer(AppDbContext db)
    {
        db.Tenants.Add(new Tenant { Id = PayerId, Name = "P", Slug = "p", DisplayName = "Ödəyən", IsActive = true });
        for (var i = 0; i < 5; i++)
            db.Employees.Add(new Employee
            {
                Id = Guid.NewGuid(), TenantId = PayerId, FullName = $"Ö {i}", Role = EmployeeRole.Employee,
                IsActive = true, PasswordHash = "h", LocationId = Guid.NewGuid(),
            });
        db.SaveChanges();
    }

    private static async Task<(JsonElement Row, JsonElement Totals)> Month(AppDbContext db)
    {
        var body = Body(await Operator(db).Billing(2026, 11));
        return (body.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("tenantId").GetGuid() == TenantId),
            body.GetProperty("totals"));
    }

    [Fact]
    public async Task A_company_that_does_not_pay_yet_is_shown_but_in_none_of_the_totals()
    {
        using var db = NewDb(employees: 20, locations: 3, priceOverride: 50m);
        AddPayer(db);

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(Pricing.NonPayingPackage));

        var (row, totals) = await Month(db);
        Assert.True(row.GetProperty("exempt").GetBoolean());
        Assert.Equal(20, row.GetProperty("employeeCount").GetInt32());
        Assert.Equal(0m, row.GetProperty("amount").GetDecimal());
        Assert.Equal(20m, totals.GetProperty("billed").GetDecimal());        // the payer's alone
        Assert.Equal(20m, totals.GetProperty("outstanding").GetDecimal());
        Assert.Equal(1, totals.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, totals.GetProperty("exemptCount").GetInt32());
        Assert.Null(db.Tenants.AsNoTracking().Single(t => t.Id == TenantId).MonthlyPriceOverride);
    }

    [Fact]
    public async Task A_month_it_did_pay_stays_counted()
    {
        using var db = NewDb(employees: 20, locations: 3);
        await Operator(db).MarkBilling(TenantId, new BillingMarkRequest(2026, 11, true));   // 85 ₼

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(Pricing.NonPayingPackage));

        var (row, totals) = await Month(db);
        Assert.False(row.GetProperty("exempt").GetBoolean());
        Assert.Equal(85m, row.GetProperty("amount").GetDecimal());
        Assert.Equal(85m, totals.GetProperty("collected").GetDecimal());
        Assert.Equal(1, totals.GetProperty("paidCount").GetInt32());
        Assert.Equal(1, totals.GetProperty("totalCount").GetInt32());
        Assert.Equal(0m, row.GetProperty("liveAmount").GetDecimal());        // the next month costs nothing
    }

    [Fact]
    public async Task An_unpaid_mark_is_not_owed_while_it_does_not_pay_and_is_back_once_it_does()
    {
        using var db = NewDb(employees: 20, locations: 3);
        await Operator(db).MarkBilling(TenantId, new BillingMarkRequest(2026, 11, false, 85m));

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(Pricing.NonPayingPackage));
        var (row, totals) = await Month(db);
        Assert.True(row.GetProperty("exempt").GetBoolean());
        Assert.Equal(0m, totals.GetProperty("outstanding").GetDecimal());
        Assert.Equal(85m, db.TenantInvoices.AsNoTracking().Single().Amount);   // nothing is rewritten

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest("Biznes"));
        (row, totals) = await Month(db);
        Assert.False(row.GetProperty("exempt").GetBoolean());
        Assert.Equal(85m, totals.GetProperty("outstanding").GetDecimal());
    }

    [Fact]
    public async Task Typing_a_fixed_price_means_the_company_pays_now()
    {
        using var db = NewDb();
        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(Pricing.NonPayingPackage));

        await Operator(db).SetBillingPackage(TenantId, new BillingPackageRequest(FixedPrice: 300m));

        Assert.Null(StoredPlan(db));   // the customer's own screen must not say «Ödənişsiz» over a 300 ₼ bill
        var (row, totals) = await Month(db);
        Assert.False(row.GetProperty("exempt").GetBoolean());
        Assert.Equal(300m, totals.GetProperty("billed").GetDecimal());
    }

    [Fact]
    public async Task Plan_and_limits_leaves_no_fixed_price_on_a_company_that_does_not_pay_yet()
    {
        using var db = NewDb(priceOverride: 50m);

        var result = await Operator(db).SetPlan(TenantId,
            new TenantPlanRequest(Plan: Pricing.NonPayingPackage, MonthlyPriceOverride: 50m));

        Assert.IsType<OkObjectResult>(result);
        Assert.Null(db.Tenants.AsNoTracking().Single().MonthlyPriceOverride);
        Assert.True((await Month(db)).Row.GetProperty("exempt").GetBoolean());
    }
}
