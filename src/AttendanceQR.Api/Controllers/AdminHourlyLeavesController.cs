using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.HourlyLeaves;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// The manager's side of hourly leave («saatlıq icazə»): the queue of requests, approve (choosing paid or unpaid) /
/// reject / revoke, and entering one directly. Only where the company has the feature switched on.
///
/// Who decides for whom is the manage rule every attendance decision uses (LocationScopeRules.CanManageEmployeeAsync):
/// a manager for the people at the branches they run, an admin for anybody — never anybody for their own leave. The
/// list a manager sees is their branches' people, the same reach.
///
/// A decision on a past day rebuilds that day's stored summary (PlanRebuilds) in the same flow as a day's leave does,
/// so the tabel and the payroll read the new figures without waiting for the night.
/// </summary>
[ApiController]
[Authorize(Roles = "Admin,Manager")]
[Route("api/admin/hourly-leaves")]
[RequireFeature(TenantFeatures.HourlyLeave)]
public class AdminHourlyLeavesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IDailySummaryService _summaries;
    private readonly IPushNotifier? _notifier;
    private readonly TimeZoneInfo _timeZone;
    private readonly ILogger<AdminHourlyLeavesController> _logger;
    private readonly TimeProvider _clock;

    public AdminHourlyLeavesController(
        AppDbContext db, IDailySummaryService summaries, AppOptions options, ILogger<AdminHourlyLeavesController> logger,
        IPushNotifier? notifier = null, TimeProvider? clock = null)
    {
        _db = db;
        _summaries = summaries;
        _notifier = notifier;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private Guid Me => User.EmployeeId();
    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_clock.GetUtcNow().UtcDateTime, _timeZone));

    /// <summary>How many leaves one answer of the list holds. A full page means there may be more: ask with skip.</summary>
    public const int ListPage = 500;

    // GET /api/admin/hourly-leaves?status=Pending|Approved|Rejected|Cancelled|Revoked|all&from&to&locationId
    //     &structureId&paid&q&skip
    // Pending ones first by day, the rest newest first. A manager sees the people at the branches they run; every
    // filter narrows that reach and none widens it. `paid` is a decision's pay kind, so it keeps only leaves that were
    // granted (approved, or approved and later revoked) — a request that waits or was refused has no pay kind yet.
    // `q` is the staff search's rule (SearchText) on the person's name. At most ListPage rows an answer; `skip` asks
    // for the ones after the first `skip` — the order ends on the id, so two pages never share or drop a row.
    [Permission(AccessPermissions.LeavesView)]
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? status, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? locationId,
        [FromQuery] Guid? structureId = null, [FromQuery] bool? paid = null, [FromQuery] string? q = null,
        [FromQuery] int skip = 0)
    {
        var ct = HttpContext.RequestAborted;
        var query = await ScopedAsync(ct);
        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<HourlyLeaveStatus>(status, ignoreCase: true, out var s) || !Enum.IsDefined(s))
                return BadRequest(new { error = "StatusInvalid" });
            query = query.Where(h => h.Status == s);
        }
        if (from is DateOnly f) query = query.Where(h => h.Date >= f);
        if (to is DateOnly t) query = query.Where(h => h.Date <= t);
        if (locationId is Guid loc)
            query = query.Where(h => _db.Employees.Any(e => e.Id == h.EmployeeId && e.LocationId == loc));
        if (structureId is Guid structure)
            query = query.Where(h => _db.Employees.Any(e => e.Id == h.EmployeeId
                && _db.Locations.Any(l => l.Id == e.LocationId && l.StructureId == structure)));
        if (paid is bool p)
            query = query.Where(h => h.IsPaid == p
                && (h.Status == HourlyLeaveStatus.Approved || h.Status == HourlyLeaveStatus.Revoked));
        if (!string.IsNullOrWhiteSpace(q))
        {
            var key = SearchText.Fold(q.Trim());
            query = query.Where(h => _db.Employees.Any(e => e.Id == h.EmployeeId && SearchText.Fold(e.FullName).Contains(key)));
        }

        var rows = await query
            .OrderBy(h => h.Status == HourlyLeaveStatus.Pending ? 0 : 1)
            .ThenByDescending(h => h.Date).ThenBy(h => h.StartsAtUtc).ThenBy(h => h.Id)
            .Skip(Math.Max(skip, 0))
            .Take(ListPage)
            .ToListAsync(ct);
        return Ok(await HourlyLeaveViews.ToViewsAsync(_db, rows, _timeZone, Me, ct));
    }

    // GET /api/admin/hourly-leaves/pending-count — the menu's badge: requests this person may decide.
    [Permission(AccessPermissions.LeavesView)]
    [HttpGet("pending-count")]
    public async Task<IActionResult> PendingCount()
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        var count = await (await ScopedAsync(ct))
            .CountAsync(h => h.Status == HourlyLeaveStatus.Pending && h.EmployeeId != me, ct);
        return Ok(new { count });
    }

    // GET /api/admin/hourly-leaves/summary — the figures above the list, within the caller's reach (no filters):
    // requests waiting on them (the badge's count), leaves granted today, and the leaves granted for today's date —
    // how many and how long. Read only; a figure the list cannot show in full is still counted in full here.
    [Permission(AccessPermissions.LeavesView)]
    [HttpGet("summary")]
    public async Task<IActionResult> Summary()
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        var today = Today;
        var dayStart = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(today.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), _timeZone);
        var dayEnd = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(today.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), _timeZone);

        var scoped = await ScopedAsync(ct);
        var pending = await scoped.CountAsync(h => h.Status == HourlyLeaveStatus.Pending && h.EmployeeId != me, ct);
        var approvedToday = await scoped.CountAsync(h => h.Status == HourlyLeaveStatus.Approved
            && h.DecidedAtUtc >= dayStart && h.DecidedAtUtc < dayEnd, ct);
        var forToday = scoped.Where(h => h.Status == HourlyLeaveStatus.Approved && h.Date == today);
        var todayCount = await forToday.CountAsync(ct);
        var todayMinutes = todayCount == 0 ? 0 : await forToday.SumAsync(h => h.Minutes, ct);

        return Ok(new { date = today, pending, approvedToday, todayCount, todayMinutes });
    }

    // POST /api/admin/hourly-leaves — enter an hourly leave directly; granted at once.
    [Permission(AccessPermissions.LeavesManage)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] HourlyLeaveDeskBody body)
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        if (User.IsImpersonating())
            return NotDuringSupport();
        if (body.EmployeeId == me)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OwnLeave" });
        if (HourlyLeaveRules.CheckReason(body.Reason, out var reason) is { } reasonError)
            return BadRequest(new { error = reasonError });
        if (!HourlyLeaveRules.InWindow(body.Date, Today, desk: true))
            return BadRequest(new { error = HourlyLeaveRules.OutOfWindow });

        var employee = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == body.EmployeeId && e.IsActive, ct);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });
        if (!await LocationScopeRules.CanManageEmployeeAsync(_db, me, User.Role(), employee.Id, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var (interval, error) = await HourlyLeaveRules.ResolveAsync(_db, employee, body.Date, body.From, body.To, _timeZone, ct);
        if (error is not null)
            return BadRequest(new { error });

        await using var tx = await LockAsync(employee.Id, ct);
        if (await HourlyLeaveRules.ConflictAsync(_db, employee.Id, body.Date, interval!, except: null, ct) is { } conflict)
            return Conflict(new { error = conflict });

        var now = _clock.GetUtcNow().UtcDateTime;
        var leave = new HourlyLeave
        {
            EmployeeId = employee.Id,
            Date = body.Date,
            StartsAtUtc = interval!.StartUtc,
            EndsAtUtc = interval.EndUtc,
            Minutes = interval.Minutes,
            IsPaid = body.IsPaid,
            Reason = SafeText.Truncate(reason, HourlyLeaveRules.ReasonMax),
            Status = HourlyLeaveStatus.Approved,
            RequestedByEmployeeId = me,
            DecidedByEmployeeId = me,
            DecidedAtUtc = now,
        };
        _db.HourlyLeaves.Add(leave);
        _db.AuditLogs.Add(Audit(leave, $"Rəhbər yazdı ({(leave.IsPaid ? "ödənişli" : "ödənişsiz")})", null));
        await SaveAndRebuildAsync(tx, leave.Date, ct);

        await HourlyLeaveViews.NotifyAsync(_notifier, [employee.Id], "Sizə saatlıq icazə yazıldı",
            $"{HourlyLeaveViews.Span(leave, _timeZone)}{(leave.IsPaid ? "" : " · ödənişsiz")}", "/hourly-leave",
            _timeZone, respectNight: false, _clock.GetUtcNow().UtcDateTime, _logger);
        return StatusCode(StatusCodes.Status201Created, await ViewAsync(leave, ct));
    }

    // POST /api/admin/hourly-leaves/{id}/approve — grant a pending request, paid unless the decider says otherwise.
    [Permission(AccessPermissions.LeavesManage)]
    [HttpPost("{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, [FromBody] HourlyLeaveDecisionBody? body) =>
        DecideAsync(id, HourlyLeaveStatus.Pending, HourlyLeaveStatus.Approved, body ?? new(), noteRequired: false);

    // POST /api/admin/hourly-leaves/{id}/reject — refuse a pending request; the reason is required.
    [Permission(AccessPermissions.LeavesManage)]
    [HttpPost("{id:guid}/reject")]
    public Task<IActionResult> Reject(Guid id, [FromBody] HourlyLeaveDecisionBody? body) =>
        DecideAsync(id, HourlyLeaveStatus.Pending, HourlyLeaveStatus.Rejected, body ?? new(), noteRequired: true);

    // POST /api/admin/hourly-leaves/{id}/revoke — take back a granted leave; the reason is required and the row stays.
    [Permission(AccessPermissions.LeavesManage)]
    [HttpPost("{id:guid}/revoke")]
    public Task<IActionResult> Revoke(Guid id, [FromBody] HourlyLeaveDecisionBody? body) =>
        DecideAsync(id, HourlyLeaveStatus.Approved, HourlyLeaveStatus.Revoked, body ?? new(), noteRequired: true);

    private async Task<IActionResult> DecideAsync(
        Guid id, HourlyLeaveStatus from, HourlyLeaveStatus to, HourlyLeaveDecisionBody body, bool noteRequired)
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        if (User.IsImpersonating())
            return NotDuringSupport();

        string? note = null;
        if (noteRequired)
        {
            if (HourlyLeaveRules.CheckReason(body.Note, out var clean) is { } noteError)
                return BadRequest(new { error = noteError == HourlyLeaveRules.ReasonRequired ? "NoteRequired" : "NoteTooLong" });
            note = clean;
        }
        else if (!string.IsNullOrWhiteSpace(body.Note))
        {
            note = SafeText.Truncate(body.Note.Trim(), HourlyLeaveRules.ReasonMax);
        }

        var subjectId = await _db.HourlyLeaves.AsNoTracking().Where(h => h.Id == id).Select(h => (Guid?)h.EmployeeId)
            .FirstOrDefaultAsync(ct);
        if (subjectId is not Guid employeeId)
            return NotFound(new { error = "LeaveNotFound" });
        if (employeeId == me)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OwnLeave" });
        if (!await LocationScopeRules.CanManageEmployeeAsync(_db, me, User.Role(), employeeId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        // Under the person's lock and re-read inside it: two managers deciding the same request at once — one wins,
        // the other is told it was decided.
        await using var tx = await LockAsync(employeeId, ct);
        var leave = await _db.HourlyLeaves.FirstAsync(h => h.Id == id, ct);
        if (leave.Status != from)
            return Conflict(new { error = "AlreadyDecided", status = leave.Status.ToString() });

        if (to == HourlyLeaveStatus.Approved)
        {
            // What was free when it was asked may not be now: a day's leave entered since, or another hourly one.
            var interval = new HourlyLeaveRules.Interval(leave.StartsAtUtc, leave.EndsAtUtc, leave.Minutes);
            if (await HourlyLeaveRules.ConflictAsync(_db, employeeId, leave.Date, interval, except: leave.Id, ct) is { } conflict)
                return Conflict(new { error = conflict });
            if (body.IsPaid is bool paid)
                leave.IsPaid = paid;
        }

        leave.Status = to;
        leave.DecidedByEmployeeId = me;
        leave.DecidedAtUtc = _clock.GetUtcNow().UtcDateTime;
        leave.DecisionNote = note;
        var what = to switch
        {
            HourlyLeaveStatus.Approved => $"Təsdiqləndi ({(leave.IsPaid ? "ödənişli" : "ödənişsiz")})",
            HourlyLeaveStatus.Rejected => "Rədd edildi",
            _ => "Ləğv edildi",
        };
        _db.AuditLogs.Add(Audit(leave, what, note));
        // Only a change to a GRANTED leave moves a stored day: approving, or taking back what was granted.
        await SaveAndRebuildAsync(tx, to is HourlyLeaveStatus.Approved or HourlyLeaveStatus.Revoked ? leave.Date : null, ct);

        // The push says only what was decided. The manager's note and the details stay in the app: a push passes
        // through the browser vendor's push service and shows on a lock screen.
        var title = to switch
        {
            HourlyLeaveStatus.Approved => "Saatlıq icazəniz təsdiqləndi",
            HourlyLeaveStatus.Rejected => "Saatlıq icazəniz rədd edildi",
            _ => "Saatlıq icazəniz ləğv edildi",
        };
        await HourlyLeaveViews.NotifyAsync(_notifier, [employeeId], title,
            "Ətraflı məlumat tətbiqdədir.", "/hourly-leave", _timeZone, respectNight: false,
            _clock.GetUtcNow().UtcDateTime, _logger);
        return Ok(await ViewAsync(leave, ct));
    }

    /// <summary>The leaves this person may see: everybody's for an admin; for a manager, the people at the branches
    /// they run — staff, and fellow managers there (never an admin, and never their own, which they see as staff).</summary>
    private async Task<IQueryable<HourlyLeave>> ScopedAsync(CancellationToken ct)
    {
        var query = _db.HourlyLeaves.AsNoTracking();
        if (User.Role() != EmployeeRole.Manager)
            return query;
        var me = Me;
        var managed = await LocationScopeRules.ManagedLocationIdsAsync(_db, me, ct);
        return query.Where(h => _db.Employees.Any(e => e.Id == h.EmployeeId && e.Id != me
            && managed.Contains(e.LocationId)
            && (e.Role == EmployeeRole.Employee || e.Role == EmployeeRole.Manager)));
    }

    /// <summary>
    /// A support (impersonation) session reads the requests but does not grant, refuse or take back leave: the decision
    /// moves somebody's pay and would be filed under the borrowed admin's name, as a self-correction approval would be
    /// (AdminAttendanceController refuses those too).
    /// </summary>
    private ObjectResult NotDuringSupport() =>
        StatusCode(StatusCodes.Status403Forbidden, new { error = "NotDuringImpersonation" });

    private AuditLog Audit(HourlyLeave leave, string what, string? note) => new()
    {
        EmployeeId = leave.EmployeeId,
        EventType = AuditEventType.HourlyLeaveDecided,
        Reason = $"{what} · {HourlyLeaveViews.Span(leave, _timeZone)} · {leave.Minutes} dəq · qərar: {Me}"
                 + (note is null ? "" : $" · {SafeText.Truncate(note, 200)}"),
    };

    private async Task SaveAndRebuildAsync(IDbContextTransaction? tx, DateOnly? day, CancellationToken ct)
    {
        var stale = day is DateOnly d ? PlanRebuilds.PastDays(d, d, Today) : [];
        // The day is noted in the same save as the decision, so an abandoned request cannot leave it stale.
        await PlanRebuilds.SaveWithNotesAsync(_db, stale, ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        if (stale.Count > 0)
            await PlanRebuilds.FinishAsync(_db, _summaries, stale, _logger);
    }

    private async Task<HourlyLeaveViews.View> ViewAsync(HourlyLeave leave, CancellationToken ct) =>
        (await HourlyLeaveViews.ToViewsAsync(_db, [leave], _timeZone, Me, ct))[0];

    private async Task<IDbContextTransaction?> LockAsync(Guid employeeId, CancellationToken ct)
    {
        if (!_db.Database.IsRelational())
            return null;
        var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})",
            [HourlyLeaveRules.LockSpace, HourlyLeavesController.LockKey(employeeId)], ct);
        return tx;
    }
}
