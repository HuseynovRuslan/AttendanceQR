using System.Linq;

namespace AttendanceQR.Application.Common;

/// <summary>App-wide settings bound from the "App" configuration section.</summary>
public sealed class AppOptions
{
    public const string SectionName = "App";

    /// <summary>
    /// IANA time zone used to interpret local shift times against UTC timestamps.
    /// Default Asia/Baku (UTC+4). Never hard-coded in logic — read from here.
    /// </summary>
    public string TimeZone { get; set; } = "Asia/Baku";

    /// <summary>
    /// Comma-separated emails hidden from the admin "İşçilər" roster — the system/root admin accounts
    /// created by bootstrap/seed. They still exist and work fully; they're just not listed (they're
    /// operators, not staff to manage). Empty = hide nobody.
    /// </summary>
    public string HiddenEmails { get; set; } = string.Empty;

    /// <summary>Parsed, lowercased list of hidden emails (from the comma-separated HiddenEmails).</summary>
    public string[] HiddenEmailList() => HiddenEmails
        .Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries)
        .Select(x => x.ToLowerInvariant())
        .ToArray();

    /// <summary>
    /// Comma-separated Employee IDs allowed to manage TENANTS — create a company, disable one, see
    /// across all of them. Empty = nobody, and the super-admin screen simply does not exist.
    ///
    /// IDs, not emails, on purpose. Emails are unique per tenant, not globally — `(TenantId, Email)`
    /// is the index — so any tenant's own admin could set their address to the operator's and, on
    /// their next login, carry a token that an email-based check would accept. An employee id cannot
    /// be taken by someone else.
    /// </summary>
    public string SuperAdminEmployeeIds { get; set; } = string.Empty;

    /// <summary>Parsed super-admin employee ids; unparseable entries are ignored rather than
    /// widening the check.</summary>
    public Guid[] SuperAdminIdList() => SuperAdminEmployeeIds
        .Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries)
        .Select(x => Guid.TryParse(x, out var id) ? id : (Guid?)null)
        .Where(x => x.HasValue)
        .Select(x => x!.Value)
        .ToArray();

    /// <summary>
    /// Comma-separated ids of the operators who are <c>Full</c> — the owner's own designation, kept in the same place
    /// as the allowlist that says who is an operator at all (audit 06.12.2026, SEC-032). An id named here holds Full
    /// whatever its profile row says, and the console's team screen cannot change it. Only ids that are ALSO in
    /// <see cref="SuperAdminEmployeeIds"/> count.
    ///
    /// Every other operator takes their role from the team screen, and one with no role yet gets the least the
    /// console offers — not Full, as it used to (see OperatorAccess.EffectiveRole). Left empty, NOBODY is Full by default
    /// (the owner's decision of 07.12.2026): until the owner's id is named here, the console only reads, unless a role
    /// row a Full operator gave earlier says Full. Set it before deploying; the start-up log warns while it is empty.
    /// </summary>
    public string FullOperatorEmployeeIds { get; set; } = string.Empty;

    /// <summary>Parsed <see cref="FullOperatorEmployeeIds"/>, restricted to the allowlist; unparseable entries are ignored.</summary>
    public Guid[] FullOperatorIdList()
    {
        var operators = SuperAdminIdList();
        return FullOperatorEmployeeIds
            .Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries)
            .Select(x => Guid.TryParse(x, out var id) ? id : (Guid?)null)
            .Where(x => x.HasValue && operators.Contains(x.Value))
            .Select(x => x!.Value)
            .Distinct()
            .ToArray();
    }

    /// <summary>Employee ids that may see the shared "Tapşırıqlar" board — a config allowlist, not a
    /// role. Include a person's id in EVERY tenant they log into (login is per-tenant, so the operator
    /// who is admin in one company and manager in another has a different id in each).</summary>
    public string TaskBoardEmployeeIds { get; set; } = string.Empty;

    public Guid[] TaskBoardIdList() => TaskBoardEmployeeIds
        .Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries)
        .Select(x => Guid.TryParse(x, out var id) ? id : (Guid?)null)
        .Where(x => x.HasValue)
        .Select(x => x!.Value)
        .ToArray();
}
