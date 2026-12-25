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
    /// A manager sees those of the PEOPLE of their branches — by the person's own branch, wherever the scan was taken: the
    /// people the bell counts for them (AdminNotificationsController, «ScanReview») and the people they may decide for
    /// (CorrectorAsync). Never somebody else's person because the scan was taken at their poster (independent audit
    /// 09.12.2026, AUD-01 and AUD-17).
    /// </summary>
    [Permission(AccessPermissions.AttendanceView)]
    [HttpGet("kept-scans")]
    public async Task<IActionResult> KeptScans()
    {
        var ct = HttpContext.RequestAborted;
        var me = User.EmployeeId();
        var role = User.Role();
        var managed = role == EmployeeRole.Manager
            ? await LocationScopeRules.ManagedLocationIdsAsync(_db, me, ct)
            : null;

        var rows = await (
            from k in _db.KeptScans.AsNoTracking()
            where k.ResolvedAtUtc == null
            join e in _db.Employees on k.EmployeeId equals e.Id
            where managed == null || managed.Contains(e.LocationId)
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

        // The selfie is offered only where the caller may open it — the photo's own rule (KeptScanPhoto), asked once per
        // person: a timekeeper or an observer follows the day without the face, and their screen shows no photo that
        // would only be refused.
        var faces = new Dictionary<Guid, bool>();
        foreach (var person in rows.Where(r => r.HasPhoto).Select(r => r.EmployeeId).Distinct())
            faces[person] = await LocationScopeRules.CanAccessEmployeeAsync(_db, me, role, person, ct,
                AccessPermissions.AttendancePhotosView);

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
                hasPhoto = x.HasPhoto && faces.GetValueOrDefault(x.EmployeeId),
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
                // The arrival of the OPEN stretch it came before, whose recorded arrival was its exit — a queued 08:55 the live
                // 18:05 exit overtook and was written as an arrival — within one stretch's reach (AUD-14). Not
                // for a scan within the hour before it — that one is most likely the arrival itself («Giriş et», canCheckIn), and
                // one click here would close the live stretch at its arrival (independent review of 10.12.2026).
                canCheckInAndOut = live && rec!.CheckOutAtUtc == null && x.ScanAtUtc < rec.CheckInAtUtc
                                   && rec.CheckInAtUtc - x.ScanAtUtc >= EarlierArrivalHint
                                   && rec.CheckInAtUtc - x.ScanAtUtc <= ManualTimeRules.MaxSpan,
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
    /// row itself (it never went to storage: it belonged to no record), never cached.
    ///
    /// A face is opened by the rule of the ordinary check-in selfie (AttendanceController.PhotoUrl), nothing wider: the
    /// right «attendance.photos.view», over the PERSON — the branch they belong to — never over the branch whose poster the
    /// scan was taken at (independent audit 09.12.2026, AUD-01 and AUD-02). A manager reaches the faces of the people they
    /// manage and nobody else's; a timekeeper or an observer sees the person's day, not their face. Another company's scan
    /// is not found at all (the tenant filter).
    /// </summary>
    [Permission(AccessPermissions.AttendancePhotosView)]
    [HttpGet("kept-scans/{keptScanId:guid}/photo")]
    public async Task<IActionResult> KeptScanPhoto(Guid keptScanId)
    {
        var ct = HttpContext.RequestAborted;
        var person = await _db.KeptScans.AsNoTracking()
            .Where(k => k.Id == keptScanId)
            .Select(k => (Guid?)k.EmployeeId)
            .FirstOrDefaultAsync(ct);
        if (person is not Guid employeeId)
            return NotFound(new { error = "PhotoNotFound" });
        if (!await LocationScopeRules.CanAccessEmployeeAsync(_db, User.EmployeeId(), User.Role(), employeeId, ct,
                AccessPermissions.AttendancePhotosView))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });
        var photo = await _db.KeptScans.AsNoTracking()
            .Where(k => k.Id == keptScanId)
            .Select(k => k.Photo)
            .FirstOrDefaultAsync(ct);
        if (photo is not { Length: > 0 } bytes)
            return NotFound(new { error = "PhotoNotFound" });
        Response.Headers.CacheControl = "no-store";
        return File(bytes, ImageType(bytes));
    }

    /// <summary>
    /// POST /api/admin/attendance/kept-scans/{id}/resolve — a person decides a kept scan.
    ///   • <c>Dismiss</c>: it was nothing (a confused tap, a repeat). The attendance does not change.
    ///   • <c>CheckIn</c>: its time becomes the arrival of the stretch it was kept beside (an earlier arrival from the queue).
    ///   • <c>CheckOut</c>: its time becomes that stretch's exit (an unconfirmed early exit that was real; a later exit), with
    ///     what the scan carried about that moment (<see cref="ExitScan"/>).
    ///   • <c>NewStretch</c>: a stretch written from it — arrival at its time, at its branch, with its position and selfie;
    ///     the exit typed by the person, or none (the next scan closes it).
    ///   • <c>CheckInAndOut</c>: it was the arrival of the OPEN stretch it came before, and that stretch's recorded arrival
    ///     was in fact its exit — a queued arrival the live exit overtook and was written as an arrival (independent audit
    ///     09.12.2026, AUD-14 and AUD-03). One decision writes the stretch [this scan → the recorded arrival]: on the same
    ///     day the stretch itself is given those times; across a night (this scan on the evening before) a stretch of that
    ///     evening is written from it and the morning's record is set aside, voided by the person deciding — never two
    ///     decisions and a void typed separately.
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
            or KeptScanDecisionRequest.CheckOut or KeptScanDecisionRequest.NewStretch or KeptScanDecisionRequest.CheckInAndOut))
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
        // CheckInAndOut across a night: the morning's record whose arrival was the exit, set aside — and its times before.
        AttendanceRecord? setAside = null;
        string? setAsideBefore = null;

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
                // The exit IS this scan: how sure the phone was, the mock mark and its offline receipt go with its time, as
                // a scanned check-out writes them (independent audit 09.12.2026, AUD-22).
                ExitScan.Of(kept).WriteTo(record);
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
            var location = await KeptScanLocationAsync(kept, employee, ct);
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

            result = await StretchFromKeptAsync(kept, employee, location, checkOut, requesterId);
            before = Times(null, null);
        }
        else if (request.Outcome == KeptScanDecisionRequest.CheckInAndOut)
        {
            var record = kept.RelatedRecordId is Guid rid
                ? await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == rid, ct)
                : null;
            if (record is null)
                return Conflict(new { error = "RelatedRecordMissing" });
            if (record.VoidedAtUtc is not null)
                return Conflict(new { error = "AlreadyVoided" });
            // Only an OPEN stretch: a closed one's recorded arrival is an arrival, its exit is on the books.
            if (record.CheckOutAtUtc is not null)
                return Conflict(new { error = RecordNotOpen });
            if (ManualTimeRules.AsUtc(record.CheckInAtUtc) is not DateTime arrival || scan >= arrival)
                return BadRequest(new { error = ScanNotBeforeArrival });
            if (arrival - scan > ManualTimeRules.MaxSpan)
                return BadRequest(new { error = ManualTimeRules.SpanTooLong });
            // What the recorded arrival carried about its moment — that scan was the exit. Read before anything moves.
            var exit = ExitScan.ArrivalOf(record);

            if (kept.AttendanceDate >= record.AttendanceDate)
            {
                // One day: the stretch itself runs from this scan to its recorded arrival. It keeps its own photo, as
                // «Giriş et» does; its arrival takes this scan's position and marks, its exit the recorded arrival's.
                var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == record.LocationId, ct);
                if (location is null)
                    return BadRequest(new { error = "LocationNotFound" });
                if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                        record.CheckInAtUtc, null, scan, arrival, _timeZone,
                        judgeCheckInDay: true, zeroLengthAllowed: false, ct: ct) is { } error)
                    return BadRequest(new { error });
                before = Times(record);
                await ApplyTimesAsync(record, location, scan, arrival, requesterId);
                ArrivalFrom(record, kept);
                exit.WriteTo(record);
                result = record;
            }
            else
            {
                // Across a night — this scan on the evening before, the open record on the morning after: the evening's
                // stretch is written from this scan, as «Yeni blok» writes one, closed at the recorded arrival; the morning's
                // record goes. Judged without that record, which this decision sets aside.
                var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == kept.EmployeeId, ct);
                if (employee is null)
                    return NotFound(new { error = "EmployeeNotFound" });
                var location = await KeptScanLocationAsync(kept, employee, ct);
                if (location is null)
                    return BadRequest(new { error = "LocationNotFound" });
                if (await ManualTimeGuard.RefusalAsync(_db, kept.EmployeeId, kept.AttendanceDate, record.Id,
                        null, null, scan, arrival, _timeZone,
                        judgeCheckInDay: true, zeroLengthAllowed: false, ct: ct) is { } error)
                    return BadRequest(new { error });

                result = await StretchFromKeptAsync(kept, employee, location, arrival, requesterId);
                exit.WriteTo(result);
                before = Times(null, null);
                setAsideBefore = Times(record);
                SetAside(record, requesterId, reason);
                setAside = record;
            }
        }

        Settle(kept, request.Outcome switch
        {
            KeptScanDecisionRequest.CheckIn => KeptScanResolution.CheckIn,
            KeptScanDecisionRequest.CheckOut => KeptScanResolution.CheckOut,
            KeptScanDecisionRequest.NewStretch => KeptScanResolution.NewStretch,
            KeptScanDecisionRequest.CheckInAndOut => KeptScanResolution.CheckInAndOut,
            _ => KeptScanResolution.Dismissed,
        }, result?.Id, requesterId, reason);

        DateOnly[] dates = result is null ? []
            : setAside is null ? [result.AttendanceDate]
            : [result.AttendanceDate, setAside.AttendanceDate];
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
            // One line for the whole decision — across a night, the stretch written and the record set aside together.
            await WriteAuditAsync(kept.EmployeeId, requesterId, result.Id, ip,
                $"kept scan {kept.Id} → {request.Outcome}: {result.AttendanceDate:yyyy-MM-dd}, {before} → {Times(result)}"
                + (setAside is null ? ""
                    : $"; record {setAside.Id} {setAside.AttendanceDate:yyyy-MM-dd}, {setAsideBefore} ləğv edildi "
                      + "(onun girişi bu blokun çıxışıdır)")
                + $", {scanText}",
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

    /// <summary>«Gəliş idi»: the stretch it would be made the arrival of has its exit already — its arrival is an arrival.</summary>
    private const string RecordNotOpen = "RecordNotOpen";

    /// <summary>«Gəliş idi»: the kept scan is not before the stretch's recorded arrival, so it cannot be that stretch's arrival.</summary>
    private const string ScanNotBeforeArrival = "ScanNotBeforeArrival";

    /// <summary>
    /// How much earlier than a stretch's arrival a kept scan may be and still be offered as that arrival («Giriş et»). An
    /// offline tap the live one overtook is minutes before it (07:55 queued, 08:10 live); hours before, it is a stretch of
    /// its own. Only the hint — the decision itself is held to the hand-typed limits whatever is chosen.
    /// </summary>
    private static readonly TimeSpan EarlierArrivalHint = TimeSpan.FromHours(1);

    /// <summary>The branch a stretch written from a kept scan is filed at: the one the scan was taken at, when it still
    /// exists — as the scan would have filed it — else the person's own.</summary>
    private async Task<Location?> KeptScanLocationAsync(KeptScan kept, Employee employee, CancellationToken ct) =>
        await _db.Locations.FirstOrDefaultAsync(l => l.Id == kept.LocationId, ct)
        ?? await _db.Locations.FirstOrDefaultAsync(l => l.Id == employee.LocationId, ct);

    /// <summary>
    /// A stretch written from a kept scan («Yeni blok», and «Gəliş idi» across a night): on the scan's company day, at
    /// <paramref name="location"/>, arrival at its time with what it carried (<see cref="ArrivalFrom"/>), the exit
    /// <paramref name="checkOut"/> or none. The selfie it carried becomes the stretch's arrival photo: the upload worker
    /// takes it from the durable queue as it takes a scan's (a poll, at the latest). Added, not saved.
    /// </summary>
    private async Task<AttendanceRecord> StretchFromKeptAsync(
        KeptScan kept, Employee employee, Location location, DateTime? checkOut, Guid requesterId)
    {
        var record = await NewRecordAsync(employee, location, kept.AttendanceDate, ManualTimeRules.AsUtc(kept.ScanAtUtc),
            checkOut, requesterId);
        record.LocationId = location.Id;
        ArrivalFrom(record, kept);
        _db.AttendanceRecords.Add(record);
        if (kept.Photo is { Length: > 0 } photo)
        {
            _db.PendingPhotoUploads.Add(new PendingPhotoUpload
            {
                RecordId = record.Id, EmployeeId = record.EmployeeId, Bytes = photo, NextAttemptUtc = DateTime.UtcNow,
            });
            if (kept.PhotoNotCompared)
                record.FaceMatchStatus = FaceMatchStatus.Skipped;
        }
        return record;
    }

    /// <summary>A stretch's arrival taken from a kept scan: where the phone stood, how sure it was, the mock mark, and — sent
    /// from the queue — when the server received it and what it doubted about the phone's time (SEC-003), as a scanned
    /// offline check-in writes them.</summary>
    private static void ArrivalFrom(AttendanceRecord record, KeptScan kept)
    {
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
    }

    /// <summary>
    /// What a scan carried about the moment it was taken, for the EXIT side of a stretch it closes: how sure the phone was
    /// of where it stood, the mock-location mark, and — sent from the queue — when the server received it and what it
    /// doubted about the phone's time (SEC-003), as a scanned offline check-out writes them (AttendanceController
    /// .CheckOutAsync). A time decided by a person is the scan's own time here, so what the scan said of it goes with it
    /// (independent audit 09.12.2026, AUD-22).
    /// </summary>
    private readonly record struct ExitScan(int? AccuracyMeters, bool? MockLocation, DateTime? ReceivedAtUtc, OfflineScanFlags Flags)
    {
        /// <summary>A kept scan made a stretch's exit.</summary>
        public static ExitScan Of(KeptScan kept) => new(kept.AccuracyMeters, kept.MockLocation,
            kept.Offline ? kept.ReceivedAtUtc : null, kept.Offline ? kept.OfflineFlags : OfflineScanFlags.None);

        /// <summary>A stretch's recorded arrival, which was in fact its exit («Gəliş idi»). Its receipt is there only when it
        /// came from the queue (AttendanceController writes it for an offline check-in alone).</summary>
        public static ExitScan ArrivalOf(AttendanceRecord record) => new(record.CheckInAccuracyMeters, record.CheckInMockLocation,
            record.CheckInReceivedAtUtc, record.CheckInReceivedAtUtc is null ? OfflineScanFlags.None : record.CheckInOfflineFlags);

        public void WriteTo(AttendanceRecord record)
        {
            record.CheckOutAccuracyMeters = AccuracyMeters;
            record.CheckOutMockLocation = MockLocation;
            if (ReceivedAtUtc is not null)
            {
                record.WasOffline = true;
                record.SubmittedAtUtc = ReceivedAtUtc;
            }
            record.CheckOutReceivedAtUtc = ReceivedAtUtc;
            record.CheckOutOfflineFlags = ReceivedAtUtc is null ? OfflineScanFlags.None : Flags;
        }
    }

    /// <summary>
    /// «Gəliş idi» across a night: the morning's record whose arrival was the evening's exit, set aside the way a person's
    /// own «Ləğv et» sets a day aside (void-fraud) — voided, by the person deciding, with the decision's reason; the row,
    /// its selfie and what it carried stay, every computation skips it, and «Bərpa et» can bring it back. And closed at its
    /// own check-in, as a parked morning is (AttendanceReview.MorningParked): a voided row left OPEN would hold the day's
    /// one open slot, and the person's next scan that day would be taken as its exit — the reason «Ləğv et» refuses an open
    /// record (VoidOpenRecord). A deferred check-out waiting beside it is decided with it.
    /// </summary>
    private static void SetAside(AttendanceRecord record, Guid requesterId, string reason)
    {
        record.CheckOutAtUtc = record.CheckInAtUtc;
        record.VoidedAtUtc = DateTime.UtcNow;
        record.VoidedByEmployeeId = requesterId;
        record.VoidReason = reason;
        AttendanceReview.Resolve(record, requesterId, DateTime.UtcNow);
    }

    /// <summary>A kept scan decided: who, when, what, the stretch it wrote or changed, the reason — and its selfie gone from
    /// the row (a stretch written from it took it to the photo queue first).</summary>
    private static void Settle(KeptScan kept, string resolution, Guid? resultRecordId, Guid requesterId, string note)
    {
        kept.ResolvedAtUtc = DateTime.UtcNow;
        kept.ResolvedByEmployeeId = requesterId;
        kept.Resolution = resolution;
        kept.ResultRecordId = resultRecordId;
        kept.ResolutionNote = SafeText.Truncate(note, 500);
        kept.Photo = null;
    }

    /// <summary>
    /// A deferred stretch (AttendanceReview.CheckOutDeferred) closed through its review (ResolveReview) at the moment one of
    /// the exit scans kept beside it was taken — the first one (KeptScanReason.CheckOutDeferred) or a later one
    /// (DeferredAgain): that exit IS the scan, so it carries what the scan carried (<see cref="ExitScan"/>), and the kept row
    /// is decided with it — «CheckOut», as its own card would have decided it — instead of waiting on «Problemlər» for a
    /// time already written (independent audit 09.12.2026, AUD-22). The review's screen sends the time cut to the minute,
    /// so the scan's own minute is the scan. Any other kept scan beside the stretch stays for a person. Null when the time
    /// chosen is none of them. Not saved here.
    /// </summary>
    private async Task<KeptScan?> SettleDeferredExitAsync(
        AttendanceRecord record, DateTime checkOut, Guid requesterId, string reason, CancellationToken ct)
    {
        var waiting = await _db.KeptScans
            .Where(k => k.RelatedRecordId == record.Id && k.ResolvedAtUtc == null
                        && (k.Reason == KeptScanReason.CheckOutDeferred || k.Reason == KeptScanReason.DeferredAgain))
            .OrderBy(k => k.ScanAtUtc)
            .ToListAsync(ct);
        var exit = waiting.FirstOrDefault(k => ManualTimeRules.AsUtc(k.ScanAtUtc) == checkOut)
                   ?? waiting.FirstOrDefault(k => ManualTimeRules.SameMinute(checkOut, k.ScanAtUtc));
        if (exit is null)
            return null;
        ExitScan.Of(exit).WriteTo(record);
        Settle(exit, KeptScanResolution.CheckOut, record.Id, requesterId,
            $"Qərar «Yoxlama gözləyən qeydlər»də verildi: çıxış bu skanın vaxtı ilə yazıldı. Səbəb: {reason}");
        return exit;
    }

    /// <summary>The image type of a selfie from its first bytes — the phone sends JPEG (Safari cannot encode WebP), an older
    /// one WebP.</summary>
    private static string ImageType(byte[] bytes) =>
        bytes is [0xFF, 0xD8, ..] ? "image/jpeg"
        : bytes is [0x89, 0x50, 0x4E, 0x47, ..] ? "image/png"
        : bytes.Length >= 12 && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P'
            ? "image/webp"
            : "application/octet-stream";
}
