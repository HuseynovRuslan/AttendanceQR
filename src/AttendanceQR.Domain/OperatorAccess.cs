using AttendanceQR.Domain.Entities;

namespace AttendanceQR.Domain;

/// <summary>The distinct powers an operator role can hold. READS (dashboards, lists, health, audit) are
/// open to every operator and are not modelled here — only the mutating powers are gated.</summary>
public enum OperatorPermission
{
    /// <summary>Create / disable companies, change branding + plans + prices.</summary>
    ManageTenants,

    /// <summary>Record payments (mark a bill paid/unpaid).</summary>
    Billing,

    /// <summary>Help users back in: reset PIN, reactivate, revoke sessions.</summary>
    ManageUsers,

    /// <summary>Impersonate a tenant admin for support.</summary>
    Impersonate,

    /// <summary>Broadcast a platform-wide announcement.</summary>
    Announce,

    /// <summary>Set other operators' roles.</summary>
    ManageTeam,

    /// <summary>
    /// READ the platform's own commercial data: plans, prices, invoices, the operator team, the
    /// operator audit log.
    ///
    /// The only READ permission here, and it exists for one reason: every other read on /api/super is
    /// open to any operator, which was correct while every operator worked for the platform. GroupHead
    /// does not — they are the customer — so the business side needs a gate of its own. Attendance
    /// reads (the HQ board, tenant dashboards, staff) stay open: that is their own data.
    /// </summary>
    ViewBusiness,
}

/// <summary>The single place that maps an operator role to its powers. One switch, so a new endpoint's
/// gate and the panel's UI can never drift apart.</summary>
public static class OperatorAccess
{
    public static bool Allows(OperatorRoleType role, OperatorPermission perm) => role switch
    {
        OperatorRoleType.Full => true,
        OperatorRoleType.Support => perm is OperatorPermission.ManageUsers or OperatorPermission.Impersonate
                                        or OperatorPermission.ViewBusiness,
        OperatorRoleType.Billing => perm is OperatorPermission.Billing or OperatorPermission.ViewBusiness,
        // GroupHead: no mutation at all, and NOT ViewBusiness — the customer's own attendance only.
        _ => false,
    };

    /// <summary>The permissions a role holds — handed to the frontend (via /me) so it can hide the
    /// actions an operator can't perform, matching the server gate exactly.</summary>
    public static IReadOnlyList<OperatorPermission> PermissionsFor(OperatorRoleType role) =>
        AllPermissions.Where(p => Allows(role, p)).ToList();

    private static readonly OperatorPermission[] AllPermissions =
        (OperatorPermission[])Enum.GetValues(typeof(OperatorPermission));

    /// <summary>
    /// The role an allowlisted operator acts with (audit 06.12.2026, SEC-032), in this order:
    /// <list type="number">
    /// <item>named Full by the owner in configuration (<paramref name="namedFull"/>, App:FullOperatorEmployeeIds) — Full,
    /// whatever a profile row says, so nobody in the console can demote the owner;</item>
    /// <item>their profile row (the team screen);</item>
    /// <item>no row: the least the console offers, <see cref="OperatorRoleType.GroupHead"/> — the customers' attendance,
    /// no change to anything, none of the platform's commercial data.</item>
    /// </list>
    /// A row-less operator used to be Full: whoever was put on the allowlist held every power until somebody remembered to
    /// give them a role, and a profile row lost in a restore made its owner Full without a trace.
    ///
    /// Nothing is Full by default, not even while nobody is named (the owner's decision of 07.12.2026: «Full operator
    /// konfiqurasiyası olmadıqda avtomatik tam səlahiyyət verilməməlidir»). A server started without a name has no Full
    /// operator from configuration: the row-less operators read, and nobody changes anything until the owner's id is in
    /// App__FullOperatorEmployeeIds — the start-up log says so on every start (Program.cs). A Full ROW still counts: it is
    /// not a default but a role a Full operator gave on the team screen, written in the operator audit log.
    /// </summary>
    public static OperatorRoleType EffectiveRole(
        Guid operatorId,
        IReadOnlyDictionary<Guid, OperatorRoleType> profiledRoles,
        IReadOnlyCollection<Guid> namedFull)
    {
        if (namedFull.Contains(operatorId))
            return OperatorRoleType.Full;
        if (profiledRoles.TryGetValue(operatorId, out var role))
            return role;
        return OperatorRoleType.GroupHead;
    }

    /// <summary>
    /// Would setting <paramref name="changingId"/> to <paramref name="newRole"/> leave NO operator acting as Full? Only Full
    /// holds ManageTeam, so an empty Full set means nobody can ever change a role again — a lockout only a redeploy or
    /// DB edit could undo. Judged by <see cref="EffectiveRole"/> after the change, so a name in configuration counts. The
    /// team endpoint calls this under a serialized section so two concurrent demotions can't each see the other as
    /// still-Full and both proceed.
    /// </summary>
    public static bool WouldLeaveNoFull(
        IEnumerable<Guid> operatorIds,
        IReadOnlyDictionary<Guid, OperatorRoleType> profiledRoles,
        Guid changingId,
        OperatorRoleType newRole,
        IReadOnlyCollection<Guid>? namedFull = null)
    {
        var named = namedFull ?? Array.Empty<Guid>();
        var after = new Dictionary<Guid, OperatorRoleType>(profiledRoles) { [changingId] = newRole };
        return !operatorIds.Any(id => EffectiveRole(id, after, named) == OperatorRoleType.Full);
    }
}
