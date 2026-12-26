namespace AttendanceQR.Domain;

/// <summary>
/// The platform's pricing — the PUBLISHED package model from qrlog.az (owner's numbers, 2026-08-08):
/// head-count picks the package, every employee is billed at that package's flat rate, and each
/// active location adds a fixed monthly fee. Invoices must match the public price list, so this
/// replaced the earlier graduated (income-tax-style) brackets.
///
///   Start       1–10 işçi     4.0 AZN / employee / month
///   Biznes      11–50         3.5
///   Korporativ  51–100        3.0
///   Enterprise  101+          "fərdi" on the site — billed at 3.0 here by default; a negotiated
///                             price belongs in <c>Tenant.MonthlyPriceOverride</c>, which bypasses
///                             this formula entirely (big accounts are hand-priced).
///   + 5 AZN / month per active location, on every published package.
///
///   Xüsusi      any size      0.99 AZN / employee / month, NO location fee — the special offer
///                             (owner's decision, 05.12.2026). The operator picks it. Shown on qrlog.az
///                             as the campaign price (26.12.2026, the ad promises it): landing/src/data/site.ts
///                             PRICING.campaign — change the figure there and in ui.ts price.camp.* too.
///
///   Ödənişsiz   any size      0 — the company does not pay YET (added 23.12.2026). The operator
///                             picks it; the company is shown as such and left out of the month's totals.
///
/// Which package prices a company: the one the operator chose (<c>Tenant.Plan</c>, picked on the
/// «Ödənişlər» screen or in «Plan və limitlər») — its rate applies whatever the head-count. No package
/// chosen → the head-count picks it, as before. A negotiated <c>Tenant.MonthlyPriceOverride</c> still
/// beats both.
///
/// DELIBERATE: a flat in-package rate means the bill can DIP at a package boundary (10 işçi = 40,
/// 11 işçi = 38.5, plus location fees) — that volume discount IS the published offer, unlike the old
/// bracket model that was built to avoid it. Do not "fix" the dip without changing qrlog.az first:
/// the failure mode that matters is an invoice that contradicts the public price list.
/// </summary>
public static class Pricing
{
    /// <summary>Monthly fee per active location (branch / QR poster site), same on every published package.</summary>
    public const decimal LocationMonthlyFee = 5.0m;

    /// <summary>The special offer's package name (0.99 AZN per employee, no location fee).</summary>
    public const string SpecialPackage = "Xüsusi";

    /// <summary>The package of a company that does not pay yet: bills nothing and is not counted among the payers.</summary>
    public const string NonPayingPackage = "Ödənişsiz";

    /// <summary>A package an operator can put a company on.</summary>
    /// <param name="Name">Stored in <c>Tenant.Plan</c> exactly as written here.</param>
    /// <param name="RatePerEmployee">AZN per active employee per month.</param>
    /// <param name="ChargesLocations">Whether each active location adds <see cref="LocationMonthlyFee"/>.</param>
    public sealed record Package(string Name, decimal RatePerEmployee, bool ChargesLocations);

    /// <summary>Every package, in the order the panel lists them: qrlog.az's four, the special offer, not paying yet.
    /// Enterprise is «fərdi» on the site — 3.0 here until a negotiated price replaces the formula.</summary>
    public static readonly IReadOnlyList<Package> Packages =
    [
        new("Start", 4.0m, true),
        new("Biznes", 3.5m, true),
        new("Korporativ", 3.0m, true),
        new("Enterprise", 3.0m, true),
        new(SpecialPackage, 0.99m, false),
        new(NonPayingPackage, 0m, false),
    ];

    /// <summary>The package with this name (case-insensitive), or null for a blank or unknown one.</summary>
    public static Package? FindPackage(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : Packages.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the company does not pay yet: put on <see cref="NonPayingPackage"/>, with no fixed price
    /// typed over it (a fixed price beats every package).</summary>
    public static bool IsNonPaying(string? plan, decimal? priceOverride) =>
        priceOverride is null && FindPackage(plan)?.Name == NonPayingPackage;

    /// <summary>The published package a head-count falls into when no package was chosen.</summary>
    public static string PackageByHeadcount(int employees) => employees switch
    {
        <= 0 => "—",
        <= 10 => "Start",
        <= 50 => "Biznes",
        <= 100 => "Korporativ",
        _ => "Enterprise",
    };

    /// <summary>The package's flat per-employee monthly rate for a given head-count.</summary>
    public static decimal RatePerEmployee(int employees) => employees switch
    {
        <= 10 => 4.0m,
        <= 50 => 3.5m,
        _ => 3.0m,
    };

    /// <summary>Per-employee rate for a company: its chosen package's, else the head-count's.</summary>
    public static decimal RatePerEmployee(string? plan, int employees) =>
        FindPackage(plan)?.RatePerEmployee ?? RatePerEmployee(employees);

    /// <summary>Per-location monthly fee for a company: 0 on a package that charges none.</summary>
    public static decimal LocationFee(string? plan) =>
        FindPackage(plan) is { ChargesLocations: false } ? 0m : LocationMonthlyFee;

    /// <summary>
    /// Monthly amount (AZN) for an active-employee count + active-location count. An empty tenant
    /// (no active employees) bills 0 — the location fee rides on a live subscription, it is not a
    /// standalone charge on a company that isn't using the system.
    /// </summary>
    public static decimal MonthlyAmount(int employees, int locations) => MonthlyAmount(null, employees, locations);

    /// <summary>Monthly amount (AZN) on the company's chosen package (<paramref name="plan"/>), or on the
    /// head-count's package when none was chosen. Same empty-tenant rule as above.</summary>
    public static decimal MonthlyAmount(string? plan, int employees, int locations)
    {
        if (employees <= 0) return 0m;
        return employees * RatePerEmployee(plan, employees) + Math.Max(0, locations) * LocationFee(plan);
    }
}
