using System.Security.Cryptography;
using AttendanceQR.Api.Approvals;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Leaves;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Infrastructure.Services.Access;
using AttendanceQR.Application.Reporting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// The write access a branch Manager has — deliberately its OWN controller, not a widening of the
/// admin one.
///
/// AdminController is a single [Authorize(Roles="Admin")] over a dozen endpoints, several of them
/// company-wide (bulk import, reset-every-photo, delete). Punching manager-sized holes in it means
/// re-gating every method individually and getting all of them right forever; miss one and a manager
/// reaches a company-wide power. Keeping a separate surface means a manager can only ever do what is
/// written HERE, and every method here begins by proving the target sits in a location this manager
/// actually oversees.
///
/// Two things a manager can never do, enforced on every path below rather than trusted to the UI:
/// touch salary (they don't see it and can't set it), or create/promote anyone above Employee (no
/// role escalation). A stale UI cannot get around either — the server re-decides both.
/// </summary>
[ApiController]
[Authorize(Roles = "Manager")]
[Route("api/manager")]
public class ManagerController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IDailySummaryService _dailySummaryService;
    // Platform operators, by employee id — never a manager's to manage, whatever role or branch the
    // row happens to carry.
    private readonly Guid[] _operatorIds;
    // The approval flow's deployment switch. Null (the tests that build this desk by hand) reads as off.
    private readonly ApprovalOptions? _approvals;
    // The sign-in locks a PIN reset clears (LoginLockout.Forget). Null only in tests that build this desk by hand.
    private readonly ILoginLockoutStore? _lockout;

    private readonly TimeZoneInfo _zone;

    public ManagerController(AppDbContext db, IPasswordHasher passwordHasher, IDailySummaryService dailySummaryService,
        AppOptions appOptions, ApprovalOptions? approvals = null, ILoginLockoutStore? lockout = null)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _dailySummaryService = dailySummaryService;
        _operatorIds = appOptions.SuperAdminIdList();
        _zone = ScheduleRevisions.Zone(appOptions.TimeZone);
        _approvals = approvals;
        _lockout = lockout;
    }

    private Guid M15() => User.EmployeeId();

    /// <summary>The locations this manager oversees. Everything they may touch is filtered to this set.</summary>
    private Task<List<Guid>> ManagedLocationIdsAsync() =>
        LocationScopeRules.ManagedLocationIdsAsync(_db, M15(), HttpContext.RequestAborted);

    /// <summary>True when the location is one this manager oversees. The gate for creating/moving.</summary>
    private async Task<bool> ManagesLocationAsync(Guid locationId) =>
        (await ManagedLocationIdsAsync()).Contains(locationId);

    /// <summary>May the caller switch a person at <paramref name="locationId"/> off or back on — «employees.deactivate»
    /// over that branch. Answered by the same scope every list narrows by, so the tenant filter and the branch
    /// boundary hold exactly as they do there.</summary>
    private async Task<bool> MayDeactivateAsync(Guid locationId, CancellationToken ct) =>
        (await LocationScopeRules.ScopeAsync(_db, M15(), User.Role(), AccessPermissions.EmployeesDeactivate, ct))
        .Covers(locationId);

    /// <summary>
    /// The check-in exceptions a person carries are rights of their own, not part of «employees.create» or
    /// «employees.update»: «Səyyar» (<c>CanFieldCheckIn</c>) is «field_checkin.grant»; the person's own QR-free and
    /// GPS-wall settings and the photo exemption are «checkin_rules.override» (the photo exemption joined it on
    /// 2026-11-11, the owner's call — the catalogue has no key of its own for it). They are what decides how this
    /// person proves they are at work, so the profile form must not carry them past somebody who does not hold
    /// them — the Tabelçi template, for one, edits people and holds neither.
    ///
    /// Only what actually changes asks: on a new person the safe defaults (no field check-in, the branch's own
    /// rules, a photo taken) ask nothing, and an edit that sends the card's values back asks nothing — so a
    /// timekeeper still fixes a name or a shift. A change is asked for over the branch the person is at AND the
    /// one they are going to, as the deactivation right is (<see cref="MayDeactivateAsync"/>). Answered by the
    /// same scope every list narrows by: in Legacy and Shadow that is the manager's own branches, which every
    /// path into this controller is already held to — so for today's managers nothing changes.
    /// </summary>
    /// <returns>A refusal (403, nothing written), or null to go on.</returns>
    private async Task<IActionResult?> CheckInExceptionsRefusalAsync(
        Employee? current, ManagerEmployeeRequest request, CancellationToken ct)
    {
        var fieldChanged = request.CanFieldCheckIn != (current?.CanFieldCheckIn ?? false);
        var rulesChanged = request.QrlessCheckInOverride != current?.QrlessCheckInOverride
                           || request.RequireGeofenceOverride != current?.RequireGeofenceOverride
                           || request.PhotoExempt != (current?.PhotoExempt ?? false);
        if (!fieldChanged && !rulesChanged)
            return null;

        Guid[] branches = current is null || current.LocationId == request.LocationId
            ? [request.LocationId]
            : [current.LocationId, request.LocationId];
        async Task<bool> HoldsAsync(string permission)
        {
            var scope = await LocationScopeRules.ScopeAsync(_db, M15(), User.Role(), permission, ct);
            return branches.All(scope.Covers);
        }

        if (fieldChanged && !await HoldsAsync(AccessPermissions.FieldCheckInGrant))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "FieldCheckInNotAllowed" });
        if (rulesChanged && !await HoldsAsync(AccessPermissions.CheckInRulesOverride))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "CheckInRulesNotAllowed" });
        return null;
    }

    /// <summary>
    /// THE authorization decision for a manager acting ON another account — every mutating
    /// per-employee endpoint below (profile edit, PIN reset, leaves) goes through here and nowhere
    /// else, so the rule cannot drift between endpoints.
    ///
    /// A manager may manage someone only if ALL of these hold, decided from the DB row, never from
    /// anything the client sent:
    ///   • same tenant — enforced by the global query filter on Employees (fail-closed);
    ///   • the target sits in a branch this manager oversees (their ManagedLocations set);
    ///   • the target's Role is Employee — NEVER an Admin, another Manager, or the manager themself.
    ///     Admins and managers also have a LocationId (where they clock in), so branch membership
    ///     alone once made them valid targets: a manager could change an admin's email/phone or
    ///     reset their PIN and read the temp PIN — a takeover, and with it role escalation.
    ///
    /// Outside the manager's reach (other branch, other tenant, nonexistent) → <paramref name="outOfScope"/>
    /// (default 404), so a manager cannot even probe for who exists elsewhere. Inside their branch but
    /// wrong role (admin/self) → 403, with no state touched and nothing sensitive returned.
    ///
    /// Since 2026-09-18 (the owner's call) a fellow MANAGER at one of these branches qualifies too — see
    /// <see cref="IsColleague"/>. Never an admin, never the caller, never another branch's manager.
    /// </summary>
    private async Task<(Employee? Employee, IActionResult? Error)> ManageableEmployeeAsync(
        Guid id, IActionResult? outOfScope = null)
    {
        var result = await LegacyManageableEmployeeAsync(id, outOfScope);
        return await DecideAsync(ShadowRules.ManageableEmployee, id, result);
    }

    private async Task<(Employee? Employee, IActionResult? Error)> LegacyManageableEmployeeAsync(
        Guid id, IActionResult? outOfScope)
    {
        var managed = await ManagedLocationIdsAsync();
        var target = await _db.Employees.FirstOrDefaultAsync(
            e => e.Id == id && managed.Contains(e.LocationId), HttpContext.RequestAborted);
        if (target is null)
            return (null, outOfScope ?? NotFound(new { error = "EmployeeNotFound" }));
        if (IsColleague(target, managed))
            return (target, null);
        if (target.Role != EmployeeRole.Employee || target.Id == M15())
            return (null, StatusCode(StatusCodes.Status403Forbidden, new { error = "ManagerCannotManageRole" }));
        // A platform operator can sit inside a tenant as an ordinary Employee row. Role and branch
        // would both pass above, and reset-pin hands back the plaintext — so without this a manager
        // could take an operator's credentials. Belt to the same suspenders AdminController wears.
        if (_operatorIds.Contains(target.Id))
            return (null, StatusCode(StatusCodes.Status403Forbidden, new { error = "CannotManageOperator" }));
        return (target, null);
    }

    /// <summary>
    /// Who a manager may hand a new PIN or a new login number: ANY plain employee in the company — not
    /// only the people at their own branches — and a fellow MANAGER at one of their own branches (the
    /// owner narrowed the managers on 2026-09-18: «qıraq filialların menecerlərini görməməlidir»).
    ///
    /// Wider than <see cref="ManageableEmployeeAsync"/> on purpose, and for these two actions only. The
    /// owner asked for it outright (2026-09-14): a manager whose colleague has lost a phone or forgotten a
    /// PIN at seven in the morning cannot wait for the one admin, and an area nobody manages — 130 people
    /// that day — left its staff with nobody at all who could help. Everything else about an account —
    /// the branch, the shift, switching it off — stays behind the branch rule.
    ///
    /// It knowingly re-opens part of what 2026-08-08 closed: a manager who resets a PEER's PIN is handed
    /// that PIN and could sign in as the peer. Two things keep that from becoming a quiet takeover:
    ///   • never an ADMIN, a platform operator or the caller — the escalation cases stay shut, and the
    ///     roles are an explicit allowlist, so a role added later is refused rather than let in;
    ///   • every use is written to the audit log against the account it changed, naming who did it.
    /// </summary>
    private async Task<(Employee? Employee, IActionResult? Error)> CredentialTargetAsync(Guid id)
    {
        var result = await LegacyCredentialTargetAsync(id);
        return await DecideAsync(ShadowRules.CredentialTarget, id, result);
    }

    private async Task<(Employee? Employee, IActionResult? Error)> LegacyCredentialTargetAsync(Guid id)
    {
        var target = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id, HttpContext.RequestAborted);
        if (target is null)
            return (null, NotFound(new { error = "EmployeeNotFound" }));
        // A fellow manager only at one of the caller's OWN branches (the owner, 2026-09-18: «qıraq
        // filialların menecerlərini görməməlidir»). Another branch's manager reads as not found — the
        // same answer as somebody who does not exist, so the desk cannot be used to probe for them.
        // Plain staff stay company-wide: that is what 2026-09-14 was for.
        if (target.Role == EmployeeRole.Manager && target.Id != M15()
            && !(await ManagedLocationIdsAsync()).Contains(target.LocationId))
            return (null, NotFound(new { error = "EmployeeNotFound" }));
        if (target.Role is not (EmployeeRole.Employee or EmployeeRole.Manager) || target.Id == M15())
            return (null, StatusCode(StatusCodes.Status403Forbidden, new { error = "ManagerCannotManageRole" }));
        if (_operatorIds.Contains(target.Id))
            return (null, StatusCode(StatusCodes.Status403Forbidden, new { error = "CannotManageOperator" }));
        return (target, null);
    }

    /// <summary>
    /// A fellow manager this caller may act on: Role == Manager, clocking in at one of the caller's OWN
    /// branches, not the caller, not a platform operator. The owner's call (2026-09-18): the colleague
    /// standing next to them, whose missed check-out, day off or «qayıb» used to wait for the one admin.
    ///
    /// Branch-bound on purpose. A first cut reached every manager in the company and the owner said no
    /// within the hour: another branch's managers are neither to be edited nor seen. An ADMIN is never
    /// a colleague — that is the 2026-08-08 takeover, still shut.
    /// </summary>
    private bool IsColleague(Employee e, List<Guid> managed) =>
        e.Role == EmployeeRole.Manager && e.Id != M15() && !_operatorIds.Contains(e.Id)
        && managed.Contains(e.LocationId);

    /// <summary>Records who changed whose credentials — the other half of <see cref="CredentialTargetAsync"/>.</summary>
    private async Task AuditCredentialChangeAsync(Employee target, string what)
    {
        var me = M15();
        var myName = await _db.Employees.Where(e => e.Id == me).Select(e => e.FullName)
            .FirstOrDefaultAsync(HttpContext.RequestAborted);
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = target.Id,
            EventType = AuditEventType.CredentialChangedByManager,
            Reason = $"{what} — menecer {myName ?? "?"} ({me})",
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });
    }

    private static string? Tail(string? phone) =>
        string.IsNullOrEmpty(phone) ? null : phone.Length <= 4 ? phone : phone[^4..];

    /// <summary>The model's per-row answers in a company switched to Enforced; null anywhere else (see EnforcedRows).</summary>
    private Task<EnforcedRows?> EnforcedRowsAsync() =>
        EnforcedRows.LoadAsync(_db, M15(), HttpContext.RequestAborted);

    /// <summary>
    /// Who a LEAVE may be filed for: anyone at this manager's own branches, including a fellow manager
    /// or an admin who works there, plus the manager THEMSELVES.
    ///
    /// Deliberately wider than <see cref="ManageableEmployeeAsync"/>. That gate's Role==Employee rule
    /// exists to stop a manager reaching a PEER's or an ADMIN's ACCOUNT — the branch-only PIN takeover
    /// of 2026-08-08 — and it still guards the only two endpoints that can take an account over: the
    /// employee edit and reset-pin. Filing an absence is not one of them. It turns one day from Qayıb
    /// into İcazə; it touches no PIN, no device binding and no role, every row carries
    /// <c>CreatedByEmployeeId</c>, and an admin can see and delete any of them.
    ///
    /// Applied here, the account rule only produced this: a company with two managers had neither able
    /// to record the other's holiday, so the days counted against them as unexcused absence until an
    /// admin got round to entering it by hand. Self was carved out for exactly that reason; the peer
    /// case is the same problem one person over.
    ///
    /// Platform operators stay out. Their row exists to support the tenant, not to be rostered in it.
    /// </summary>
    private async Task<(Employee? Employee, IActionResult? Error)> LeaveSubjectAsync(
        Guid id, IActionResult outOfScope)
    {
        var result = await LegacyLeaveSubjectAsync(id, outOfScope);
        return await DecideAsync(ShadowRules.LeaveSubject, id, result);
    }

    /// <summary>
    /// Today's manager-desk answer, given to the company's mode. In Legacy and Shadow it is returned as it is
    /// (Shadow records a disagreement). In a company switched to Enforced the permission model's answer is the
    /// one that counts (Phase 5): a «no» where today said yes is refused, a «yes» where today said no loads the
    /// person — a timekeeper who is plain staff by today's role reaches their own branches' people.
    /// </summary>
    private async Task<(Employee? Employee, IActionResult? Error)> DecideAsync(
        string rule, Guid targetId, (Employee? Employee, IActionResult? Error) today)
    {
        var legacy = today.Employee is not null;
        var decided = _db.AuthzObserver is { } observer
            ? await observer.DecideScopeAsync(_db, rule, M15(), User.Role(), targetId, legacy, HttpContext.RequestAborted)
            : legacy;
        if (decided == legacy)
            return today;
        if (!decided)
            return (null, StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" }));
        var target = await _db.Employees.FirstOrDefaultAsync(e => e.Id == targetId, HttpContext.RequestAborted);
        return target is null ? (null, NotFound(new { error = "EmployeeNotFound" })) : (target, null);
    }

    private async Task<(Employee? Employee, IActionResult? Error)> LegacyLeaveSubjectAsync(
        Guid id, IActionResult outOfScope)
    {
        if (id == M15())
        {
            var self = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id, HttpContext.RequestAborted);
            return self is null ? (null, outOfScope) : (self, null);
        }

        var managed = await ManagedLocationIdsAsync();
        var target = await _db.Employees.FirstOrDefaultAsync(
            e => e.Id == id && managed.Contains(e.LocationId), HttpContext.RequestAborted);
        if (target is null)
            return (null, outOfScope);
        if (_operatorIds.Contains(target.Id))
            return (null, StatusCode(StatusCodes.Status403Forbidden, new { error = "CannotManageOperator" }));
        return (target, null);
    }

    /// <summary>
    /// <see cref="LeaveSubjectAsync"/> asked again once the people's locks are held (HR Faza 0D; ILeaveSubjects
    /// .StillAllowedAsync): of <paramref name="ids"/>, whom this manager may file a leave for, or remove one of, now. The
    /// gate answered before the request waited at the locks — as long as another request about the same person ran — and
    /// a person moved to another branch or company, a branch taken off this manager, or this manager demoted or switched
    /// off in that wait is not acted on with the reach of before.
    ///
    /// Everything is read afresh and untracked: the company's mode, this manager's row and branches or assignments, each
    /// person's branch. Nothing comes from what the gate loaded or the permission model cached (its mode for 30 s, its
    /// assignments and people's branches for the request). Read-only: Shadow recorded its comparison at the gate, and
    /// nothing is written inside the transaction from here. Only ever narrows the gate's answer: it is asked about the
    /// people the gate let through, and nobody else.
    ///
    /// The gate's rule, mode by mode. Legacy and Shadow: still a Manager, active, in an active company — the facts the
    /// token was checked against when the request began, a role change bumping its version — and the person is this
    /// manager or at one of their branches and not an operator (<see cref="LeaveSubjects"/>). Enforced: active, in an
    /// active company, and the permission model's LeaveSubject over the live assignments, the answer
    /// <see cref="DecideAsync"/> lets decide there. Without the model's observer the desk decides by today's rule
    /// whatever the company's mode, as <see cref="DecideAsync"/> does.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> LeaveSubjectsNowAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var self = M15();
        var caller = await _db.Employees.AsNoTracking()
            .Where(e => e.Id == self)
            .Select(e => new
            {
                e.Role,
                e.IsActive,
                CompanyActive = _db.Tenants.Any(t => t.Id == e.TenantId && t.IsActive),
                Mode = _db.Tenants.Where(t => t.Id == e.TenantId).Select(t => t.AuthzMode).FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);
        if (caller is not { IsActive: true, CompanyActive: true })
            return new HashSet<Guid>();

        if (_db.AuthzObserver is { } observer && caller.Mode == AuthzMode.Enforced)
        {
            var graph = await AccessGraph.LoadAsync(_db, ct);
            var homes = await _db.Employees.AsNoTracking()
                .Where(e => ids.Contains(e.Id) || e.Id == self)
                .Select(e => new { e.Id, e.LocationId })
                .ToDictionaryAsync(e => e.Id, e => e.LocationId, ct);
            Guid? callerHome = homes.TryGetValue(self, out var own) ? own : null;
            return ids.Where(id => homes.TryGetValue(id, out var home)
                    && ShadowRules.Decide(ShadowRules.LeaveSubject, graph.For(self), id, home, graph.For(id),
                        observer.OperatorIds.Contains(id), callerHome))
                .ToHashSet();
        }

        if (caller.Role != EmployeeRole.Manager)
            return new HashSet<Guid>();
        var managed = await _db.ManagedLocations.AsNoTracking()
            .Where(m => m.EmployeeId == self)
            .Select(m => m.LocationId)
            .ToListAsync(ct);
        return (await LeaveSubjects(_db.Employees.AsNoTracking().Where(e => ids.Contains(e.Id)), managed, self, _operatorIds)
            .Select(e => e.Id)
            .ToListAsync(ct)).ToHashSet();
    }

    /// <summary>Everyone this manager may file a leave for — the predicate behind both the picker and
    /// the list, kept in one place so the three surfaces cannot drift apart (a name that can be filed
    /// against but not listed reads as a bug, and a row listed but not deletable reads as a worse one).</summary>
    private static IQueryable<Employee> LeaveSubjects(IQueryable<Employee> source, List<Guid> managed, Guid self, Guid[] operatorIds)
        => source.Where(e => (managed.Contains(e.LocationId) && !operatorIds.Contains(e.Id)) || e.Id == self);

    // --- reference data (for the manager's own forms) ---------------------------

    // GET /api/manager/employee-branches — the branches the staff screen offers: every branch the caller sees
    // people at, each saying whether a person may be ADDED there and MOVED there by this caller. The same scope
    // CreateEmployee and UpdateEmployee then check (ManagesLocationAsync under «employees.create» /
    // «employees.update»), so the form never offers a branch the save refuses.
    //
    // Why not /locations: that one is the branch list itself and asks «locations.view». A Tabelçi does not
    // hold it — by design, their role is people, not sites — and the staff form read its branches from there,
    // so «İşçi əlavə et» sat disabled for every Tabelçi (E2E, 2026-10-17). Handing them «locations.view» to fix
    // it would open the branches screen as well. This answers with ids and names of their own area only.
    [Permission(AccessPermissions.EmployeesView, Twin = true)]
    [HttpGet("employee-branches")]
    public async Task<IActionResult> EmployeeBranches()
    {
        var ct = HttpContext.RequestAborted;
        var seen = await ManagedLocationIdsAsync();
        var create = await LocationScopeRules.ScopeAsync(_db, M15(), User.Role(), AccessPermissions.EmployeesCreate, ct);
        var move = await LocationScopeRules.ScopeAsync(_db, M15(), User.Role(), AccessPermissions.EmployeesUpdate, ct);
        var rows = await _db.Locations
            .Where(l => seen.Contains(l.Id))
            .OrderBy(l => l.Name)
            .Select(l => new { l.Id, l.Name })
            .ToListAsync(ct);
        return Ok(rows.Select(l => new { id = l.Id, name = l.Name, canCreate = create.Covers(l.Id), canMove = move.Covers(l.Id) }));
    }

    // GET /api/manager/locations — the branches this manager may file against, for dropdowns.
    [Permission(AccessPermissions.LocationsView, Twin = true)]
    [HttpGet("locations")]
    public async Task<IActionResult> Locations()
    {
        var managed = await ManagedLocationIdsAsync();
        var rows = await _db.Locations
            .Where(l => managed.Contains(l.Id))
            .OrderBy(l => l.Name)
            .Select(l => new { id = l.Id, name = l.Name })
            .ToListAsync(HttpContext.RequestAborted);
        return Ok(rows);
    }

    // GET /api/manager/positions — the job-title catalogue, read-only (managers pick, admins curate).
    [Permission(AccessPermissions.EmployeesView, Twin = true)]
    [HttpGet("positions")]
    public async Task<IActionResult> Positions()
    {
        var rows = await _db.JobPositions
            .OrderBy(p => p.Name)
            .Select(p => new { name = p.Name })
            .ToListAsync(HttpContext.RequestAborted);
        return Ok(rows);
    }

    // GET /api/manager/schedules — the named shifts, read-only. A manager assigns people to a shift
    // but does not define them; the hours a company runs on are an admin decision.
    [Permission(AccessPermissions.SchedulesView, Twin = true)]
    [HttpGet("schedules")]
    public async Task<IActionResult> Schedules()
    {
        var rows = await _db.Schedules.Templates()
            .OrderBy(sc => sc.Name)
            .Select(sc => new
            {
                id = sc.Id,
                name = sc.Name,
                locationId = sc.LocationId,
                // Resolved here rather than left to the screen: without it every shift read «bütün
                // şirkət» on the manager's list — including the ones pinned to their own branch — and
                // a manager comparing two branches' rotas was told they were all the same shift.
                locationName = _db.Locations.Where(l => l.Id == sc.LocationId).Select(l => l.Name).FirstOrDefault(),
                shiftStart = sc.ShiftStart.ToString("HH:mm"),
                shiftEnd = sc.ShiftEnd.ToString("HH:mm"),
                // The second stretch of a split day. The manager cannot SET it — that stays with the
                // admin — but they must be able to SEE it: this is the screen the «əlavə qüvvə» crew's
                // shift is read from, and without these the 22:00–07:00 half is invisible, so the
                // shift reads as an ordinary morning that ends at eleven.
                secondShiftStart = sc.SecondShiftStart != null ? sc.SecondShiftStart.Value.ToString("HH:mm") : null,
                secondShiftEnd = sc.SecondShiftEnd != null ? sc.SecondShiftEnd.Value.ToString("HH:mm") : null,
                isSplit = sc.SecondShiftStart != null && sc.SecondShiftEnd != null,
                lateThresholdMinutes = sc.LateThresholdMinutes,
                workDaysMask = sc.WorkDaysMask,
                workCycleDays = sc.WorkCycleDays,
                workCycleOnDays = sc.WorkCycleOnDays,
                workCycleAnchor = sc.WorkCycleAnchor,
                isOvernight = sc.ShiftEnd < sc.ShiftStart,
                // The raw column: DayHours.Parse cannot run inside the SQL projection, so it is
                // turned into the map below, once the rows are in memory.
                dayHoursSpec = sc.DayHours,
                // «Elastik qrafik» — sent so the manager's form can show it and round-trip it; their save sends
                // no mode, which the server reads as «unchanged» (ScheduleFlexibility).
                isFlexible = sc.IsFlexible,
                flexibleNormMinutes = sc.FlexibleNormMinutes,
                flexibleNormWeekly = sc.FlexibleNormPeriod == FlexibleNormPeriod.Week,
            })
            .ToListAsync(HttpContext.RequestAborted);

        // Sent back so the form can round-trip them. Without this the manager's edit screen loads a
        // shift with no per-day hours, and saving it — changing nothing — quietly wipes the ones the
        // admin set.
        var shaped = rows.Select(r => new
        {
            r.id, r.name, r.locationId, r.locationName, r.shiftStart, r.shiftEnd,
            r.secondShiftStart, r.secondShiftEnd, r.isSplit,
            r.lateThresholdMinutes, r.workDaysMask,
            r.workCycleDays, r.workCycleOnDays, r.workCycleAnchor, r.isOvernight,
            r.isFlexible, r.flexibleNormMinutes,
            flexibleNormPeriod = r.flexibleNormWeekly ? "week" : "day",
            dayHours = DayHours.Parse(r.dayHoursSpec).ToDictionary(
                kv => ((int)kv.Key).ToString(),
                kv => new { start = kv.Value.Start.ToString(@"HH\:mm"), end = kv.Value.End.ToString(@"HH\:mm") }),
        });
        return Ok(shaped);
    }

    // POST /api/manager/schedules — a manager may define a shift. They are the person who knows what
    // hours their crews actually work; the whole reason the old library drifted from reality is that
    // only an admin could correct it.
    //
    // Shifts are company-wide, not branch-scoped, so a new one simply joins the list.
    [Permission(AccessPermissions.SchedulesManage, Twin = true)]
    [HttpPost("schedules")]
    public async Task<IActionResult> CreateSchedule([FromBody] ScheduleRequest request)
    {
        if (!TryParseSchedule(request, out var start, out var end, out var error))
            return BadRequest(new { error });

        var schedule = new Schedule
        {
            Name = request.Name.Trim(),
            ShiftStart = start,
            ShiftEnd = end,
            LateThresholdMinutes = request.LateThresholdMinutes,
            WorkDaysMask = request.WorkDaysMask,
        };
        if (WorkCycle.Apply(schedule, request.WorkCycleDays, request.WorkCycleOnDays, request.WorkCycleAnchor) is { } cycleError)
            return BadRequest(new { error = cycleError });

        if (ScheduleDayHours.Apply(schedule, request.DayHours) is { } dayHoursError)
            return BadRequest(new { error = dayHoursError });
        if (ScheduleFlexibility.Apply(schedule, request) is { } flexibleError)
            return BadRequest(new { error = flexibleError });

        _db.Schedules.Add(schedule);
        ScheduleFlexibility.AuditIfChanged(_db, null, schedule, User.EmployeeId(), HttpContext.Connection.RemoteIpAddress?.ToString());
        await _db.SaveChangesAsync(HttpContext.RequestAborted);
        return Ok(new { id = schedule.Id });
    }

    // PUT /api/manager/schedules/{id} — allowed only while every employee on the shift is one of this
    // manager's own. A shift is shared company-wide, and editing its hours re-judges past days for
    // everyone on it — so changing one that another branch depends on would move somebody else's pay.
    [Permission(AccessPermissions.SchedulesManage, Twin = true)]
    [HttpPut("schedules/{id:guid}")]
    public async Task<IActionResult> UpdateSchedule(Guid id, [FromBody] ScheduleRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var schedule = await _db.Schedules.Templates().FirstOrDefaultAsync(sc => sc.Id == id, ct);
        if (schedule is null)
            return NotFound(new { error = "ScheduleNotFound" });
        if (!TryParseSchedule(request, out var start, out var end, out var error))
            return BadRequest(new { error });
        var before = ShiftResolver.Snapshot(schedule);
        if (await HasOutsideUseAsync(id))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "ScheduleUsedOutsideBranch" });

        schedule.Name = request.Name.Trim();
        schedule.ShiftStart = start;
        schedule.ShiftEnd = end;
        schedule.LateThresholdMinutes = request.LateThresholdMinutes;
        schedule.WorkDaysMask = request.WorkDaysMask;
        if (WorkCycle.Apply(schedule, request.WorkCycleDays, request.WorkCycleOnDays, request.WorkCycleAnchor) is { } cycleError)
            return BadRequest(new { error = cycleError });

        if (ScheduleDayHours.Apply(schedule, request.DayHours) is { } dayHoursError)
            return BadRequest(new { error = dayHoursError });
        if (ScheduleFlexibility.Apply(schedule, request) is { } flexibleError)
            return BadRequest(new { error = flexibleError });

        var zone = _zone;
        await ScheduleRevisions.KeepAsync(_db, schedule, before, ScheduleRevisions.Today(zone), zone, ct);
        ScheduleFlexibility.AuditIfChanged(_db, before, schedule, User.EmployeeId(), HttpContext.Connection.RemoteIpAddress?.ToString());
        await _db.SaveChangesAsync(ct);
        return Ok(new { id = schedule.Id });
    }

    // DELETE /api/manager/schedules/{id} — only while nobody at all is on it. Same rule the admin
    // path uses: without a foreign key, deleting a shift in use drops those employees back to their
    // branch's hours, which changes how their pay is worked out.
    [Permission(AccessPermissions.SchedulesManage, Twin = true)]
    [HttpDelete("schedules/{id:guid}")]
    public async Task<IActionResult> DeleteSchedule(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var schedule = await _db.Schedules.Templates().FirstOrDefaultAsync(sc => sc.Id == id, ct);
        if (schedule is null)
            return NotFound(new { error = "ScheduleNotFound" });

        var assigned = await _db.Employees.CountAsync(e => e.ScheduleId == id, ct);
        if (assigned > 0)
            return Conflict(new { error = "ScheduleInUse", employeeCount = assigned });
        // A shift still written on a day ahead in somebody's plan would leave that day pointing at nothing —
        // it would quietly fall back to the person's own shift. Refused with the count, like a shift in use.
        var today = ScheduleRevisions.Today(_zone);
        var planned = await _db.ShiftOverrides.CountAsync(o => o.ScheduleId == id && o.Date >= today, ct);
        if (planned > 0)
            return Conflict(new { error = "ScheduleInPlan", dayCount = planned });

        _db.Schedules.Remove(schedule);
        await _db.SaveChangesAsync(ct);
        return Ok(new { deleted = id });
    }

    /// <summary>True when anyone beyond this manager's reach is on the shift — another branch, OR a
    /// same-branch admin/manager. Editing a shift re-judges past days for everyone on it (hours decide
    /// pay), so the same Role==Employee boundary that guards account edits guards this indirect write:
    /// without it a manager could move an admin's pay by editing the shift the admin sits on.</summary>
    private async Task<bool> HasOutsideUseAsync(Guid scheduleId)
    {
        var managed = await ManagedLocationIdsAsync();
        return await _db.Employees.AnyAsync(
            e => e.ScheduleId == scheduleId
                 && !(managed.Contains(e.LocationId) && e.Role == EmployeeRole.Employee),
            HttpContext.RequestAborted);
    }

    /// <summary>Shift-field validation, identical to the admin path's.</summary>
    private static bool TryParseSchedule(ScheduleRequest r, out TimeOnly start, out TimeOnly end, out string? error)
    {
        start = default; end = default; error = null;
        if (string.IsNullOrWhiteSpace(r.Name)) { error = "NameRequired"; return false; }
        if (ScheduleFlexibility.HoursOptional(r)) { start = new TimeOnly(0, 0); end = new TimeOnly(23, 59); return true; }
        if (!TimeOnly.TryParse(r.ShiftStart, out start)) { error = "ShiftStartInvalid"; return false; }
        if (!TimeOnly.TryParse(r.ShiftEnd, out end)) { error = "ShiftEndInvalid"; return false; }
        if (r.LateThresholdMinutes < 0) { error = "LateThresholdNegative"; return false; }
        return true;
    }

    // --- employees --------------------------------------------------------------

    // GET /api/manager/employees — the manager's own branches' staff. No salary field is projected —
    // it is not merely hidden in the UI, it never leaves the server for a manager. Only Role==Employee
    // rows: this list feeds the manager's edit/reset-PIN surface, and admins/managers who merely clock
    // in at the branch are not the manager's to manage (ManageableEmployeeAsync refuses them anyway),
    // so listing them would only leak their contact details behind buttons that 403.
    [Permission(AccessPermissions.EmployeesView, Twin = true)]
    [HttpGet("employees")]
    public async Task<IActionResult> Employees([FromQuery] bool includeSelf = false)
    {
        // includeSelf is for the LEAVE form only: a manager may file their own absence (see
        // LeaveSubjectAsync), so that one screen needs their own row in the picker. Off by default, and
        // it can only ever add the caller's OWN row — never a peer's.
        var self = M15();
        var managed = await ManagedLocationIdsAsync();
        var operatorIds = _operatorIds;
        var locationNames = await _db.Locations
            .Where(l => managed.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, HttpContext.RequestAborted);

        // Everyone at the manager's branches, not just plain staff.
        //
        // It returned Role == Employee only, so a two-manager site showed each of them a roster their
        // colleague was missing from — and the same filter fed the leave picker, which is why filing
        // leave for another manager looked impossible when the endpoint had allowed it all along.
        //
        // Seeing is not acting, and the two boundaries stay apart: this is the SEE rule (their
        // branches, any role), the same one the boards and the profile card already use. What a
        // manager may CHANGE is still decided per write by ManageableEmployeeAsync — their branch AND
        // plain staff — which is the 2026-08-08 line and is untouched here.
        var rows = await _db.Employees
            .Where(e => managed.Contains(e.LocationId) || (includeSelf && e.Id == self))
            .OrderBy(e => e.FullName)
            .Select(e => new
            {
                id = e.Id,
                isSelf = e.Id == self,
                // Whether this row may be acted on — the screen greys out what it cannot change, and
                // the single-card endpoint answers the same question the same way.
                // Plain staff and — since 2026-09-18 — a fellow manager, both at these branches only.
                manageable = (e.Role == EmployeeRole.Employee || (e.Role == EmployeeRole.Manager && !operatorIds.Contains(e.Id)))
                             && e.Id != self && managed.Contains(e.LocationId),
                isColleague = e.Role != EmployeeRole.Employee && e.Id != self,
                fullName = e.FullName,
                firstName = e.FirstName,
                lastName = e.LastName,
                fatherName = e.FatherName,
                position = e.Position,
                paperEmployer = e.PaperEmployer,
                paperSite = e.PaperSite,
                // A colleague's phone and e-mail are half their login credentials, and the review
                // caught exactly this on the single card in the morning. Widening the roster must not
                // reopen it, so contact details ride only on rows this manager may act on.
                phoneNumber = (e.Role != EmployeeRole.Admin && !operatorIds.Contains(e.Id)) || e.Id == self ? e.PhoneNumber : null,
                email = (e.Role != EmployeeRole.Admin && !operatorIds.Contains(e.Id)) || e.Id == self ? e.Email : null,
                locationId = e.LocationId,
                birthDate = e.BirthDate,
                birthYear = e.BirthYear,
                workStart = e.WorkStart == null ? null : e.WorkStart.Value.ToString("HH:mm"),
                workEnd = e.WorkEnd == null ? null : e.WorkEnd.Value.ToString("HH:mm"),
                scheduleId = e.ScheduleId,
                workCycleDays = e.WorkCycleDays,
                workCycleOnDays = e.WorkCycleOnDays,
                workCycleAnchor = e.WorkCycleAnchor,
                photoExempt = e.PhotoExempt,
                canFieldCheckIn = e.CanFieldCheckIn,
                qrlessCheckInOverride = e.QrlessCheckInOverride,
                requireGeofenceOverride = e.RequireGeofenceOverride,
                // Not settable through the per-employee edit — ManagerEmployeeRequest carries it but
                // UpdateEmployee never assigns it — and granted only through the bulk action below,
                // which narrows to this manager's own branches' plain staff. Projected because their
                // screen counts and displays it.
                canShareDevice = e.CanShareDevice,
                isActive = e.IsActive,
                activated = e.ActivatedAtUtc != null,
            })
            .ToListAsync(HttpContext.RequestAborted);

        var enforced = await EnforcedRowsAsync();
        // «employees.deactivate», asked once for the whole list — the scope MayDeactivateAsync asks per person, so
        // the row and the single card give the same answer. The roster did not send it at all, so the row's menu
        // could not offer «Deaktiv et» and the only way to switch somebody off was a dropdown at the bottom of
        // the edit form.
        var deactivateScope = await LocationScopeRules.ScopeAsync(
            _db, self, User.Role(), AccessPermissions.EmployeesDeactivate, HttpContext.RequestAborted);
        bool Manageable(Guid id, Guid locationId, bool legacy) =>
            enforced?.Allows(ShadowRules.ManageableEmployee, id, locationId) ?? legacy;
        return Ok(rows.Select(r => new
        {
            r.id, r.isSelf,
            manageable = Manageable(r.id, r.locationId, r.manageable),
            // Plain staff only: a fellow manager or an admin is switched off by an admin (CannotDeactivateManager),
            // a platform operator never by a manager (CannotManageOperator) — UpdateEmployee refuses all three.
            deactivatable = Manageable(r.id, r.locationId, r.manageable) && !r.isColleague && !operatorIds.Contains(r.id)
                            && deactivateScope.Covers(r.locationId),
            r.isColleague, r.fullName, r.firstName, r.lastName, r.fatherName, r.position, r.paperEmployer, r.paperSite,
            phoneNumber = enforced is null || enforced.SeesContacts(r.id, r.locationId) ? r.phoneNumber : null,
            email = enforced is null || enforced.SeesContacts(r.id, r.locationId) ? r.email : null,
            r.locationId,
            locationName = locationNames.GetValueOrDefault(r.locationId, ""),
            r.birthDate, r.birthYear, r.workStart, r.workEnd, r.photoExempt, r.canFieldCheckIn,
            // Was projected above and then dropped here, so the manager's screen counted zero however
            // many people had it and the "take it back" button computed an empty set and did nothing.
            r.canShareDevice,
            // Dropped here the same way until 2026-10-15 — and these two the edit form sends back as it
            // got them, so every save from the roster sent null and quietly put the person back on
            // their branch's QR-less and GPS rules. A test now holds every field the form round-trips.
            r.qrlessCheckInOverride, r.requireGeofenceOverride,
            r.isActive, r.activated,
            r.scheduleId, r.workCycleDays, r.workCycleOnDays, r.workCycleAnchor,
        }));
    }

    /// <summary>
    /// ONE employee at one of this manager's branches — what the profile screen needs.
    ///
    /// The admin profile page fetches the whole company and picks the row out of it, which is fine for
    /// an admin and impossible for a manager: that list is unscoped and carries <c>monthlySalary</c>.
    /// This is the same projection as the manager roster, one row, so the profile screen can be shared
    /// without the salary ever leaving the server.
    ///
    /// Uses the SEE boundary, not the ACT one: a manager may open the card of anyone at their branches,
    /// including a peer or an admin who clocks in there — the same rule the boards already follow, and
    /// the reason a two-manager site stopped reading a headcount short. What they may CHANGE is still
    /// decided by <see cref="ManageableEmployeeAsync"/> on each write.
    /// </summary>
    [Permission(AccessPermissions.EmployeesView, Twin = true)]
    [HttpGet("employees/{id:guid}")]
    public async Task<IActionResult> Employee(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var managed = await ManagedLocationIdsAsync();

        var e = await _db.Employees
            .FirstOrDefaultAsync(x => x.Id == id && (managed.Contains(x.LocationId) || x.Id == M15()), ct);
        if (e is null)
            return NotFound(new { error = "EmployeeNotFound" });

        var locationName = await _db.Locations
            .Where(l => l.Id == e.LocationId).Select(l => l.Name).FirstOrDefaultAsync(ct) ?? "";

        // WHO may open the card is the SEE boundary — anyone at their branches, so a name on the board
        // is never dead. WHAT the card shows is not the same question.
        //
        // Login here is a phone number or an email plus a four-digit PIN. Handing a manager the
        // telephone number of the admin who clocks in at their branch hands them half of that admin's
        // credentials, which is the reconnaissance half of the 2026-08-08 takeover — the same reason
        // `role` is withheld below. This file already refuses it twice for exactly this reason: the
        // roster filters Role==Employee because "listing them would only leak their contact details
        // behind buttons that 403", and LeaveSubjectList exists as a name-only endpoint on the same
        // argument. A first draft of this card reversed both without noticing.
        var mayAct = IsColleague(e, managed)
                     || (e.Role == EmployeeRole.Employee && e.Id != M15() && managed.Contains(e.LocationId));
        var ownContacts = mayAct || e.Id == M15();
        // The PIN / number actions reach further than the full edit — see CredentialTargetAsync — so a
        // plain employee at another branch still gets «PIN sıfırla» without «Redaktə et».
        var mayResetCredentials = (e.Role == EmployeeRole.Employee
                                   || (e.Role == EmployeeRole.Manager && managed.Contains(e.LocationId)))
                                  && e.Id != M15() && !_operatorIds.Contains(e.Id);
        if (await EnforcedRowsAsync() is { } enforced)
        {
            mayAct = enforced.Allows(ShadowRules.ManageableEmployee, e.Id, e.LocationId);
            ownContacts = enforced.SeesContacts(e.Id, e.LocationId);
            mayResetCredentials = enforced.Allows(ShadowRules.CredentialTarget, e.Id, e.LocationId);
        }

        return Ok(new
        {
            id = e.Id,
            isSelf = e.Id == M15(),
            fullName = e.FullName,
            firstName = e.FirstName,
            lastName = e.LastName,
            fatherName = e.FatherName,
            position = e.Position,
            paperEmployer = e.PaperEmployer,
            paperSite = e.PaperSite,
            // Null for a peer or an admin: identity, not identifiers.
            phoneNumber = ownContacts ? e.PhoneNumber : null,
            email = ownContacts ? e.Email : null,
            locationId = e.LocationId,
            locationName,
            birthDate = ownContacts ? e.BirthDate : (DateOnly?)null,
            birthYear = ownContacts ? e.BirthYear : null,
            workStart = e.WorkStart?.ToString("HH:mm"),
            workEnd = e.WorkEnd?.ToString("HH:mm"),
            photoExempt = e.PhotoExempt,
            canFieldCheckIn = e.CanFieldCheckIn,
            canShareDevice = e.CanShareDevice,
            qrlessCheckInOverride = e.QrlessCheckInOverride,
            requireGeofenceOverride = e.RequireGeofenceOverride,
            isActive = e.IsActive,
            // Who switched the account off (or back on), and when — see AdminController.Detail.
            activationChange = await ActivationAudit.LastChangeAsync(_db, e.Id, ct),
            activated = e.ActivatedAtUtc != null,
            scheduleId = e.ScheduleId,
            workCycleDays = e.WorkCycleDays,
            workCycleOnDays = e.WorkCycleOnDays,
            workCycleAnchor = e.WorkCycleAnchor,
            // Deliberately absent: MonthlySalary and Role. Not hidden in the UI — never sent.
            // Whether this manager may ACT on this person is a separate question, answered per write.
            manageable = mayAct,
            // Switching them off or back on — a right of its own (see UpdateEmployee), and never a colleague's.
            deactivatable = mayAct && !IsColleague(e, managed) && await MayDeactivateAsync(e.LocationId, ct),
            credentialsManageable = mayResetCredentials,
            // A fellow manager: editable, but not switched off from here — the card hides that button.
            isColleague = IsColleague(e, managed),
        });
    }

    // POST /api/manager/employees — add an employee to one of the manager's branches, activated with a
    // temporary PIN they hand over. Role is fixed to Employee and salary is ignored, whatever the body
    // carried.
    [Permission(AccessPermissions.EmployeesCreate, Twin = true)]
    [HttpPost("employees")]
    public async Task<IActionResult> CreateEmployee([FromBody] ManagerEmployeeRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (string.IsNullOrWhiteSpace(request.FullName))
            return BadRequest(new { error = "NameRequired" });
        if (!await ManagesLocationAsync(request.LocationId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "LocationNotManaged" });
        if (await CheckInExceptionsRefusalAsync(null, request, ct) is { } exceptionsRefused)
            return exceptionsRefused;

        // In an approval area the change is the operator's to make, or a request's to ask for. This holds in every
        // AuthzMode: a timekeeper who is a Manager by today's role is still sent to «Müraciət göndər» here.
        var approval = await ApprovalGate.DirectChangeAsync(_db, _approvals, M15(), request.LocationId, ct);
        if (approval.Outcome == ApprovalGate.Outcome.Refused)
            return StatusCode(StatusCodes.Status403Forbidden, approval.RefusalBody);

        // The rules of a new person are NewEmployee's, the same ones an approved request goes through.
        var (ready, error, conflict) = await NewEmployee.PrepareAsync(_db, _passwordHasher, request, ct);
        if (error is not null)
            return conflict ? Conflict(new { error }) : BadRequest(new { error });
        var (employee, tempPin) = (ready!.Employee, ready.TempPin);

        await NewEmployee.AddAsync(_db, employee, ct);
        // An operator adding somebody directly in an approval area: recorded beside the requests, in the same save.
        ApprovalGate.RecordDirect(_db, approval, M15(), employee, DateTime.UtcNow);
        await _db.SaveChangesAsync(ct);

        return Ok(new { id = employee.Id, tempPin });
    }

    // PUT /api/manager/employees/{id} — edit one of the manager's own staff. Salary, role and any move
    // to a branch they don't oversee are all refused here, not just absent from the form.
    [Permission(AccessPermissions.EmployeesUpdate, Twin = true)]
    [HttpPut("employees/{id:guid}")]
    public async Task<IActionResult> UpdateEmployee(Guid id, [FromBody] ManagerEmployeeRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var (employee, denied) = await ManageableEmployeeAsync(id);
        if (employee is null)
            return denied!;
        if (string.IsNullOrWhiteSpace(request.FullName))
            return BadRequest(new { error = "NameRequired" });
        var colleague = employee.Role == EmployeeRole.Manager;
        // Moving is allowed, but only between branches this same manager oversees. A colleague may stay
        // where they are — their branch is usually not this manager's — but not be moved by them.
        if (!(colleague && request.LocationId == employee.LocationId) && !await ManagesLocationAsync(request.LocationId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "LocationNotManaged" });
        // Switching a manager OFF locks them out of the company. That stays the admin's decision: a
        // colleague's edit is for their details and their days, not for removing them.
        if (colleague && request.IsActive != employee.IsActive)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "CannotDeactivateManager" });
        // Switching somebody off — or back on — is a right of its own, «employees.deactivate», over the branch
        // they work at now; «employees.update» there is not enough. The Tabelçi template carries the one and not
        // the other, and until 2026-10-17 that made no difference: this flag rode in on the profile edit and
        // nothing asked. Today's managers hold both over their branches (Legacy and Shadow: their
        // ManagedLocations), so for them nothing changes.
        if (request.IsActive != employee.IsActive && !await MayDeactivateAsync(employee.LocationId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "DeactivateNotAllowed" });
        // Before anything is written to the tracked row: a refusal leaves the person exactly as they were.
        if (await CheckInExceptionsRefusalAsync(employee, request, ct) is { } exceptionsRefused)
            return exceptionsRefused;

        var phone = PhoneNumbers.Normalize(request.PhoneNumber);
        var email = string.IsNullOrWhiteSpace(request.Email) ? employee.Email : request.Email.Trim();
        // Neither a number nor an e-mail leaves nothing to sign in with — the rule the invite already holds
        // (NeedEmailOrPhone), held on the edit too: blanking the only number of a phone-only employee left
        // an account nobody could reach, with nothing on screen to say why. None exists today (2026-10-15).
        if (phone is null && string.IsNullOrWhiteSpace(email))
            return BadRequest(new { error = "NeedEmailOrPhone" });
        // Guard the uniqueness probe on a non-empty email exactly like the phone one below: with a null
        // email (a phone-only employee), `e.Email == email` translates to `Email IS NULL`, which matches
        // EVERY other phone-only employee and falsely reports "EmailAlreadyExists" — blocking any edit
        // (a shift change, a birthday) for the ~94 accounts that have no email.
        if (!string.IsNullOrWhiteSpace(email) && await _db.Employees.AnyAsync(e => e.Email == email && e.Id != id, ct))
            return Conflict(new { error = "EmailAlreadyExists" });
        if (phone is not null && await _db.Employees.AnyAsync(e => e.PhoneNumber == phone && e.Id != id, ct))
            return Conflict(new { error = "PhoneAlreadyExists" });

        // Deactivating logs the account out (login rejects inactive); bump the token version so the
        // change takes effect immediately, same rule the admin path uses.
        var wasActive = employee.IsActive;
        if (employee.IsActive != request.IsActive)
            employee.TokenVersion++;

        (employee.FullName, employee.FirstName, employee.LastName) =
            EmployeeName.Resolve(request.FirstName, request.LastName, request.FullName);
        employee.Email = email;
        employee.PhoneNumber = phone;
        employee.FatherName = string.IsNullOrWhiteSpace(request.FatherName) ? null : request.FatherName.Trim();
        employee.Position = string.IsNullOrWhiteSpace(request.Position) ? null : request.Position.Trim();
        // The branch manager is usually the only person who knows where this employee sits on paper.
        employee.PaperEmployer = string.IsNullOrWhiteSpace(request.PaperEmployer) ? null : request.PaperEmployer.Trim();
        employee.PaperSite = string.IsNullOrWhiteSpace(request.PaperSite) ? null : request.PaperSite.Trim();
        employee.BirthDate = request.BirthDate;
        employee.BirthYear = request.BirthDate?.Year ?? request.BirthYear;
        employee.LocationId = request.LocationId;
        employee.WorkStart = ParseTimeOrNull(request.WorkStart);
        employee.WorkEnd = ParseTimeOrNull(request.WorkEnd);
        employee.PhotoExempt = request.PhotoExempt;
        employee.CanFieldCheckIn = request.CanFieldCheckIn;
        // Round-tripped, never defaulted: a manager's edit must not put somebody back on their
        // branch's check-in mode by omission.
        employee.QrlessCheckInOverride = request.QrlessCheckInOverride;
        employee.RequireGeofenceOverride = request.RequireGeofenceOverride;
        employee.IsActive = request.IsActive;
        if (WorkCycle.Apply(employee, request.WorkCycleDays, request.WorkCycleOnDays, request.WorkCycleAnchor) is { } cycleError)
            return BadRequest(new { error = cycleError });
        if (await ApplyScheduleAsync(employee, request.ScheduleId) is { } scheduleError)
            return BadRequest(new { error = scheduleError });
        // Deliberately NOT touched: Role, MonthlySalary. A manager cannot change either, so the fields
        // are simply never read from the request. Nor the branches a colleague manages — that is not in
        // the request at all.
        await RegisterPositionAsync(employee.Position, ct);
        // A peer's account is not the caller's own staff: every change to one is written down against
        // it, naming who made it, same as a PIN reset.
        if (colleague)
            await AuditCredentialChangeAsync(employee, "Profil redaktə olundu");
        // Who switched the account off or back on — written by the same save as the switch (ActivationAudit).
        ActivationAudit.AddIfChanged(_db, User, HttpContext.Connection.RemoteIpAddress?.ToString(), employee.TenantId,
            employee.Id, wasActive, employee.IsActive, ActivationAudit.Via.ManagerEmployeeEdit);
        await _db.SaveChangesAsync(ct);

        return Ok(new { id = employee.Id });
    }

    // POST /api/manager/employees/{id}/reset-pin — hand a fresh temporary PIN to a plain employee or a
    // fellow manager anywhere in the company. Who qualifies is CredentialTargetAsync's decision alone.
    [Permission(AccessPermissions.EmployeesResetPin, Twin = true)]
    [HttpPost("employees/{id:guid}/reset-pin")]
    public async Task<IActionResult> ResetPin(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var (employee, denied) = await CredentialTargetAsync(id);
        if (employee is null)
            return denied!;

        var tempPin = PinRules.Generate();
        employee.PasswordHash = _passwordHasher.Hash(tempPin);
        employee.MustChangePin = true;
        employee.TokenVersion++; // any existing session stops working — a reset should end old logins
        await AuditCredentialChangeAsync(employee, "PIN sıfırlandı");
        await _db.SaveChangesAsync(ct);

        // The new PIN must work at once: an account locked for a day by somebody else's guessing (SEC-006) is exactly
        // the one a manager is asked to reset.
        if (_lockout is not null)
            LoginLockout.Forget(_lockout, employee);

        return Ok(new { id = employee.Id, tempPin });
    }

    // PUT /api/manager/employees/{id}/phone — change ONLY the login number, for the same people as
    // reset-pin. Deliberately not the full edit: moving somebody, changing their shift or switching them
    // off stays with the manager of their own branch.
    [Permission(AccessPermissions.EmployeesChangePhone, Twin = true)]
    [HttpPut("employees/{id:guid}/phone")]
    public async Task<IActionResult> ChangePhone(Guid id, [FromBody] ManagerPhoneChangeRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var (employee, denied) = await CredentialTargetAsync(id);
        if (employee is null)
            return denied!;

        var phone = PhoneNumbers.Normalize(request.PhoneNumber);
        if (phone is null)
            return BadRequest(new { error = "PhoneInvalid" });
        if (phone == employee.PhoneNumber)
            return Ok(new { id = employee.Id });
        // Login is phone + PIN, and Employees has no unique index on the number — a second row carrying
        // it silently signs the wrong person in. Refused here exactly as the full edit refuses it.
        if (await _db.Employees.AnyAsync(e => e.PhoneNumber == phone && e.Id != id, ct))
            return Conflict(new { error = "PhoneAlreadyExists" });

        var before = Tail(employee.PhoneNumber);
        employee.PhoneNumber = phone;
        // No TokenVersion bump: they stay signed in, and the new number is what they type next time.
        // Logging people out is the one thing this product does not do to them.
        await AuditCredentialChangeAsync(employee, $"Nömrə dəyişdi …{before ?? "—"} → …{Tail(phone)}");
        await _db.SaveChangesAsync(ct);
        return Ok(new { id = employee.Id });
    }

    // GET /api/manager/credential-targets?q= — find whose PIN or number to change, company-wide.
    //
    // The roster is a manager's branches and nothing else, so without this the widened reset-pin had no
    // door in for exactly the people it was widened for. It returns what finding the right person takes —
    // name, job, area and the LAST FOUR digits, enough to confirm «the Rəşad whose number ends 7391» —
    // and not a directory of every login number in the company.
    [Permission(AccessPermissions.EmployeesResetPin, Twin = true)]
    [HttpGet("credential-targets")]
    public async Task<IActionResult> CredentialTargets([FromQuery] string? q)
    {
        var ct = HttpContext.RequestAborted;
        var term = (q ?? "").Trim();
        if (term.Length < 2)
            return Ok(Array.Empty<object>());

        var self = M15();
        var lowered = SearchText.Fold(term);
        var digits = new string(term.Where(char.IsDigit).ToArray());
        var byPhone = digits.Length >= 3;
        var managed = await ManagedLocationIdsAsync();

        var matching = _db.Employees
            .Where(e => e.IsActive && e.Id != self && !_operatorIds.Contains(e.Id)
                        && (SearchText.Fold(e.FullName).Contains(lowered)
                            || (byPhone && e.PhoneNumber != null && e.PhoneNumber.Contains(digits))));

        var enforced = await EnforcedRowsAsync();
        IQueryable<Employee> candidates;
        if (enforced is null)
        {
            // Plain staff anywhere; a fellow manager only at the caller's own branches.
            candidates = matching.Where(e => e.Role == EmployeeRole.Employee
                                             || (e.Role == EmployeeRole.Manager && managed.Contains(e.LocationId)));
        }
        else
        {
            // Enforced: wherever the caller holds «employees.reset_pin» (today's managers: the whole company, as
            // above), then the model's own rule person by person below — it is the one that decides the reset.
            var reach = await LocationScopeRules.ScopeAsync(_db, self, User.Role(), AccessPermissions.EmployeesResetPin, ct);
            var branches = reach.Branches.ToList();
            candidates = reach.Company ? matching : matching.Where(e => branches.Contains(e.LocationId));
        }

        var found = await candidates
            .OrderBy(e => e.FullName)
            // A few more in Enforced: the rule below may set some of them aside.
            .Take(enforced is null ? 20 : 60)
            .Select(e => new
            {
                e.Id, e.FullName, e.Position, e.Role, e.PhoneNumber, e.LocationId,
                Activated = e.ActivatedAtUtc != null,
            })
            .ToListAsync(ct);
        var rows = enforced is null
            ? found
            : found.Where(e => enforced.Allows(ShadowRules.CredentialTarget, e.Id, e.LocationId)).Take(20).ToList();

        var locationIds = rows.Select(r => r.LocationId).Distinct().ToList();
        var locationNames = await _db.Locations.Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        return Ok(rows.Select(r => new
        {
            id = r.Id,
            fullName = r.FullName,
            position = r.Position,
            locationName = locationNames.GetValueOrDefault(r.LocationId, ""),
            isManager = r.Role == EmployeeRole.Manager,
            phoneTail = Tail(r.PhoneNumber),
            activated = r.Activated,
        }));
    }

    /// <summary>
    /// Grant or withdraw an opt-in capability across this manager's own staff.
    ///
    /// The manager is the one who knows which of their brigade owns no phone and which of their sites
    /// has no poster, so making them ask an admin for every name is how the permission ends up either
    /// never granted or granted to everyone. The owner asked for this deliberately.
    ///
    /// It is narrower than the admin's in the way that matters: the same
    /// <see cref="ManageableEmployeeAsync"/> boundary as every other manager write. Their own
    /// branches, and Role==Employee only — a manager cannot hand a capability to a fellow manager or
    /// to an admin who clocks in at their site, which is the 2026-08-08 rule and stays.
    ///
    /// Silently skipping anyone out of reach rather than failing the whole call is deliberate too: a
    /// bulk action over a filtered list will sometimes include a name the manager may not act on, and
    /// refusing all of it would teach them to stop using the button.
    ///
    /// One route per capability, each gated by its own right (2026-11-11) — see AdminController.BulkShareDevice.
    /// Inside, the capability's right is asked again over each person's branch, so a caller who holds it at one
    /// branch and only sees another cannot reach the second, whatever the request's other rights.
    /// </summary>
    [Permission(AccessPermissions.DevicesShareGrant, Twin = true)]
    [HttpPost("employees/bulk-permission/share-device")]
    public Task<IActionResult> BulkShareDevice([FromBody] BulkGrantRequest request) =>
        BulkGrantAsync(request, BulkPermission.ShareDevice);

    /// <summary>«Sahə ziyarəti» across this manager's own staff — see <see cref="BulkShareDevice"/>.</summary>
    [Permission(AccessPermissions.FieldCheckInGrant, Twin = true)]
    [HttpPost("employees/bulk-permission/field-check-in")]
    public Task<IActionResult> BulkFieldCheckIn([FromBody] BulkGrantRequest request) =>
        BulkGrantAsync(request, BulkPermission.FieldCheckIn);

    private async Task<IActionResult> BulkGrantAsync(BulkGrantRequest request, BulkPermission which)
    {
        var ids = (request.EmployeeIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
            return BadRequest(new { error = "NoEmployees" });
        if (ids.Count > 300)
            return BadRequest(new { error = "TooMany" });

        var ct = HttpContext.RequestAborted;
        var managed = await ManagedLocationIdsAsync();
        // Legacy and Shadow: the manager's own branches again, so nothing changes for today's managers.
        var right = await LocationScopeRules.ScopeAsync(_db, M15(), User.Role(), AdminController.RightFor(which), ct);
        var targets = (await _db.Employees
                .Where(e => ids.Contains(e.Id)
                            && managed.Contains(e.LocationId)
                            && e.Role == EmployeeRole.Employee)
                .ToListAsync(ct))
            .Where(e => right.Covers(e.LocationId))
            .ToList();

        var changed = AdminController.ApplyPermission(targets, which, request.Allowed);
        if (changed > 0)
            await _db.SaveChangesAsync(ct);

        // "skipped" so the screen can say so rather than quietly doing less than it was asked.
        return Ok(new { changed, total = targets.Count, skipped = ids.Count - targets.Count, allowed = request.Allowed });
    }

    // --- leaves -----------------------------------------------------------------

    // GET /api/manager/leaves — leave records for everyone at this manager's branches, plus their own.
    // Exactly the set LeaveSubjectAsync accepts: a row that can be filed but not seen, or seen but not
    // deleted, reads as a broken screen.
    [Permission(AccessPermissions.LeavesView, Twin = true)]
    [HttpGet("leaves")]
    public async Task<IActionResult> Leaves([FromQuery] DateOnly? from, [FromQuery] DateOnly? to)
    {
        var ct = HttpContext.RequestAborted;
        var managed = await ManagedLocationIdsAsync();
        var self = M15();
        var staff = await LeaveSubjects(_db.Employees, managed, self, _operatorIds)
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);

        var staffIds = staff.Keys.ToList();
        var query = _db.LeaveRecords.Where(l => staffIds.Contains(l.EmployeeId));
        if (from is not null) query = query.Where(l => l.ToDate >= from);
        if (to is not null) query = query.Where(l => l.FromDate <= to);

        var leaves = await query.OrderByDescending(l => l.FromDate).ToListAsync(ct);
        var names = staff;

        return Ok(leaves.Select(l => new
        {
            id = l.Id,
            employeeId = l.EmployeeId,
            employeeName = names.GetValueOrDefault(l.EmployeeId, "—"),
            fromDate = l.FromDate,
            toDate = l.ToDate,
            type = l.Type.ToString(),
            note = l.Note,
        }));
    }

    /// <summary>
    /// The names the leave form may choose from — everyone at this manager's branches, plus themselves.
    ///
    /// A separate endpoint rather than a wider <c>GET employees</c> on purpose. That list feeds the
    /// edit and reset-PIN surface and projects phone, email and birth date; a manager has no business
    /// editing a peer or an admin, so widening it would hand over their contact details to enable a
    /// feature that needs nothing but a name. This returns the name and nothing else that matters.
    /// </summary>
    [Permission(AccessPermissions.LeavesView, Twin = true)]
    [HttpGet("leave-subjects")]
    public async Task<IActionResult> LeaveSubjectList()
    {
        var self = M15();
        var managed = await ManagedLocationIdsAsync();
        var rows = await LeaveSubjects(_db.Employees, managed, self, _operatorIds)
            .Where(e => e.IsActive)
            .OrderBy(e => e.FullName)
            .Select(e => new
            {
                id = e.Id,
                fullName = e.FullName,
                position = e.Position,
                // Which of the manager's branches — two people of one name are told apart by it.
                locationName = _db.Locations.Where(l => l.Id == e.LocationId).Select(l => l.Name).FirstOrDefault(),
                isSelf = e.Id == self,
                // So the form can say WHY a name that is not ordinary staff is in the list.
                isColleague = e.Role != EmployeeRole.Employee && e.Id != self,
            })
            .ToListAsync(HttpContext.RequestAborted);

        return Ok(rows);
    }

    // POST /api/manager/leaves — file a leave for anyone at the manager's branches, or for themselves.
    [Permission(AccessPermissions.LeavesManage, Twin = true)]
    [HttpPost("leaves")]
    public async Task<IActionResult> CreateLeave([FromBody] LeaveRecordRequest request)
    {
        // Each person goes through the same central rule as a single one does (LeaveSubjectAsync): a manager cannot
        // file (and so cannot alter the paid attendance of) somebody beyond their reach. Filing for several people at
        // once must not become a way around it.
        var result = await LeaveOperations().CreateAsync(request, LeaveDesk(),
            LeaveActor.Of(HttpContext, LeaveRecordAudit.Via.ManagerCreate), HttpContext.RequestAborted);
        if (result.Error is { } error)
            return BadRequest(LeaveResponses.Refusal(error));

        if (result.Created.Count == 0)
        {
            var onlyScope = result.Skipped.Count > 0
                            && result.Skipped.All(s => s.Reason == LeaveSkipReason.EmployeeNotManaged);
            return onlyScope
                ? StatusCode(StatusCodes.Status403Forbidden, new { error = "EmployeeNotManaged" })
                : Conflict(new { error = "AllOverlap", skipped = LeaveResponses.Skipped(result) });
        }

        return Ok(LeaveResponses.Batch(result, request));
    }

    // DELETE /api/manager/leaves/{id} — remove a leave of the manager's own staff, or their own.
    [Permission(AccessPermissions.LeavesManage, Twin = true)]
    [HttpDelete("leaves/{id:guid}")]
    public async Task<IActionResult> DeleteLeave(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var leave = await _db.LeaveRecords.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (leave is null)
            return NotFound(new { error = "NotFound" });
        // The record exists, but does it belong to someone THIS manager may manage? Out of scope
        // answers as if it doesn't exist rather than confirm a leave belonging to another branch;
        // an admin's/manager's leave in the manager's own branch is refused like every other edit.
        var (target, denied) = await LeaveSubjectAsync(
            leave.EmployeeId, NotFound(new { error = "NotFound" }));
        if (target is null)
            return denied!;

        // Gone by the time its person's lock was held — another removal of it committed first (G2) — or its person out
        // of this manager's reach by then (LeaveSubjectsNowAsync): either way not theirs to remove, answered as above.
        if (await LeaveOperations().RemoveAsync(leave, LeaveDesk(),
                LeaveActor.Of(HttpContext, LeaveRecordAudit.Via.ManagerDelete), ct) != LeaveRemoval.Removed)
            return NotFound(new { error = "NotFound" });
        return Ok(new { deleted = id });
    }

    private LeaveRecordOperations LeaveOperations() => new(_db, _dailySummaryService, _zone, null);

    /// <summary>Whom this desk files for: its gate before the locks, the same rule read afresh under them.</summary>
    private ManagedLeaveSubjects LeaveDesk() =>
        new(async id => (await LeaveSubjectAsync(id, null)).Employee, LeaveSubjectsNowAsync);

    // --- helpers ----------------------------------------------------------------

    private Task RegisterPositionAsync(string? position, CancellationToken ct) =>
        NewEmployee.RegisterPositionAsync(_db, position, ct);

    private static TimeOnly? ParseTimeOrNull(string? value) =>
        TimeOnly.TryParse(value, out var t) ? t : null;

    /// <summary>Assigns (or clears) the employee's named shift. See NewEmployee.ApplyScheduleAsync.</summary>
    private Task<string?> ApplyScheduleAsync(Employee employee, Guid? scheduleId) =>
        NewEmployee.ApplyScheduleAsync(_db, employee, scheduleId, HttpContext.RequestAborted, User.EmployeeId());
}
