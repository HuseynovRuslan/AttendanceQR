namespace AttendanceQR.Api.Contracts;

/// <summary>
/// Stand up a new company. Only the slug is required — everything else has a sensible default,
/// because this replaces a startup env-var block that had none and still worked.
///
/// The admin's phone is optional: a company is built before it has an owner, so the account is
/// created without a way to sign in and SetTenantAdminRequest gives it to a person at handover.
/// </summary>
/// <param name="Slug">Becomes the hostname: &lt;slug&gt;.qrlog.az. Lowercase, 2–20 chars.</param>
/// <param name="AdminPin">Their first PIN, 4 digits. Omit and one is generated — either way they are
/// forced to replace it on first login, and it is shown once and never readable again.</param>
/// <param name="TaxId">VÖEN, exactly ten digits, or blank.</param>
/// <param name="Industry">One of the TenantIndustries labels, or blank.</param>
/// <param name="ContactName">«Məsul şəxs» — also the name the company's admin account is given.</param>
/// <param name="ContactEmail">Where the login invitation goes; it becomes the admin's sign-in address.</param>
/// <param name="ContactPhone">Optional; becomes a second way for the admin to sign in.</param>
/// <param name="LocationAddress">The first branch's street address, as text.</param>
/// <param name="IsActive">«İlkin status». Null = active, as every company was before this existed.</param>
/// <param name="SendInvite">Null = send the invitation when there is an address to send it to.</param>
public record CreateTenantRequest(
    string Slug,
    string? DisplayName = null,
    string? AdminName = null,
    string? AdminPhone = null,
    string? AdminPin = null,
    string? LocationName = null,
    double? Latitude = null,
    double? Longitude = null,
    string? Color = null,
    string? LogoUrl = null,
    string? TaxId = null,
    string? Industry = null,
    string? ContactName = null,
    string? ContactEmail = null,
    string? ContactPhone = null,
    string? LocationAddress = null,
    bool? IsActive = null,
    bool? SendInvite = null);

/// <summary>
/// «Redaktə et» on a company: its name and profile. Every field is REPLACED — a blank one clears it — so the
/// console always sends the whole form, the way the plan endpoint works. The name may not be blank.
/// Never touches anybody's credentials: the contact is company metadata, the login is the Admin row.
/// </summary>
public record TenantProfileRequest(
    string? DisplayName = null,
    string? TaxId = null,
    string? Industry = null,
    string? ContactName = null,
    string? ContactEmail = null,
    string? ContactPhone = null);

/// <summary>«Passiv et» / «Geri qaytar» on several companies at once.</summary>
public record BulkTenantActiveRequest(Guid[]? Ids, bool IsActive);

/// <summary>Display name / accent colour / logo. A null field is left alone; an empty string clears
/// it back to the built-in default.</summary>
public record TenantBrandingRequest(
    string? DisplayName = null,
    string? Color = null,
    string? LogoUrl = null);

/// <summary>Commercial plan, soft limits and per-tenant feature flags. Null/zero limits = unlimited.
/// <c>DisabledFeatures</c> is the list of feature keys turned OFF (see TenantFeatures); omit/empty =
/// every feature on.</summary>
public record TenantPlanRequest(
    string? Plan = null,
    int? MaxEmployees = null,
    int? MaxLocations = null,
    string[]? DisabledFeatures = null,
    // Negotiated flat monthly price (AZN). Null clears the override → billing falls back to the formula.
    decimal? MonthlyPriceOverride = null,
    // Demo end date. While it is in the future the customer's billing screen says DEMO and shows what
    // the first real bill will be; null means an ordinary paying subscription. Nothing is switched off
    // when it passes — see Tenant.TrialEndsAtUtc.
    DateTime? TrialEndsAtUtc = null);

/// <summary>Switch ONE opt-in feature (TenantFeatures.OptIn) on or off for a company. One key per call, so two
/// operators changing different features at once cannot overwrite each other, and never part of
/// <see cref="TenantPlanRequest"/>, whose full replace would let an older console switch these off.</summary>
public record TenantFeatureRequest(bool Enabled = false);

/// <summary>Mark a company's bill for a period paid/unpaid. Year/Month default to the current month;
/// Amount defaults to the tenant's negotiated/ formula price.</summary>
public record BillingMarkRequest(
    int? Year = null,
    int? Month = null,
    bool IsPaid = false,
    decimal? Amount = null,
    string? Note = null);

/// <summary>How a company is priced, as picked on «Ödənişlər». Either a typed <c>FixedPrice</c> (AZN a month — the
/// «Fərdi qiymət» choice; the package stays as it is), or a <c>Plan</c>: one of <c>Pricing.Packages</c> by name, or
/// null/blank for «Avtomatik» (the head-count's package). Choosing a plan removes a fixed price, so the bill is the
/// package's.</summary>
public record BillingPackageRequest(string? Plan = null, decimal? FixedPrice = null);

/// <summary>Broadcast a platform-wide announcement to every company's employees.
/// <c>ScheduledForUtc</c> null = live immediately.</summary>
public record GlobalAnnouncementRequest(
    string? Title,
    string? Message,
    DateTime? ScheduledForUtc = null);

/// <summary>Set an operator's role — "Full" / "Support" / "Billing" (see OperatorRoleType).</summary>
public record OperatorRoleRequest(string? Role);

/// <summary>
/// Naming the customer's admin on a company the operator has already built. The phone is the login;
/// a blank PIN generates one. No email field on purpose — nothing here has ever needed an address,
/// and inventing one is what this surface stopped doing.
/// </summary>
public record SetTenantAdminRequest(
    string Phone,
    string? FullName = null,
    string? Pin = null);

/// <summary>
/// Deleting a company. <paramref name="Confirm"/> must be the company's own display name, typed by
/// the operator — the console shows what would be destroyed and asks for the name before it will send.
/// </summary>
public record DeleteTenantRequest(string? Confirm);
