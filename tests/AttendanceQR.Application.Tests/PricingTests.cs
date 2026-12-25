using AttendanceQR.Domain;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Pins the PUBLISHED package pricing (qrlog.az, owner's numbers 2026-08-08): head-count picks the
/// package, every employee bills at that package's flat rate, each active location adds 5 AZN.
/// Invoices must match the public price list — that is the invariant now, replacing the old
/// graduated-bracket "bill never dips" property: a flat in-package rate deliberately dips at a
/// package boundary (10 → 40 ₼, 11 → 38.5 ₼), because that volume discount IS the published offer.
/// If a test here fails, either the engine or qrlog.az is lying about the price.
/// </summary>
public class PricingTests
{
    [Theory]
    // Start: 1–10 @ 4.0
    [InlineData(0, 0)]
    [InlineData(-5, 0)]         // guard: no negative head-count
    [InlineData(1, 4)]
    [InlineData(10, 40)]
    // Biznes: 11–50 @ 3.5 — the deliberate package-boundary dip (40 → 38.5)
    [InlineData(11, 38.5)]
    [InlineData(50, 175)]
    // Korporativ: 51–100 @ 3.0
    [InlineData(51, 153)]
    [InlineData(100, 300)]
    // Enterprise: 101+ — default 3.0 until a negotiated MonthlyPriceOverride replaces the formula
    [InlineData(101, 303)]
    [InlineData(1000, 3000)]    // ≈ Bakı Abadlıq scale
    public void MonthlyAmount_matches_the_published_package_table(int employees, decimal expected)
    {
        Assert.Equal(expected, Pricing.MonthlyAmount(employees, locations: 0));
    }

    [Theory]
    // Each active location adds a flat 5 ₼ on every package.
    [InlineData(10, 1, 45)]     // 40 + 5
    [InlineData(10, 3, 55)]     // 40 + 15
    [InlineData(50, 2, 185)]    // 175 + 10
    [InlineData(100, 4, 320)]   // 300 + 20
    public void Each_location_adds_the_flat_monthly_fee(int employees, int locations, decimal expected)
    {
        Assert.Equal(expected, Pricing.MonthlyAmount(employees, locations));
    }

    [Fact]
    public void Empty_tenant_bills_zero_even_with_locations()
    {
        // The location fee rides on a live subscription — a company with no active employees is not
        // using the system and gets no standalone location charge.
        Assert.Equal(0m, Pricing.MonthlyAmount(0, 5));
        Assert.Equal(0m, Pricing.MonthlyAmount(-1, 3));
    }

    [Fact]
    public void Negative_location_count_never_discounts_the_bill()
    {
        Assert.Equal(40m, Pricing.MonthlyAmount(10, -2));
    }

    [Theory]
    // The package boundaries, exactly as published: 10|11 and 50|51.
    [InlineData(10, 4.0)]
    [InlineData(11, 3.5)]
    [InlineData(50, 3.5)]
    [InlineData(51, 3.0)]
    [InlineData(100, 3.0)]
    [InlineData(101, 3.0)]
    public void RatePerEmployee_matches_the_package_boundaries(int employees, decimal rate)
    {
        Assert.Equal(rate, Pricing.RatePerEmployee(employees));
    }

    // --- A package the operator chose (Tenant.Plan) ---------------------------------------------------------

    [Fact]
    public void The_packages_are_qrlog_az_s_four_the_special_offer_and_not_paying_yet()
    {
        Assert.Equal(
            new[] { "Start:4.0:True", "Biznes:3.5:True", "Korporativ:3.0:True", "Enterprise:3.0:True", "Xüsusi:0.99:False", "Ödənişsiz:0:False" },
            Pricing.Packages.Select(p => FormattableString.Invariant($"{p.Name}:{p.RatePerEmployee}:{p.ChargesLocations}")));
    }

    [Theory]
    // The special offer: 0.99 ₼ per employee and NO location fee, at any size (owner's decision, 05.12.2026).
    [InlineData(1, 0, 0.99)]
    [InlineData(20, 3, 19.80)]
    [InlineData(150, 10, 148.50)]
    public void The_special_package_bills_0_99_per_employee_and_no_location_fee(int employees, int locations, decimal expected)
    {
        Assert.Equal(expected, Pricing.MonthlyAmount(Pricing.SpecialPackage, employees, locations));
    }

    [Fact]
    public void A_chosen_package_s_rate_applies_whatever_the_head_count()
    {
        // 30 people would be Biznes by head-count (3.5); the operator put them on Start.
        Assert.Equal(30 * 4.0m + 2 * 5m, Pricing.MonthlyAmount("Start", 30, 2));
        // 5 people would be Start by head-count (4.0); the operator put them on Korporativ.
        Assert.Equal(5 * 3.0m + 1 * 5m, Pricing.MonthlyAmount("Korporativ", 5, 1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Premium")]   // not a package — never priced as one
    public void No_package_or_an_unknown_one_prices_by_head_count_as_before(string? plan)
    {
        Assert.Equal(Pricing.MonthlyAmount(12, 2), Pricing.MonthlyAmount(plan, 12, 2));
        Assert.Equal(52m, Pricing.MonthlyAmount(plan, 12, 2));
    }

    [Fact]
    public void A_package_is_found_whatever_case_it_is_written_in()
    {
        Assert.Equal("Xüsusi", Pricing.FindPackage("xüsusi")?.Name);
        Assert.Equal("Biznes", Pricing.FindPackage(" BIZNES ")?.Name);
        Assert.Null(Pricing.FindPackage("Gold"));
    }

    [Theory]
    [InlineData("Ödənişsiz", null, true)]
    [InlineData(" ödənişsiz ", null, true)]
    [InlineData("Ödənişsiz", 300, false)]   // a fixed price beats every package
    [InlineData("Ödənişsiz", 0, false)]     // a price of 0 typed by hand is still a price
    [InlineData("Start", null, false)]
    [InlineData(null, null, false)]
    public void Only_the_package_without_a_fixed_price_means_not_paying_yet(string? plan, int? price, bool nonPaying)
    {
        Assert.Equal(nonPaying, Pricing.IsNonPaying(plan, price));
        Assert.Equal(0m, Pricing.MonthlyAmount(Pricing.NonPayingPackage, 40, 6));
    }

    [Fact]
    public void An_empty_company_bills_nothing_on_any_package()
    {
        foreach (var p in Pricing.Packages)
            Assert.Equal(0m, Pricing.MonthlyAmount(p.Name, 0, 4));
    }
}
