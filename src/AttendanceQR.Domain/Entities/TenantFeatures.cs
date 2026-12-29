namespace AttendanceQR.Domain.Entities;

/// <summary>
/// The catalogue of per-tenant feature flags and the single place that reads
/// <see cref="Tenant.DisabledFeatures"/> and <see cref="Tenant.EnabledFeatures"/>. Keys are stable strings —
/// never rename one, stored lists reference it.
///
/// Two kinds of switch, kept apart on purpose:
/// <list type="bullet">
/// <item><b>Opt-OUT</b> (<see cref="All"/>): ON unless the key is in the tenant's disabled list, so a feature that
/// every company already has keeps working with no data change.</item>
/// <item><b>Opt-IN</b> (<see cref="OptIn"/>): OFF unless the key is in the tenant's enabled list — a new
/// capability that only some companies should get, switched on by the operator one company at a time. An empty
/// or missing list means OFF, for every existing company and every new one. Fail-closed: an opt-in key is never
/// read from the opt-out list, so forgetting to enable it can only hide a feature, never expose it.</item>
/// </list>
///
/// Only features that are actually ENFORCED live here. A toggle in the super-admin panel that changed nothing
/// would be a trap: the operator would think they turned a feature off while it kept running. Each key below has
/// a real gate — a hidden screen and a <c>[RequireFeature]</c> guard that 403s the endpoint.
/// </summary>
public static class TenantFeatures
{
    // Opt-OUT keys (never rename). The order here is the order shown in the super-admin toggle list.
    public const string Payroll = "payroll";
    public const string Announcements = "announcements";
    public const string Assistant = "assistant";

    // Opt-IN keys (never rename).
    /// <summary>«Sahə ziyarəti» — any employee records a visit with a selfie (face-checked) and GPS; the visit is
    /// never attendance. Not the older per-employee «Səyyar» field-task module, which is not switched by this.</summary>
    public const string SiteVisits = "site_visits";

    /// <summary>«Saatlıq icazə» — an employee asks for a few hours off, an authorised manager decides.</summary>
    public const string HourlyLeave = "hourly_leave";

    /// <summary>«Çıxışda üz yoxlaması» — the check-out takes a selfie too, face-checked like the check-in's.</summary>
    public const string ExitFaceCheck = "exit_face_check";

    /// <summary>The HR module's first package, leave management (HR Faza 1A, 29.12.2026). Today: the HR card on a
    /// person's profile and the HR list — time at the company, the work year, prior service. Switching it off hides
    /// them and 403s their endpoints; it deletes nothing.</summary>
    public const string HrLeave = "hr_leave";

    /// <summary>Every opt-OUT feature, with a human (Azerbaijani) label for the super-admin UI.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> All = new[]
    {
        (Payroll, "Maaş hesabatı"),
        (Announcements, "Elanlar"),
        (Assistant, "Süni intellekt köməkçisi"),
    };

    /// <summary>Every opt-IN feature, with its label and a one-line description for the super-admin UI.</summary>
    public static readonly IReadOnlyList<(string Key, string Label, string Description)> OptIn = new[]
    {
        (SiteVisits, "Ziyarət qeydləri", "İşçi ziyarəti selfi (üz yoxlaması) və GPS ilə qeyd edir. Davamiyyətə təsir etmir."),
        (HourlyLeave, "Saatlıq icazə", "İşçi bir neçə saatlıq icazə istəyir, səlahiyyətli rəhbər təsdiqləyir."),
        (ExitFaceCheck, "Çıxışda üz yoxlaması", "İşdən çıxışda da selfi çəkilir və üz yoxlanılır."),
        (HrLeave, "HR: məzuniyyət idarəetməsi", "İşçilərin HR kartı və siyahısı: şirkətdəki müddət, iş ili, əvvəlki iş stajı."),
    };

    /// <summary>Is <paramref name="key"/> one of the opt-in features?</summary>
    public static bool IsOptIn(string key) =>
        OptIn.Any(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Parses a stored CSV into a set of keys (lowercased).</summary>
    public static HashSet<string> ParseDisabled(string? disabledCsv) => ParseCsv(disabledCsv);

    /// <summary>The opt-in features switched on, in catalogue order — unknown keys in the stored list are ignored.</summary>
    public static IReadOnlyList<string> ParseEnabled(string? enabledCsv)
    {
        var stored = ParseCsv(enabledCsv);
        return OptIn.Select(f => f.Key).Where(stored.Contains).ToList();
    }

    /// <summary>
    /// Is <paramref name="key"/> on for a tenant with these two stored lists? The one resolver every gate goes through.
    /// </summary>
    public static bool IsEnabled(string? disabledCsv, string? enabledCsv, string key) =>
        IsOptIn(key)
            ? ParseCsv(enabledCsv).Contains(key.ToLowerInvariant())
            : !ParseCsv(disabledCsv).Contains(key.ToLowerInvariant());

    /// <summary>
    /// The opt-OUT check, for callers that only read the disabled list. An opt-in key is reported OFF here (it can
    /// only be turned on through the enabled list, which this overload does not see) — fail-closed by design.
    /// </summary>
    public static bool IsEnabled(string? disabledCsv, string key) =>
        !IsOptIn(key) && !ParseCsv(disabledCsv).Contains(key.ToLowerInvariant());

    /// <summary>Normalises disabled keys to a clean CSV (known opt-out keys only, deduped), or null when nothing
    /// is disabled — so an all-on tenant stores null rather than an empty string.</summary>
    public static string? ToCsv(IEnumerable<string> disabledKeys)
    {
        var known = All.Select(f => f.Key).ToHashSet();
        var clean = disabledKeys.Select(k => k.ToLowerInvariant()).Where(known.Contains).Distinct().ToList();
        return clean.Count == 0 ? null : string.Join(",", clean);
    }

    /// <summary>Normalises enabled keys to a clean CSV (known opt-in keys only, catalogue order), or null when
    /// nothing is on.</summary>
    public static string? ToEnabledCsv(IEnumerable<string> enabledKeys)
    {
        var wanted = enabledKeys.Select(k => k.ToLowerInvariant()).ToHashSet();
        var clean = OptIn.Select(f => f.Key).Where(wanted.Contains).ToList();
        return clean.Count == 0 ? null : string.Join(",", clean);
    }

    /// <summary>The label of an opt-in key, or the key itself when unknown.</summary>
    public static string LabelOf(string key) =>
        OptIn.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)).Label ?? key;

    private static HashSet<string> ParseCsv(string? csv) =>
        (csv ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant())
            .ToHashSet();
}
