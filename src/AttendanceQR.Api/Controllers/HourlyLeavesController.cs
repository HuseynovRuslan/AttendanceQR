using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.HourlyLeaves;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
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
/// The employee's side of hourly leave («saatlıq icazə»): ask for hours off on a working day, see what was decided,
/// withdraw a request nobody has decided yet. Only where the company has the feature switched on; the manager's side
/// is <see cref="AdminHourlyLeavesController"/>.
///
/// Not under /api/admin, so a support (impersonation) session cannot file one in somebody's name — ImpersonationBoundary
/// refuses writes outside the admin surfaces.
/// </summary>
[ApiController]
[Authorize]
[Route("api/hourly-leaves")]
[RequireFeature(TenantFeatures.HourlyLeave)]
public class HourlyLeavesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IPushNotifier? _notifier;
    private readonly TimeZoneInfo _timeZone;
    private readonly ILogger<HourlyLeavesController> _logger;
    private readonly TimeProvider _clock;

    public HourlyLeavesController(
        AppDbContext db, AppOptions options, ILogger<HourlyLeavesController> logger,
        IPushNotifier? notifier = null, TimeProvider? clock = null)
    {
        _db = db;
        _notifier = notifier;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private Guid Me => User.EmployeeId();
    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_clock.GetUtcNow().UtcDateTime, _timeZone));

    // GET /api/hourly-leaves/mine?from&to — the caller's own leaves, newest day first. Defaults to the last month and
    // what is ahead.
    [HttpGet("mine")]
    public async Task<IActionResult> Mine([FromQuery] DateOnly? from, [FromQuery] DateOnly? to)
    {
        var ct = HttpContext.RequestAborted;
        var start = from ?? Today.AddDays(-31);
        var end = to ?? Today.AddDays(HourlyLeaveRules.RequestDaysAhead);
        var me = Me;
        var rows = await _db.HourlyLeaves.AsNoTracking()
            .Where(h => h.EmployeeId == me && h.Date >= start && h.Date <= end)
            .OrderByDescending(h => h.Date).ThenByDescending(h => h.StartsAtUtc)
            .Take(200)
            .ToListAsync(ct);
        return Ok(await HourlyLeaveViews.ToViewsAsync(_db, rows, _timeZone, me, ct));
    }

    // POST /api/hourly-leaves — ask for hours off. Arrives paid; the decider may change that.
    [HttpPost]
    public async Task<IActionResult> Ask([FromBody] HourlyLeaveRequestBody body)
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;

        // A submit retried over a bad connection: answer with the request it already made.
        if (body.ClientRequestId is Guid clientId)
        {
            var seen = await _db.HourlyLeaves.AsNoTracking()
                .FirstOrDefaultAsync(h => h.EmployeeId == me && h.ClientRequestId == clientId, ct);
            if (seen is not null)
                return Ok((await HourlyLeaveViews.ToViewsAsync(_db, [seen], _timeZone, me, ct))[0]);
        }

        if (HourlyLeaveRules.CheckReason(body.Reason, out var reason) is { } reasonError)
            return BadRequest(new { error = reasonError });
        if (!HourlyLeaveRules.InWindow(body.Date, Today, desk: false))
            return BadRequest(new { error = HourlyLeaveRules.OutOfWindow });

        var employee = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == me && e.IsActive, ct);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });

        var (interval, error) = await HourlyLeaveRules.ResolveAsync(_db, employee, body.Date, body.From, body.To, _timeZone, ct);
        if (error is not null)
            return BadRequest(new { error });

        // The overlap check and the insert under one lock per person: two submits racing (two phones, a double tap)
        // must not both pass the check.
        await using var tx = await LockAsync(me, ct);
        if (await HourlyLeaveRules.ConflictAsync(_db, me, body.Date, interval!, except: null, ct) is { } conflict)
            return Conflict(new { error = conflict });

        var leave = new HourlyLeave
        {
            EmployeeId = me,
            Date = body.Date,
            StartsAtUtc = interval!.StartUtc,
            EndsAtUtc = interval.EndUtc,
            Minutes = interval.Minutes,
            IsPaid = true,
            Reason = SafeText.Truncate(reason, HourlyLeaveRules.ReasonMax),
            Status = HourlyLeaveStatus.Pending,
            RequestedByEmployeeId = me,
            ClientRequestId = body.ClientRequestId,
        };
        _db.HourlyLeaves.Add(leave);
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = me,
            EventType = AuditEventType.HourlyLeaveRequested,
            Reason = $"{HourlyLeaveViews.Span(leave, _timeZone)} · {leave.Minutes} dəq · {SafeText.Truncate(leave.Reason, 200)}",
        });
        await _db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);

        // The reason stays out of the push: it can be about someone's health, and a push travels through the
        // browser vendor's push service and shows on a lock screen. The approver reads it in the panel.
        var approvers = await HourlyLeaveRules.ApproversAsync(_db, employee, ct);
        await HourlyLeaveViews.NotifyAsync(_notifier, approvers, "Saatlıq icazə müraciəti",
            $"{employee.FullName}: {HourlyLeaveViews.Span(leave, _timeZone)}",
            "/admin/hourly-leaves", _timeZone, respectNight: true, _clock.GetUtcNow().UtcDateTime, _logger);

        return StatusCode(StatusCodes.Status201Created,
            (await HourlyLeaveViews.ToViewsAsync(_db, [leave], _timeZone, me, ct))[0]);
    }

    // POST /api/hourly-leaves/{id}/cancel — withdraw one's own request before anybody decided it.
    [HttpPost("{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        await using var tx = await LockAsync(me, ct);
        var leave = await _db.HourlyLeaves.FirstOrDefaultAsync(h => h.Id == id && h.EmployeeId == me, ct);
        if (leave is null)
            return NotFound(new { error = "LeaveNotFound" });
        if (leave.Status != HourlyLeaveStatus.Pending)
            return Conflict(new { error = "AlreadyDecided", status = leave.Status.ToString() });

        leave.Status = HourlyLeaveStatus.Cancelled;
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = me,
            EventType = AuditEventType.HourlyLeaveDecided,
            Reason = $"Geri götürüldü · {HourlyLeaveViews.Span(leave, _timeZone)}",
        });
        await _db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return Ok((await HourlyLeaveViews.ToViewsAsync(_db, [leave], _timeZone, me, ct))[0]);
    }

    private async Task<IDbContextTransaction?> LockAsync(Guid employeeId, CancellationToken ct)
    {
        if (!_db.Database.IsRelational())
            return null;
        var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})",
            [HourlyLeaveRules.LockSpace, LockKey(employeeId)], ct);
        return tx;
    }

    internal static int LockKey(Guid id)
    {
        Span<byte> b = stackalloc byte[16];
        id.TryWriteBytes(b);
        return BitConverter.ToInt32(b[..4]) ^ BitConverter.ToInt32(b[4..8])
             ^ BitConverter.ToInt32(b[8..12]) ^ BitConverter.ToInt32(b[12..]);
    }
}
