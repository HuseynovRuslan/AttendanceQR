using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Leaves;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// Admin-approved leave/permission ranges. Adding or removing one immediately recomputes every
/// date in its range's DailySummary rows so reports agree right away, not just after the next
/// nightly run.
/// </summary>
[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/leaves")]
public class AdminLeaveController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IDailySummaryService _dailySummaryService;
    private readonly TimeZoneInfo _zone;
    private readonly ILogger<AdminLeaveController>? _logger;

    public AdminLeaveController(
        AppDbContext db, IDailySummaryService dailySummaryService, AppOptions appOptions,
        ILogger<AdminLeaveController>? logger = null)
    {
        _db = db;
        _dailySummaryService = dailySummaryService;
        _zone = ScheduleRevisions.Zone(appOptions.TimeZone);
        _logger = logger;
    }

    [Permission(AccessPermissions.LeavesView, AtCompany = true)]
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? employeeId)
    {
        var query = _db.LeaveRecords.AsQueryable();
        if (from is not null)
            query = query.Where(l => l.ToDate >= from);
        if (to is not null)
            query = query.Where(l => l.FromDate <= to);
        if (employeeId is not null)
            query = query.Where(l => l.EmployeeId == employeeId);

        var leaves = await query.OrderByDescending(l => l.FromDate).ToListAsync(HttpContext.RequestAborted);

        var employeeNames = await _db.Employees
            .ToDictionaryAsync(e => e.Id, e => e.FullName, HttpContext.RequestAborted);

        return Ok(leaves.Select(l => new
        {
            id = l.Id,
            employeeId = l.EmployeeId,
            employeeName = employeeNames.GetValueOrDefault(l.EmployeeId, "—"),
            fromDate = l.FromDate,
            toDate = l.ToDate,
            type = l.Type.ToString(),
            note = l.Note,
            createdAtUtc = l.CreatedAtUtc
        }));
    }

    // Anyone in the company may be filed for here (CompanyLeaveSubjects); a batch where nobody could be filed is 409.
    [Permission(AccessPermissions.LeavesManage, AtCompany = true)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] LeaveRecordRequest request)
    {
        var result = await Operations().CreateAsync(request, new CompanyLeaveSubjects(_db),
            LeaveActor.Of(HttpContext, LeaveRecordAudit.Via.AdminCreate), HttpContext.RequestAborted);
        if (result.Error is { } error)
            return BadRequest(LeaveResponses.Refusal(error));
        if (result.Created.Count == 0)
            return Conflict(new { error = "AllOverlap", skipped = LeaveResponses.Skipped(result) });
        return Ok(LeaveResponses.Batch(result, request));
    }

    [Permission(AccessPermissions.LeavesManage, AtCompany = true)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        // Any leave in the company: the tenant filter is the only boundary on this desk.
        var leave = await _db.LeaveRecords.FirstOrDefaultAsync(l => l.Id == id);
        if (leave is null)
            return NotFound(new { error = "NotFound" });

        // Gone by the time its person's lock was held: another removal of it committed first (G2). The company desk is
        // never refused under the lock (CompanyLeaveSubjects.StillAllowedAsync).
        if (await Operations().RemoveAsync(leave, new CompanyLeaveSubjects(_db),
                LeaveActor.Of(HttpContext, LeaveRecordAudit.Via.AdminDelete), HttpContext.RequestAborted) != LeaveRemoval.Removed)
            return NotFound(new { error = "NotFound" });
        return Ok(new { deleted = id });
    }

    private LeaveRecordOperations Operations() => new(_db, _dailySummaryService, _zone, _logger);
}
