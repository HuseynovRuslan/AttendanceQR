namespace AttendanceQR.Domain.Entities;

/// <summary>
/// The catalogue behind <see cref="Tenant.Industry"/> («Fəaliyyət sahəsi») and the one place that decides
/// whether a value belongs to it. A fixed list rather than free text: the operator console filters and
/// exports by sector, and «İaşə», «iaşə» and «Restoran» typed by three people would be three sectors.
/// Labels are stored as-is, so a label is never renamed — add a new one instead.
/// </summary>
public static class TenantIndustries
{
    /// <summary>Every sector, in the order the «Sahə seçin» list shows them. «Digər» stays last.</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        "Təmizlik və abadlıq",
        "İaşə və restoran",
        "Pərakəndə satış",
        "Tikinti",
        "İstehsal",
        "Logistika və nəqliyyat",
        "Səhiyyə",
        "Təhsil",
        "Mehmanxana və turizm",
        "Mühafizə",
        "Xidmət",
        "Digər",
    };

    /// <summary>
    /// The catalogue label <paramref name="value"/> names (case-insensitive), null for a blank value, and
    /// <paramref name="valid"/> false when it names nothing in the catalogue.
    /// </summary>
    public static string? Resolve(string? value, out bool valid)
    {
        valid = true;
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        var match = All.FirstOrDefault(i => string.Equals(i, trimmed, StringComparison.OrdinalIgnoreCase));
        valid = match is not null;
        return match;
    }
}
