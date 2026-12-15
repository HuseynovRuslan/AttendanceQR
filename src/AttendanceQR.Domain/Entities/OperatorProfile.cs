namespace AttendanceQR.Domain.Entities;

/// <summary>What an operator may do. WHO is an operator at all is still the .env allowlist
/// (App__SuperAdminEmployeeIds) — becoming one requires a deploy. This only narrows an existing
/// operator's powers. Stored as int; values are stable, never renumber.</summary>
public enum OperatorRoleType
{
    /// <summary>Everything. Held by the operators the owner names in App:FullOperatorEmployeeIds and by those given it on
    /// the team screen — no longer by every operator without a profile row (SEC-032, see OperatorAccess.EffectiveRole).</summary>
    Full = 0,

    /// <summary>Read everything + help users (PIN reset / reactivate / revoke) + impersonate for support.
    /// Cannot create/disable companies, change plans/prices, broadcast, or manage the team.</summary>
    Support = 1,

    /// <summary>Read everything + record payments. Nothing else.</summary>
    Billing = 2,

    /// <summary>
    /// «Qrup rəhbəri» — the head of the CUSTOMER's group of companies, not an operator of this
    /// platform. Sees every company's attendance on one screen (the HQ board is the thing they ask
    /// for) and nothing else: no impersonation, no user management, no tenant changes, and — unlike
    /// every other role — no sight of the platform's own commercial data (plans, prices, invoices,
    /// the operator team, the operator audit log).
    ///
    /// It exists because the only cross-company view lived inside the OPERATOR console, so the only
    /// way to answer "I want to see all my companies" was to hand a customer the keys to the
    /// business: what each company pays, and the ability to act as anyone in any of them.
    /// </summary>
    GroupHead = 3,
}

/// <summary>
/// A per-operator role. GLOBAL (no tenant filter, like <see cref="SuperAdminAuditLog"/>): operators are a
/// platform concept, not a tenant's. One row per operator employee id. An allowlisted operator with NO row
/// used to be <see cref="OperatorRoleType.Full"/>; since SEC-032 they get the least role the console offers,
/// unless the owner names them Full in configuration (OperatorAccess.EffectiveRole). Nothing is Full by default —
/// not a missing row, and not a row created without a role (<see cref="Role"/> starts at the least role).
/// </summary>
public class OperatorProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The operator's Employee id (unique). Must also be in the .env allowlist to have any access.</summary>
    public Guid EmployeeId { get; set; }

    // The least role, not Full: a row somebody forgets to give a role must not be the one that hands out every power.
    // A CLR default only — the column has no database default, so this changes no migration.
    public OperatorRoleType Role { get; set; } = OperatorRoleType.GroupHead;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
