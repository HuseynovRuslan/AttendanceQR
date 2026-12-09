using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Api.SiteVisits;
using AttendanceQR.Application.Common;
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
using Microsoft.Extensions.Options;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// The management side of «Sahə ziyarəti»: the visits as a list and on a map, filtered by person, structure, branch and
/// date; the ones the face check could not confirm — or that reached the server more than a day late — with a manager's
/// decision on each; and — for those only — the selfie beside the reference photo.
///
/// Who sees what is the visit's own branch (copied in when it was recorded) against the caller's scope for the right in
/// question: «field_visits.view» to list, «attendance.photos.view» to see a face, «field_visits.manage» to decide.
/// An administrator reaches the whole company, a branch manager their branches.
/// </summary>
[ApiController]
[Authorize(Roles = "Admin,Manager")]
[Route("api/admin/site-visits")]
[RequireFeature(TenantFeatures.SiteVisits)]
public class AdminSiteVisitsController : ControllerBase
{
    /// <summary>Advisory-lock space for one visit's decision ("SVIS"), so two managers cannot both decide it.</summary>
    internal const int LockSpace = 0x5356_4953;

    /// <summary>The list feeds a map as well: past this many rows the answer says it was cut, and the range should narrow.</summary>
    internal const int MaxRows = 1000;

    private readonly AppDbContext _db;
    private readonly IPhotoStorageService? _storage;
    private readonly TimeZoneInfo _timeZone;
    private readonly TimeProvider _clock;
    private readonly int _retentionDays;

    public AdminSiteVisitsController(
        AppDbContext db, AppOptions options,
        IPhotoStorageService? storage = null, IOptions<MinioOptions>? storageOptions = null, TimeProvider? clock = null)
    {
        _db = db;
        _storage = storage;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone);
        _clock = clock ?? TimeProvider.System;
        _retentionDays = storageOptions?.Value.RetentionDays ?? 90;
    }

    private Guid Me => User.EmployeeId();
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    // GET /api/admin/site-visits?from&to&employeeId&structureId&locationId&status
    // status: all (default) | verified | pending | review | approved | rejected.
    [Permission(AccessPermissions.FieldVisitsView)]
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? employeeId,
        [FromQuery] Guid? structureId, [FromQuery] Guid? locationId, [FromQuery] string? status)
    {
        var ct = HttpContext.RequestAborted;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Now, _timeZone));
        var end = to ?? today;
        var start = from ?? end.AddDays(-6);
        if (end < start)
            return BadRequest(new { error = "RangeInvalid" });
        if (end.DayNumber - start.DayNumber > 92)
            return BadRequest(new { error = "RangeTooLong" });

        var query = await ScopedAsync(AccessPermissions.FieldVisitsView, ct);
        if (query is null)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var fromUtc = StartOfDayUtc(start);
        var toUtc = StartOfDayUtc(end.AddDays(1));
        query = query.Where(v => v.VisitedAtUtc >= fromUtc && v.VisitedAtUtc < toUtc);
        if (employeeId is Guid person) query = query.Where(v => v.EmployeeId == person);
        if (structureId is Guid structure) query = query.Where(v => v.StructureId == structure);
        if (locationId is Guid branch) query = query.Where(v => v.LocationId == branch);
        switch ((status ?? "all").ToLowerInvariant())
        {
            case "all": break;
            case "verified": query = query.Where(v => v.Review == SiteVisitReview.None && v.FaceStatus == SiteVisitFaceStatus.Verified && !v.SyncedLate); break;
            case "pending": query = query.Where(v => v.Review == SiteVisitReview.None && v.FaceStatus == SiteVisitFaceStatus.Pending); break;
            case "review": query = query.Where(SiteVisitRules.NeedsReview); break;
            case "approved": query = query.Where(v => v.Review == SiteVisitReview.Approved); break;
            case "rejected": query = query.Where(v => v.Review == SiteVisitReview.Rejected); break;
            default: return BadRequest(new { error = "StatusInvalid" });
        }

        var rows = await query.OrderByDescending(v => v.VisitedAtUtc).Take(MaxRows + 1).ToListAsync(ct);
        var truncated = rows.Count > MaxRows;
        if (truncated) rows.RemoveAt(rows.Count - 1);
        return Ok(new
        {
            items = await SiteVisitViews.ToViewsAsync(_db, rows, Me, Now, _retentionDays, ct),
            truncated,
            from = start,
            to = end,
        });
    }

    // GET /api/admin/site-visits/review-count — the menu's badge: visits in the caller's reach waiting for a decision.
    [Permission(AccessPermissions.FieldVisitsView)]
    [HttpGet("review-count")]
    public async Task<IActionResult> ReviewCount()
    {
        var ct = HttpContext.RequestAborted;
        var query = await ScopedAsync(AccessPermissions.FieldVisitsView, ct);
        var me = Me;
        var count = query is null ? 0 : await query.Where(SiteVisitRules.NeedsReview).CountAsync(v => v.EmployeeId != me, ct);
        return Ok(new { count });
    }

    // GET /api/admin/site-visits/{id}/photo — the selfie beside the reference photo, for a visit there is a reason to
    // look at (not confirmed by the face check, or decided by a manager). A verified visit's face is never sent.
    [Permission(AccessPermissions.AttendancePhotosView)]
    [HttpGet("{id:guid}/photo")]
    public async Task<IActionResult> Photo(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var query = await ScopedAsync(AccessPermissions.AttendancePhotosView, ct);
        var visit = query is null ? null : await query.FirstOrDefaultAsync(v => v.Id == id, ct);
        if (visit is null)
            return NotFound(new { error = "VisitNotFound" });
        if (!SiteVisitRules.PhotoMayBeShown(visit))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotFlagged" });
        if (visit.PhotoKey is null || visit.ReceivedAtUtc < Now.AddDays(-_retentionDays))
            return StatusCode(StatusCodes.Status410Gone, new { error = "PhotoExpired" });
        if (_storage is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "StorageUnavailable" });

        var referenceKey = await _db.Employees.AsNoTracking()
            .Where(e => e.Id == visit.EmployeeId)
            .Select(e => e.ReferencePhotoKey)
            .FirstOrDefaultAsync(ct);
        return Ok(new
        {
            visitPhotoUrl = await _storage.GetPresignedUrlAsync(visit.PhotoKey, ct),
            referencePhotoUrl = referenceKey is null ? null : await _storage.GetPresignedUrlAsync(referenceKey, ct),
        });
    }

    // POST /api/admin/site-visits/{id}/review — accept or reject a visit the face check did not confirm by itself.
    [Permission(AccessPermissions.FieldVisitsManage)]
    [HttpPost("{id:guid}/review")]
    public async Task<IActionResult> ReviewVisit(Guid id, [FromBody] SiteVisitReviewRequest body)
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        // A support session reads, it does not decide: the decision would be filed under the borrowed admin's name.
        if (User.IsImpersonating())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotDuringImpersonation" });
        var note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
        if (!body.Approve && (note is null || note.Length < SiteVisitRules.ReviewNoteMin))
            return BadRequest(new { error = "NoteRequired" });
        if (note is { Length: > SiteVisitRules.NoteMax })
            return BadRequest(new { error = "NoteTooLong" });

        var query = await ScopedAsync(AccessPermissions.FieldVisitsManage, ct);
        if (query is null || !await query.AnyAsync(v => v.Id == id, ct))
            return NotFound(new { error = "VisitNotFound" });

        await using var tx = await LockAsync(id, ct);
        var visit = await _db.SiteVisits.FirstAsync(v => v.Id == id, ct);
        if (visit.EmployeeId == me)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OwnVisit" });
        // Reading a visit is not deciding it. Deciding asks what acting on a field visit asks: the visitor is somebody
        // this caller manages — never an Admin.
        if (!await LocationScopeRules.CanManageEmployeeAsync(_db, me, User.Role(), visit.EmployeeId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });
        if (visit.Review != SiteVisitReview.None)
            return Conflict(new { error = "AlreadyReviewed" });
        // A matching face settles a visit by itself — unless it reached the server too late to trust its time.
        if (visit.FaceStatus == SiteVisitFaceStatus.Verified && !visit.SyncedLate)
            return Conflict(new { error = "NothingToReview" });

        var now = Now;
        visit.Review = body.Approve ? SiteVisitReview.Approved : SiteVisitReview.Rejected;
        visit.ReviewedByEmployeeId = me;
        visit.ReviewedAtUtc = now;
        visit.ReviewNote = note;
        // A decision ends the background check: a person has answered the question it was asking.
        visit.NextFaceCheckAtUtc = null;
        var local = TimeZoneInfo.ConvertTimeFromUtc(visit.VisitedAtUtc, _timeZone);
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = visit.EmployeeId,
            EventType = AuditEventType.SiteVisitReviewed,
            Reason = SafeText.Truncate(
                $"Ziyarət {local:dd.MM.yyyy HH:mm} · üz: {visit.FaceStatus}{(visit.SyncedLate ? " · serverə 24 saatdan gec çatıb" : "")}"
                + $" · {(body.Approve ? "təsdiqləndi" : "rədd edildi")}"
                + $" · qərar verən {me}{(note is null ? "" : $" · {note}")}", 1000),
            CreatedAtUtc = now,
        });
        await _db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);

        return Ok((await SiteVisitViews.ToViewsAsync(_db, [visit], me, now, _retentionDays, ct))[0]);
    }

    /// <summary>
    /// The company's visits as far as the caller's scope for <paramref name="permission"/> reaches. Null when it reaches
    /// nowhere.
    ///
    /// Where AND whose. The branch the visit was recorded at must be in reach, and the visitor must be somebody the
    /// field-visit surface lets this caller read (LocationScopeRules.FieldVisitReach, the owner's hierarchy): the plain
    /// staff there; a branch manager only for a Structure Manager over that branch, and never another Structure Manager;
    /// never an Admin. A branch alone said nothing about the person — a manager read, opened and could reject the visits
    /// of an Admin or a fellow manager whose home was a branch they ran. One's own visits stay in one's list (deciding
    /// one is refused). An administrator reaches everybody.
    /// </summary>
    private async Task<IQueryable<SiteVisit>?> ScopedAsync(string permission, CancellationToken ct)
    {
        var me = Me;
        var scope = await LocationScopeRules.ScopeAsync(_db, me, User.Role(), permission, ct);
        if (!scope.Any)
            return null;
        var query = _db.SiteVisits.AsNoTracking();
        if (scope.Company)
            return query;
        var branches = scope.Branches.ToList();
        var reach = await LocationScopeRules.FieldVisitReachAsync(_db, me, branches, ct);
        var timekeepers = reach.TimekeeperBranches.ToList();
        var structureManagers = reach.StructureManagers.ToList();
        return query.Where(v => v.EmployeeId == me
            || (v.LocationId != null && branches.Contains(v.LocationId.Value)
                && _db.Employees.Any(e => e.Id == v.EmployeeId
                    && (e.Role == EmployeeRole.Employee
                        || (e.Role == EmployeeRole.Manager && timekeepers.Contains(v.LocationId.Value)
                            && !structureManagers.Contains(e.Id))))));
    }

    private DateTime StartOfDayUtc(DateOnly day) =>
        TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), _timeZone);

    private async Task<IDbContextTransaction?> LockAsync(Guid visitId, CancellationToken ct)
    {
        if (!_db.Database.IsRelational())
            return null;
        var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})",
            [LockSpace, HourlyLeavesController.LockKey(visitId)], ct);
        return tx;
    }
}
