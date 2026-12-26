using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Api.SiteVisits;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// The visitor's side of «Sahə ziyarəti»: record a visit (a position, a selfie, a moment) and see one's own. Only where
/// the company has the feature switched on; the management side is <see cref="AdminSiteVisitsController"/>.
///
/// Not under /api/admin, so a support (impersonation) session cannot record a visit in somebody's name —
/// ImpersonationBoundary refuses writes outside the admin surfaces.
///
/// A visit touches nothing else: no check-in, no check-out, no day's figures. Identity is the face check — refused on
/// the spot when it says «somebody else» or «nobody», recorded as waiting when the service cannot answer in time or the
/// visit was made without a connection, and handed to a manager when there is no reference photo to compare with.
/// </summary>
[ApiController]
[Authorize]
[Route("api/site-visits")]
[RequireFeature(TenantFeatures.SiteVisits)]
public class SiteVisitsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IFaceMatchService? _face;
    private readonly IPhotoStorageService? _storage;
    private readonly ILogger<SiteVisitsController> _logger;
    private readonly TimeProvider _clock;
    private readonly int _retentionDays;
    private readonly IMemoryCache? _attempts;

    public SiteVisitsController(
        AppDbContext db, ILogger<SiteVisitsController> logger,
        IFaceMatchService? face = null, IPhotoStorageService? storage = null, IOptions<MinioOptions>? storageOptions = null,
        TimeProvider? clock = null, IMemoryCache? attempts = null)
    {
        _db = db;
        _face = face;
        _storage = storage;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _retentionDays = storageOptions?.Value.RetentionDays ?? 90;
        _attempts = attempts;
    }

    private Guid Me => User.EmployeeId();

    // GET /api/site-visits/mine?days=30 — the caller's own visits, newest first.
    [HttpGet("mine")]
    public async Task<IActionResult> Mine([FromQuery] int? days)
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        var now = _clock.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-Math.Clamp(days ?? 30, 1, 90));
        var rows = await _db.SiteVisits.AsNoTracking()
            .Where(v => v.EmployeeId == me && v.VisitedAtUtc >= since)
            .OrderByDescending(v => v.VisitedAtUtc)
            .Take(100)
            .ToListAsync(ct);
        return Ok(await SiteVisitViews.ToViewsAsync(_db, rows, me, now, _retentionDays, ct));
    }

    // POST /api/site-visits — record a visit. Safe to send again: the same ClientVisitId is the same visit.
    [HttpPost]
    [RequestSizeLimit(SiteVisitRules.RequestMaxBytes)]
    public async Task<IActionResult> Record([FromBody] SiteVisitRequest body)
    {
        var ct = HttpContext.RequestAborted;
        var me = Me;
        var now = _clock.GetUtcNow().UtcDateTime;

        if (body.ClientVisitId == Guid.Empty)
            return BadRequest(new { error = SiteVisitRules.ClientVisitIdRequired });

        // Sent before and recorded: the same answer again, so a lost response cannot become a second visit.
        var existing = await _db.SiteVisits.AsNoTracking()
            .FirstOrDefaultAsync(v => v.EmployeeId == me && v.ClientVisitId == body.ClientVisitId, ct);
        if (existing is not null)
            return Ok(await SingleViewAsync(existing, me, now, ct));

        // Everything below may cost something — a face comparison, an object in storage, a row, an audit line — so a
        // person's sends are budgeted first (SiteVisitRules.MaxAttemptsPerWindow). 429: the phone keeps it and retries.
        if (!TakeAttempt(me))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = SiteVisitRules.TooManyVisits });

        var employee = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == me && e.IsActive, ct);
        if (employee is null)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });
        // The selfie IS the proof here, and somebody excused from photos cannot give it.
        if (employee.PhotoExempt)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = SiteVisitRules.PhotoExempt });

        if (body.MockLocation == true)
            return await RefuseAsync(employee, SiteVisitRules.MockLocation, "saxta GPS tətbiqi", ct);
        if (!SiteVisitRules.IsValidPosition(body.Latitude, body.Longitude))
            return BadRequest(new { error = SiteVisitRules.LocationInvalid });

        var note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
        if (note is { Length: > SiteVisitRules.NoteMax })
            return BadRequest(new { error = SiteVisitRules.NoteTooLong });

        var photo = SiteVisitRules.DecodePhoto(body.PhotoBase64);
        if (photo.Length == 0)
            return BadRequest(new { error = SiteVisitRules.PhotoRequired });
        if (photo.Length > SiteVisitRules.PhotoMaxBytes)
            return BadRequest(new { error = SiteVisitRules.PhotoTooLarge });
        if (photo.Length < SiteVisitRules.PhotoMinBytes || !SiteVisitRules.LooksLikeImage(photo))
            return BadRequest(new { error = SiteVisitRules.PhotoInvalid });

        var (visitedAt, adjusted) = SiteVisitRules.VisitTime(body.Offline, body.CapturedAtUtc, now);
        var accuracy = SiteVisitRules.Accuracy(body.AccuracyMeters);
        var branch = await _db.Locations.AsNoTracking()
            .Where(l => l.Id == employee.LocationId)
            .Select(l => new { l.Id, l.StructureId })
            .FirstOrDefaultAsync(ct);

        var visit = new SiteVisit
        {
            EmployeeId = me,
            LocationId = branch?.Id,
            StructureId = branch?.StructureId,
            VisitedAtUtc = visitedAt,
            ClientReportedAtUtc = body.CapturedAtUtc is DateTime c ? DateTime.SpecifyKind(c, DateTimeKind.Utc) : now,
            ReceivedAtUtc = now,
            WasOffline = body.Offline,
            ClockAdjusted = adjusted,
            // Sent more than a day after the phone says it happened: a manager looks at it, whatever the face says.
            SyncedLate = SiteVisitRules.SyncedLate(body.Offline, body.CapturedAtUtc, now),
            Latitude = body.Latitude,
            Longitude = body.Longitude,
            AccuracyMeters = accuracy,
            LowAccuracy = SiteVisitRules.IsLowAccuracy(accuracy),
            MockLocation = body.MockLocation,
            Note = note,
            FaceStatus = SiteVisitFaceStatus.Pending,
            ClientVisitId = body.ClientVisitId,
        };

        // Not to be compared without the person's agreement (FaceConsent): the visit goes straight to a manager, who looks
        // at the selfie.
        if (!FaceConsent.MayCompare(Request, employee))
            visit.FaceStatus = SiteVisitFaceStatus.Skipped;
        // The face, while the person is still there to take another selfie. Offline there is nobody to ask: the
        // visit waits for the background check instead.
        else if (!body.Offline)
        {
            var refusal = await CheckFaceAsync(employee, visit, photo, now, ct);
            if (refusal is not null)
                return await RefuseAsync(employee, refusal, refusal switch
                {
                    SiteVisitRules.FaceMismatch => "üz etalon şəkillə uyğun gəlmədi",
                    SiteVisitRules.MultiFace => "şəkildə bir neçə üz",
                    _ => "şəkildə üz yoxdur",
                }, ct);
        }
        if (visit.FaceStatus == SiteVisitFaceStatus.Pending)
            visit.NextFaceCheckAtUtc = now;

        // The selfie is the proof: without it stored there is no visit. The app keeps it and sends it again.
        try
        {
            if (_storage is null) throw new InvalidOperationException("Photo storage is not available.");
            visit.PhotoKey = await _storage.UploadCheckInPhotoAsync(me, visit.Id, photo, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Site visit photo for {EmployeeId} could not be stored", me);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = SiteVisitRules.PhotoStoreFailed });
        }

        _db.SiteVisits.Add(visit);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two sends of the same visit raced and the other one won (the unique key refused this one): it is
            // recorded, which is what was asked. Anything else is a real failure and goes on up.
            _db.ChangeTracker.Clear();
            var winner = await _db.SiteVisits.AsNoTracking()
                .FirstOrDefaultAsync(v => v.EmployeeId == me && v.ClientVisitId == body.ClientVisitId, ct);
            if (winner is null) throw;
            return Ok(await SingleViewAsync(winner, me, now, ct));
        }

        return StatusCode(StatusCodes.Status201Created, await SingleViewAsync(visit, me, now, ct));
    }

    /// <summary>
    /// Compares the selfie with the person's reference photo inside <see cref="SiteVisitRules.FaceBudget"/>. Returns a
    /// refusal code when the person should take another selfie; otherwise sets the visit's face status (verified,
    /// waiting, or handed to a manager when there is no reference).
    /// </summary>
    private async Task<string?> CheckFaceAsync(Employee employee, SiteVisit visit, byte[] photo, DateTime now, CancellationToken ct)
    {
        if (_face is null || !_face.Enabled)
            return null; // waits for the background check, which hands it to a person if the service never comes

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(SiteVisitRules.FaceBudget);
        try
        {
            if (string.IsNullOrWhiteSpace(employee.ReferencePhotoKey))
            {
                // Nothing to compare with — but whether a face is there at all is still worth asking while they can
                // take another one. Never approved automatically: a manager decides.
                var faces = await _face.DetectFaceCountAsync(photo, budget.Token);
                // -1: the service could not tell (an error, an open circuit, an image it would not read) — not «no
                // reference» yet. The visit waits for the background check, which asks again before a manager is.
                if (faces < 0) return null;
                if (faces == 0) return SiteVisitRules.NoFace;
                if (faces > 1) return SiteVisitRules.MultiFace;
                visit.FaceStatus = SiteVisitFaceStatus.NoReference;
                visit.FaceCheckedAtUtc = now;
                return null;
            }

            if (_storage is null) return null;
            var reference = await _storage.GetBytesAsync(employee.ReferencePhotoKey, budget.Token);
            var outcome = await _face.CompareAsync(reference, photo, budget.Token);
            switch (outcome.Status)
            {
                case FaceMatchStatus.Ok:
                    visit.FaceStatus = SiteVisitFaceStatus.Verified;
                    visit.FaceScore = outcome.Score;
                    visit.FaceCheckedAtUtc = _clock.GetUtcNow().UtcDateTime;
                    return null;
                case FaceMatchStatus.Mismatch:
                    return SiteVisitRules.FaceMismatch;
                case FaceMatchStatus.NoFace:
                    return SiteVisitRules.NoFace;
                case FaceMatchStatus.MultiFace:
                    return SiteVisitRules.MultiFace;
                case FaceMatchStatus.NoReference:
                    visit.FaceStatus = SiteVisitFaceStatus.NoReference;
                    visit.FaceCheckedAtUtc = _clock.GetUtcNow().UtcDateTime;
                    return null;
                default:
                    return null; // an error answer: waits for the background check
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Too slow or failed: the visit is not lost, it waits for the background check.
            _logger.LogInformation(ex, "Site visit face check for {EmployeeId} deferred", employee.Id);
            return null;
        }
    }

    /// <summary>One send out of this person's budget; false when it is spent. Counted before the work, so a send that
    /// then fails still spends it — otherwise forcing failures would be a free loop. No cache (a test): no budget.</summary>
    private bool TakeAttempt(Guid employeeId)
    {
        if (_attempts is null)
            return true;
        var key = $"sitevisit-attempts:{employeeId:N}";
        var used = _attempts.TryGetValue(key, out int n) ? n : 0;
        if (used >= SiteVisitRules.MaxAttemptsPerWindow)
            return false;
        _attempts.Set(key, used + 1, SiteVisitRules.AttemptWindow);
        return true;
    }

    /// <summary>A refusal leaves no visit behind, so the attempt itself is the record: who, when and why. No photo.</summary>
    private async Task<IActionResult> RefuseAsync(Employee employee, string code, string why, CancellationToken ct)
    {
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = employee.Id,
            EventType = AuditEventType.SiteVisitRefused,
            Reason = $"Ziyarət qəbul olunmadı: {why}",
            CreatedAtUtc = _clock.GetUtcNow().UtcDateTime,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Site visit refusal for {EmployeeId} could not be written to the audit log", employee.Id);
        }
        return UnprocessableEntity(new { error = code });
    }

    private async Task<SiteVisitViews.View> SingleViewAsync(SiteVisit visit, Guid me, DateTime now, CancellationToken ct) =>
        (await SiteVisitViews.ToViewsAsync(_db, [visit], me, now, _retentionDays, ct))[0];
}
