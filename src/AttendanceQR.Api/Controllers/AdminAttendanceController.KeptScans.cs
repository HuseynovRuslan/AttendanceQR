using AttendanceQR.Api.Contracts;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// «Saxlanılmış skanlar» — the scans the scan path could not decide by itself and KEPT for a person instead of refusing or
/// dropping them (KeptScan; the owner's rule of 08.12.2026, round 2). Listed on «Problemlər» and decided here, one at a
/// time, with a reason: dismissed, or turned into an arrival, an exit, or a new stretch — through the same guards a
/// hand-typed time goes through (ManualTimeGuard), under the person's lock, so a decision never lays a stretch over another
/// or makes a day longer than a day can be.
/// </summary>
public partial class AdminAttendanceController
{
    /// <summary>
    /// GET /api/admin/attendance/kept-scans — the kept scans still waiting, oldest first (each is a day's pay to somebody).
    /// The same scope as the open-records and review lists: a manager sees the scans taken at their branches.
    /// </summary>
    [Permission(AccessPermissions.AttendanceView)]
    [HttpGet("kept-scans")]
    public async Task<IActionResult> KeptScans()
    {
        var ct = HttpContext.RequestAborted;
        var managed = User.Role() == EmployeeRole.Manager
            ? await LocationScopeRules.ManagedLocationIdsAsync(_db, User.EmployeeId(), ct)
            : null;

        // A manager sees the scans taken at their branches and those of their branches' people, wherever they were taken —
        // the people the bell counts for them (AdminNotificationsController).
        var rows = await (
            from k in _db.KeptScans.AsNoTracking()
            where k.ResolvedAtUtc == null
            join e in _db.Employees on k.EmployeeId equals e.Id
            where managed == null || managed.Contains(k.LocationId) || managed.Contains(e.LocationId)
            orderby k.ScanAtUtc
            select new
            {
                k.Id, k.EmployeeId, e.FullName, e.Role, EmployeeLocationId = e.LocationId, k.LocationId, k.AttendanceDate,
                k.ScanAtUtc, k.ReceivedAtUtc, k.Offline, k.OfflineFlags, k.Reason, k.RelatedRecordId,
                HasPhoto = k.Photo != null, k.AccuracyMeters, k.MockLocation, k.Qrless,
            })
            .Take(200)
            .ToListAsync(ct);

        var locationIds = rows.Select(r => r.LocationId).Distinct().ToList();
        var locations = locationIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Locations.AsNoTracking().Where(l => locationIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var relatedIds = rows.Where(r => r.RelatedRecordId != null).Select(r => r.RelatedRecordId!.Value).Distinct().ToList();
        var related = relatedIds.Count == 0
            ? new Dictionary<Guid, AttendanceRecord>()
            : await _db.AttendanceRecords.AsNoTracking().Where(r => relatedIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, ct);

        var me = User.EmployeeId();
        return Ok(rows.Select(x =>
        {
            var rec = x.RelatedRecordId is Guid rid && related.TryGetValue(rid, out var found) ? found : null;
            var live = rec is { VoidedAtUtc: null, CheckInAtUtc: not null };
            return new
            {
                keptScanId = x.Id,
                employeeId = x.EmployeeId,
                employeeName = x.FullName,
                locationName = locations.TryGetValue(x.LocationId, out var name) ? name : null,
                attendanceDate = x.AttendanceDate,
                scanAtUtc = x.ScanAtUtc,
                receivedAtUtc = x.ReceivedAtUtc,
                offline = x.Offline,
                offlineFlags = x.OfflineFlags == OfflineScanFlags.None ? null : x.OfflineFlags.ToString(),
                reason = x.Reason,
                hasPhoto = x.HasPhoto,
                accuracyMeters = x.AccuracyMeters,
                mockLocation = x.MockLocation,
                qrless = x.Qrless,
                related = rec is null ? null : new
                {
                    recordId = rec.Id,
                    attendanceDate = rec.AttendanceDate,
                    checkInAtUtc = rec.CheckInAtUtc,
                    checkOutAtUtc = rec.CheckOutAtUtc,
                    voided = rec.VoidedAtUtc != null,
                },
                // What the scan's time could become — hints for the screen; the decision is judged again when it is made.
                // The arrival only to an EARLIER time, and a near one (EarlierArrivalHint): a later one would shorten the
                // stretch with one click, and one hours before it is a stretch of its own (a queued night before a
                // morning's session), not its arrival — moved there, the morning would run from last night.
                canCheckIn = live && x.ScanAtUtc < rec!.CheckInAtUtc && rec.CheckInAtUtc - x.ScanAtUtc < EarlierArrivalHint,
                canCheckOut = live && x.ScanAtUtc > rec!.CheckInAtUtc && x.ScanAtUtc != rec.CheckOutAtUtc,
                // The same rule the write applies (KeptScanDecision → CorrectorAsync), so the screen can say who must decide.
                decidable = x.EmployeeId != me
                            && (managed is null
                                || ((x.Role == EmployeeRole.Employee || x.Role == EmployeeRole.Manager)
                                    && managed.Contains(x.EmployeeLocationId))),
            };
        }));
    }

    /// <summary>
    /// GET /api/admin/attendance/kept-scans/{id}/photo — the selfie a kept scan carried, while it waits. Served from the
    /// row itself (it never went to storage: it belonged to no record), never cached; the same scope as the list.
    /// </summary>
    [Permission(AccessPermissions.AttendanceView)]
    [HttpGet("kept-scans/{keptScanId:guid}/photo")]
    public async Task<IActionResult> KeptScanPhoto(Guid keptScanId)
    {
        var ct = HttpContext.RequestAborted;
        var row = await (
                from k in _db.KeptScans.AsNoTracking()
                where k.Id == keptScanId
                join e in _db.Employees on k.EmployeeId equals e.Id
                select new { k.LocationId, HomeLocationId = e.LocationId, k.Photo })
            .FirstOrDefaultAsync(ct);
        if (row?.Photo is not { Length: > 0 } bytes)
            return NotFound(new { error = "PhotoNotFound" });
        if (User.Role() == EmployeeRole.Manager
            && await LocationScopeRules.ManagedLocationIdsAsync(_db, User.EmployeeId(), ct) is var managed
            && !managed.Contains(row.LocationId) && !managed.Contains(row.HomeLocationId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });
        Response.Headers.CacheControl = "no-store";
        return File(bytes, ImageType(bytes));
    }

    /// <summary>
    /// POST /api/admin/attendance/kept-scans/{id}/resolve — a person decides a kept scan.
    ///   • <c>Dismiss</c>: it was nothing (a confused tap, a repeat). The attendance does not change.
    ///   • <c>CheckIn</c>: its time becomes the arrival of the stretch it was kept beside (an earlier arrival from the queue).
    ///   • <c>CheckOut</c>: its time becomes that stretch's exit (an unconfirmed early exit that was real; a later exit).
    ///   • <c>NewStretch</c>: a stretch written from it — arrival at its time, at its branch, with its position and selfie;
    ///     the exit typed by the person, or none (the next scan closes it).
    /// Never on one's own day, only within the caller's correction scope, a reason always; every time held to what typing it
    /// in is held to (ManualTimeGuard). Under the person's lock, the kept row and the stretch judged as they stand after any
    /// scan or edit that held it first: a second decision on the same scan is «AlreadyResolved».
    /// </summary>
    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpPost("kept-scans/{keptScanId:guid}/resolve")]
    public async Task<IActionResult> KeptScanDecision(Guid keptScanId, [FromBody] KeptScanDecisionRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (CorrectionReason.Clean(request.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });
        if (request.Outcome is not (KeptScanDecisionRequest.Dismiss or KeptScanDecisionRequest.CheckIn
            or KeptScanDecisionRequest.CheckOut or KeptScanDecisionRequest.NewStretch))
            return BadRequest(new { error = "InvalidOutcome" });

        var kept = await _db.KeptScans.FirstOrDefaultAsync(k => k.Id == keptScanId, ct);
        if (kept is null)
            return NotFound(new { error = "KeptScanNotFound" });
        if (OwnDay(kept.EmployeeId) is { } own)
            return own;
        var (refusal, _) = await CorrectorAsync(kept.EmployeeId, "OutOfScope");
        if (refusal is not null)
            return refusal;

        await using var work = await ManualTimeGuard.LockPersonAsync(_db, kept.EmployeeId, ct);
        if (!await ReloadedAsync(kept))
            return NotFound(new { error = "KeptScanNotFound" });
        if (kept.ResolvedAtUtc is not null)
            return Conflict(new { error = "AlreadyResolved" });

        var requesterId = User.EmployeeId();
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var scan = ManualTimeRules.AsUtc(kept.ScanAtUtc);
        AttendanceRecord? result = null;
        string? before = null;

        if (request.Outcome is KeptScanDecisionRequest.CheckIn or KeptScanDecisionRequest.CheckOut)
        {
            var record = kept.RelatedRecordId is Guid rid
                ? await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == rid, ct)
                : null;
            if (record is null)
                return Conflict(new { error = "RelatedRecordMissing" });
            if (record.VoidedAtUtc is not null)
                return Conflict(new { error = "AlreadyVoided" });
            var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == record.LocationId, ct);
            if (location is null)
                return BadRequest(new { error = "LocationNotFound" });
            before = Times(record);

            if (request.Outcome == KeptScanDecisionRequest.CheckIn)
            {
                if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                        record.CheckInAtUtc, record.CheckOutAtUtc, scan, record.CheckOutAtUtc, _timeZone,
                        judgeCheckInDay: true, zeroLengthAllowed: false, ct: ct) is { } error)
                    return BadRequest(new { error });
                await ApplyTimesAsync(record, location, scan, null, requesterId);
            }
            else
            {
                if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                        record.CheckInAtUtc, record.CheckOutAtUtc, record.CheckInAtUtc, scan, _timeZone,
                        judgeCheckInDay: false, zeroLengthAllowed: false, ct: ct) is { } error)
                    return BadRequest(new { error });
                await ApplyTimesAsync(record, location, null, scan, requesterId);
            }
            result = record;
        }
        else if (request.Outcome == KeptScanDecisionRequest.NewStretch)
        {
            var checkOut = ManualTimeRules.AsUtc(request.CheckOutAtUtc);
            var date = kept.AttendanceDate;
            var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == kept.EmployeeId, ct);
            if (employee is null)
                return NotFound(new { error = "EmployeeNotFound" });
            // At the branch the scan was taken at, when it still exists — as the scan would have filed it.
            var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == kept.LocationId, ct)
                           ?? await _db.Locations.FirstOrDefaultAsync(l => l.Id == employee.LocationId, ct);
            if (location is null)
                return BadRequest(new { error = "LocationNotFound" });
            if (checkOut is null)
            {
                // Left open, a stretch is closed by the person's next scan — so only where that scan will be its exit. A
                // past day's open stretch is a forgotten check-out the moment it is written, and a night worker's morning
                // one would be set aside by tonight's arrival (the evening rule parks an open morning) instead of closed:
                // the exit is typed with the decision (independent review, 08.12.2026 round 2).
                var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_clock.GetUtcNow().UtcDateTime, _timeZone));
                if (date < todayLocal)
                    return BadRequest(new { error = "CheckOutRequired" });
                var shiftThatDay = EffectiveShift.Resolve(employee, await ScheduleForAsync(employee, date), location);
                var scanLocal = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(scan, _timeZone));
                if (shiftThatDay.IsOvernightOn(date) && shiftThatDay.HoursOn(date).Start.Hour >= NightScanRules.MorningBefore
                    && scanLocal.Hour < NightScanRules.MorningBefore)
                    return BadRequest(new { error = "CheckOutRequired" });
                // A day holds one open stretch (IX_AttendanceRecords_OneOpenPerDay): one left open beside another open one
                // is refused by name — the open one's exit is typed first.
                if (await _db.AttendanceRecords.AnyAsync(r =>
                        r.EmployeeId == kept.EmployeeId && r.AttendanceDate == date && r.CheckOutAtUtc == null, ct))
                    return Conflict(new { error = "AnotherStretchOpen" });
            }
            if (await ManualTimeGuard.RefusalAsync(_db, kept.EmployeeId, date, null, null, null, scan, checkOut, _timeZone,
                    judgeCheckInDay: true, zeroLengthAllowed: false, ct: ct) is { } error)
                return BadRequest(new { error });

            var record = await NewRecordAsync(employee, location, date, scan, checkOut, requesterId);
            record.LocationId = location.Id;
            record.CheckInLatitude = kept.Latitude;
            record.CheckInLongitude = kept.Longitude;
            record.CheckInAccuracyMeters = kept.AccuracyMeters;
            record.CheckInMockLocation = kept.MockLocation;
            if (kept.Offline)
            {
                record.WasOffline = true;
                record.SubmittedAtUtc = kept.ReceivedAtUtc;
                record.CheckInReceivedAtUtc = kept.ReceivedAtUtc;
                record.CheckInOfflineFlags = kept.OfflineFlags;
            }
            _db.AttendanceRecords.Add(record);
            // The selfie it carried becomes the stretch's arrival photo: the upload worker takes it from the durable
            // queue as it takes a scan's (a poll, at the latest).
            if (kept.Photo is { Length: > 0 } photo)
                _db.PendingPhotoUploads.Add(new PendingPhotoUpload
                {
                    RecordId = record.Id, EmployeeId = record.EmployeeId, Bytes = photo, NextAttemptUtc = DateTime.UtcNow,
                });
            before = Times(null, null);
            result = record;
        }

        kept.ResolvedAtUtc = DateTime.UtcNow;
        kept.ResolvedByEmployeeId = requesterId;
        kept.Resolution = request.Outcome switch
        {
            KeptScanDecisionRequest.CheckIn => KeptScanResolution.CheckIn,
            KeptScanDecisionRequest.CheckOut => KeptScanResolution.CheckOut,
            KeptScanDecisionRequest.NewStretch => KeptScanResolution.NewStretch,
            _ => KeptScanResolution.Dismissed,
        };
        kept.ResultRecordId = result?.Id;
        kept.ResolutionNote = SafeText.Truncate(reason, 500);
        kept.Photo = null;

        DateOnly[] dates = result is null ? [] : [result.AttendanceDate];
        try
        {
            await PlanRebuilds.SaveWithNotesAsync(_db, dates, ct);
        }
        catch (DbUpdateException ex) when (IsSecondOpenStretch(ex))
        {
            return Conflict(new { error = "AnotherStretchOpen" });
        }
        var scanText = $"skan {kept.ScanAtUtc:yyyy-MM-dd HH:mm} UTC ({kept.Reason}{(kept.Offline ? ", oflayn" : "")})";
        if (result is not null)
            await WriteAuditAsync(kept.EmployeeId, requesterId, result.Id, ip,
                $"kept scan {kept.Id} → {request.Outcome}: {result.AttendanceDate:yyyy-MM-dd}, {before} → {Times(result)}, {scanText}",
                reason);
        else
        {
            _db.AuditLogs.Add(new AuditLog
            {
                EmployeeId = kept.EmployeeId,
                EventType = AuditEventType.ScanKeptForReview,
                Reason = Cap($"Dismissed|kept {kept.Id}|by {requesterId}|{scanText}. Səbəb: {reason}"),
                IpAddress = ip,
            });
            await _db.SaveChangesAsync(ct);
        }
        await work.CommitAsync();
        if (dates.Length > 0)
            await PlanRebuilds.FinishAsync(_db, _dailySummaryService, dates, _logger);

        return Ok(new
        {
            resolved = kept.Id,
            outcome = request.Outcome,
            record = result is null ? null : Project(result),
        });
    }

    /// <summary>
    /// How much earlier than a stretch's arrival a kept scan may be and still be offered as that arrival («Giriş et»). An
    /// offline tap the live one overtook is minutes before it (07:55 queued, 08:10 live); hours before, it is a stretch of
    /// its own. Only the hint — the decision itself is held to the hand-typed limits whatever is chosen.
    /// </summary>
    private static readonly TimeSpan EarlierArrivalHint = TimeSpan.FromHours(1);

    /// <summary>The image type of a selfie from its first bytes — the phone sends JPEG (Safari cannot encode WebP), an older
    /// one WebP.</summary>
    private static string ImageType(byte[] bytes) =>
        bytes is [0xFF, 0xD8, ..] ? "image/jpeg"
        : bytes is [0x89, 0x50, 0x4E, 0x47, ..] ? "image/png"
        : bytes.Length >= 12 && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P'
            ? "image/webp"
            : "application/octet-stream";
}
