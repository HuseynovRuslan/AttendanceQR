namespace AttendanceQR.Domain.Entities;

/// <summary>
/// A customer company on the platform (multi-tenancy). Every tenant-scoped row carries a TenantId →
/// Tenant, and each tenant is reached at its own subdomain (<c>Slug</c>.qrlog.az). Phase 0 only
/// introduces the model + a single backfilled tenant; isolation (query filters) arrives in Phase 1.
/// </summary>
public class Tenant
{
    public Tenant()
    {
        Id = Guid.NewGuid();
        CreatedAtUtc = DateTime.UtcNow;
    }

    public Guid Id { get; set; }

    /// <summary>Internal/legal name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Subdomain slug — lowercase, unique, e.g. "bax", "eastcafe" → &lt;slug&gt;.qrlog.az.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Name shown in the app header / branding.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Optional branding: logo object key + primary colour (hex).</summary>
    public string? LogoKey { get; set; }

    public string? Color { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAtUtc { get; set; }

    // ── Company profile (super-admin managed — the operator console's «Şirkət məlumatları») ─────────

    /// <summary>VÖEN — the company's 10-digit tax id. Optional; when set it is exactly ten digits.</summary>
    public string? TaxId { get; set; }

    /// <summary>«Fəaliyyət sahəsi» — one of the <see cref="TenantIndustries"/> labels, or null. A catalogue,
    /// not free text, for the same reason job titles are: one sector spelled three ways cannot be filtered.</summary>
    public string? Industry { get; set; }

    /// <summary>
    /// «Məsul şəxs» — the person at the customer who answers for the account. Company metadata only: the
    /// login itself is the Admin employee row, and editing these never touches anybody's credentials. The
    /// e-mail is where the login invitation goes (see <see cref="InviteSentAtUtc"/>).
    /// </summary>
    public string? ContactName { get; set; }

    public string? ContactEmail { get; set; }

    /// <summary>Normalised the way login phones are (9 digits, no leading 0 / +994).</summary>
    public string? ContactPhone { get; set; }

    /// <summary>When the login invitation last went out by e-mail. Null = never sent by e-mail (no address,
    /// mail not configured on this server, or the send failed and the operator handed it over by hand).</summary>
    public DateTime? InviteSentAtUtc { get; set; }

    // ── Commercial plan, limits and per-tenant feature flags (super-admin managed) ──────────────────

    /// <summary>The commercial package this company is on — "Start" / "Biznes" / "Korporativ" /
    /// "Enterprise". Informational + drives the price shown; null = not set.</summary>
    public string? Plan { get; set; }

    /// <summary>Soft caps for the plan. Null = unlimited. Surfaced as usage-vs-limit in the super-admin.
    /// Enforcement (blocking creation over the cap) is intentionally left to a later step so setting a
    /// limit can never break a tenant that is already over it.</summary>
    public int? MaxEmployees { get; set; }

    public int? MaxLocations { get; set; }

    /// <summary>
    /// While this is in the future the company is on a DEMO — the product works in full and nothing is
    /// billed. Null means no demo: an ordinary paying subscription from day one.
    ///
    /// Informational, and deliberately so. Nothing switches off when it passes; the customer sees that
    /// their demo ended and what the monthly amount will be, and the operator decides what happens
    /// next. A trial that silently locks people out of clocking in would cost them a day's pay over a
    /// billing question, which is never the right trade in this product — the same reason a missing
    /// photo or a failed face check does not block a scan.
    /// </summary>
    public DateTime? TrialEndsAtUtc { get; set; }

    /// <summary>Negotiated flat monthly price in AZN. When set it OVERRIDES the graduated per-employee
    /// formula (<see cref="Pricing"/>) for billing — big/Enterprise accounts are hand-priced. Null = use
    /// the formula on the live employee count.</summary>
    public decimal? MonthlyPriceOverride { get; set; }

    /// <summary>Comma-separated feature keys that are turned OFF for this company (e.g.
    /// "facematch,payroll"). Empty/null = every feature on. Stored as an opt-OUT list so adding a new
    /// feature to the platform needs no migration and defaults to enabled everywhere.
    /// See <c>TenantFeatures</c> for the key catalogue and the resolver.</summary>
    public string? DisabledFeatures { get; set; }

    /// <summary>Comma-separated OPT-IN feature keys that are turned ON for this company (e.g.
    /// "hourly_leave,site_visits"). Empty/null = every opt-in feature off, which is what every existing and
    /// every new company starts with. Switched one key at a time by the operator, each change audited; turning
    /// one off hides it and refuses its endpoints but deletes nothing. See <c>TenantFeatures</c>.</summary>
    public string? EnabledFeatures { get; set; }

    // The other companies in this customer's group, comma-separated — the choices the employee form
    // offers under «Sənəd üzrə şirkət» (Employee.PaperEmployer). Empty or null and that field falls
    // back to a plain text box, so a tenant that never sets this loses nothing.
    //
    // A stored list rather than a lookup because those companies are separate tenants and one tenant
    // may not read another's rows; a list rather than free text because a single company spelled
    // three ways would make the group's mismatch report unreadable.
    public string? GroupCompanies { get; set; }

    /// <summary>Which authorization decides for this company while the permission model is introduced —
    /// Legacy until the owner moves it on. See <see cref="Enums.AuthzMode"/>.</summary>
    public Enums.AuthzMode AuthzMode { get; set; } = Enums.AuthzMode.Legacy;

    /// <summary>
    /// A correction somebody makes to their own day (allowed only where nobody else could make it — see
    /// <see cref="AttendanceSelfCorrection"/>) waits for a second person's approval instead of applying at once.
    /// Off by default: the owner wanted no company made to keep a second admin. Turned on only where such a
    /// person exists, and every change of it is audited.
    /// </summary>
    public bool SelfCorrectionNeedsApproval { get; set; }

    /// <summary>
    /// UNUSED since 2026-11-20 — superseded by <see cref="DailyReportRecipient.SendAtLocal"/>. One company-wide
    /// time could only be set by the company admin, so a structure manager could not schedule the report for
    /// their own branches. Never set in production; kept only because dropping a column is not an additive
    /// migration. Do not read it; drop it in a hand-run migration.
    /// </summary>
    public TimeOnly? DailyReportAtLocal { get; set; }
}
