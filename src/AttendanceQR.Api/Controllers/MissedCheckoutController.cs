using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// Employee side of the "forgot to check out" flow. The home banner asks here whether the caller has a
/// past day left open; if so, they submit the time they actually left. It becomes a request a
/// manager/admin approves — the employee never writes their own hours. Deterrents: a required reason
/// and a per-calendar-month cap so this stays a safety net, not a habit.
/// </summary>
[ApiController]
[Authorize]
[Route("api/attendance/missed-checkout")]
public class MissedCheckoutController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly TimeZoneInfo _timeZone;

    // Per-calendar-month cap on self-reports before the employee must go through the admin directly.
    public const int MonthlyLimit = 3;

    public MissedCheckoutController(AppDbContext db, AppOptions options)
    {
        _db = db;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone);
    }

    /// <summary>The company day — what AttendanceDate is stamped with. See AttendanceController.Scan.</summary>
    /// <summary>Was this person on «Elastik qrafik» on <paramref name="date"/>? Resolved like the scan resolves it.</summary>
    private async Task<bool> IsFlexibleOnAsync(Guid employeeId, DateOnly date)
    {
        var ct = HttpContext.RequestAborted;
        var employee = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null) return false;
        var location = await _db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Id == employee.LocationId, ct);
        if (location is null) return false;
        var schedule = await ShiftResolver.ScheduleOnAsync(_db, employeeId, employee.ScheduleId, date, ct);
        return EffectiveShift.Resolve(employee, schedule, location).IsFlexible;
    }

    private DateOnly TodayLocal() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone));

    // GET /api/attendance/missed-checkout — for the home banner: the oldest open past day (if any),
    // this month's self-report count, the cap, and whether a request is already pending for that day.
    [HttpGet]
    public async Task<IActionResult> Status()
    {
        var employeeId = User.EmployeeId();

        var today = TodayLocal();

        // A morning the evening arrival PARKED instead of deleting (AttendanceReview.MorningParked) is a forgotten check-out
        // to the person who forgot it: closed at its own check-in only to free the day for the night, counted for nothing.
        var open = await _db.AttendanceRecords
            .Where(r => r.EmployeeId == employeeId && r.CheckInAtUtc != null && r.AttendanceDate < today
                        && (r.CheckOutAtUtc == null
                            || (r.ReviewReason == AttendanceReview.MorningParked && r.ReviewResolvedAtUtc == null
                                && r.VoidedAtUtc != null)))
            .OrderByDescending(r => r.AttendanceDate)
            .Select(r => new { r.Id, r.AttendanceDate, r.CheckInAtUtc })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);

        // «Elastik qrafik»: last night's session is not a forgotten check-out while a scan can still close it — the
        // person may be at work right now. Only once FlexibleScanRules says it is stale does the banner speak.
        if (open?.CheckInAtUtc is DateTime openedAt && open.AttendanceDate == today.AddDays(-1)
            && !FlexibleScanRules.IsForgotten(openedAt, open.AttendanceDate, DateTime.UtcNow, today)
            && await IsFlexibleOnAsync(employeeId, open.AttendanceDate))
            open = null;

        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var monthlyCount = await CountThisMonthAsync(employeeId, monthStart, HttpContext.RequestAborted);

        var pending = open is not null && await _db.MissedCheckoutRequests.AnyAsync(
            r => r.AttendanceRecordId == open.Id && r.Status == MissedCheckoutStatus.Pending,
            HttpContext.RequestAborted);

        return Ok(new
        {
            openDay = open is null ? null : new
            {
                recordId = open.Id,
                attendanceDate = open.AttendanceDate,
                checkInAtUtc = open.CheckInAtUtc
            },
            monthlyCount,
            limit = MonthlyLimit,
            pending
        });
    }

    // POST /api/attendance/missed-checkout — submit the claimed check-out time for a forgotten day.
    [HttpPost]
    public async Task<IActionResult> Submit([FromBody] MissedCheckoutRequestBody request)
    {
        var employeeId = User.EmployeeId();

        if (string.IsNullOrWhiteSpace(request.Reason))
            return BadRequest(new { error = "ReasonRequired" });
        var reason = request.Reason.Trim();
        reason = SafeText.Truncate(reason, 300);

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(
            r => r.Id == request.RecordId && r.EmployeeId == employeeId, HttpContext.RequestAborted);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });
        if (record.CheckInAtUtc is null)
            return BadRequest(new { error = "NoCheckIn" });
        // A parked morning is still open for a claim — see Status (AttendanceReview.IsParked).
        if (record.CheckOutAtUtc is not null && !AttendanceReview.IsParked(record))
            return Conflict(new { error = "AlreadyClosed" });
        if (record.AttendanceDate >= TodayLocal())
            return BadRequest(new { error = "NotPastDay" });

        // DAT-001: the claimed time is held to the limits of any hand-typed one (ManualTimeRules) — not in the future,
        // after the check-in, and at most a day after it. The approval asks again, with the person's other days; a
        // claim of five days' work is refused here, where the person who typed it can still correct it.
        var checkOut = ManualTimeRules.AsUtc(request.CheckOutAtUtc);
        if (ManualTimeRules.Check(record.AttendanceDate, record.CheckInAtUtc, checkOut, DateTime.UtcNow, _timeZone,
                judgeCheckInDay: false, zeroLengthAllowed: false) is { } error)
            return BadRequest(new { error });

        // Cap reached — the employee must talk to the admin instead of self-reporting again.
        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        if (await CountThisMonthAsync(employeeId, monthStart, HttpContext.RequestAborted) >= MonthlyLimit)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "MonthlyLimitReached" });

        if (await _db.MissedCheckoutRequests.AnyAsync(
                r => r.AttendanceRecordId == record.Id && r.Status == MissedCheckoutStatus.Pending,
                HttpContext.RequestAborted))
            return Conflict(new { error = "AlreadyRequested" });

        var mc = new MissedCheckoutRequest
        {
            EmployeeId = employeeId,
            AttendanceRecordId = record.Id,
            AttendanceDate = record.AttendanceDate,
            RequestedCheckOutAtUtc = checkOut,
            Reason = reason,
            Status = MissedCheckoutStatus.Pending
        };
        _db.MissedCheckoutRequests.Add(mc);
        await _db.SaveChangesAsync(HttpContext.RequestAborted);

        return StatusCode(StatusCodes.Status201Created, new { id = mc.Id });
    }

    // Requests this calendar month that "used" the path — pending or approved (a rejected one isn't
    // counted against the employee).
    private Task<int> CountThisMonthAsync(Guid employeeId, DateTime monthStart, CancellationToken ct)
        => _db.MissedCheckoutRequests.CountAsync(
            r => r.EmployeeId == employeeId && r.RequestedAtUtc >= monthStart
                 && r.Status != MissedCheckoutStatus.Rejected, ct);
}
