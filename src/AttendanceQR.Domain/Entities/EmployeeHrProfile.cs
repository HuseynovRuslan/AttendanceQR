using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Domain.Entities;

/// <summary>
/// What HR knows about a person beyond what attendance ever needed (HR Faza 1A, 29.12.2026) — one row per person,
/// made the first time somebody saves one. A company that never switched the HR module on
/// (<see cref="TenantFeatures.HrLeave"/>) has no rows, and its people are exactly as they were.
///
/// Not columns on <see cref="Employee"/>, on purpose: <c>EmployeeUpdateRequest</c> null-defaults every field it is not
/// handed, so every form that saves a person would have to carry these, and the first one that did not would wipe them.
///
/// What is NOT here, on purpose:
/// <list type="bullet">
/// <item>the hire and leaving dates — <see cref="Employee.HireDate"/> and <see cref="Employee.TerminationDate"/> are the
/// one source, never copied;</item>
/// <item>anything computed from them — the time at the company, the work year — worked out on every read
/// (Hr.EmploymentTimeline), so it can never go stale;</item>
/// <item>the personal facts a leave rule may later turn on (children, disability, identity numbers): when the leave
/// rules come (1B), what is kept is HR's determination — a category and until when it holds — not the facts behind it.</item>
/// </list>
/// </summary>
public class EmployeeHrProfile : ITenantScoped
{
    /// <summary>The person — and the key: one profile per person.</summary>
    public Guid EmployeeId { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>
    /// Service at previous employers, in years, months and days, as the document gives it. All three null: not known
    /// yet. All three set — zeros included — known: 0/0/0 says «no previous service», which is not the same as «nobody
    /// has looked». Kept exactly as entered and never added to the time at this company: how two stretches of service
    /// add up — and whether a month is thirty days — is a legal rule, not arithmetic (the owner, 29.12.2026).
    /// </summary>
    public short? PriorServiceYears { get; set; }
    public short? PriorServiceMonths { get; set; }
    public short? PriorServiceDays { get; set; }

    /// <summary>The document the prior service was read from. Set exactly when the prior service is known.</summary>
    public PriorServiceSource? PriorServiceSource { get; set; }

    /// <summary>Who confirmed the prior service — the account that saved it — and when. Cleared with it. The person is
    /// kept as a reference, not a name: a deleted account leaves the fact standing and the reference empty.</summary>
    public Guid? PriorServiceConfirmedById { get; set; }
    public DateTime? PriorServiceConfirmedAtUtc { get; set; }

    public Guid? UpdatedById { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>Optimistic concurrency: every save moves it on by one, and a save made against an older value is
    /// refused (409) — two admins with the same card open cannot silently overwrite each other.</summary>
    public int Version { get; set; }
}
