using AttendanceQR.Api.Approvals;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// Admin corrections to raw AttendanceRecords — for the "forgot to check out" case a record can
/// otherwise get permanently stuck as Incomplete. Every change is audited (RecordEditedByAdmin)
/// and immediately recomputes that date's DailySummary so reports agree right away.
/// </summary>
[ApiController]
// Manager too, for the two actions a branch manager is actually asked about: seeing which of THEIR
// staff has an unclosed day, and closing it. A day left open reads as zero hours, so leaving it to an
// admin means a manager watching their own people's time silently disappear. Every read below is
// filtered to their branches and every write re-checks the employee — the wider actions (creating a
// record from nothing, re-running face checks tenant-wide) keep their own Admin-only attributes.
[Authorize(Roles = "Admin,Manager")]
[Route("api/admin/attendance")]
// DAT-001: a hand-written change that waited too long for the person's lock is answered «PersonBusy», not a 500.
[PersonBusyRefusal]
public partial class AdminAttendanceController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IDailySummaryService _dailySummaryService;
    private readonly IFaceMatchQueue _faceQueue;
    private readonly IPhotoStorageService _photoStorage;
    private readonly ILogger<AdminAttendanceController> _logger;
    private readonly TimeZoneInfo _timeZone;

    /// <summary>The wall clock. TimeProvider.System in production — the same value as DateTime.UtcNow — and pinned by a
    /// test that needs a particular hour (the day written between 00:00 and 04:00 in Baku). Read where a day is created
    /// by hand (Create); the rest of the controller reads DateTime.UtcNow, the same instant.</summary>
    private readonly TimeProvider _clock;

    public AdminAttendanceController(
        AppDbContext db, IDailySummaryService dailySummaryService, IFaceMatchQueue faceQueue,
        IPhotoStorageService photoStorage, ILogger<AdminAttendanceController> logger, AppOptions appOptions,
        TimeProvider? clock = null)
    {
        _db = db;
        _dailySummaryService = dailySummaryService;
        _faceQueue = faceQueue;
        _photoStorage = photoStorage;
        _logger = logger;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(appOptions.TimeZone);
        _clock = clock ?? TimeProvider.System;
    }

    // GET /api/admin/attendance/open — records with a check-in but no check-out, from BEFORE today.
    // These are the "forgot / couldn't scan to check out" days: the nightly summary marks them
    // Incomplete with 0 minutes worked, so a full day silently reads as zero until an admin closes it.
    // Today is excluded on purpose — an open record for today is just someone still at work.
    [Permission(AccessPermissions.AttendanceView)]
    [HttpGet("open")]
    public async Task<IActionResult> Open()
    {
        // The company day — the same one the scan stamps onto AttendanceDate. It was the UTC day on
        // both sides until 02.10.2026; see AttendanceController.Scan for the night that changed it. Read from _clock
        // (TimeProvider.System in production, the same instant) so a test can pin the hour the two calendars differ.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_clock.GetUtcNow().UtcDateTime, _timeZone));

        // A manager sees their own branches; an admin sees the company. Without this the list was
        // tenant-wide for whoever could reach it, and the 500-row cap would have quietly hidden a
        // manager's own people behind another branch's backlog.
        var role = User.Role();
        var managed = role == EmployeeRole.Manager
            ? await LocationScopeRules.ManagedLocationIdsAsync(_db, User.EmployeeId(), HttpContext.RequestAborted)
            : null;

        var rows = await (
            from r in _db.AttendanceRecords
            where r.CheckInAtUtc != null && r.CheckOutAtUtc == null && r.AttendanceDate < today
                  && (managed == null || managed.Contains(r.LocationId))
            join e in _db.Employees on r.EmployeeId equals e.Id
            join l in _db.Locations on r.LocationId equals l.Id
            orderby r.AttendanceDate descending, e.FullName
            select new
            {
                recordId = r.Id,
                employeeId = e.Id,
                employeeName = e.FullName,
                locationName = l.Name,
                attendanceDate = r.AttendanceDate,
                checkInAtUtc = r.CheckInAtUtc,
                e.Role,
                EmployeeLocationId = e.LocationId,
                OwnScheduleId = e.ScheduleId,
                // A scan's time kept beside this stretch for a person (AttendanceReview.CheckOutDeferred), while it waits.
                Proposed = r.ReviewReason == AttendanceReview.CheckOutDeferred && r.ReviewResolvedAtUtc == null
                    ? r.ProposedCheckOutAtUtc : null,
            })
            .Take(500)
            .ToListAsync(HttpContext.RequestAborted);

        // «Elastik qrafik»: a flexible session has no shift end, so this screen must not offer one (it used to put
        // 18:00 in the box for everybody, and a blind «Bağla» paid hours nobody worked) — the admin types the real
        // exit. Resolved per person per date by the one resolver every report uses, so a person moved onto or off a
        // flexible shift is judged by the shift of THAT day. The batch close leaves these out for the same reason.
        var flexibleRecords = new HashSet<Guid>();
        if (rows.Count > 0 && await _db.Schedules.AnyAsync(s => s.IsFlexible, HttpContext.RequestAborted))
        {
            var people = rows.Select(x => x.employeeId).Distinct().ToList();
            var map = await ShiftOverrideMap.LoadAsync(
                _db, rows.Min(x => x.attendanceDate), rows.Max(x => x.attendanceDate), people, HttpContext.RequestAborted);
            var schedules = await _db.Schedules.AsNoTracking().ToDictionaryAsync(s => s.Id, HttpContext.RequestAborted);
            foreach (var x in rows)
                if (map.ScheduleFor(x.employeeId, x.attendanceDate, x.OwnScheduleId, schedules) is { IsFlexible: true })
                    flexibleRecords.Add(x.recordId);
        }

        // The list is what a manager SEES — every day scanned at their branches — but closing one goes
        // through CanManageEmployeeAsync, which stops at plain staff of their own branches. So their own
        // forgotten day and a fellow manager's sat at the top of this list, took a time, and answered
        // «Bağlanmadı» with no reason (one manager, 2026-09-14: five such rows — three of one colleague's,
        // one of another's, one his own). Each row now says whether THIS caller may close it, by the
        // same rule the write applies, so the screen can say «admin bağlamalıdır» instead of failing.
        var me = User.EmployeeId();
        return Ok(rows.Select(x => new
        {
            x.recordId, x.employeeId, x.employeeName, x.locationName, x.attendanceDate, x.checkInAtUtc,
            // Never one's own day — an admin's included since 2026-10-15 (CanCorrectAttendanceAsync).
            closable = x.employeeId != me
                       && (managed is null
                           // Plain staff, and since 2026-09-18 a fellow manager — both of the caller's own branches.
                           || ((x.Role == EmployeeRole.Employee || x.Role == EmployeeRole.Manager)
                               && managed.Contains(x.EmployeeLocationId))),
            // No shift end to suggest or to batch-close at — the real exit time is typed by hand.
            flexible = flexibleRecords.Contains(x.recordId),
            // The scan that could not close it (over 28 hours, or after noon past the handover): when it came. The real
            // end is still typed by hand, under the same limits — this is what the person's phone saw, not a decision.
            proposedCheckOutAtUtc = x.Proposed,
        }));
    }

    // ─────────────────────────── yoxlama: what a scan set aside for a person (AttendanceReview) ───────────────────────────

    /// <summary>
    /// GET /api/admin/attendance/review — the records a scan could not decide (08.12.2026, the owner's items 1 and 3): a
    /// morning parked by the evening arrival instead of being deleted, and a check-out kept beside its open stretch instead
    /// of closing it into more than 28 hours, or after noon past the handover. Oldest first: these wait on a person, and the
    /// day they belong to is pay. The same scope as the open-records list: a manager sees their branches.
    /// </summary>
    [Permission(AccessPermissions.AttendanceView)]
    [HttpGet("review")]
    public async Task<IActionResult> ReviewList()
    {
        var ct = HttpContext.RequestAborted;
        var managed = User.Role() == EmployeeRole.Manager
            ? await LocationScopeRules.ManagedLocationIdsAsync(_db, User.EmployeeId(), ct)
            : null;

        var rows = await (
            from r in _db.AttendanceRecords
            where r.ReviewReason != null && r.ReviewResolvedAtUtc == null
                  && (managed == null || managed.Contains(r.LocationId))
            join e in _db.Employees on r.EmployeeId equals e.Id
            join l in _db.Locations on r.LocationId equals l.Id
            orderby r.AttendanceDate, e.FullName
            select new
            {
                r.Id, EmployeeId = e.Id, e.FullName, LocationName = l.Name, r.AttendanceDate, r.ReviewReason,
                r.CheckInAtUtc, r.CheckOutAtUtc, r.ProposedCheckOutAtUtc, r.ReviewRaisedAtUtc,
                Voided = r.VoidedAtUtc != null, e.Role, EmployeeLocationId = e.LocationId,
            })
            .Take(200)
            .ToListAsync(ct);

        var ids = rows.Select(x => x.Id).ToList();
        var claimed = ids.Count == 0
            ? []
            : await _db.MissedCheckoutRequests
                .Where(m => ids.Contains(m.AttendanceRecordId) && m.Status == MissedCheckoutStatus.Pending)
                .Select(m => m.AttendanceRecordId)
                .ToListAsync(ct);

        var me = User.EmployeeId();
        return Ok(rows.Select(x => new
        {
            recordId = x.Id,
            employeeId = x.EmployeeId,
            employeeName = x.FullName,
            locationName = x.LocationName,
            attendanceDate = x.AttendanceDate,
            reason = x.ReviewReason,
            checkInAtUtc = x.CheckInAtUtc,
            checkOutAtUtc = x.CheckOutAtUtc,
            proposedCheckOutAtUtc = x.ProposedCheckOutAtUtc,
            raisedAtUtc = x.ReviewRaisedAtUtc,
            voided = x.Voided,
            // A «çıxışı unutdum» claim the person filed for it waits too — deciding the claim decides this.
            pendingClaim = claimed.Contains(x.Id),
            // The same rule the write applies (ResolveReview → CorrectorAsync), so the screen can say who must decide.
            decidable = x.EmployeeId != me
                        && (managed is null
                            || ((x.Role == EmployeeRole.Employee || x.Role == EmployeeRole.Manager)
                                && managed.Contains(x.EmployeeLocationId))),
        }));
    }

    /// <summary>
    /// POST /api/admin/attendance/{id}/review — a person decides what a scan set aside.
    ///   • <c>CheckOut</c> with a time: the stretch gets its real end. A parked morning comes back from its system void with
    ///     it; a deferred stretch is closed with it. Either way the time is held to exactly what typing it in the edit is
    ///     held to (ManualTimeGuard — at most 28 hours, its own day, over none of the person's other stretches), so a
    ///     proposed 30-hour close is never applied by a click: a longer duty is split by hand. A deferred stretch closed at
    ///     the time of an exit scan kept beside it takes what that scan carried, and the kept scan is decided with it.
    ///   • <c>Dismiss</c>: it was nothing — a parked morning was the repeat of the night's exit and stays voided; a
    ///     deferred scan was not this stretch's end, and the stretch stays on «Çıxışı unudulan günlər» like any other.
    /// Never on one's own day, and only within the caller's correction scope; under the person's lock, the record judged as
    /// it stands after any scan or edit that held the lock first.
    /// </summary>
    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpPost("{recordId:guid}/review")]
    public async Task<IActionResult> ResolveReview(Guid recordId, [FromBody] ReviewDecisionRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (CorrectionReason.Clean(request.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });
        if (request.Outcome is not (ReviewDecisionRequest.CheckOut or ReviewDecisionRequest.Dismiss))
            return BadRequest(new { error = "InvalidOutcome" });

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });
        if (OwnDay(record.EmployeeId) is { } own)
            return own;
        var (refusal, _) = await CorrectorAsync(record.EmployeeId, "OutOfScope");
        if (refusal is not null)
            return refusal;

        await using var work = await ManualTimeGuard.LockPersonAsync(_db, record.EmployeeId, ct);
        if (!await ReloadedAsync(record))
            return NotFound(new { error = "RecordNotFound" });
        if (!AttendanceReview.IsWaiting(record))
            return Conflict(new { error = "NotWaitingForReview" });

        var requesterId = User.EmployeeId();
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var before = Times(record);
        var kind = record.ReviewReason!;
        var parked = AttendanceReview.IsParked(record);
        // A deferred stretch closed at the time one of its kept exit scans was taken: that scan, decided with it.
        KeptScan? exitScan = null;

        if (request.Outcome == ReviewDecisionRequest.CheckOut)
        {
            if (ManualTimeRules.AsUtc(request.CheckOutAtUtc) is not DateTime checkOut)
                return BadRequest(new { error = "CheckOutRequired" });
            if (parked)
            {
                // Back from a void that counted for nothing: none of what it brings back is «already there» (the rule
                // un-void applies — RestoreRefusalAsync).
                if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                        null, null, record.CheckInAtUtc, checkOut, _timeZone, judgeCheckInDay: false,
                        zeroLengthAllowed: false, ct: ct) is { } error)
                    return BadRequest(new { error });
                record.VoidedAtUtc = null;
                record.VoidedByEmployeeId = null;
                record.VoidReason = null;
                record.ForgetOfflineSide(checkOut: true);
                // A typed check-out is not the one an exit selfie was taken at (CheckOutPhotoCheck), like any other typed one.
                await Jobs.CheckOutPhotoCheck.ForgetAsync(_db, record, ct);
                record.CheckOutAtUtc = checkOut;
                record.ManualByEmployeeId = requesterId;
            }
            else
            {
                if (record.CheckOutAtUtc is not null)
                    return Conflict(new { error = "NotWaitingForReview" });
                if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                        record.CheckInAtUtc, null, record.CheckInAtUtc, checkOut, _timeZone, judgeCheckInDay: false,
                        zeroLengthAllowed: false, ct: ct) is { } error)
                    return BadRequest(new { error });
                var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == record.LocationId, ct);
                if (location is null)
                    return BadRequest(new { error = "LocationNotFound" });
                await ApplyTimesAsync(record, location, null, checkOut, requesterId);
                // The exit chosen is the time an exit scan kept beside the stretch was taken — the deferred one or a later
                // one: it carries what that scan carried, and the kept scan is decided with it (AUD-22).
                if (kind == AttendanceReview.CheckOutDeferred)
                    exitScan = await SettleDeferredExitAsync(record, checkOut, requesterId, reason, ct);
            }
        }
        AttendanceReview.Resolve(record, requesterId, DateTime.UtcNow);

        await PlanRebuilds.SaveWithNotesAsync(_db, [record.AttendanceDate], ct);
        await WriteAuditAsync(record.EmployeeId, requesterId, record.Id, ip,
            $"review {kind} → {request.Outcome}: {record.AttendanceDate:yyyy-MM-dd}, {before} → {Times(record)}"
            + (record.ProposedCheckOutAtUtc is DateTime p ? $" (skanın vaxtı {p:yyyy-MM-dd HH:mm} UTC)" : "")
            + (exitScan is null ? "" : $", kept scan {exitScan.Id} → CheckOut"), reason);
        await work.CommitAsync();
        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, [record.AttendanceDate], _logger);

        return Ok(new { resolved = record.Id, outcome = request.Outcome, record = Project(record) });
    }

    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpPut("{recordId:guid}")]
    public async Task<IActionResult> Update(Guid recordId, [FromBody] AdminAttendanceUpdateRequest request)
    {
        if (request.CheckInAtUtc is null && request.CheckOutAtUtc is null)
            return BadRequest(new { error = "NothingToUpdate" });
        if (CorrectionReason.Clean(request.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });

        // A manager may only correct their OWN staff's record. Same boundary as every other manager
        // write: their branches, and Role==Employee — the 2026-08-08 rule that stopped a manager
        // reaching a same-branch admin's account. An admin passes straight through — except to their own
        // day, which nobody corrects for themselves (the owner, 2026-10-15) unless nobody else could
        // (CorrectorAsync — the single-admin rule of 2026-10-16).
        var (refusal, self) = await CorrectorAsync(record.EmployeeId, "OutOfScope");
        if (refusal is not null)
            return refusal;
        // DAT-001: from here on the person's days are written by this request alone (ManualTimeGuard.LockPersonAsync), and
        // the record is judged and changed as it stands now — not as it was read before the wait.
        await using var work = await ManualTimeGuard.LockPersonAsync(_db, record.EmployeeId, HttpContext.RequestAborted);
        if (!await ReloadedAsync(record))
            return NotFound(new { error = "RecordNotFound" });
        var before = Times(record);
        var (beforeIn, beforeOut) = (record.CheckInAtUtc, record.CheckOutAtUtc);

        var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == record.LocationId);
        if (location is null)
            return BadRequest(new { error = "LocationNotFound" });

        // As instants, whatever zone the body wrote them in (ManualTimeRules.AsUtc). The edit screens send both times cut
        // to the minute, whichever of them was changed: a sent time in the stored one's minute IS the stored one — not a
        // move, so not judged again as one, and not shaved of the seconds the scan wrote (which put a stretch up to 59 s
        // over the one before it).
        static DateTime? Kept(DateTime? sent, DateTime? stored) =>
            sent is DateTime t && ManualTimeRules.SameMinute(t, stored) ? stored : sent;
        var requestedIn = Kept(ManualTimeRules.AsUtc(request.CheckInAtUtc), record.CheckInAtUtc);
        var requestedOut = Kept(ManualTimeRules.AsUtc(request.CheckOutAtUtc), record.CheckOutAtUtc);
        var newCheckIn = requestedIn ?? record.CheckInAtUtc;
        var newCheckOut = requestedOut ?? record.CheckOutAtUtc;

        // DAT-001: a day the person could have worked — at most a day long, its check-in on its own date, over nobody
        // else's stretch of theirs. Asked after the scope check (an out-of-scope caller learns nothing of the person's
        // other days) and before the self-correction branch, so a request filed for approval is one that could apply.
        // The stored check-in is judged only when this edit moves it.
        if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                beforeIn, beforeOut, newCheckIn, newCheckOut, _timeZone,
                judgeCheckInDay: requestedIn is not null && requestedIn != record.CheckInAtUtc,
                ct: HttpContext.RequestAborted) is { } error)
            return BadRequest(new { error });

        var requesterId = User.EmployeeId();
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        if (self == SelfCorrectionAnswer.AwaitApproval)
        {
            SelfCorrection.Record(_db, record.EmployeeId, record.Id, record.AttendanceDate, SelfCorrection.Update,
                beforeIn, beforeOut, newCheckIn, newCheckOut, reason, awaitsApproval: true, ip);
            await _db.SaveChangesAsync();
            await work.CommitAsync();
            return Accepted(new { status = "AwaitingApproval" });
        }

        await ApplyTimesAsync(record, location, requestedIn, requestedOut, requesterId);
        if (self == SelfCorrectionAnswer.Apply)
            SelfCorrection.Record(_db, record.EmployeeId, record.Id, record.AttendanceDate, SelfCorrection.Update,
                beforeIn, beforeOut, record.CheckInAtUtc, record.CheckOutAtUtc, reason, awaitsApproval: false, ip);
        await PlanRebuilds.SaveWithNotesAsync(_db, [record.AttendanceDate], default);

        if (self is null)
            await WriteAuditAsync(record.EmployeeId, requesterId, record.Id, ip,
                $"edited {record.AttendanceDate:yyyy-MM-dd}, {before} → {Times(record)}", reason);
        // The change and its audit line in one commit, and the lock let go before the day's summary is rebuilt.
        await work.CommitAsync();

        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, [record.AttendanceDate], _logger);

        return Ok(Project(record));
    }

    /// <summary>
    /// Closes many forgotten check-outs at once, each at the end of THAT person's own shift on THAT
    /// day — never a blanket hour.
    ///
    /// One at a time, this screen is a chore nobody finishes: a day that is checked in and never out
    /// scores zero hours, the list only grows, and the fix is the same three clicks per row. What made
    /// a batch honest is that the hour is no longer a guess — every employee is on a named shift or
    /// carries their own, so «bitir 18:00» comes from EffectiveShift rather than from a default typed
    /// into a form.
    ///
    /// Deliberately still a BUTTON, not a nightly job. Closing days automatically was offered with the
    /// figures and turned down on 2026-08-11, and for a good reason: an unclosed day is evidence that
    /// somebody did not scan, and a job that quietly tidies it away destroys the evidence and pays the
    /// hours anyway. A person pressing this is vouching for the days on their screen.
    ///
    /// TODAY is never closed, whatever is sent: a shift still running is not a forgotten check-out —
    /// the same rule the board and «Saatlarım» apply.
    /// </summary>
    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpPost("close-open")]
    public async Task<IActionResult> CloseOpenDays([FromBody] CloseOpenDaysRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var ids = (request.RecordIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
            return BadRequest(new { error = "NothingSelected" });
        if (ids.Count > MaxBulkClose)
            return BadRequest(new { error = "TooMany" });
        if (CorrectionReason.Clean(request.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });

        var requesterId = User.EmployeeId();
        var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone));

        var records = await _db.AttendanceRecords
            .Where(r => ids.Contains(r.Id) && r.CheckInAtUtc != null && r.CheckOutAtUtc == null)
            .ToListAsync(ct);

        var closed = new List<AttendanceRecord>();
        var skipped = 0;
        var awaiting = 0;
        // Flexible sessions left out — counted apart so the screen can say why («saatı əl ilə yazın»), not lumped
        // in with «bugünkü və ya səlahiyyətdən kənar».
        var flexible = 0;
        // Days whose shift end would make an impossible day (DAT-001) — their own count, so the screen can say «close
        // these by hand», not «outside your scope».
        var implausible = 0;
        // Days whose person another write held past the wait for their lock (DAT-001, ManualTimeGuard.TryLockPersonAsync):
        // left open, to be closed again in a moment.
        var busy = 0;
        var days = new HashSet<DateOnly>();
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        SelfCorrectionVerdict? ownVerdict = null;

        foreach (var record in records)
        {
            if (record.AttendanceDate >= todayLocal) { skipped++; continue; }

            // One's own day: only where nobody else could close it (SelfCorrection) — otherwise skipped, as before.
            SelfCorrectionAnswer? self = null;
            if (record.EmployeeId == requesterId)
            {
                ownVerdict ??= await SelfCorrection.AskAsync(_db, requesterId, User.Role(), User.IsImpersonating(), ct);
                if (ownVerdict.Refused) { skipped++; continue; }
                self = ownVerdict.Answer;
            }
            else if (!await LocationScopeRules.CanCorrectAttendanceAsync(_db, requesterId, User.Role(), record.EmployeeId, ct))
            { skipped++; continue; }

            // DAT-001: this person's days are written by this request alone from here until the close and its audit line
            // are committed (ManualTimeGuard.LockPersonAsync) — one person at a time, never the whole batch at once, so a
            // scan waits for one close at most. Read again under the lock: a day a scan or another admin closed in the
            // meantime is no longer open, and is left alone.
            await using var work = await ManualTimeGuard.TryLockPersonAsync(_db, record.EmployeeId, ct);
            // Another write of this person's held their days past the wait. The days before this one are already closed
            // and committed, each with its line, so «PersonBusy — nothing changed» would be untrue: this day is left open,
            // counted, and the batch goes on.
            if (work is null) { busy++; continue; }
            if (!await ReloadedAsync(record) || record.CheckInAtUtc is null || record.CheckOutAtUtc is not null)
            { skipped++; continue; }

            var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == record.LocationId, ct);
            var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == record.EmployeeId, ct);
            if (location is null || employee is null) { skipped++; continue; }

            var shift = EffectiveShift.Resolve(employee, await ScheduleForAsync(employee, record.AttendanceDate), location);
            // «Elastik qrafik» has no shift end to close at — closing there would invent an exit time (23:59) that
            // nobody scanned. Such a session is corrected one at a time, with the real time, and is left for that.
            if (shift.IsFlexible) { flexible++; continue; }
            var closeAt = ShiftEndUtc(shift, record.AttendanceDate, record.CheckInAtUtc!.Value);
            if (closeAt <= record.CheckInAtUtc) { skipped++; continue; }

            // DAT-001: the shift's end is a time nobody typed, so it is held to the same limits as one that was. A night
            // whose end has not come yet is still running — skipped like today. A stray arrival after midnight closed at
            // the end of an overnight shift (a 31-hour day), or an end that lies over the person's next stretch, is not
            // a forgotten check-out to close blind: it is left for a person to close with the real time.
            if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                    record.CheckInAtUtc, null, record.CheckInAtUtc, closeAt, _timeZone, judgeCheckInDay: false, ct: ct) is { } refusal)
            {
                if (refusal == ManualTimeRules.CheckOutInFuture) skipped++;
                else implausible++;
                continue;
            }
            // Nor longer than the shift itself and an early arrival: the margin over 24 hours is for times somebody
            // typed (a duty's handover), not for an end nobody did. A night worker's stray 07:00 scan would close at the
            // next morning's 08:00 — 25 hours of a 12-hour night; a 24-hour duty begun at 07:45 still closes.
            if (closeAt - record.CheckInAtUtc.Value > ShiftLength(shift.HoursOn(record.AttendanceDate)) + ManualTimeRules.ShiftEndMargin)
            {
                implausible++;
                continue;
            }

            if (self == SelfCorrectionAnswer.AwaitApproval)
            {
                SelfCorrection.Record(_db, record.EmployeeId, record.Id, record.AttendanceDate, SelfCorrection.CloseOpen,
                    record.CheckInAtUtc, null, record.CheckInAtUtc, closeAt, reason, awaitsApproval: true, ip);
                await _db.SaveChangesAsync(ct);
                await work.CommitAsync();
                awaiting++;
                continue;
            }

            record.CheckOutAtUtc = closeAt;
            record.ManualByEmployeeId = requesterId; // written by hand, and attributed like any other
            if (record.ReviewReason == AttendanceReview.CheckOutDeferred)
                AttendanceReview.Resolve(record, requesterId, DateTime.UtcNow);
            if (self == SelfCorrectionAnswer.Apply)
                SelfCorrection.Record(_db, record.EmployeeId, record.Id, record.AttendanceDate, SelfCorrection.CloseOpen,
                    record.CheckInAtUtc, null, record.CheckInAtUtc, closeAt, reason, awaitsApproval: false, ip);
            await PlanRebuilds.SaveWithNotesAsync(_db, [record.AttendanceDate], ct);
            // One audit row per record, exactly as a single edit writes — a batch must not be cheaper to audit than the
            // twenty clicks it replaces. The batch's one reason goes on every row. One's own day already has its own line
            // (SelfCorrection.Record). Committed with the close it describes: a batch cut short keeps every close it made,
            // each with its line.
            if (self is null)
                await WriteAuditAsync(record.EmployeeId, requesterId, record.Id, ip,
                    $"closed at shift end {record.AttendanceDate:yyyy-MM-dd}, {Times(record.CheckInAtUtc, null)} → {Times(record)}", reason);
            await work.CommitAsync();
            closed.Add(record);
            days.Add(record.AttendanceDate);
        }

        if (closed.Count == 0 && awaiting == 0)
            return Ok(new { closed = 0, skipped, awaiting, flexible, implausible, busy });

        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, days, _logger);

        return Ok(new { closed = closed.Count, skipped, awaiting, flexible, implausible, busy });
    }

    /// <summary>How many days one press may close. High enough for a month's backlog at a big company,
    /// low enough that a malformed call cannot rewrite a year of attendance in one request.</summary>
    private const int MaxBulkClose = 500;

    /// <summary>A void refused because the record is still open (08.12.2026, item 2) — see VoidFraud.</summary>
    public const string VoidOpenRecord = "VoidOpenRecord";

    /// <summary>A void refused because the record's day is today or later (08.12.2026, item 2) — see VoidFraud.</summary>
    public const string VoidTodayRecord = "VoidTodayRecord";

    /// <summary>
    /// The moment that shift ends, in UTC, on that date. An overnight shift (end before start) ends on
    /// the FOLLOWING day — closing a 22:00–06:00 shift at 06:00 of the day it began would put the
    /// check-out sixteen hours before the check-in.
    /// </summary>
    private DateTime ShiftEndUtc(EffectiveShift shift, DateOnly date, DateTime checkInUtc)
    {
        var hours = shift.HoursOn(date);
        var endDate = hours.End < hours.Start ? date.AddDays(1) : date;
        var localEnd = DateTime.SpecifyKind(endDate.ToDateTime(hours.End), DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(localEnd, _timeZone);
        // A day whose scan came in AFTER its own shift end (a late arrival on a short shift) would
        // otherwise close before it opened. Fall back to the check-in itself plus the shift's length.
        if (utc <= checkInUtc)
            utc = checkInUtc.Add(ShiftLength(hours));
        return utc;
    }

    /// <summary>How long a shift with these hours is, across midnight when it crosses it.</summary>
    private static TimeSpan ShiftLength((TimeOnly Start, TimeOnly End) hours) => hours.End < hours.Start
        ? (TimeSpan.FromDays(1) - hours.Start.ToTimeSpan()) + hours.End.ToTimeSpan()
        : hours.End - hours.Start;

    // Open to a manager, scoped exactly as the edit beside it is.
    //
    // It was Admin-only on the reasoning that writing a day out of nothing is a different power from
    // correcting one that exists. True, but it left the manager stuck in the case that actually
    // happens: somebody leaves their phone at home and never scans at all, so there is NO record to
    // correct — and the person who knows they were at work is the manager who saw them. Refusing here
    // did not prevent a wrong day being recorded; it only meant the right one could not be.
    //
    // The two limits that matter are unchanged and enforced below: their own branch, and plain staff
    // only. A manager cannot write a day onto an admin or onto another manager, which is the 2026-08-08
    // boundary — and writing attendance for the account that can reset PINs is not a smaller version
    // of resetting one.
    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AdminAttendanceCreateRequest request)
    {
        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        // The company's date, as the scan files it (AttendanceController.Scan) — not the UTC one. Baku is four hours ahead
        // of UTC, so between 00:00 and 04:00 the UTC calendar still reads yesterday, and the day that had just begun — a
        // shift from 00:30, written at 02:00 for somebody who could not scan — was refused here as «in the future» (DAT-001,
        // the owner's item of 08.12.2026). Every time written for it is still held to «not in the future» below.
        if (request.Date > DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone)))
            return BadRequest(new { error = "DateInFuture" });

        // DAT-001: the times on their own first — the check-in on the day being written, at most a day to the check-out.
        // What needs the person's other days is asked below, once the caller is known to be allowed to see them.
        var checkIn = ManualTimeRules.AsUtc(request.CheckInAtUtc);
        var checkOut = ManualTimeRules.AsUtc(request.CheckOutAtUtc);
        if (ManualTimeRules.Check(request.Date, checkIn, checkOut, nowUtc, _timeZone) is { } error)
            return BadRequest(new { error });
        if (CorrectionReason.Clean(request.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == request.EmployeeId);
        if (employee is null)
            return BadRequest(new { error = "EmployeeNotFound" });

        var (refusal, self) = await CorrectorAsync(request.EmployeeId, "Forbidden");
        if (refusal is not null)
            return refusal;

        var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == employee.LocationId);
        if (location is null)
            return BadRequest(new { error = "LocationNotFound" });

        // DAT-001: from here on the person's days are written by this request alone (ManualTimeGuard.LockPersonAsync). Two
        // «Yarat» presses — a double-click, two admins — each found the day empty and each wrote it: one person, two
        // records of the same hours, paid twice. Under the lock the second finds the first.
        await using var work = await ManualTimeGuard.LockPersonAsync(_db, request.EmployeeId, HttpContext.RequestAborted);
        if (await _db.AttendanceRecords.AnyAsync(r => r.EmployeeId == request.EmployeeId && r.AttendanceDate == request.Date))
            return Conflict(new { error = "RecordAlreadyExists" });

        // DAT-001: not over a stretch of theirs on a neighbouring day, and not past a day for this one with its visits.
        if (await ManualTimeGuard.CheckAsync(_db, request.EmployeeId, request.Date, null, null, null, checkIn, checkOut,
                _timeZone, HttpContext.RequestAborted, nowUtc: nowUtc) is { } clash)
            return BadRequest(new { error = clash });

        var requesterId = User.EmployeeId();
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        if (self == SelfCorrectionAnswer.AwaitApproval)
        {
            SelfCorrection.Record(_db, request.EmployeeId, null, request.Date, SelfCorrection.Create,
                null, null, checkIn, checkOut, reason, awaitsApproval: true, ip);
            await _db.SaveChangesAsync();
            await work.CommitAsync();
            return Accepted(new { status = "AwaitingApproval" });
        }

        var record = await NewRecordAsync(employee, location, request.Date, checkIn, checkOut, requesterId);
        _db.AttendanceRecords.Add(record);
        if (self == SelfCorrectionAnswer.Apply)
            SelfCorrection.Record(_db, record.EmployeeId, record.Id, request.Date, SelfCorrection.Create,
                null, null, record.CheckInAtUtc, record.CheckOutAtUtc, reason, awaitsApproval: false, ip);
        await PlanRebuilds.SaveWithNotesAsync(_db, [request.Date], default);

        if (self is null)
            await WriteAuditAsync(record.EmployeeId, requesterId, record.Id, ip,
                $"created {request.Date:yyyy-MM-dd}, {Times(null, null)} → {Times(record)}", reason);
        await work.CommitAsync();

        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, [request.Date], _logger);

        return Ok(Project(record));
    }

    // Undo an accidental check-out — clears CheckOutAtUtc so the employee is "checked in, not out"
    // again and can check out properly later. The Update endpoint can't do this (a null CheckOutAtUtc
    // there means "leave as-is"), so an accidental double-scan check-out needs this explicit action.
    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpPost("{recordId:guid}/clear-checkout")]
    public async Task<IActionResult> ClearCheckOut(
        Guid recordId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AttendanceCorrectionRequest? request)
    {
        if (CorrectionReason.Clean(request?.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });

        // A manager may only correct their OWN staff's record. Same boundary as every other manager
        // write: their branches, and Role==Employee — the 2026-08-08 rule that stopped a manager
        // reaching a same-branch admin's account. An admin passes straight through — except to their own day,
        // unless nobody else could (CorrectorAsync).
        var (refusal, self) = await CorrectorAsync(record.EmployeeId, "OutOfScope");
        if (refusal is not null)
            return refusal;
        // DAT-001: from here on the person's days are written by this request alone (ManualTimeGuard.LockPersonAsync) —
        // a scan can no longer open the later stretch between the questions below and the save — and the record is the
        // one stored now.
        await using var work = await ManualTimeGuard.LockPersonAsync(_db, record.EmployeeId, HttpContext.RequestAborted);
        if (!await ReloadedAsync(record))
            return NotFound(new { error = "RecordNotFound" });

        // Never a voided record reopened (08.12.2026, the owner's item 2): a voided OPEN record is the state a void is now
        // refused for — the fixed-shift scan takes the day's open row, voided or not, and the person's next real scans
        // would close it and be refused after it. A voided record is restored first (un-void or the review), then corrected.
        if (record.VoidedAtUtc is not null)
            return Conflict(new { error = "AlreadyVoided" });

        if (record.CheckOutAtUtc is not null)
        {
            // Asked before a waiting self-correction is filed as well: approving it later would only meet the
            // same refusal, and the person asking can do something about it now.
            if (await AnotherStretchOpenAsync(record))
                return Conflict(new { error = AnotherBlockOpen });
            // DAT-001. The record is closed again by the person's next scan, and a scan's check-out judges no length.
            if (await ReopenRefusalAsync(record, HttpContext.RequestAborted) is { } reopenRefusal)
                return BadRequest(new { error = reopenRefusal });

            var before = Times(record);
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
            if (self == SelfCorrectionAnswer.AwaitApproval)
            {
                SelfCorrection.Record(_db, record.EmployeeId, record.Id, record.AttendanceDate, SelfCorrection.ClearCheckout,
                    record.CheckInAtUtc, record.CheckOutAtUtc, record.CheckInAtUtc, null, reason, awaitsApproval: true, ip);
                await _db.SaveChangesAsync();
                await work.CommitAsync();
                return Accepted(new { status = "AwaitingApproval" });
            }
            var beforeOut = record.CheckOutAtUtc;
            record.CheckOutAtUtc = null;
            record.ForgetOfflineSide(checkOut: true); // SEC-003: the cleared scan's receipt and doubts go with it
            await Jobs.CheckOutPhotoCheck.ForgetAsync(_db, record);
            var requesterId = User.EmployeeId();
            record.ManualByEmployeeId = requesterId; // undoing a check-out is a manual touch
            if (self == SelfCorrectionAnswer.Apply)
                SelfCorrection.Record(_db, record.EmployeeId, record.Id, record.AttendanceDate, SelfCorrection.ClearCheckout,
                    record.CheckInAtUtc, beforeOut, record.CheckInAtUtc, null, reason, awaitsApproval: false, ip);
            try
            {
                await PlanRebuilds.SaveWithNotesAsync(_db, [record.AttendanceDate], default);
            }
            catch (DbUpdateException ex) when (IsSecondOpenStretch(ex))
            {
                // The later stretch was opened between the check above and this save — by a writer that does not take the
                // person's lock, since a scan or another correction now waits for this one.
                return Conflict(new { error = AnotherBlockOpen });
            }

            if (self is null)
                await WriteAuditAsync(record.EmployeeId, requesterId, record.Id, ip,
                    $"check-out cleared {record.AttendanceDate:yyyy-MM-dd}, {before} → {Times(record)}", reason);
            await work.CommitAsync();
            await PlanRebuilds.FinishAsync(_db, _dailySummaryService, [record.AttendanceDate], _logger);
        }

        return Ok(Project(record));
    }

    /// <summary>
    /// Say something without taking anything away.
    ///
    /// The lighter of the two actions on a suspect selfie, and the one that should usually come
    /// first. The day stands, the pay stands — the employee simply learns that the photograph was
    /// looked at and did not pass. Most «Mismatch» readings are a cap, a low sun or a dark room, and
    /// docking a day's wage over a bad photograph is a far worse mistake than sending a message that
    /// turns out to have been unnecessary.
    ///
    /// It lands in the employee's in-app inbox as well as on their phone: a push banner is gone the
    /// moment it is swiped, and a warning nobody can re-read afterwards is not a warning. The
    /// (EmployeeId, Type, RelatedDate) unique index means a second press cannot accuse the same
    /// person twice for the same day — the guard is the database's, not the button's.
    /// </summary>
    [Permission(AccessPermissions.AttendanceFraud)]
    [HttpPost("{recordId:guid}/send-photo-warning")]
    public async Task<IActionResult> SendPhotoWarning(
        Guid recordId,
        [FromBody] PhotoWarningRequest? request,
        [FromServices] IPushNotifier pushNotifier)
    {
        var ct = HttpContext.RequestAborted;

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });

        // Same boundary as every other write here. Sending an accusation is not a smaller power than
        // editing a day: it reaches the person directly.
        if (!await LocationScopeRules.CanManageEmployeeAsync(
                _db, User.EmployeeId(), User.Role(), record.EmployeeId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });

        var already = await _db.EmployeeNotifications
            .Where(n => n.EmployeeId == record.EmployeeId
                        && n.Type == EmployeeNotificationType.PhotoWarning
                        && n.RelatedDate == record.AttendanceDate)
            .Select(n => new { n.CreatedAtUtc, n.AcknowledgedAtUtc })
            .FirstOrDefaultAsync(ct);
        if (already is not null)
            // Not merely "already sent": whether they OPENED it. That is the fact an admin is
            // actually after when they press the button a second time.
            return Conflict(new
            {
                error = "AlreadyWarned",
                sentAtUtc = already.CreatedAtUtc,
                acknowledgedAtUtc = already.AcknowledgedAtUtc,
            });

        // The admin's own words when they wrote any, the neutral template otherwise. Free text
        // because the sentence that fits depends entirely on the two photographs and on the person —
        // «papağı çıxar» and «bu, sən deyilsən» are not the same message, and only the person looking
        // at them knows which one this is. Trimmed and capped; what it SAYS is the sender's to decide,
        // and their name is on the audit line beside it.
        var custom = request?.Message?.Trim();
        var title = string.IsNullOrWhiteSpace(custom) ? "Giriş şəkli yoxlanıldı" : "Rəhbərlikdən mesaj";
        var body = string.IsNullOrWhiteSpace(custom)
            ? $"{record.AttendanceDate:dd.MM.yyyy} tarixli girişinizdə çəkilən şəkil üz "
              + "yoxlamasından keçmədi. Bu dəfə girişiniz qüvvədədir. Zəhmət olmasa növbəti "
              + "skanda üzünüz aydın görünsün — papaq və eynəyi çıxarın, işıqlı yerdə çəkin."
            : SafeText.Truncate(custom, 500);

        _db.EmployeeNotifications.Add(new EmployeeNotification
        {
            EmployeeId = record.EmployeeId,
            Type = EmployeeNotificationType.PhotoWarning,
            RelatedDate = record.AttendanceDate,
            Title = title,
            Body = body,
            CreatedAtUtc = DateTime.UtcNow,
        });

        // Audited like the void beside it. A message sent to a named person about their honesty is
        // not a smaller act than editing their day, and «kim göndərdi» is the first question asked
        // when it is disputed.
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = record.EmployeeId,
            EventType = AuditEventType.RecordEditedByAdmin,
            // The message text goes in the audit line, not just the fact that one was sent. A note
            // to a named person about their honesty is the kind of thing that gets asked about later,
            // and «bir mesaj göndərildi» answers nothing.
            Reason = $"Photo warning sent by {User.EmployeeId()}: {record.AttendanceDate:yyyy-MM-dd}, "
                   + $"face {record.FaceMatchStatus}"
                   + (record.FaceMatchScore is int sc ? $" {sc}%" : "")
                   + $" — \"{body}\"",
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two admins pressed at once; the unique index caught the second. Not an error — the
            // employee has the warning, which is what was asked for.
            return Conflict(new { error = "AlreadyWarned" });
        }

        // Best-effort, and last: the inbox row is the record of what was said, so a phone with no
        // live subscription must not turn this into a failure. `pushTransient` = the phone has a
        // subscription but its push service did not take it this time (timeout, 429, 5xx): the admin
        // must not read «telefonuna çatdı», nor «tətbiq quraşdırılmayıb».
        var delivery = PushDelivery.NoDevice;
        try
        {
            var outcome = await pushNotifier.NotifyEachAsync(
                new[] { record.EmployeeId }, title, body, "/notifications", ct);
            delivery = outcome.GetValueOrDefault(record.EmployeeId, PushDelivery.NoDevice);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Photo warning {RecordId}: push failed", recordId);
            delivery = PushDelivery.Transient;
        }

        return Ok(new
        {
            sent = true,
            notified = delivery == PushDelivery.Delivered ? 1 : 0,
            pushTransient = delivery == PushDelivery.Transient,
        });
    }

    /// <summary>
    /// «Saxta giriş» — the selfie is not this person, so the scan does not count.
    ///
    /// Someone photographed a face off a monitor and the face audit scored it 1%. The admin opens the
    /// two photographs side by side, sees it, and needs one action that makes the day honest again.
    ///
    /// VOIDS, IT DOES NOT DELETE — the difference matters more here than anywhere else in this
    /// controller. Delete beside it removes the row AND the selfie; here that selfie is the ENTIRE
    /// evidence for a disciplinary action against a named person, and destroying it in the act of
    /// taking the action leaves nothing to stand behind if they dispute it. The row stays, the
    /// photograph stays, and the day reads Qayıb because every computation skips a voided record.
    ///
    /// Reversible for the same reason: an admin can be wrong about a face, and un-voiding restores
    /// the day exactly. Nothing could do that after a delete.
    ///
    /// The warning to the employee is sent LAST and its failure is not fatal: the record of what
    /// happened must not depend on whether a phone had a live push subscription.
    /// </summary>
    [Permission(AccessPermissions.AttendanceFraud)]
    [HttpPost("{recordId:guid}/void-fraud")]
    public async Task<IActionResult> VoidFraud(
        Guid recordId,
        [FromBody] VoidFraudRequest request,
        [FromServices] IPushNotifier pushNotifier)
    {
        var ct = HttpContext.RequestAborted;
        // Required since 2026-10-15 like every correction; the old fallback wording («Giriş şəkli saxtadır»)
        // is now the screen's first preset, chosen by a person rather than filled in for them.
        if (CorrectionReason.Clean(request.Reason) is not { } voidReason)
            return BadRequest(new { error = CorrectionReason.Required });

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });

        // Same boundary as every other write here: a manager reaches only their own branches' plain
        // employees. This one docks a day's pay and sends an accusation, so the check runs first.
        // Voiding or restoring a day changes what it pays — never on one's own (the owner, 2026-10-15).
        if (OwnDay(record.EmployeeId) is { } own)
            return own;
        if (!await LocationScopeRules.CanManageEmployeeAsync(
                _db, User.EmployeeId(), User.Role(), record.EmployeeId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });

        // Judged as the record stands under the person's lock (ManualTimeGuard.LockPersonAsync): a scan or a hand-written
        // change of the same person waits for this one, and this one judges what they left — never a copy read before.
        await using var work = await ManualTimeGuard.LockPersonAsync(_db, record.EmployeeId, ct);
        if (!await ReloadedAsync(record))
            return NotFound(new { error = "RecordNotFound" });

        if (record.VoidedAtUtc is not null)
            return Conflict(new { error = "AlreadyVoided" });

        // Only a CLOSED record of a PAST day (08.12.2026, the owner's item 2). A void stamps no check-out, and the fixed-shift
        // scan takes the day's open row, voided or not, as the one to close: the person's next real scan became the voided
        // row's «check-out», every later one «AlreadyCompleted», and the whole day read Qayıb — a queued scan was even
        // archived as «ignored» in silence. A closed record of today is the same trap one step later: the day reads as
        // finished, and an arrival after it is refused. So a void waits until the day is over; a warning can go at once
        // (send-photo-warning), and a wrong time is corrected with the edit.
        if (record.CheckOutAtUtc is null)
            return Conflict(new { error = VoidOpenRecord });
        var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_clock.GetUtcNow().UtcDateTime, _timeZone));
        if (record.AttendanceDate >= todayLocal)
            return Conflict(new { error = VoidTodayRecord });

        var requesterId = User.EmployeeId();
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == record.EmployeeId, ct);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });

        record.VoidedAtUtc = DateTime.UtcNow;
        record.VoidedByEmployeeId = requesterId;
        record.VoidReason = voidReason;

        // Spelled out, because the row itself will read as an ordinary voided record a month from now
        // and this line is what says who decided, when, on what evidence, and with what score.
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = record.EmployeeId,
            EventType = AuditEventType.RecordEditedByAdmin,
            Reason = $"Voided as fraud by {requesterId}: {record.AttendanceDate:yyyy-MM-dd} "
                   + $"{record.CheckInAtUtc:HH:mm} UTC, face {record.FaceMatchStatus}"
                   + (record.FaceMatchScore is int sc ? $" {sc}%" : "")
                   + (record.CheckInPhotoKey is null ? "" : $", photo {record.CheckInPhotoKey}")
                   // «Səbəb:» like every other correction's line, so one search finds them all.
                   + $". Səbəb: {record.VoidReason}",
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });

        // Killing the device is a SEPARATE decision from voiding the day, and the caller makes it.
        // On a shared brigade phone it would lock out everyone who rides on that handset, so it is
        // never implied by the void itself.
        var revoked = 0;
        if (request.RevokeDevice)
        {
            var devices = await _db.DeviceBindings
                .Where(d => d.EmployeeId == employee.Id && d.IsActive)
                .ToListAsync(ct);
            foreach (var d in devices)
            {
                d.IsActive = false;
                d.RevokedAtUtc = DateTime.UtcNow;
            }
            revoked = devices.Count;
            if (revoked > 0)
            {
                _db.AuditLogs.Add(new AuditLog
                {
                    EmployeeId = employee.Id,
                    EventType = AuditEventType.DeviceBindingRevoked,
                    Reason = $"Photo fraud, {revoked} device(s), by {requesterId}",
                    IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                });
            }
        }

        await PlanRebuilds.SaveWithNotesAsync(_db, [record.AttendanceDate], ct);
        // The void, its audit line and any device revocation in one commit; the person's lock let go before the rebuild.
        await work.CommitAsync();

        // The day has to be re-judged without the voided scan, or the summary keeps its hours and the
        // board disagrees with the records it is built from. Today is deliberately refused by the
        // summary job (today is computed live everywhere), so this is a no-op for a same-day void —
        // which is correct: the live path already skips voided records.
        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, [record.AttendanceDate], _logger);

        // Last, and best-effort. A phone with no live subscription must not make the void fail.
        var reached = 0;
        if (request.NotifyEmployee)
        {
            try
            {
                reached = await pushNotifier.NotifyEmployeesAsync(
                    new[] { employee.Id },
                    "⚠️ Giriş ləğv edildi",
                    $"{record.AttendanceDate:dd.MM.yyyy} tarixli girişiniz ləğv edildi: giriş şəkli "
                    + "yoxlamadan keçmədi. Sualınız varsa rəhbərinizlə danışın.",
                    "/menu", ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fraud void {RecordId}: warning push failed", recordId);
            }
        }

        return Ok(new
        {
            voided = recordId,
            employeeId = employee.Id,
            date = record.AttendanceDate,
            devicesRevoked = revoked,
            notified = reached,
        });
    }

    /// <summary>
    /// SEC-003: «Yoxlanıldı» — somebody looked at an offline record whose phone time was in doubt (OfflineScanFlags) and
    /// accepts it. Nothing about the day changes: the times stand, the day was already counted as they say, and the
    /// reasons stay on the record for whoever reads it later. Only the record leaves the «Problemlər» list and the
    /// tabel's «!» goes. A record judged false is voided instead (void-fraud), which keeps the selfie and the day reads
    /// Qayıb; a wrong time is corrected with the edit beside this one.
    ///
    /// Who may: whoever may correct the day (attendance.correct, in their own branches) — and never on their own day,
    /// the rule every write here keeps. A NEW doubtful side arriving later (a check-out synced after the check-in was
    /// checked) opens the record again, so this answers for the scans that existed when it was pressed.
    /// </summary>
    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpPost("{recordId:guid}/offline-review")]
    public async Task<IActionResult> OfflineReview(
        Guid recordId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] OfflineReviewRequest? request)
    {
        var ct = HttpContext.RequestAborted;
        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });
        if (OwnDay(record.EmployeeId) is { } own)
            return own;
        if (!await LocationScopeRules.CanManageEmployeeAsync(
                _db, User.EmployeeId(), User.Role(), record.EmployeeId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });
        if ((record.CheckInOfflineFlags | record.CheckOutOfflineFlags) == OfflineScanFlags.None)
            return Conflict(new { error = "NotSuspicious" });
        if (record.VoidedAtUtc is not null)
            return Conflict(new { error = "AlreadyVoided" });
        // Pressed twice, or by two admins at once: the first one stands, and saying so is not an error worth a red card.
        if (record.OfflineReviewedAtUtc is not null)
            return Ok(new { reviewed = recordId, at = record.OfflineReviewedAtUtc, already = true });
        // What the admin saw must still be what there is: a side synced since then has not been looked at.
        static bool Same(IReadOnlyList<string>? seen, OfflineScanFlags now) =>
            seen is null || seen.ToHashSet(StringComparer.Ordinal).SetEquals(OfflineScanRules.Names(now));
        if (!Same(request?.CheckInFlags, record.CheckInOfflineFlags) || !Same(request?.CheckOutFlags, record.CheckOutOfflineFlags))
            return Conflict(new { error = "Changed" });

        var requesterId = User.EmployeeId();
        var now = DateTime.UtcNow;
        var (seenIn, seenOut) = (record.CheckInOfflineFlags, record.CheckOutOfflineFlags);
        var note = CorrectionReason.Clean(request?.Reason);
        var audit = new AuditLog
        {
            EmployeeId = record.EmployeeId,
            EventType = AuditEventType.RecordEditedByAdmin,
            // «Səbəb:» like every other line here, so one search finds them all; the reasons as they were when checked.
            Reason = Cap($"Offline time reviewed by {requesterId}: {record.AttendanceDate:yyyy-MM-dd} "
                         + $"giriş {record.CheckInAtUtc:HH:mm} UTC ({seenIn}), "
                         + $"çıxış {(record.CheckOutAtUtc is DateTime outAt ? outAt.ToString("HH:mm") : "—")} UTC ({seenOut})"
                         + (note is null ? "" : $". Səbəb: {note}")),
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        };

        if (_db.Database.IsRelational())
        {
            // Everything above was decided on a READ. Between it and this write the row can move: a second admin pressing
            // the same button (the bulk «Hamısı yoxlanıldı» runs one of these per record), a doubtful check-out from the
            // queue, a void. So the mark is one statement that re-checks it all on the row itself — under the row lock,
            // where Postgres re-reads a row another transaction has just changed — and the audit line commits with it or
            // not at all. Exactly one press wins and writes one line; the loser is told why, nothing is double-counted.
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var marked = await _db.AttendanceRecords
                .Where(r => r.Id == recordId && r.OfflineReviewedAtUtc == null && r.VoidedAtUtc == null
                            && r.CheckInOfflineFlags == seenIn && r.CheckOutOfflineFlags == seenOut)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(r => r.OfflineReviewedAtUtc, now)
                    .SetProperty(r => r.OfflineReviewedByEmployeeId, requesterId), ct);
            if (marked == 0)
            {
                await tx.RollbackAsync(ct);
                return await LostReviewRaceAsync(recordId, ct);
            }
            _db.AuditLogs.Add(audit);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { reviewed = recordId, at = now, already = false });
        }

        // The in-memory test store has no ExecuteUpdate and no transactions: the same decision, made on the tracked row.
        record.OfflineReviewedAtUtc = now;
        record.OfflineReviewedByEmployeeId = requesterId;
        _db.AuditLogs.Add(audit);
        await _db.SaveChangesAsync(ct);
        return Ok(new { reviewed = recordId, at = now, already = false });
    }

    /// <summary>The answer when the conditional mark above found the row changed since it was read — the same answers
    /// as if this request had arrived a moment later.</summary>
    private async Task<IActionResult> LostReviewRaceAsync(Guid recordId, CancellationToken ct)
    {
        var now = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => r.Id == recordId)
            .Select(r => new { r.VoidedAtUtc, r.OfflineReviewedAtUtc })
            .FirstOrDefaultAsync(ct);
        if (now is null)
            return NotFound(new { error = "RecordNotFound" });
        if (now.VoidedAtUtc is not null)
            return Conflict(new { error = "AlreadyVoided" });
        if (now.OfflineReviewedAtUtc is not null)
            return Ok(new { reviewed = recordId, at = now.OfflineReviewedAtUtc, already = true });
        return Conflict(new { error = "Changed" });
    }

    /// <summary>Undo of the above. It exists because the judgement being undone is a judgement about
    /// a photograph of a face, and people get those wrong.</summary>
    [Permission(AccessPermissions.AttendanceFraud)]
    [HttpPost("{recordId:guid}/unvoid")]
    public async Task<IActionResult> Unvoid(
        Guid recordId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AttendanceCorrectionRequest? request)
    {
        var ct = HttpContext.RequestAborted;
        if (CorrectionReason.Clean(request?.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });
        // Voiding or restoring a day changes what it pays — never on one's own (the owner, 2026-10-15).
        if (OwnDay(record.EmployeeId) is { } own)
            return own;
        if (!await LocationScopeRules.CanManageEmployeeAsync(
                _db, User.EmployeeId(), User.Role(), record.EmployeeId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });
        // DAT-001: from here on the person's days are written by this request alone (ManualTimeGuard.LockPersonAsync), and
        // the record is the one stored now.
        await using var work = await ManualTimeGuard.LockPersonAsync(_db, record.EmployeeId, ct);
        if (!await ReloadedAsync(record))
            return NotFound(new { error = "RecordNotFound" });
        if (record.VoidedAtUtc is null)
            return Conflict(new { error = "NotVoided" });
        // DAT-001: restoring puts the record's hours back into its day, so it is held to what typing those times would be
        // (the owner's item of 08.12.2026) — see RestoreRefusalAsync. Refused, nothing changes: the record stays voided.
        if (await RestoreRefusalAsync(record, ct) is { } restoreRefusal)
            return BadRequest(new { error = restoreRefusal });

        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = record.EmployeeId,
            EventType = AuditEventType.RecordEditedByAdmin,
            // The hours that come back, with their dates and how long (DAT-001) — before the reasons, so the length cap
            // can only ever shorten a reason.
            Reason = Cap($"Void reversed by {User.EmployeeId()}: {record.AttendanceDate:yyyy-MM-dd}, {Times(record)} "
                         + $"(ləğvin səbəbi: {record.VoidReason}). Səbəb: {reason}"),
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });

        record.VoidedAtUtc = null;
        record.VoidedByEmployeeId = null;
        record.VoidReason = null;
        // A parked morning restored is a parked morning decided (AttendanceReview.MorningParked).
        if (record.ReviewReason == AttendanceReview.MorningParked)
            AttendanceReview.Resolve(record, User.EmployeeId(), DateTime.UtcNow);
        await PlanRebuilds.SaveWithNotesAsync(_db, [record.AttendanceDate], ct);
        await work.CommitAsync();
        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, [record.AttendanceDate], _logger);

        return Ok(new { unvoided = recordId, date = record.AttendanceDate });
    }

    /// <summary>
    /// Removes a record entirely. Not "zero it out" — remove it.
    ///
    /// Needed for a shape the edit beside it cannot fix: a PHANTOM day. Somebody on a night shift that
    /// the system did not know was a night shift scans twice in the morning; the first scan opens a
    /// day that never existed and the second closes it, leaving a seven-minute record on a date the
    /// person was asleep. That row is not merely wrong — it BLOCKS them, because a day with both a
    /// check-in and a check-out makes the next scan `AlreadyCompleted`. Editing cannot help: any
    /// times at all on that date keep the block. The row has to go.
    ///
    /// Deliberately not guarded by "only if it looks like a phantom". A rule that tried to recognise
    /// one would be wrong about somebody's real short shift, and refusing to delete a record an admin
    /// has looked at and judged false is how people end up editing the database by hand instead —
    /// which is exactly what this endpoint exists to stop.
    ///
    /// What survives: the AuditLog row written below, carrying the times being removed, and the scan's
    /// own audit trail. The check-in selfie does NOT survive — a face photo whose record no longer
    /// exists is an orphan nobody can account for, and deleting an employee already purges theirs.
    /// Storage is cleaned after the row is committed and a failure there is logged, not returned: the
    /// record is gone either way, and the audit line carries the key so a leftover can still be found.
    /// </summary>
    [Permission(AccessPermissions.AttendanceCorrect)]
    [HttpDelete("{recordId:guid}")]
    public async Task<IActionResult> Delete(
        Guid recordId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AttendanceCorrectionRequest? request)
    {
        // In the body, not the query string: a reason is free text about a person, and URLs end up in logs.
        if (CorrectionReason.Clean(request?.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });

        // Same boundary as the edit and the clear-checkout beside it: a manager reaches only their own
        // branches' plain employees. Deletion is not a wider power than editing a day to zero, and the
        // manager is who notices a phantom on their own board — but it is irreversible, so the scope
        // check runs before anything is touched. Never one's own day.
        if (OwnDay(record.EmployeeId) is { } own)
            return own;
        if (!await LocationScopeRules.CanCorrectAttendanceAsync(
                _db, User.EmployeeId(), User.Role(), record.EmployeeId, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OutOfScope" });

        var requesterId = User.EmployeeId();
        var employeeId = record.EmployeeId;
        var date = record.AttendanceDate;

        // Written BEFORE the delete and with the times spelled out: once the row is gone this audit
        // line is the only place that says what was removed, so "record {id}" alone would be useless
        // to whoever later asks where a day went.
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = employeeId,
            EventType = AuditEventType.RecordEditedByAdmin,
            Reason = Cap($"Deleted by {requesterId}: {date:yyyy-MM-dd} {Times(record)}"
                         + (record.CheckInPhotoKey is null ? "" : $", photo {record.CheckInPhotoKey}")
                         + $". Səbəb: {reason}"),
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });

        // The arrival's selfie and, where the exit face check took one, the check-out's — two objects.
        var photoKeys = new[] { record.CheckInPhotoKey, record.CheckOutPhotoKey }.OfType<string>().ToArray();
        // An exit selfie still waiting in the queue is this record's too — bytes in the database, under no foreign key.
        _db.PendingCheckOutPhotos.RemoveRange(await _db.PendingCheckOutPhotos.Where(p => p.RecordId == record.Id).ToListAsync());
        _db.AttendanceRecords.Remove(record);
        await PlanRebuilds.SaveWithNotesAsync(_db, [date], default);

        if (photoKeys.Length > 0)
        {
            try
            {
                await _photoStorage.DeleteObjectsAsync(photoKeys);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Record {RecordId} deleted, but its selfies {Keys} could not be removed from storage",
                    recordId, string.Join(", ", photoKeys));
            }
        }

        // The day has to be re-judged without it — otherwise the summary keeps the deleted row's
        // hours and the board disagrees with the record it is built from.
        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, [date], _logger);

        return Ok(new { deleted = recordId, employeeId, date });
    }

    /// <summary>
    /// Rebuilds the stored daily summaries for a date range from the underlying records.
    ///
    /// Needed whenever a CONFIGURATION fix changes what a past day means: a night shift assigned to
    /// someone who was on a day shift, a work-days mask corrected, a phantom record deleted — or the
    /// onboarding rule that stopped an import being billed as absenteeism. The records were always
    /// right; the rows derived from them were computed under the wrong assumptions, and until they
    /// are rebuilt every report keeps repeating the old answer.
    ///
    /// Idempotent and additive-safe: it upserts each day and removes rows that should no longer
    /// exist. It reads AttendanceRecords and never writes them, so nothing anybody scanned can be
    /// lost here — the worst case is that it recomputes to the same numbers.
    ///
    /// TODAY is refused. Today is live everywhere else (the board and the reports compute it rather
    /// than read it), and freezing a half-finished day into the table is how a morning's snapshot
    /// used to get shown for the rest of the day.
    ///
    /// Admin-only and capped at 92 days: it walks the whole tenant per day.
    /// </summary>
    [Permission(AccessPermissions.AttendanceMaintenance)]
    [HttpPost("recompute")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Recompute([FromQuery] DateOnly from, [FromQuery] DateOnly to)
    {
        if (to < from) (from, to) = (to, from);

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone));
        if (to >= today) to = today.AddDays(-1);
        if (to < from)
            return BadRequest(new { error = "NothingToRecompute" });

        if (to.DayNumber - from.DayNumber > 92)
            return BadRequest(new { error = "RangeTooLong", maxDays = 92 });

        var days = 0;
        var employees = 0;
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            employees += await _dailySummaryService.GenerateForDateAsync(d, HttpContext.RequestAborted);
            days++;
        }

        _logger.LogInformation("Recomputed {Days} days ({From}..{To}) by {Requester}",
            days, from, to, User.EmployeeId());

        return Ok(new { days, employees, from, to });
    }

    // Re-queue a background face-match for every record that has a check-in photo — e.g. after the
    // references were corrected, to (re)score the history. Returns how many were queued.
    // Admin-only by its own attribute: a paid Rekognition call per record, tenant-wide.
    // Faza 1.1: off unless the owner turns it on (Rekognition:BulkRecheckEnabled) — see RekognitionOptions.
    [Permission(AccessPermissions.AttendanceMaintenance)]
    [HttpPost("recheck-faces")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RecheckFaces([FromServices] IOptions<RekognitionOptions> rekognition)
    {
        if (!rekognition.Value.BulkRecheckEnabled)
            return Conflict(new { error = "BulkRecheckOff" });
        var ids = await _db.AttendanceRecords
            // Never the ones taken without an agreement to compare: those are left alone on purpose. (Of somebody who has
            // refused since, FaceMatchWorker sends nothing either.)
            .Where(r => r.CheckInPhotoKey != null && r.FaceMatchStatus != FaceMatchStatus.Skipped)
            .Select(r => r.Id)
            .ToListAsync(HttpContext.RequestAborted);
        foreach (var id in ids)
            _faceQueue.Enqueue(_db.CurrentTenantId, id);
        return Ok(new { queued = ids.Count });
    }

    // ─────────────────────────── one's own day (docs/strukturlar-ve-selahiyyetler.md §18) ───────────────────────────

    /// <summary>
    /// Who may correct this day, and how. Somebody else's: today's rule (CanCorrectAttendanceAsync), refused with
    /// <paramref name="outOfScope"/>. One's own: only where nobody else in the company could (SelfCorrection) — at
    /// once, or waiting for approval — and otherwise refused with the names of who can, so the screen says whom to
    /// ask. Self is null for somebody else's day.
    /// </summary>
    private async Task<(IActionResult? Refusal, SelfCorrectionAnswer? Self)> CorrectorAsync(Guid employeeId, string outOfScope)
    {
        var ct = HttpContext.RequestAborted;
        if (employeeId == User.EmployeeId())
        {
            var verdict = await SelfCorrection.AskAsync(_db, employeeId, User.Role(), User.IsImpersonating(), ct);
            return verdict.Refused
                ? (StatusCode(StatusCodes.Status403Forbidden, new { error = "OwnAttendance", correctors = verdict.Correctors }), null)
                : (null, verdict.Answer);
        }
        if (!await LocationScopeRules.CanCorrectAttendanceAsync(_db, User.EmployeeId(), User.Role(), employeeId, ct))
            return (StatusCode(StatusCodes.Status403Forbidden, new { error = outOfScope }), null);
        return (null, null);
    }

    /// <summary>Sets a day's times — what an edit does now and what an approved self-correction does later — with the
    /// status recomputed the way the scan would have, so a corrected time cannot produce a status the person's own
    /// shift would never have given. Null leaves a time as it is. Not saved here.</summary>
    private async Task ApplyTimesAsync(AttendanceRecord record, Location location, DateTime? checkIn, DateTime? checkOut, Guid manualBy)
    {
        // SEC-003: a time typed in by hand replaces the phone's — the receipt and doubts that described the phone's go.
        if (checkIn is not null && checkIn != record.CheckInAtUtc)
            record.ForgetOfflineSide(checkOut: false);
        if (checkOut is not null && checkOut != record.CheckOutAtUtc)
            record.ForgetOfflineSide(checkOut: true);
        if (checkIn is not null)
        {
            record.CheckInAtUtc = checkIn;
            var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == record.EmployeeId);
            var shift = employee is null
                ? EffectiveShift.Resolve(null, null, null, 1, null, null, location)
                : EffectiveShift.Resolve(employee, await ScheduleForAsync(employee, record.AttendanceDate), location);
            // On the calendar of the day the record belongs to, exactly as the scan judges it: a night
            // that began at 23:50 is due at 00:05 the next morning, and an arrival corrected to 23:55
            // is on time — the time-of-day comparison used here wrapped 00:05 to the same evening.
            record.Status = AttendanceController.DetermineStatus(
                record.AttendanceDate, shift.HoursOn(record.AttendanceDate).Start, shift.LateThresholdMinutes,
                checkIn.Value, _timeZone);
        }
        if (checkOut is not null)
        {
            // A typed check-out is not the one an exit selfie was taken at: its verdict goes, and a queued selfie with it.
            if (checkOut != record.CheckOutAtUtc)
                await Jobs.CheckOutPhotoCheck.ForgetAsync(_db, record);
            record.CheckOutAtUtc = checkOut;
            // A stretch a scan kept open for a person (AttendanceReview.CheckOutDeferred) is decided the moment a person
            // writes its end — here or by the batch close. A parked morning is not: it is still voided, and is decided by
            // restoring it (the review's own action, or un-void).
            if (record.ReviewReason == AttendanceReview.CheckOutDeferred)
                AttendanceReview.Resolve(record, manualBy, DateTime.UtcNow);
        }
        record.ManualByEmployeeId = manualBy; // this record was touched by hand — attribute it
    }

    /// <summary>A day written by hand for somebody who never scanned. Not added or saved here.</summary>
    private async Task<AttendanceRecord> NewRecordAsync(
        Employee employee, Location location, DateOnly date, DateTime checkIn, DateTime? checkOut, Guid manualBy)
    {
        // The same verdict the scan would have given: that day's start and the SHIFT's own late threshold,
        // on the calendar of the day written. The branch's threshold was read here before, so a person on
        // a named shift with thirty minutes' grace was marked late by the branch's fifteen.
        var shift = EffectiveShift.Resolve(employee, await ScheduleForAsync(employee, date), location);
        return new AttendanceRecord
        {
            EmployeeId = employee.Id,
            LocationId = employee.LocationId,
            AttendanceDate = date,
            CheckInAtUtc = checkIn,
            CheckOutAtUtc = checkOut,
            ManualByEmployeeId = manualBy, // created by hand, not a scan
            Status = AttendanceController.DetermineStatus(
                date, shift.HoursOn(date).Start, shift.LateThresholdMinutes, checkIn, _timeZone),
        };
    }

    /// <summary>
    /// The company's self-corrections — one's own, and those of the people whose days the caller may see —
    /// newest first, with whether each waits, how it was decided, and whether the caller may decide it. And the
    /// company's setting: does a self-correction wait for a second approval, and is there anybody to give it.
    /// </summary>
    [Permission(AccessPermissions.AttendanceView)]
    [HttpGet("self-corrections")]
    public async Task<IActionResult> SelfCorrections([FromQuery] int days = 90)
    {
        var ct = HttpContext.RequestAborted;
        var me = User.EmployeeId();
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 366));
        var all = await _db.AttendanceSelfCorrections.AsNoTracking()
            .Where(c => c.AtUtc >= since).OrderByDescending(c => c.AtUtc).Take(1000).ToListAsync(ct);
        var decisions = all.Where(c => c.DecisionForId != null).ToDictionary(c => c.DecisionForId!.Value);

        var subjects = all.Select(c => c.EmployeeId).Distinct().ToList();
        var seen = new HashSet<Guid>();
        foreach (var subject in subjects)
            if (subject == me || await LocationScopeRules.CanAccessEmployeeAsync(_db, me, User.Role(), subject, ct, AccessPermissions.AttendanceView))
                seen.Add(subject);
        var mayDecide = new Dictionary<Guid, bool>();
        foreach (var subject in seen.Where(s => s != me))
            mayDecide[subject] = !User.IsImpersonating() && (await SelfCorrection.ApproversAsync(_db, subject, ct)).Contains(me);

        var people = all.Select(c => c.EmployeeId).Concat(all.Select(c => c.ActorEmployeeId)).Distinct().ToList();
        var names = await _db.Employees.AsNoTracking().Where(e => people.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        var tenant = await _db.Tenants.AsNoTracking().Where(t => t.Id == _db.CurrentTenantId)
            .Select(t => new { t.SelfCorrectionNeedsApproval }).FirstOrDefaultAsync(ct);

        return Ok(new
        {
            needsApproval = tenant?.SelfCorrectionNeedsApproval ?? false,
            // Whether this caller could switch the second approval on: somebody would have to give it.
            approverAvailable = (await SelfCorrection.ApproversAsync(_db, me, ct)).Count > 0,
            items = all.Where(c => c.DecisionForId == null && seen.Contains(c.EmployeeId)).Select(c =>
            {
                decisions.TryGetValue(c.Id, out var decision);
                return new
                {
                    id = c.Id,
                    employeeId = c.EmployeeId,
                    employeeName = names.GetValueOrDefault(c.EmployeeId, "?"),
                    date = c.AttendanceDate,
                    kind = c.Kind,
                    checkInBeforeUtc = c.CheckInBeforeUtc,
                    checkOutBeforeUtc = c.CheckOutBeforeUtc,
                    checkInAfterUtc = c.CheckInAfterUtc,
                    checkOutAfterUtc = c.CheckOutAfterUtc,
                    reason = c.Reason,
                    atUtc = c.AtUtc,
                    awaitsApproval = c.AwaitsApproval && decision is null,
                    decision = decision is null ? null : new
                    {
                        approved = decision.Kind == SelfCorrection.Approved,
                        byName = names.GetValueOrDefault(decision.ActorEmployeeId, "?"),
                        reason = decision.Reason,
                        atUtc = decision.AtUtc,
                    },
                    mayDecide = c.AwaitsApproval && decision is null && mayDecide.GetValueOrDefault(c.EmployeeId),
                };
            }),
        });
    }

    /// <summary>
    /// The answer to a self-correction that waited (the company asked for a second approval). Approved: applied
    /// now, exactly as the person asked — if the day is still what they saw; a day changed meanwhile is refused,
    /// never overwritten. Rejected: nothing changes. Either way a decision row of its own and an audit line. Only
    /// somebody the company counts as an approver (SelfCorrection.ApproversAsync), never the person themselves.
    /// </summary>
    // Today an admin's (the approvers are the other admins); in Enforced whoever holds the approval right, the
    // action narrowing itself to the people they may approve for (Scoped).
    [Permission(AccessPermissions.AttendanceSelfCorrectionApprove, Scoped = true)]
    [Authorize(Roles = "Admin")]
    [HttpPost("self-corrections/{id:guid}/decide")]
    public async Task<IActionResult> DecideSelfCorrection(Guid id, [FromBody] SelfCorrectionDecisionRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (CorrectionReason.Clean(request.Reason) is not { } reason)
            return BadRequest(new { error = CorrectionReason.Required });
        var row = await _db.AttendanceSelfCorrections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.AwaitsApproval, ct);
        if (row is null)
            return NotFound(new { error = "RequestNotFound" });
        var me = User.EmployeeId();
        if (row.EmployeeId == me || User.IsImpersonating())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OwnAttendance" });
        if (!(await SelfCorrection.ApproversAsync(_db, row.EmployeeId, ct)).Contains(me))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotAnApprover" });
        // DAT-001: from here on the person's days are written by this request alone (ManualTimeGuard.LockPersonAsync): two
        // approvers deciding the same request at once, or a decision beside an edit or a scan, are judged one after the
        // other — the second finds the first's decision, or the day as the first left it.
        await using var work = await ManualTimeGuard.LockPersonAsync(_db, row.EmployeeId, ct);
        if (await _db.AttendanceSelfCorrections.AnyAsync(c => c.DecisionForId == id, ct))
            return Conflict(new { error = "AlreadyReviewed" });

        Guid? recordId = row.RecordId;
        if (request.Approve)
        {
            if (row.Kind == SelfCorrection.Create)
            {
                if (await _db.AttendanceRecords.AnyAsync(r => r.EmployeeId == row.EmployeeId && r.AttendanceDate == row.AttendanceDate, ct))
                    return Conflict(new { error = "RecordAlreadyExists" });
                var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == row.EmployeeId, ct);
                var home = employee is null ? null : await _db.Locations.FirstOrDefaultAsync(l => l.Id == employee.LocationId, ct);
                if (employee is null || home is null || row.CheckInAfterUtc is not DateTime checkIn)
                    return BadRequest(new { error = "EmployeeNotFound" });
                // DAT-001, asked again now: the request was valid when filed, but the person's other days may have
                // changed since. Refused, nothing is written and the request still waits — to be rejected or re-filed.
                if (await ManualTimeGuard.RefusalAsync(_db, row.EmployeeId, row.AttendanceDate, null, null, null,
                        checkIn, row.CheckOutAfterUtc, _timeZone, judgeCheckInDay: true, ct: ct) is { } refusal)
                    return BadRequest(new { error = refusal });
                var created = await NewRecordAsync(employee, home, row.AttendanceDate, checkIn, row.CheckOutAfterUtc, row.EmployeeId);
                _db.AttendanceRecords.Add(created);
                recordId = created.Id;
            }
            else
            {
                var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == row.RecordId, ct);
                if (record is null)
                    return NotFound(new { error = "RecordNotFound" });
                // The day as the person saw it when they asked, or nothing: never an overwrite of a later change.
                if (record.CheckInAtUtc != row.CheckInBeforeUtc || record.CheckOutAtUtc != row.CheckOutBeforeUtc)
                    return Conflict(new { error = "RecordChanged" });
                if (row.Kind == SelfCorrection.ClearCheckout)
                {
                    // Voided since it was filed: never reopened as a voided record (see ClearCheckOut, 08.12.2026, item 2).
                    if (record.VoidedAtUtc is not null)
                        return Conflict(new { error = "AlreadyVoided" });
                    // The request was filed while no other stretch was open; one may have opened since.
                    if (await AnotherStretchOpenAsync(record))
                        return Conflict(new { error = AnotherBlockOpen });
                    // DAT-001, asked at approval too: a request filed before the rule, or a day changed since, is held to it.
                    if (await ReopenRefusalAsync(record, ct) is { } reopenRefusal)
                        return BadRequest(new { error = reopenRefusal });
                    record.CheckOutAtUtc = null;
                    record.ForgetOfflineSide(checkOut: true);
                    await Jobs.CheckOutPhotoCheck.ForgetAsync(_db, record, ct);
                    record.ManualByEmployeeId = row.EmployeeId;
                }
                else
                {
                    var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == record.LocationId, ct);
                    if (location is null)
                        return BadRequest(new { error = "LocationNotFound" });
                    // DAT-001, asked again at approval (see the creation above): the day as it would be once applied.
                    var inChanged = row.CheckInAfterUtc != row.CheckInBeforeUtc;
                    if (await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
                            record.CheckInAtUtc, record.CheckOutAtUtc,
                            inChanged ? row.CheckInAfterUtc : record.CheckInAtUtc, row.CheckOutAfterUtc ?? record.CheckOutAtUtc,
                            _timeZone, judgeCheckInDay: inChanged && row.CheckInAfterUtc is not null, ct: ct) is { } refusal)
                        return BadRequest(new { error = refusal });
                    await ApplyTimesAsync(record, location,
                        row.CheckInAfterUtc != row.CheckInBeforeUtc ? row.CheckInAfterUtc : null, row.CheckOutAfterUtc, row.EmployeeId);
                }
            }
        }

        _db.AttendanceSelfCorrections.Add(new AttendanceSelfCorrection
        {
            TenantId = _db.CurrentTenantId, EmployeeId = row.EmployeeId, ActorEmployeeId = me, RecordId = recordId,
            AttendanceDate = row.AttendanceDate, Kind = request.Approve ? SelfCorrection.Approved : SelfCorrection.Rejected,
            CheckInBeforeUtc = row.CheckInBeforeUtc, CheckOutBeforeUtc = row.CheckOutBeforeUtc,
            CheckInAfterUtc = row.CheckInAfterUtc, CheckOutAfterUtc = row.CheckOutAfterUtc,
            Reason = reason, DecisionForId = row.Id,
        });
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = row.EmployeeId,
            EventType = AuditEventType.SelfCorrectionDecided,
            Reason = Cap($"{(request.Approve ? "Təsdiqləndi" : "Rədd edildi")} — by {me}: {row.Kind} {row.AttendanceDate:yyyy-MM-dd} "
                         + $"{SelfCorrection.Times(row.CheckInBeforeUtc, row.CheckOutBeforeUtc)} → {SelfCorrection.Times(row.CheckInAfterUtc, row.CheckOutAfterUtc)}. Səbəb: {reason}"),
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });
        DateOnly[] stale = request.Approve ? [row.AttendanceDate] : [];
        try
        {
            await PlanRebuilds.SaveWithNotesAsync(_db, stale, ct);
        }
        catch (DbUpdateException ex) when (IsSecondOpenStretch(ex))
        {
            // Nothing was written — the decision row goes with the record in this one save — so the request
            // still waits and can be approved once the later stretch is closed, or rejected.
            return Conflict(new { error = AnotherBlockOpen });
        }
        await work.CommitAsync();
        await PlanRebuilds.FinishAsync(_db, _dailySummaryService, stale, _logger);
        return Ok(new { status = request.Approve ? "Approved" : "Rejected" });
    }

    /// <summary>
    /// Switches «a self-correction waits for a second approval» on or off for the company. On only where somebody
    /// could give that approval — a setting nobody can satisfy would only freeze the admin's own days. Audited.
    /// </summary>
    [Permission(AccessPermissions.AttendanceCorrect, AtCompany = true)]
    [Authorize(Roles = "Admin")]
    [HttpPut("self-corrections/setting")]
    public async Task<IActionResult> SetSelfCorrectionSetting([FromBody] SelfCorrectionSettingRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var me = User.EmployeeId();
        if (request.NeedsApproval && (await SelfCorrection.ApproversAsync(_db, me, ct)).Count == 0)
            return Conflict(new { error = "NoApprover" });
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == _db.CurrentTenantId, ct);
        if (tenant is null)
            return NotFound(new { error = "TenantNotFound" });
        if (tenant.SelfCorrectionNeedsApproval != request.NeedsApproval)
        {
            tenant.SelfCorrectionNeedsApproval = request.NeedsApproval;
            _db.AuditLogs.Add(new AuditLog
            {
                EmployeeId = me,
                EventType = AuditEventType.SelfCorrectionSettingChanged,
                Reason = $"By {me}: öz düzəlişi üçün ikinci təsdiq {(request.NeedsApproval ? "açıldı" : "bağlandı")}",
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
            });
            await _db.SaveChangesAsync(ct);
        }
        return Ok(new { needsApproval = tenant.SelfCorrectionNeedsApproval });
    }

    /// <summary>
    /// One audit line per corrected record: who (the corrector's id), which record, the day, the times before and after
    /// with their dates (Times), and — required since 2026-10-15 — why, in the corrector's own words. The times come
    /// before the reason, so the 1000-character cap can only ever shorten the reason.
    /// </summary>
    private async Task WriteAuditAsync(Guid employeeId, Guid requesterId, Guid recordId, string? ip, string what, string reason)
    {
        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = employeeId,
            EventType = AuditEventType.RecordEditedByAdmin,
            Reason = Cap($"By {requesterId}, record {recordId}: {what}. Səbəb: {reason}"),
            IpAddress = ip
        });
        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// The refusal for re-opening one stretch of a day while another stretch of the same day is still open.
    ///
    /// A day can be two rows — a split shift's second block, a night after a morning, a day re-opened after a
    /// field visit, any number of «Elastik qrafik» sessions — always the earlier closed and the later open.
    /// Clearing the earlier one's check-out would leave the person checked in twice with no way to say which
    /// stretch the next scan closes, and IX_AttendanceRecords_OneOpenPerDay forbids exactly that. Postgres
    /// refused the UPDATE with a 23505 nothing caught, so the admin got a bare 500 and «Çıxış silinmədi» with
    /// no reason; the in-memory tests never saw it because that provider enforces no index. Now it is asked
    /// first and said plainly (close or remove the later stretch first), and the 23505 is caught as well for
    /// a scan that opens the later stretch between the question and the save.
    /// </summary>
    private const string AnotherBlockOpen = "AnotherBlockOpen";

    private const string OneOpenPerDayIndex = "IX_AttendanceRecords_OneOpenPerDay";

    /// <summary>Whether another row of this person's day has no check-out — the same rows the index counts (it
    /// filters on the check-out alone, so a row with no check-in counts too).</summary>
    private Task<bool> AnotherStretchOpenAsync(AttendanceRecord record) =>
        _db.AttendanceRecords.AnyAsync(r => r.EmployeeId == record.EmployeeId && r.AttendanceDate == record.AttendanceDate
                                            && r.Id != record.Id && r.CheckOutAtUtc == null, HttpContext.RequestAborted);

    private static bool IsSecondOpenStretch(DbUpdateException ex) =>
        ChangeRequestDesk.UniqueViolation(ex) == OneOpenPerDayIndex;

    /// <summary>
    /// DAT-001: the refusal for undoing this record's check-out, or null. A reopened record is closed by the person's
    /// next scan, and a scan's check-out judges no length, so it is held to what a record left open by hand is:
    /// <list type="bullet">
    /// <item>its check-in on its own date, up to noon the day after (<see cref="ManualTimeRules.CheckInWindowUtc"/>) —
    /// where every scan files one. A check-in typed onto the afternoon before is lawful while the record is closed (an
    /// arrival before midnight); reopened, the day's scan would close it up to 36 hours on, the next morning's up to 48.</item>
    /// <item>its claim — at work from its check-in until now, or until the latest anything but a person could still close
    /// it if that comes first (<see cref="ManualTimeRules.LastScanCloseUtc"/>) — over none of the person's other
    /// stretches, never more than before (<see cref="ManualTimeGuard.CheckAsync"/>). Undone under a later stretch, the
    /// next scan closed it over that stretch: a morning reopened under the evening's block and closed by the 23:45 scan
    /// was paid 16¾ hours for 5½. Ten days on the same: an OFFLINE scan is filed by its phone's clock, which the server
    /// trusts <see cref="AttendanceController.OfflineTrustWindowHours"/> back, so a queued — or forged — scan stamped
    /// 23:45 that day still closes it. A stretch past that reach (a day worker's next working day, a night worker's next
    /// night) is nothing's to close over and refuses nothing; a record past the offline reach is closed by no scan at
    /// all, only by a person, whose close is judged then — undoing it is left as it was.</item>
    /// </list>
    /// An accidental scan-out on the latest stretch passes both; for the rest the real check-out is typed instead. The
    /// other order — the undo first, the later stretch typed after it — is refused where that stretch is typed, on the
    /// record's own date: an open row claims its date until midnight against it (ManualTimeGuard). Past that midnight
    /// (a night's morning scan, a flexible session, a field visit's check-out) only the undo itself is judged.
    /// </summary>
    /// <param name="counted">Whether the record counted in the day before this write: an undone check-out's did (what it
    /// claimed is weighed against what it will claim); a voided record restored open did not (RestoreRefusalAsync), so
    /// everything its claim lies over is new.</param>
    private async Task<string?> ReopenRefusalAsync(AttendanceRecord record, CancellationToken ct, bool counted = true)
    {
        if (record.CheckInAtUtc is not DateTime checkIn)
            return null;
        if (!ManualTimeRules.CheckInBelongsTo(record.AttendanceDate, checkIn, _timeZone, staysOpen: true))
            return ManualTimeRules.CheckInOutsideDay;
        var now = DateTime.UtcNow;
        var lastClose = ManualTimeRules.LastScanCloseUtc(record.AttendanceDate, checkIn, now, _timeZone);
        if (lastClose < now.AddHours(-AttendanceController.OfflineTrustWindowHours))
            return null;
        return await ManualTimeGuard.CheckAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
            counted ? checkIn : null, counted ? record.CheckOutAtUtc : null, checkIn, null, _timeZone, ct,
            openUntilUtc: lastClose);
    }

    /// <summary>
    /// DAT-001: the refusal for un-voiding this record, or null (the owner's item of 08.12.2026). Restoring puts its hours
    /// back into the day as surely as typing them would, so it is held to what typed times are — and a voided record
    /// counted for nothing, so none of what it brings back is «already there»:
    /// <list type="bullet">
    /// <item>closed: one stretch of at most <see cref="ManualTimeRules.MaxSpanHours"/> hours, its check-in on its own date,
    /// over none of the person's other stretches, a day of at most <see cref="ManualTimeRules.MaxDayHours"/> hours with
    /// them and the day's field visits (<see cref="ManualTimeGuard.RefusalAsync"/>). A 72-hour row voided because it was
    /// wrong is not paid again by a press of «restore»; nor is a stretch the day has since been given by hand or by scan.
    /// Its times can be corrected first (the edit takes a voided record) and then restored.</item>
    /// <item>open: what an undone check-out is held to (<see cref="ReopenRefusalAsync"/>) — the next scan closes it, and a
    /// scan's check-out judges no length.</item>
    /// </list>
    /// What it does not ask is whether the face was the person's: that is the judgement being undone, and whoever undoes it
    /// answers for it (the audit line names them).
    /// </summary>
    private async Task<string?> RestoreRefusalAsync(AttendanceRecord record, CancellationToken ct)
    {
        if (record.CheckInAtUtc is null)
            return null;
        if (record.CheckOutAtUtc is null)
            return await ReopenRefusalAsync(record, ct, counted: false);
        return await ManualTimeGuard.RefusalAsync(_db, record.EmployeeId, record.AttendanceDate, record.Id,
            null, null, record.CheckInAtUtc, record.CheckOutAtUtc, _timeZone, judgeCheckInDay: true, ct: ct);
    }

    /// <summary>
    /// The entity read again from the database, under the person's lock (ManualTimeGuard.LockPersonAsync): whatever another
    /// write committed while this one waited is what this one judges and changes, never a copy read before the wait. False
    /// when it has been deleted meanwhile.
    /// </summary>
    private async Task<bool> ReloadedAsync(object entity)
    {
        var entry = _db.Entry(entity);
        await entry.ReloadAsync(HttpContext.RequestAborted);
        return entry.State != EntityState.Detached;
    }

    /// <summary>The 403 for a correction to one's own day, or null when the day is somebody else's. Nobody —
    /// an admin included — corrects the day they are paid for (the owner, 2026-10-15).</summary>
    private IActionResult? OwnDay(Guid employeeId) =>
        employeeId == User.EmployeeId()
            ? StatusCode(StatusCodes.Status403Forbidden, new { error = "OwnAttendance" })
            : null;

    /// <summary>A record's times as every audit line here spells them: dates included, and how long (DAT-001).</summary>
    private static string Times(AttendanceRecord r) => Times(r.CheckInAtUtc, r.CheckOutAtUtc);

    private static string Times(DateTime? checkIn, DateTime? checkOut) => SelfCorrection.Times(checkIn, checkOut);

    /// <summary>The audit column holds 1000 characters; a long reason is cut, never refused at save time.</summary>
    private static string Cap(string text) => SafeText.Truncate(text, 1000);

    private static object Project(AttendanceRecord r) => new
    {
        recordId = r.Id,
        employeeId = r.EmployeeId,
        attendanceDate = r.AttendanceDate,
        checkInAtUtc = r.CheckInAtUtc,
        checkOutAtUtc = r.CheckOutAtUtc,
        status = r.Status.ToString()
    };

    /// <summary>The employee's assigned shift, or null when they are not on one.</summary>
    /// <summary>
    /// The schedule that answers for this employee ON THIS DATE — the day's «əvəzləmə» when there is
    /// one, otherwise their own. An admin correcting a cover night has to recompute it against the
    /// shift that night was actually worked under, or the correction re-states the error it is fixing.
    /// </summary>
    private Task<Schedule?> ScheduleForAsync(Employee employee, DateOnly date)
        => ShiftResolver.ScheduleOnAsync(_db, employee.Id, employee.ScheduleId, date, HttpContext.RequestAborted);
}
