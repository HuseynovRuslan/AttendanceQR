using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Domain.Notifications;
using AttendanceQR.Application.Common;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/attendance")]
public class AttendanceController : ControllerBase
{
    // A second scan within this many minutes of check-in is treated as an accidental double-scan,
    // not a check-out — stops an employee being checked straight back out seconds after arriving.
    private const int MinCheckoutMinutes = 5;

    // Reasons the client may self-report against its own account. An allow-list, not free text:
    // the body is employee-controlled and lands straight in the audit log the admin panel reads.
    /// <remarks>Public so a test can pin it against the reasons the phone actually sends: an unknown
    /// reason is a 4xx, the client drops the report rather than queueing it, and the failure becomes
    /// invisible again — the exact silence these reasons exist to end.</remarks>
    public static readonly string[] ClientFailureReasons =
        ["GpsPermissionDenied", "GpsUnavailable", "GpsTimeout", "GpsUnsupported", "GpsInaccurate",
         // The scan failed on the phone for a non-GPS reason too — so a stuck employee is visible on
         // the Problems screen instead of only phoning in. NetworkError = the request never reached
         // us (reported later, once the phone reconnects).
         "NetworkError", "ScanError",
         // Why the camera would not open. These were one label, CameraBlocked, and the difference is
         // the whole of the admin's answer: CameraDenied is a settings screen the employee can fix,
         // CameraInUse is another app holding the device, CameraNotFound means this phone will never
         // work and somebody must record them another way, and ScannerLoadFailed is not the camera at
         // all — the phone could not fetch the scanner over a weak connection. CameraFailed is the
         // honest one: the browser did not say. CameraBlocked stays accepted because phones run a
         // cached copy of the app for days and queue reports offline for up to 18 hours.
         "CameraDenied", "CameraInUse", "CameraNotFound", "CameraInsecure", "ScannerLoadFailed",
         "CameraFailed", "CameraBlocked",
         // An offline scan that never became a record. OfflineRejected = the replay was refused by a
         // definitive 4xx; OfflineExpired = it sat past the window in which the phone's clock is still
         // trusted, so replaying it would have written the wrong DAY. Both used to be a silent delete
         // on the device: the employee saw "saved", the tabel said Qayıb, and nobody could connect
         // the two. These put the event where an admin can act on it.
         "OfflineRejected", "OfflineExpired",
         // This server failed on the scan (an unhandled exception, 500). ServerError = a live tap, told so on its
         // card; OfflineServerError = a queued one that kept failing and was set aside so it stops holding the queue
         // (audit 03.12.2026, P1-1). Neither became a record, and nothing on this server says so but the phone.
         "ServerError", "OfflineServerError"];

    // A blocked employee retries over and over. Collapse the same (employee, reason) into one
    // incident for this long, so one stuck phone doesn't bury the day's real problems.
    private static readonly TimeSpan FailureDedupeWindow = TimeSpan.FromMinutes(5);

    // Every photo-check is a paid AWS Rekognition call, and the endpoint is [Authorize]-only with no
    // ceiling — any signed-in employee could loop it and run up the bill (or exhaust the quota for
    // everyone else). A generous per-employee hourly budget bounds both: a real person scans twice a
    // day and might retake a photo once or twice, so 20 is far above normal use and far below abuse.
    /// <summary>
    /// How far back an OFFLINE scan's own timestamp is still trusted. Past it the scan is refused,
    /// never silently re-dated.
    ///
    /// Thirty days. It was eighteen hours, and the phone threw away whatever was older — ninety scans by
    /// forty-two people in one month, each one a day somebody worked and was not paid for: a phone off
    /// for the weekend, an app not opened until Monday. The owner's rule (2026-09-18): an offline scan
    /// is never lost. The record is written on the day it was TAKEN (the phone's clock), marked
    /// WasOffline with the day it arrived, so a late one is visible to the admin as late; and the day's
    /// stored summary is rebuilt (ISummaryRebuildQueue), so the tabel and the payroll see it.
    /// </summary>
    public const int OfflineTrustWindowHours = 30 * 24;

    private const int MaxFaceChecksPerHour = 20;
    private static readonly TimeSpan FaceCheckWindow = TimeSpan.FromHours(1);

    private readonly AppDbContext _db;
    private readonly ISummaryRebuildQueue? _summaryRebuild;
    private readonly IQrTokenService _qrTokenService;
    private readonly IAttendanceQueryService _attendanceQuery;
    private readonly IPhotoStorageService _photoStorage;
    private readonly IFaceMatchQueue _faceQueue;
    private readonly IPhotoUploadQueue _photoQueue;
    private readonly IFaceMatchService _faceMatch;
    private readonly DeviceBindingOptions _deviceOptions;
    private readonly TimeZoneInfo _timeZone;
    // Divar saatı. İstehsalda TimeProvider.System-dir, yəni DateTime.UtcNow ilə eyni dəyər;
    // testlər onu sabitləyə bilsin deyə inject olunur — bax aşağıda Scan-ın serverNow-u.
    private readonly TimeProvider _clock;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AttendanceController> _logger;
    // Tells a branch's managers about somebody stuck at the poster (see StaffAlerts). Optional: no queue,
    // no alert — never an error, and never anything a scan waits on.
    private readonly IStaffAlertQueue? _alerts;

    // The notification module's producer: an outbox row rides in the check-in's/check-out's own save. Optional, so the
    // test rigs that build this controller by hand keep working (no outbox = no events).
    private readonly Notifications.NotificationOutbox? _outbox;

    public AttendanceController(
        AppDbContext db,
        IQrTokenService qrTokenService,
        IAttendanceQueryService attendanceQuery,
        IPhotoStorageService photoStorage,
        IFaceMatchQueue faceQueue,
        IPhotoUploadQueue photoQueue,
        IFaceMatchService faceMatch,
        DeviceBindingOptions deviceOptions,
        AppOptions appOptions,
        IMemoryCache cache,
        ILogger<AttendanceController> logger,
        ISummaryRebuildQueue? summaryRebuild = null,
        TimeProvider? clock = null,
        IStaffAlertQueue? alerts = null,
        Notifications.NotificationOutbox? outbox = null)
    {
        _outbox = outbox;
        _summaryRebuild = summaryRebuild;
        _clock = clock ?? TimeProvider.System;
        _alerts = alerts;
        _db = db;
        _qrTokenService = qrTokenService;
        _attendanceQuery = attendanceQuery;
        _photoStorage = photoStorage;
        _faceQueue = faceQueue;
        _photoQueue = photoQueue;
        _faceMatch = faceMatch;
        _deviceOptions = deviceOptions;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(appOptions.TimeZone);
        _cache = cache;
        _logger = logger;
    }

    // GET /api/attendance/me — the caller's own records. Identity is the JWT "sub"; there is no
    // way to ask for anyone else's here.
    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        var employeeId = User.EmployeeId();

        var records = await _attendanceQuery.GetOwnRecordsAsync(employeeId, HttpContext.RequestAborted);
        return Ok(records);
    }

    // GET /api/attendance/me/today — just the caller's record for today (or null). The Scan page waits
    // on THIS before opening the camera, so it must not pull the whole history — one indexed row only.
    [HttpGet("me/today")]
    public async Task<IActionResult> MyToday()
    {
        var employeeId = User.EmployeeId();
        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone);
        var today = DateOnly.FromDateTime(nowLocal);
        var record = await _attendanceQuery.GetTodayAsync(employeeId, today, HttpContext.RequestAborted);
        // Nothing today yet — unless last night is still open and THIS scan is its end (Faza 1.1, N2): then that
        // stretch, marked carried over. Null when there is neither.
        if (record is null) return Ok(await CarriedOverAsync(employeeId, today, nowLocal, nowUtc));

        // A finished day may still take another scan — back from a field visit, or the second stretch
        // of a split shift. The phone used to decide «finished» on its own and hide the button; it now
        // shows it when THIS says so, and this asks the same two rules Scan does.
        //
        // There used to be a third condition here, that the UTC day still matched the company day,
        // because Scan filed by the UTC calendar and between 00:00 and 04:00 in Baku the two
        // disagreed. Scan now files by the company day as well, so the hedge is gone — and with it the
        // four hours after midnight when this screen hid a button the poster would have accepted.
        if (record.CheckOutAtUtc is not null && record.CheckInAtUtc is not null
            && await MayScanAgainAsync(employeeId, today, nowLocal))
            record = record with { MayScanAgain = true };
        return Ok(record);
    }

    /// <summary>
    /// Last night's stretch, still open, that a scan right now would close — asked the way <c>Scan</c> asks it,
    /// so the screen and the poster can never disagree about what the next scan is:
    /// <list type="bullet">
    /// <item>«Elastik qrafik»: the latest open session from an earlier day that <see cref="FlexibleScanRules.Decide"/>
    /// would close or ask about (open at most <see cref="FlexibleScanRules.MaxSessionHours"/> hours) — the
    /// FlexibleScanAsync query, voided records excluded as there;</item>
    /// <item>a fixed shift: before noon, yesterday's own shift crossing into this morning, and yesterday's row open —
    /// the night branch of the fixed-shift path, judged at the person's own branch.</item>
    /// </list>
    /// One case can differ, and cannot be helped from here: this call does not know which poster will be scanned. For a
    /// person with no shift of their own (the branch's hours apply), a poster at ANOTHER branch is judged by that branch's
    /// hours, as the scan always has; the screen then skips the selfie the server's new check-in would have taken. The
    /// record the server writes is the same as before (Faza 1.1 review, F3).
    /// Null otherwise; then the screen shows an ordinary «no scan yet» day, as it always has. Read-only: it only says
    /// what the scan will do, it decides nothing. Runs only when today has no row, so a day's normal answer costs nothing more.
    /// </summary>
    private async Task<AttendanceRecordDto?> CarriedOverAsync(Guid employeeId, DateOnly today, DateTime nowLocal, DateTime nowUtc)
    {
        var ct = HttpContext.RequestAborted;
        // Cheap first (one indexed lookup): almost nobody has a stretch from the last two days still open, and with none
        // there is nothing to carry. Measured on PostgreSQL: the shift resolution below costs nine statements, ~10 ms, on
        // the scan screen's opening call — paid now only by the few who do have one open.
        if (!await _db.AttendanceRecords.AnyAsync(r =>
                r.EmployeeId == employeeId && r.CheckInAtUtc != null && r.CheckOutAtUtc == null
                && r.AttendanceDate < today && r.AttendanceDate >= today.AddDays(-2), ct))
            return null;

        var employee = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null) return null;
        var location = await _db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Id == employee.LocationId, ct);
        if (location is null) return null;

        var yesterday = today.AddDays(-1);
        DateOnly? openOn = null;
        var shift = await ResolveShiftAsync(employee, location, today);
        if (shift.IsFlexible)
        {
            var open = await _db.AttendanceRecords.AsNoTracking()
                .Where(r => r.EmployeeId == employeeId && r.CheckInAtUtc != null && r.CheckOutAtUtc == null
                            && r.VoidedAtUtc == null && r.AttendanceDate >= today.AddDays(-2))
                .OrderByDescending(r => r.CheckInAtUtc)
                .Select(r => new { r.CheckInAtUtc, r.AttendanceDate })
                .FirstOrDefaultAsync(ct);
            if (open is not null && open.AttendanceDate < today
                && FlexibleScanRules.Decide(open.CheckInAtUtc, open.AttendanceDate, nowUtc, today)
                    is FlexibleScanRules.Outcome.CheckOut or FlexibleScanRules.Outcome.AskLongSession)
                openOn = open.AttendanceDate;
        }
        else if (nowLocal.Hour < 12)
        {
            var nightShift = await ResolveShiftAsync(employee, location, yesterday);
            if (nightShift.CrossesIntoNextMorningOn(yesterday)
                && await _db.AttendanceRecords.AnyAsync(r =>
                    r.EmployeeId == employeeId && r.AttendanceDate == yesterday
                    && r.CheckInAtUtc != null && r.CheckOutAtUtc == null, ct))
                openOn = yesterday;
        }
        if (openOn is not DateOnly date) return null;

        // GetTodayAsync hands back a day's OPEN stretch first, which is the one asked about.
        var carried = await _attendanceQuery.GetTodayAsync(employeeId, date, ct);
        return carried is { CheckInAtUtc: not null, CheckOutAtUtc: null } ? carried with { CarriedOver = true } : null;
    }

    /// <summary>
    /// Would a scan right now open another stretch of a day whose stretches are all closed? The same
    /// questions the closed-day branch of Scan asks — field-visit reopen first, then a night worker's
    /// evening arrival after the morning's stretches, then the split shift's second window. The check-out
    /// cool-off is left out on purpose: it is five minutes, and a button that appears five minutes early
    /// costs one «bir az gözləyin».
    ///
    /// The night rule was missing here (independent review, 08.12.2026 round 2): the scan path took the
    /// evening arrival, but this answered «finished», the phone hid the button and closed the camera — and
    /// the phone it had told so could not queue the scan either. Tonight went unrecorded at the poster.
    /// </summary>
    private async Task<bool> MayScanAgainAsync(Guid employeeId, DateOnly today, DateTime nowLocal)
    {
        var ct = HttpContext.RequestAborted;
        var blocks = await _db.AttendanceRecords
            .Where(r => r.EmployeeId == employeeId && r.AttendanceDate == today)
            .OrderBy(r => r.CheckInAtUtc)
            .Select(r => new { r.CheckInAtUtc, r.CheckOutAtUtc, r.ClosedByFieldVisitId })
            .ToListAsync(ct);
        if (blocks.Count == 0 || blocks.Any(b => b.CheckOutAtUtc is null)) return false;

        if (SplitShiftRules.MayReopenAfterFieldVisit(blocks[^1].ClosedByFieldVisitId is not null, blocks.Count))
            return true;

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null) return false;
        var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == employee.LocationId, ct);
        if (location is null) return false;
        var shift = await ResolveShiftAsync(employee, location, today);
        // «Elastik qrafik»: a finished session never finishes the day — the next scan opens another one.
        if (shift.IsFlexible)
            return true;
        if (NightScanRules.MayOpenNightAfterMorningBlocks(
                TimeOnly.FromDateTime(nowLocal), shift.HoursOn(today).Start, shift.IsOvernightOn(today),
                shift.HasSecondWindow, LocalBlocks(blocks.Select(b => (b.CheckInAtUtc, b.CheckOutAtUtc)))))
            return true;
        return SplitShiftRules.MayOpenSecondBlock(TimeOnly.FromDateTime(nowLocal), shift.HasSecondWindow,
            shift.SecondStart, shift.SecondEnd, blocks.Count, anyOpen: false);
    }

    // GET /api/attendance/me/profile — the caller's own profile (name/location) for the mobile
    // home greeting + menu card. The JWT only carries id/email/role, so name comes from here.
    [HttpGet("me/profile")]
    public async Task<IActionResult> MyProfile()
    {
        var employeeId = User.EmployeeId();

        // Record "Son aktivlik" — the mobile home/menu load this on open, so it's our signal for
        // "opened the app". Throttled to once per 15 min so a refresh-happy client doesn't write on
        // every load; best-effort, and it never blocks the profile response.
        var now = DateTime.UtcNow;
        var activityCutoff = now.AddMinutes(-15);
        await _db.Employees
            .Where(e => e.Id == employeeId && (e.LastActiveAtUtc == null || e.LastActiveAtUtc < activityCutoff))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.LastActiveAtUtc, now), HttpContext.RequestAborted);

        var profile = await _db.Employees
            .Where(e => e.Id == employeeId)
            .Select(e => new
            {
                fullName = e.FullName,
                email = e.Email,
                role = e.Role.ToString(),
                position = e.Position,
                // For the home-screen birthday greeting; the client compares day/month to today.
                birthDate = e.BirthDate,
                // The scan screen skips the selfie entirely for an exempted employee — showing a
                // camera it will then discard would just teach them the step is optional.
                photoRequired = !e.PhotoExempt,
                // Gates the field/mobile check-in surfaces in the app (menu row, home self-report).
                canFieldCheckIn = e.CanFieldCheckIn,
                // Gates the account switcher. The server refuses to adopt a shared handset without
                // this anyway, but offering a button that always ends in a refusal at a QR poster is
                // its own kind of broken — the employee cannot tell a permission from a bug.
                canShareDevice = e.CanShareDevice,
                // The app blocks on the consent screen until this is accepted.
                consentRequired = e.ConsentAcceptedAtUtc == null,
                e.FaceConsentAgreed, e.FaceConsentTextVersion,
                // Whether there is a profile picture, and when it last changed — NOT a URL. Minting a
                // presigned URL on every profile open is exactly what was taken out of the admin
                // employee page (a0e1772); the client caches the image against this timestamp and
                // asks for a URL only when it actually changed, which is roughly never.
                hasAvatar = e.AvatarPhotoKey != null,
                avatarUpdatedAtUtc = e.AvatarUpdatedAtUtc,
                e.LocationId, e.ScheduleId,
                e.WorkStart, e.WorkEnd, e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                // The branch's id as well as its name: the scan screen routes by PLACE, and "inside my
                // branch" and "inside another one" must not be told apart by comparing names.
                locationId = e.LocationId,
                locationName = _db.Locations
                    .Where(l => l.Id == e.LocationId)
                    .Select(l => l.Name)
                    .FirstOrDefault(),
                // No poster at this branch: the scan screen goes straight to the selfie instead of
                // opening the QR camera, and the home card says «Giriş et», not «skan et».
                branchQrless = _db.Locations
                    .Where(l => l.Id == e.LocationId)
                    .Select(l => l.QrlessCheckIn)
                    .FirstOrDefault(),
                e.QrlessCheckInOverride,
                e.RequireGeofenceOverride,
                // Whether the radius REFUSES or merely measures. The phone runs its own copy of the
                // fence before the camera — so without this it goes on blocking people the server
                // would happily record, and switching the wall off in the admin panel does nothing
                // anybody can see. That is exactly what happened the first time it was switched on.
                branchFenced = _db.Locations
                    .Where(l => l.Id == e.LocationId)
                    .Select(l => l.RequireGeofence)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);

        if (profile is null)
            return NotFound(new { error = "NotFound" });

        // The employee's effective shift END, so the home screen can escalate a still-open check-in to
        // "your shift is over, don't forget to check out" — the mobile side of the forgotten-checkout
        // problem. Resolved the same way the scan and reports do; null if the location vanished.
        string? shiftEnd = null, shiftStart = null;
        var isFlexible = false;
        var loc = await _db.Locations.FirstOrDefaultAsync(l => l.Id == profile.LocationId, HttpContext.RequestAborted);
        if (loc is not null)
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone));
            // Today's plan — a planned shift, a cover or a rest day — not only the standing shift: on a planned day
            // the card and the check-out reminder have to show the hours the person is actually on.
            var sched = await ShiftResolver.ScheduleOnAsync(_db, employeeId, profile.ScheduleId, today, HttpContext.RequestAborted);
            var shift = EffectiveShift.Resolve(
                profile.WorkStart, profile.WorkEnd, profile.WorkCycleDays, profile.WorkCycleOnDays,
                profile.WorkCycleAnchor, sched, loc);
            // Today's hours: the app prints these on the check-in card and times the check-out
            // reminder against them, so on a day the crew starts later it must say so.
            // «Elastik qrafik» has no hours to print and no end to remind anybody of: the card says «Elastik», and
            // with no shiftEnd the app never shows «Növbəniz bitib · çıxışı unutmayın» over a session that may
            // rightly run past midnight.
            isFlexible = shift.IsFlexible;
            if (!isFlexible)
            {
                var todayHours = shift.HoursOn(today);
                shiftStart = todayHours.Start.ToString("HH:mm");
                shiftEnd = todayHours.End.ToString("HH:mm");
            }
        }

        // Check-ins this month whose photo showed no face. Told to the employee themselves, not only
        // to an auditor: people correct a habit they can see a count of, long before anyone has to
        // raise it with them.
        // Two things were wrong with this count, and one employee's record showed both at once:
        // twelve scans, five with no face and one that was a photograph of an actor on a monitor —
        // and on the day the actor was scanned this figure read ZERO.
        //
        //   • It counted only NoFace. A picture of SOMEBODY ELSE is the graver case and was invisible
        //     to the person doing it, who therefore had no reason to stop.
        //   • It reset on the 1st. Five bad photographs in August became a clean slate on 1 September,
        //     which is precisely when a habit needs to still be visible.
        //
        // A rolling 30 days, and both verdicts.
        var windowStart = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-30);
        var unverified = await _db.AttendanceRecords
            .CountAsync(r => r.EmployeeId == employeeId && r.AttendanceDate >= windowStart
                             && (r.FaceMatchStatus == FaceMatchStatus.NoFace
                                 || r.FaceMatchStatus == FaceMatchStatus.Mismatch),
                        HttpContext.RequestAborted);

        // Whether the LAST check-in was one of them — the scan screen warns before the camera opens,
        // which is the only moment the warning can still change what they do.
        var lastWasUnverified = await _db.AttendanceRecords
            .Where(r => r.EmployeeId == employeeId && r.CheckInAtUtc != null)
            .OrderByDescending(r => r.AttendanceDate)
            .Select(r => r.FaceMatchStatus)
            .FirstOrDefaultAsync(HttpContext.RequestAborted) == FaceMatchStatus.NoFace;

        // The company's opt-in features that are on (TenantFeatures.OptIn). The app shows a screen only when its
        // feature is listed here, and keeps the last answer for offline — the server refuses the endpoints anyway.
        var enabledCsv = await _db.Tenants.AsNoTracking()
            .Where(t => t.Id == _db.CurrentTenantId)
            .Select(t => t.EnabledFeatures)
            .FirstOrDefaultAsync(HttpContext.RequestAborted);

        return Ok(new
        {
            profile.fullName, profile.email, profile.role, profile.position, profile.birthDate,
            profile.photoRequired, profile.consentRequired, profile.locationName,
            // The person's own answer on face comparison (FaceConsent), and the text it has to be given to. The iPhone app
            // asks on «none»; a phone that does not carry this version of the text does not ask at all.
            faceConsent = FaceConsent.State(profile.FaceConsentAgreed, profile.FaceConsentTextVersion),
            faceConsentText = FaceConsent.CurrentText,
            profile.canFieldCheckIn,
            // The phone is told the ANSWER, never the two halves — one rule, resolved once, so a
            // screen can never disagree with the scan endpoint about who has a poster.
            qrlessCheckIn = CheckInMode.IsQrless(profile.branchQrless, profile.QrlessCheckInOverride),
            requireGeofence = CheckInMode.IsFenced(profile.branchFenced, profile.RequireGeofenceOverride),
            profile.locationId,
            shiftStart, shiftEnd,
            // «Elastik qrafik»: no hours (shiftStart/shiftEnd are null) and a session may run past midnight.
            isFlexible,
            unverifiedCheckIns = unverified,
            lastCheckInUnverified = lastWasUnverified,
            features = TenantFeatures.ParseEnabled(enabledCsv),
        });
    }

    // POST /api/attendance/me/reference-photo — the caller sets their OWN reference selfie (the
    // face-audit baseline). Used by the first-login flow for temp-PIN accounts, which never took an
    // activation selfie.
    //
    // Only while the account HAS no reference (full audit 06.12.2026, SEC-020). The reference is what
    // every check-in selfie is judged against, and one of the two factors of self-service PIN recovery;
    // a person who could replace their own whenever they liked could point it at the colleague who clocks
    // in for them, or at a picture of nothing, and the check would go on passing — or go grey — with no
    // trace. The «first login only» rule used to live in the client alone (SetPinPage shows the step only
    // when set-initial-pin says needsReferencePhoto); it is the server's rule now. A changed face goes
    // through an admin: «Referansı sıfırla» clears it, and the next good check-in selfie seeds it again
    // (PhotoUploadWorker).
    //
    // And held to the bar that seeding is held to (ReferencePhoto.JudgeAsync): with face matching on, exactly
    // one face, or it is not kept; when the service cannot say (an AWS error), nothing is kept either, so the
    // reference then seeds from a later check-in. With face matching switched off a real image is enough.
    //
    // «Only while there is none» is decided by the write itself (ReferencePhoto.StoreIfNoneAsync), not by the
    // read below: two of these at once, or one and the worker seeding from a check-in, cannot both set it.
    [HttpPost("me/reference-photo")]
    public async Task<IActionResult> SetMyReferencePhoto([FromBody] ReferencePhotoRequest request)
    {
        var employeeId = User.EmployeeId();

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, HttpContext.RequestAborted);
        if (employee is null)
            return Unauthorized(new { error = "InvalidToken" });

        // Early and cheap — no paid face detection for an account that already has one. Not the guarantee.
        if (!string.IsNullOrEmpty(employee.ReferencePhotoKey))
            return Conflict(new { error = "ReferenceAlreadySet" });

        var bytes = DecodeImage(request.PhotoBase64);
        if (bytes.Length is <= 0 or > 2 * 1024 * 1024 || !ReferencePhoto.LooksLikeImage(bytes))
            return BadRequest(new { error = "InvalidPhoto" });

        // A reference photo exists only to be compared with, so none is kept of somebody whose photos may not be. Answered
        // as done: the phone has nothing to put right, and the first selfie after an agreement seeds one.
        if (!FaceConsent.MayCompare(Request, employee))
            return Ok(new { ok = true });

        // Each look is a paid face detection, and until a reference is set this endpoint answers as often as it
        // is asked. The same hourly budget as me/photo-check, counted before the call so a failing call still
        // spends it. Over budget is a «not now», which the first-login screen treats like any other: it moves on.
        if (_faceMatch.Enabled)
        {
            var budgetKey = $"facecheck:{employeeId}";
            var used = _cache.TryGetValue(budgetKey, out int n) ? n : 0;
            if (used >= MaxFaceChecksPerHour)
                return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "TooManyAttempts" });
            _cache.Set(budgetKey, used + 1, FaceCheckWindow);
        }

        var ct = HttpContext.RequestAborted;
        switch (await ReferencePhoto.JudgeAsync(bytes, _faceMatch, ct))
        {
            case ReferencePhotoVerdict.NotAnImage:
                return BadRequest(new { error = "InvalidPhoto" });
            case ReferencePhotoVerdict.NoFace:
                return BadRequest(new { error = "NoFace" });
            case ReferencePhotoVerdict.MultipleFaces:
                return BadRequest(new { error = "MultipleFaces" });
            case ReferencePhotoVerdict.CannotSay:
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "FaceCheckUnavailable" });
        }

        if (!await ReferencePhoto.StoreIfNoneAsync(_db, _photoStorage, employee, bytes, DateTime.UtcNow, ct, _logger))
            return Conflict(new { error = "ReferenceAlreadySet" });
        return Ok(new { ok = true });
    }

    // ---- PROFİL ŞƏKLİ ------------------------------------------------------------------------------
    // A picture the employee chose, not a face-audit baseline. Kept strictly apart from
    // me/reference-photo above: this one is never compared to anything, never reaches the face-match
    // worker, and lives under its own avatars/ prefix. See Employee.AvatarPhotoKey for why it exists.

    // POST /api/attendance/me/avatar — set (or replace) my own profile picture.
    [HttpPost("me/avatar")]
    public async Task<IActionResult> SetMyAvatar([FromBody] ReferencePhotoRequest request)
    {
        var employeeId = User.EmployeeId();
        var ct = HttpContext.RequestAborted;

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null)
            return Unauthorized(new { error = "InvalidToken" });

        // The client resizes to a small square before sending, so anything approaching the cap is a
        // client that did not — refuse it rather than filling the bucket with camera originals.
        var bytes = DecodeImage(request.PhotoBase64);
        if (bytes.Length is <= 0 or > 1024 * 1024)
            return BadRequest(new { error = "InvalidPhoto" });

        employee.AvatarPhotoKey = await _photoStorage.UploadAvatarAsync(employee.Id, bytes, ct);
        employee.AvatarUpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, avatarUpdatedAtUtc = employee.AvatarUpdatedAtUtc });
    }

    // GET /api/attendance/me/avatar — my own profile picture, as a data URL.
    //
    // The BYTES, not a presigned URL, and for two reasons. A presigned URL expires, so it cannot be
    // kept — and the whole point of this call is that the client keeps the answer: a crew phone works
    // where there is no signal, and a list of thirty faces that only renders online is a list of
    // thirty question marks at the poster. Re-encoding a cross-origin image to store it is also not
    // open to us; a canvas tainted by an R2 response cannot be read back.
    //
    // Asked for only when the cached copy is older than avatarUpdatedAtUtc, which is to say once per
    // change. The account switcher asks once per account, at the moment the account is added, using
    // that account's own token — thirty faces cost thirty requests in total, not thirty per open.
    // The picture is already small: the client resizes to a 192px square before uploading.
    [HttpGet("me/avatar")]
    public async Task<IActionResult> MyAvatar()
    {
        var employeeId = User.EmployeeId();
        var ct = HttpContext.RequestAborted;

        var key = await _db.Employees
            .Where(e => e.Id == employeeId)
            .Select(e => e.AvatarPhotoKey)
            .FirstOrDefaultAsync(ct);

        if (string.IsNullOrWhiteSpace(key))
            return NotFound(new { error = "NoAvatar" });

        var bytes = await _photoStorage.GetBytesAsync(key, ct);
        return Ok(new { dataUrl = $"data:image/jpeg;base64,{Convert.ToBase64String(bytes)}" });
    }

    // DELETE /api/attendance/me/avatar — go back to initials.
    //
    // The row is cleared but the object is left in the bucket, where the NEXT upload overwrites it at
    // the same key and employee deletion removes it by name. Deleting it here would mean a failed
    // storage call could leave the employee with a broken picture they cannot clear; the wasted object
    // is at most one small JPEG per person.
    [HttpDelete("me/avatar")]
    public async Task<IActionResult> DeleteMyAvatar()
    {
        var employeeId = User.EmployeeId();
        var ct = HttpContext.RequestAborted;

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null)
            return Unauthorized(new { error = "InvalidToken" });

        employee.AvatarPhotoKey = null;
        employee.AvatarUpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true });
    }

    // POST /api/attendance/me/consent — the employee agrees to the data-processing notice. Idempotent:
    // the first acceptance stamps the time; later calls leave it untouched (the original consent stands).
    [HttpPost("me/consent")]
    public async Task<IActionResult> AcceptConsent()
    {
        var employeeId = User.EmployeeId();
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, HttpContext.RequestAborted);
        if (employee is null)
            return Unauthorized(new { error = "EmployeeNotFound" });

        employee.ConsentAcceptedAtUtc ??= DateTime.UtcNow;
        await _db.SaveChangesAsync(HttpContext.RequestAborted);
        return Ok(new { acceptedAtUtc = employee.ConsentAcceptedAtUtc });
    }

    // POST /api/attendance/me/face-consent — may my selfies be compared by the face service? The employee's own answer,
    // given once in the iPhone app and changeable at any time in either direction. What it means: FaceConsent. A support
    // session cannot give it for them (ImpersonationBoundary refuses every write here).
    [HttpPost("me/face-consent")]
    public async Task<IActionResult> AnswerFaceConsent([FromBody] FaceConsentRequest request)
    {
        if (request.Agree is not { } agree)
            return BadRequest(new { error = "AnswerRequired" });
        // Nobody can agree to a text they were not shown. A refusal is taken whatever was on the screen.
        if (agree && request.TextVersion != FaceConsent.CurrentText)
            return Conflict(new { error = "FaceConsentTextChanged" });

        var ct = HttpContext.RequestAborted;
        var employeeId = User.EmployeeId();
        // Everything below is judged on the row as it is under this lock. A reference is claimed by one UPDATE of the same
        // row (ReferencePhoto.StoreIfNoneAsync), which refuses once a refusal is there: it either lands before this and is
        // cleared here by name, or waits and finds the refusal. NO KEY: a scan being written for this person does not wait.
        await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        if (tx is not null)
            await _db.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Employees\" WHERE \"Id\" = {0} FOR NO KEY UPDATE", [employeeId], ct);
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == employeeId, ct);
        if (employee is null)
            return Unauthorized(new { error = "InvalidToken" });

        var before = FaceConsent.State(employee.FaceConsentAgreed, employee.FaceConsentTextVersion);
        var answer = agree ? FaceConsent.Agreed : FaceConsent.Refused;
        // The same answer again (a lost reply, a second tap) changes nothing: the first one's time and record stand.
        if (before == answer)
            return Ok(new { faceConsent = answer });

        employee.FaceConsentAgreed = agree;
        employee.FaceConsentAtUtc = DateTime.UtcNow;
        employee.FaceConsentTextVersion = request.TextVersion;
        StageAudit(employee.Id, AuditEventType.FaceConsentAnswered,
            $"{answer}; text={request.TextVersion}; app={(IosApp.Sent(Request) ? "ios" : "web")}",
            HttpContext.Connection.RemoteIpAddress?.ToString());
        var cleared = agree ? null : FaceConsent.ClearReference(_db, User, HttpContext.Connection.RemoteIpAddress?.ToString(), employee);
        await _db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);

        // The photo itself, after the commit; a storage that does not answer is asked again every night (PhotoCleanupJob).
        if (cleared is not null)
            await ReferencePhotoAudit.DeleteClearedAsync(_db, _photoStorage, [cleared], _logger, DateTime.UtcNow);
        return Ok(new { faceConsent = answer });
    }

    // POST /api/attendance/me/photo-check — "is there a face in this photo?", asked from the scan
    // screen BEFORE the check-in is submitted.
    //
    // This lives on the server because the browsers people actually use cannot answer it: Chrome's
    // FaceDetector is behind an experimental flag and Safari has nothing at all, so an on-device
    // check is silent on every real phone. Rekognition already runs here for the audit; this is the
    // same detection asked a few seconds earlier, when the employee can still retake the photo.
    //
    // Deliberately advisory: it records nothing, decides nothing, and answers -1 whenever it cannot
    // tell. The check-in that follows is submitted either way.
    [HttpPost("me/photo-check")]
    public async Task<IActionResult> PhotoCheck([FromBody] ReferencePhotoRequest request)
    {
        // Counting faces is the face service too: not without the person's word (FaceConsent).
        var me = User.EmployeeId();
        var consent = await _db.Employees.AsNoTracking()
            .Where(e => e.Id == me)
            .Select(e => new { e.FaceConsentAgreed, e.FaceConsentTextVersion })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);
        if (!FaceConsent.MayCompare(Request, consent?.FaceConsentAgreed, consent?.FaceConsentTextVersion))
            return Ok(new { faces = -1 });

        // Out of budget answers the SAME -1 this endpoint already returns whenever it cannot tell, so
        // the cap can never become a new failure mode: the employee just loses the retake hint, and
        // the check-in that follows was never gated on this.
        var budgetKey = $"facecheck:{User.EmployeeId()}";
        var used = _cache.TryGetValue(budgetKey, out int n) ? n : 0;
        if (used >= MaxFaceChecksPerHour)
            return Ok(new { faces = -1 });

        var bytes = DecodeImage(request.PhotoBase64);
        if (bytes.Length is <= 0 or > 2 * 1024 * 1024)
            return Ok(new { faces = -1 });

        // Counted immediately before the paid call, so a call that then fails still spends budget —
        // otherwise forcing failures would be a free loop.
        _cache.Set(budgetKey, used + 1, FaceCheckWindow);
        var faces = await _faceMatch.DetectFaceCountAsync(bytes, HttpContext.RequestAborted);
        return Ok(new { faces });
    }

    // GET /api/attendance/me/device?fingerprint=… — is the browser asking bound to the caller's own
    // account? Answers the one question an employee cannot otherwise find out except by walking to
    // the poster and failing: "will this phone/app actually work tomorrow morning?"
    [HttpGet("me/device")]
    public async Task<IActionResult> MyDevice([FromQuery] string? fingerprint)
    {
        var employeeId = User.EmployeeId();

        var bindings = await _db.DeviceBindings
            .Where(d => d.EmployeeId == employeeId)
            .ToListAsync(HttpContext.RequestAborted);

        var mine = bindings.FirstOrDefault(d =>
            string.Equals(d.DeviceFingerprint, fingerprint, StringComparison.Ordinal));

        // The employee's assigned location, so the scan page can pre-check the geofence (show "you're
        // at the workplace / X m away" BEFORE scanning). The scan itself still checks against the QR's
        // own location server-side — this is a pre-check against where the employee is expected to be.
        var location = await _db.Employees
            .Where(e => e.Id == employeeId)
            .Join(_db.Locations, e => e.LocationId, l => l.Id,
                (e, l) => new { l.Name, l.Latitude, l.Longitude, l.RadiusMeters })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);

        // EVERY active branch of the company, not only the assigned one. The scan itself has always
        // accepted any branch of the same company (the QR names the branch; the geofence is checked
        // against THAT), but the pre-check compared the phone against the assigned branch alone — so
        // somebody sent to help at another site opened the app and read «İş yerində deyilsiniz».
        // There was a "scan anyway" link under it, and nobody pressed it: the sentence had already
        // told them scanning was not allowed. Given the whole list, the phone can say which branch
        // they are standing at instead. Nothing new is exposed — the field-visit picker already hands
        // employees this same list. The tenant filter scopes it; it is never cross-company.
        var locations = await _db.Locations
            .Where(l => l.IsActive)
            .Select(l => new { id = l.Id, name = l.Name, latitude = l.Latitude, longitude = l.Longitude, radiusMeters = l.RadiusMeters })
            .ToListAsync(HttpContext.RequestAborted);

        return Ok(new
        {
            bound = mine is { IsActive: true },
            // Revoked by an admin: no scan will adopt it back, so the employee must ask rather than
            // stand at the poster wondering. Distinct from simply never having been bound.
            revoked = mine?.RevokedAtUtc != null,
            deviceLabel = mine?.DeviceLabel,
            boundAtUtc = mine is { IsActive: true } ? mine.BoundAtUtc : (DateTime?)null,
            activeDeviceCount = bindings.Count(d => d.IsActive),
            // Nothing to adopt an unknown device with while this is off — the app says so plainly.
            autoBindEnabled = _deviceOptions.AutoBind,
            location = location is null
                ? null
                : new
                {
                    name = location.Name,
                    latitude = location.Latitude,
                    longitude = location.Longitude,
                    radiusMeters = location.RadiusMeters
                },
            locations
        });
    }

    // GET /api/attendance/employee/{id} — another employee's records, subject to a resource-level
    // check in the service ([Authorize] alone cannot enforce "only your own / your team's").
    [HttpGet("employee/{employeeId:guid}")]
    public async Task<IActionResult> ForEmployee(Guid employeeId)
    {
        var requesterId = User.EmployeeId();

        var role = User.Role();

        var (access, records) = await _attendanceQuery.GetForEmployeeAsync(
            employeeId, requesterId, role, HttpContext.RequestAborted);

        if (access == AttendanceAccess.Forbidden)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        return Ok(records);
    }

    // GET /api/attendance/{recordId}/photo-url — short-lived presigned URLs for the check-in selfie
    // and the employee's reference selfie, to be eyeballed side by side. Photos never pass through the
    // DB or this API; the browser loads them straight from object storage.
    //
    // A MANAGER MAY LOOK AGAIN, within their own branches (owner's call, 2026-09-04). It was opened
    // to managers, closed to Admin-only on 2026-08-31, and is now open again — the reasoning on each
    // side is worth keeping, because it is a judgement and not a fact.
    //
    // Against: a check-in selfie is a photograph of somebody's face taken at work — biometric data,
    // of which the company is the named controller in its own privacy notice. Who may look at it is
    // arguably a question about the PERSON looking, not about which site they run.
    //
    // For, and what decided it: the manager is who NOTICES. They stand at the site, they know which
    // of their people is on which shift, and an admin two offices away opening photographs for a
    // company of 514 is not a control anyone actually performs. Routing every suspect photograph
    // through one person did not make the data safer; it made the check not happen.
    //
    // The boundary is now the scope, and it is a real one: LocationScopeRules below means a manager
    // reaches the faces of the people they manage and nobody else's. Acting on what they see is
    // still not theirs — voiding a day and sending a warning stay Admin-only.
    //
    // Enforced here rather than by hiding the button: the URL is guessable from a record id, and a
    // hidden control is not a boundary.
    [HttpGet("{recordId:guid}/photo-url")]
    public async Task<IActionResult> PhotoUrl(Guid recordId)
    {
        var requesterId = User.EmployeeId();
        var role = User.Role();

        var ct = HttpContext.RequestAborted;

        // No role gate: the scope check below IS the gate. An employee reaching another employee's
        // record fails it, a manager reaching outside their branches fails it, and an admin passes.
        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });

        // A selfie is its own right in the model («attendance.photos.view»): a timekeeper or an observer sees
        // their people's days, not their faces. Read in Enforced only — today the scope alone decides.
        if (!await LocationScopeRules.CanAccessEmployeeAsync(_db, requesterId, role, record.EmployeeId, ct,
                AccessPermissions.AttendancePhotosView))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var referenceKey = await _db.Employees
            .Where(e => e.Id == record.EmployeeId)
            .Select(e => e.ReferencePhotoKey)
            .FirstOrDefaultAsync(ct);

        var checkInUrl = record.CheckInPhotoKey is null
            ? null
            : await _photoStorage.GetPresignedUrlAsync(record.CheckInPhotoKey, ct);
        var referenceUrl = referenceKey is null
            ? null
            : await _photoStorage.GetPresignedUrlAsync(referenceKey, ct);

        return Ok(new
        {
            hasPhoto = checkInUrl is not null,
            checkInPhotoUrl = checkInUrl,
            checkInPhotoTakenAtUtc = record.CheckInPhotoTakenAtUtc,
            referencePhotoUrl = referenceUrl,
            faceMatchScore = record.FaceMatchScore,
            faceMatchStatus = record.FaceMatchStatus.ToString()
        });
    }

    // GET /api/attendance/{recordId}/checkout-photo-url — the exit selfie («çıxış selfisi») beside the reference.
    //
    // The same gate as the arrival's photo above — the caller's scope over that person WITH the photo right
    // («attendance.photos.view»), inside their own company — and now the same policy as the arrival's: every
    // check-out's selfie may be opened, whatever its verdict (owner's decision, 08.12.2026; until then only a flagged
    // one, while the arrival's has opened on every row since 31.08). Refused while the company has the module off: the
    // verdicts stay on the days as history, the photographs are not opened. A check-out whose selfie never reached
    // storage — none was taken, or it still waits in the queue — says so; past the retention period the object is gone
    // (PhotoCleanupJob), and the answer says that instead of handing out a link to nothing.
    [HttpGet("{recordId:guid}/checkout-photo-url")]
    public async Task<IActionResult> CheckOutPhotoUrl(
        Guid recordId, [FromServices] Microsoft.Extensions.Options.IOptions<MinioOptions>? storageOptions = null)
    {
        var requesterId = User.EmployeeId();
        var role = User.Role();
        var ct = HttpContext.RequestAborted;

        var record = await _db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record is null)
            return NotFound(new { error = "RecordNotFound" });
        if (!await LocationScopeRules.CanAccessEmployeeAsync(_db, requesterId, role, record.EmployeeId, ct,
                AccessPermissions.AttendancePhotosView))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });
        var retentionDays = storageOptions?.Value.RetentionDays ?? 90;

        var enabled = await _db.Tenants.AsNoTracking()
            .Where(t => t.Id == _db.CurrentTenantId)
            .Select(t => t.EnabledFeatures)
            .FirstOrDefaultAsync(ct);
        if (!TenantFeatures.IsEnabled(null, enabled, TenantFeatures.ExitFaceCheck))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "FeatureDisabled", feature = TenantFeatures.ExitFaceCheck });
        if (record.CheckOutPhotoKey is null)
            return NotFound(new { error = "NoExitPhoto" });
        if (record.CheckOutPhotoTakenAtUtc < _clock.GetUtcNow().UtcDateTime.AddDays(-retentionDays))
            return StatusCode(StatusCodes.Status410Gone, new { error = "PhotoExpired" });

        var referenceKey = await _db.Employees
            .Where(e => e.Id == record.EmployeeId)
            .Select(e => e.ReferencePhotoKey)
            .FirstOrDefaultAsync(ct);
        var checkOutUrl = await _photoStorage.GetPresignedUrlAsync(record.CheckOutPhotoKey, ct);
        var referenceUrl = referenceKey is null ? null : await _photoStorage.GetPresignedUrlAsync(referenceKey, ct);

        return Ok(new
        {
            hasPhoto = true,
            checkOutPhotoUrl = checkOutUrl,
            checkOutPhotoTakenAtUtc = record.CheckOutPhotoTakenAtUtc,
            referencePhotoUrl = referenceUrl,
            faceMatchScore = record.CheckOutFaceMatchScore,
            faceMatchStatus = record.CheckOutFaceMatchStatus.ToString(),
        });
    }

    // POST /api/attendance/scan-failure — the scan never happened: the browser would not give the
    // client a position, so there is no QR token, no coordinates and nothing to validate. Recorded
    // so the employee surfaces in the admin "Problemlər" screen rather than failing silently all
    // morning while nobody knows. Advisory only — it can never create or alter an attendance record.
    [HttpPost("scan-failure")]
    public async Task<IActionResult> ScanFailure([FromBody] ScanFailureRequest request)
    {
        var employeeId = User.EmployeeId();

        if (string.IsNullOrEmpty(request.Reason) || !ClientFailureReasons.Contains(request.Reason, StringComparer.Ordinal))
            return BadRequest(new { error = "UnknownReason" });

        // Detail rides along as "Code|detail"; the reports layer splits it back off so the per-reason
        // tally still groups on the bare code. Built HERE, never accepted pre-joined, because the
        // allow-list above matches the whole Reason string.
        //   • a coarse position → the metres
        //   • an offline scan reported later → the DAY it was taken, which is the only thing that
        //     makes the row actionable (the admin has to enter that day by hand)
        var scanDay = request.ScanAtUtc is DateTime taken
            ? DateOnly.FromDateTime(DateTime.SpecifyKind(taken, DateTimeKind.Utc)).ToString("yyyy-MM-dd")
            : null;
        var detail = scanDay ?? (request.AccuracyMeters is > 0
            ? Math.Round(request.AccuracyMeters.Value).ToString()
            : null);

        // Platform + browser permission state ride along too, '·'-joined inside the same detail slot.
        // Only allow-listed values — this is a client-supplied string headed for an admin screen.
        var platform = request.Platform is "ios" or "android" or "other" ? request.Platform : null;
        var permState = request.PermissionState is "granted" or "denied" or "prompt" or "unknown"
            ? request.PermissionState : null;
        var tags = string.Join('·', new[] { detail, platform, permState }.Where(t => t is not null));
        var reason = tags.Length == 0 ? request.Reason : $"{request.Reason}|{tags}";

        // Collapse a retrying phone into one incident — but on the FULL reason, so two different lost
        // DAYS stay two rows. A drain loop emits its reports in the same second, so deduping on the
        // bare code alone turned four lost days into one line and hid three of them.
        var since = DateTime.UtcNow - FailureDedupeWindow;
        var alreadyLogged = await _db.AuditLogs.AnyAsync(a =>
            a.EmployeeId == employeeId
            && a.EventType == AuditEventType.ScanBlockedOnDevice
            && a.CreatedAtUtc >= since
            && a.Reason != null
            && a.Reason == reason, HttpContext.RequestAborted);

        if (!alreadyLogged)
        {
            await WriteAuditAsync(employeeId, AuditEventType.ScanBlockedOnDevice, reason,
                HttpContext.Connection.RemoteIpAddress?.ToString());

            // A permission the manager at the site can switch on: they hear about it if the person is
            // still stuck once the grace period is over.
            if (StaffAlertKinds.IsAlertable(request.Reason))
                _alerts?.Enqueue(new StaffAlert(_db.CurrentTenantId, employeeId, request.Reason, _clock.GetUtcNow().UtcDateTime));
        }

        return Accepted();
    }

    /// <summary>
    /// How sure the phone was of its position, and whether the Android app caught a mock-location app — for the
    /// record this scan writes, at check-in or check-out (audit 03.12.2026, P1-3 and P1-6). A field rather than one
    /// more parameter through every CheckInAsync/CheckOutAsync caller: a controller lives for one request, and these
    /// describe that request. Measurements, never reasons to refuse: an accuracy that is not a sane number is dropped.
    /// </summary>
    private (int? Accuracy, bool? Mock) _place;

    /// <summary>
    /// What this scan brought for the exit face check («çıxış selfisi»): its selfie, and the phone's word for why there is
    /// none. Read only by a check-out (ExitPhotoAsync) — a field for the reason <see cref="_place"/> is one.
    /// </summary>
    private (string? Photo, string? Reason) _exitAsk;

    /// <summary>
    /// This scan's transaction, and the lock on the person scanning (Faza 1, 04.12.2026 — see <see cref="ScanUnitOfWork"/>).
    /// Open from the moment the scan knows who is scanning until the record is saved, or until the answer when no record
    /// is saved. A field for the same reason <see cref="_place"/> is one: it describes this one request.
    /// </summary>
    private ScanUnitOfWork? _scanWork;

    /// <summary>The scan's idempotency key and a digest of what it asked for (Faza 1, audit P2-d; see ProcessedScan).</summary>
    private (Guid? Id, string Hash) _ledger;

    /// <summary>
    /// SEC-003: this request's offline scan — when the server received it, and what is doubtful about the time the phone
    /// gave it (OfflineScanRules). Null for an online scan. A field for the reason <see cref="_place"/> is one: it
    /// describes this one request, and CheckInAsync / CheckOutAsync — reached from a dozen branches — write it onto
    /// whichever side of whichever record the scan turns out to be.
    /// </summary>
    private OfflineAssessment? _offline;

    private sealed record OfflineAssessment(DateTime ReceivedAtUtc, OfflineScanFlags Flags);

    /// <summary>
    /// This request's scan as it came, for <see cref="KeepScanAsync"/> — set once the scan knows who is scanning, where and
    /// when. A field for the reason <see cref="_place"/> is one: it describes this one request, and the dozen branches that
    /// may keep it would otherwise each carry the request, the person, the branch and the poster mode as parameters.
    /// </summary>
    private (ScanRequest Request, Employee Employee, Location Location, bool Qrless, DateTime ServerNow)? _scan;

    /// <summary>
    /// Set when this request's scan was kept and the selfie it carried was NOT stored with it — why (KeptScanBudget
    /// .PhotoLimit / PhotoTooLarge / PhotoUnreadable). The answer then says so (<see cref="WithPhotoNotKept"/>). Set only once
    /// the kept row is saved.
    /// </summary>
    private string? _keptPhotoNotKept;

    /// <summary>The scan's answer with «photoKept: false» and why beside what it already says — every phone reads the
    /// answer's own fields as before and ignores these two.</summary>
    private static IActionResult WithPhotoNotKept(IActionResult answer, string why)
    {
        if (answer is not ObjectResult { Value: { } value } result)
            return answer;
        var body = value.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(value));
        body["photoKept"] = false;
        body["photoNotKept"] = why;
        return new ObjectResult(body) { StatusCode = result.StatusCode };
    }

    /// <summary>What the ledger records a kept scan as — its replay is answered «recorded», with this (≤ 16 characters).</summary>
    internal const string KeptForReview = "KeptForReview";

    // The photo is 2 MB at most once decoded (DecodeImage's check) — under 2.8 MB as base64 in JSON. Anything bigger is
    // refused before it is read into memory, not after (audit 03.12.2026, P2-6). A real selfie is 40–100 KB.
    [HttpPost("scan")]
    [RequestSizeLimit(4 * 1024 * 1024)]
    public async Task<IActionResult> Scan([FromBody] ScanRequest request)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        _place = (
            request.Accuracy is double accuracy && double.IsFinite(accuracy) && accuracy is >= 0 and < 100_000
                ? (int)Math.Round(accuracy) : null,
            request.MockLocation);
        _exitAsk = (request.PhotoBase64, request.PhotoMissingReason);

        // Identity comes from the authenticated JWT ("sub" claim), never from the body.
        var employeeId = User.EmployeeId();

        // From here on, one scan of this person at a time, and what it decides written in one transaction (Faza 1,
        // 04.12.2026 — ScanUnitOfWork). A scan that throws writes nothing: the phone's «Serverdə xəta» is then the truth.
        _ledger = (request.ClientScanId, LedgerHash(request));
        try
        {
            _scanWork = await ScanUnitOfWork.BeginAsync(_db, employeeId, HttpContext.RequestAborted);
        }
        catch (ScanBusyException)
        {
            // Another scan of this person is still being written. 503 is what the phone keeps and sends again — with the
            // same id, so if the other one was this very scan, the retry is answered by the ledger.
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "ScanBusy" });
        }
        catch (Exception ex) when (DbWaits.IsPoolExhausted(ex))
        {
            // No free database connection for the transaction (a crowded 08:00): nothing has been written yet (Faza 1.1).
            _logger.LogWarning(ex, "Scan: no free database connection; answered ScanBusy");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "ScanBusy" });
        }
        try
        {
            var answer = await ScanAsync(request, employeeId, ip);
            await _scanWork.CommitAsync();
            // A kept scan whose selfie was not stored is never answered as if it had been (YENİ-1).
            return _keptPhotoNotKept is { } why ? WithPhotoNotKept(answer, why) : answer;
        }
        catch (KeptScanLimitException limit)
        {
            // YENİ-1: this person already has KeptScanBudget.MaxPerWindow kept scans within KeptScanBudget.Window. Nothing
            // of this scan is written — the transaction is rolled back below — and the answer is one the phone keeps the
            // scan on and sends again, with its own time, position and selfie, so a real scan is never lost to the bound,
            // nor told it was recorded. Which status: a LIVE scan gets 503, which every app (and the 4960d50 bundle) puts
            // in its queue as if the network had dropped. A scan sent FROM the queue gets 507 instead — a 503 there stops
            // the drain for every profile on the phone, a crew phone's other workers included, while any other 5xx holds
            // only this person's own taps (in order) and retries them; the oldest kept scan leaves the window before the
            // phone's hour of patience is up, and the scan gets in. Retry-After says when.
            var seconds = (int)Math.Clamp(Math.Ceiling(limit.RetryAfter.TotalSeconds), 1, KeptScanBudget.Window.TotalSeconds);
            Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var status = request.Offline ? StatusCodes.Status507InsufficientStorage : StatusCodes.Status503ServiceUnavailable;
            _logger.LogWarning("Scan of {EmployeeId}: {Max} kept scans within {Minutes} min; nothing kept, answered {Status}",
                employeeId, KeptScanBudget.MaxPerWindow, KeptScanBudget.Window.TotalMinutes, status);
            return StatusCode(status, new { error = "KeptScanLimit", retryAfterSeconds = seconds });
        }
        catch (Exception ex) when (DbWaits.IsLockTimeout(ex))
        {
            // Faza 1.1, review N2: only the person's advisory lock used to become «busy». A row lock the scan gave up on
            // past the 8 s lock_timeout was a 500, which the phone does not keep. Nothing is committed (the transaction is
            // rolled back below), the phone keeps the tap and sends it again with the same id. A command timeout or any
            // other failure stays a 500: a 503 holds the phone's whole queue back, so it is kept for the waits that pass.
            _logger.LogWarning(ex, "Scan: gave up waiting for a row lock; answered ScanBusy");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "ScanBusy" });
        }
        finally
        {
            await _scanWork.DisposeAsync();
            _scanWork = null;
        }
    }

    private async Task<IActionResult> ScanAsync(ScanRequest request, Guid employeeId, string? ip)
    {
        // A scan this server has already recorded is answered with what it did, before anything else is looked at —
        // its kiosk code may have expired since, the person may have moved branch, and none of that changes a scan that
        // was recorded (Faza 1, audit P2-d). Under the lock above, so two sends of one scan cannot both be new.
        if (await LedgerAnswerAsync(employeeId, ip) is { } recorded)
            return recorded;

        // 1. WHERE this scan is for. Normally the QR says: it is signed, it names the branch, and it
        //    carries the version an admin bumps to revoke a poster. A branch with no poster
        //    (Location.QrlessCheckIn) has nothing to scan, so the employee's OWN branch stands in.
        //    Only their own — with no poster there is no walk to a fixed point, and letting the phone
        //    name a branch would make the geofence whichever one the person happened to be nearest.
        //    And only where the branch says so: an empty token anywhere else is still malformed,
        //    exactly as before, so a poster can never be bypassed by sending nothing.
        Guid scanLocationId;
        int? tokenVersion = null;
        var qrless = string.IsNullOrWhiteSpace(request.QrToken);
        if (qrless)
        {
            var own = await _db.Employees
                .Where(e => e.Id == employeeId && e.IsActive)
                .Join(_db.Locations, e => e.LocationId, l => l.Id,
                    (e, l) => new { l.Id, l.QrlessCheckIn, e.QrlessCheckInOverride })
                .FirstOrDefaultAsync();
            // The branch answers for everybody posted to it; this person may carry an exception.
            if (own is null || !CheckInMode.IsQrless(own.QrlessCheckIn, own.QrlessCheckInOverride))
            {
                await WriteAuditAsync(employeeId, AuditEventType.CheckInRejected, "TokenMalformed", ip);
                return BadRequest(new { error = "TokenMalformed" });
            }
            scanLocationId = own.Id;
        }
        else
        {
            var validation = _qrTokenService.Validate(request.QrToken!);
            if (!validation.IsValid)
            {
                await WriteAuditAsync(employeeId, AuditEventType.CheckInRejected, validation.FailureReason, ip);
                return BadRequest(new { error = validation.FailureReason });
            }
            scanLocationId = validation.LocationId!.Value;
            tokenVersion = validation.Version;
        }

        // No per-token replay/nonce check: the QR is a STATIC printed poster meant to be scanned by
        // many employees, repeatedly, all day. A single-use nonce would let only one person check in
        // per ~TTL window and reject everyone else with "TokenReused". Anti-fraud is instead enforced
        // by geofence + device binding + photo audit + QrVersion (admin revoke) + token expiry.

        // 3. Employee must exist and be active.
        var employee = await _db.Employees
            .Include(e => e.DeviceBindings)
            .FirstOrDefaultAsync(e => e.Id == employeeId && e.IsActive);
        if (employee is null)
        {
            await WriteAuditAsync(null, AuditEventType.CheckInRejected, "EmployeeNotFoundOrInactive", ip);
            return Unauthorized(new { error = "EmployeeNotFoundOrInactive" });
        }

        // (Idempotency — a replay of a scan already recorded — is answered first thing in ScanAsync.)

        // 4. Geofence — must be within the location's radius (token carries the LocationId).
        //    Checked BEFORE the device on purpose: an unrecognised device may only be adopted once we
        //    know the employee is standing at the location, so nobody can bind a phone from home.
        var location = await _db.Locations.FirstOrDefaultAsync(l => l.Id == scanLocationId);
        if (location is null)
        {
            await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "LocationNotFound", ip);
            return BadRequest(new { error = "LocationNotFound" });
        }
        if (!location.IsActive)
        {
            await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "LocationInactive", ip);
            return BadRequest(new { error = "LocationInactive" });
        }
        // A version mismatch means this QR was revoked (admin "invalidated" it after this token was
        // issued — e.g. a printed poster after regeneration) — treat it the same as an expired code.
        // (A QR-less scan carries no version — there is no poster to have revoked.)
        if (tokenVersion is int version && version != location.QrVersion)
        {
            await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "TokenExpired", ip);
            return BadRequest(new { error = "TokenExpired" });
        }

        var distanceMeters = GeoCalculator.DistanceMeters(
            request.Latitude, request.Longitude, location.Latitude, location.Longitude);
        var fenced = CheckInMode.IsFenced(location.RequireGeofence, employee.RequireGeofenceOverride);
        if (distanceMeters > location.RadiusMeters && !fenced)
        {
            // The wall is down at this branch: record where they were and carry on. Written as its own
            // audit event rather than swallowed, because the whole point of switching the fence off is
            // to COLLECT these points and size the circle from them — an allowance nobody can see is
            // just a hole. Same "lat,lng,dist" shape as the rejection below, so one map reads both.
            var seen = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"OutsideFenceAllowed|{request.Latitude:F5},{request.Longitude:F5},{Math.Round(distanceMeters)}");
            await WriteAuditAsync(employee.Id, AuditEventType.CheckInOutsideFence, seen, ip);
        }
        else if (distanceMeters > location.RadiusMeters)
        {
            // Record WHERE the scan came from, not just that it was outside. A repeated OutsideRadius
            // at one site is almost always the geofence, not the employee — the poster is beyond the
            // radius, or the centre is on the wrong spot — and that is only diagnosable if the rejected
            // points can be drawn on a map. Stashed in the reason as "OutsideRadius|lat,lng,dist"
            // (invariant '.' decimals; the Problems screen already splits detail off the first '|').
            var geo = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"OutsideRadius|{request.Latitude:F5},{request.Longitude:F5},{Math.Round(distanceMeters)}");
            await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, geo, ip);
            return StatusCode(StatusCodes.Status403Forbidden,
                new { error = "OutsideRadius", distanceMeters = Math.Round(distanceMeters) });
        }

        // 5. Device. The fingerprint identifies a BROWSER STORAGE CONTEXT, not a phone — Safari and
        //    the installed PWA are separate contexts on the same handset and the web offers no way to
        //    link them. So the employee holds several bindings, and an unknown one arriving from
        //    inside the geofence is adopted rather than rejected (while AutoBind is on).
        var deviceRejection = await ResolveDeviceAsync(employee, request.DeviceFingerprint, ip);
        if (deviceRejection is not null)
            return deviceRejection;

        // 6. Resolve today's record (the COMPANY's day) and decide check-in vs check-out.
        // An offline scan carries the phone's clock; trust it only within a sane window, otherwise fall
        // back to server time so a rolled-back clock can't fake an on-time arrival. Online scans (the
        // overwhelming majority) always use server time — Offline is false, so this is a no-op for them.
        var serverNow = _clock.GetUtcNow().UtcDateTime;
        var nowUtc = serverNow;
        // From here on the scan may be one the path cannot decide, and then it is kept as it came (KeepScanAsync).
        _scan = (request, employee, location, qrless, serverNow);
        if (request.Offline && request.ClientTimestampUtc is DateTime clientTs)
        {
            var clientUtc = DateTime.SpecifyKind(clientTs, DateTimeKind.Utc);
            // Outside the window this used to fall back to SERVER time in silence — which does not
            // record the scan late, it records it on the WRONG DAY, and if the employee has already
            // checked in today it is then read as their check-out and closes a live shift. Refuse it
            // instead: the phone drops it down its definitive-4xx path, which reports the lost day to
            // the Problems screen and warns the employee. The client keeps its own age pre-filter, but
            // only ONE side decides — the client cannot know this server's clock, and a phone running
            // slow would otherwise sit in a band where it believes an item is fresh and we disagree.
            if (clientUtc < serverNow.AddHours(-OfflineTrustWindowHours))
            {
                await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected,
                    $"OfflineTooOld|{clientUtc:yyyy-MM-dd}", ip);
                return BadRequest(new { error = "OfflineTooOld" });
            }
            // A time that has not happened yet is a phone whose clock runs ahead — the scan itself was real. It used to be
            // refused with the too-old answer above and was never written. Still never written by itself: it is kept for a
            // person, at the best estimate of when it was taken (independent audit 09.12.2026, AUD-13).
            if (clientUtc > serverNow.AddMinutes(10))
                return await KeepClockAheadAsync(request, employee.Id, clientUtc, serverNow, ip);
            nowUtc = clientUtc;
        }
        // SEC-003. Inside the window an offline scan is still written at the phone's time — somebody who really had no
        // internet must not lose the day — but that time is the person's to change, so it is weighed here and the record
        // is MARKED when it is in doubt (never refused). Assessed once, for whichever record the scan goes on to write.
        _offline = request.Offline ? await AssessOfflineAsync(employee.Id, request, nowUtc, serverNow) : null;
        // Which day this scan belongs to, by the clock on the wall in Baku.
        //
        // It used to be the UTC day, and Baku is four hours ahead of it: between midnight and 04:00
        // the scan was still filing under YESTERDAY. On the night of 01→02.10.2026 six people worked
        // a presidential event at Heydər Əliyev Mərkəzi, checked out at 23:53, and tried to start the
        // new day a few minutes later. Their yesterday was closed, so the poster answered «Giriş və
        // çıxış artıq qeydə alınıb» — forty-one times, until the hour reached 04:00 and the UTC
        // calendar finally agreed it was tomorrow. Six hours each of real work exists only in the
        // audit log.
        //
        // Everything else in the system had always used the company day: the nightly summary, the
        // tabel, the reports, the reminders, the field visits, and this controller's own /me/today.
        // The scan was the single place that did not, so what this changes is an inconsistency, not a
        // convention. The only scans that move are those between 00:00 and 04:00 Baku — in the whole
        // history there have been three of them, and this is why.
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone);
        var today = DateOnly.FromDateTime(nowLocal);

        // Resolved once here and carried through both branches, so a single scan cannot judge its
        // check-in against one set of hours and its check-out against another.
        var shift = await ResolveShiftAsync(employee, location, today);

        // «Elastik qrafik» has no timetable for the branches below to read: its scan is decided by the session the
        // person has open, and nothing else. Branching here, before any of the fixed-shift logic, is what keeps that
        // logic byte-for-byte what it was for every fixed shift. See FlexibleScanRules.
        if (shift.IsFlexible)
            return await FlexibleScanAsync(employee, location, shift, today, nowUtc, ip, request, serverNow, qrless);

        // A day is a LIST of stretches now, not a row. For everybody but a split-shift crew the list
        // has one entry and every branch below behaves exactly as it did — the open one if there is
        // one, otherwise the last closed one, which for a single-entry day is the same row as before.
        var blocks = await _db.AttendanceRecords
            .Where(r => r.EmployeeId == employee.Id && r.AttendanceDate == today)
            .OrderBy(r => r.CheckInAtUtc)
            .ToListAsync();
        var record = blocks.FirstOrDefault(r => r.CheckOutAtUtc is null) ?? blocks.LastOrDefault();

        // Both branches below need to know where in the day this scan falls: a night shift's single
        // working day spans two dates, so "morning" and "evening" decide what a scan can possibly mean.
        // nowLocal is resolved with `today` above — they answer the same question.
        var yesterday = today.AddDays(-1);

        if (record is null)
        {
            // Night shift: a MORNING scan is the check-OUT of a shift that began the previous evening
            // and crossed midnight. There is no record for "today" yet, so without this the scan would
            // wrongly open a fresh check-in and leave last night's shift forever un-closed. Strictly
            // additive — the branch only runs for an overnight shift (end earlier than start) scanned
            // before noon, so ordinary day shifts are completely unaffected.
            //
            // The shift asked about is YESTERDAY's, not today's. They are the same for everybody on a
            // standing rota — and different for exactly the person this branch has to serve: somebody
            // covering a night that was not their own shift. One worker is on a 13:00–23:00 day
            // shift; the night he covered was judged against it, so this branch never ran, his
            // Saturday stayed open at zero hours and his 06:51 exit opened a fresh check-in on his
            // rest day. Resolving the night's own shift is what makes the branch see an overnight.
            //
            // Ordered so the cheap test comes first: an afternoon scan never pays for the extra read.
            var nightShift = nowLocal.Hour < 12 ? await ResolveShiftAsync(employee, location, yesterday) : shift;
            // CrossesIntoNextMorningOn, not IsOvernightOn: a split day's ordinary hours end at eleven
            // in the morning and cross nothing, while its second window runs 22:00–07:00. The narrow
            // test read the first window, decided this was no night shift, and walked past nine hours
            // of work that then stayed open for ever.
            if (nowLocal.Hour < 12 && nightShift.CrossesIntoNextMorningOn(yesterday))
            {
                var openNight = await _db.AttendanceRecords.FirstOrDefaultAsync(r =>
                    r.EmployeeId == employee.Id && r.AttendanceDate == yesterday
                    && r.CheckInAtUtc != null && r.CheckOutAtUtc == null);
                // 08.12.2026 (the owner's item 3): a scan never closes a stretch into more than a hand-typed one may be
                // (ManualTimeRules.MaxSpan) — CheckOutAsync keeps its time beside it for a person instead. And when TODAY has
                // a morning shift, such a scan is today's ARRIVAL (docs/dat-001-skan-28-saat-plani.md §5.3): a real arrival
                // is never spent on a stretch nobody may close by scan; last night stays on «Çıxışı unudulan günlər».
                var tooLongToClose = openNight?.CheckInAtUtc is DateTime nightBegan && nowUtc - nightBegan > ManualTimeRules.MaxSpan;
                var morningShiftToday = shift.IsWorkingDay(today) && shift.HoursOn(today).Start.Hour < NightScanRules.MorningBefore;
                if (openNight is not null && !(tooLongToClose && morningShiftToday))
                {
                    // Taken before the night it would close had even begun — see OutOfOrderAsync.
                    if (request.Offline && openNight.CheckInAtUtc is DateTime nightOpened && nowUtc < nightOpened)
                        return await OutOfOrderAsync(openNight, nowUtc, nightOpened, ip);
                    if (openNight.CheckInAtUtc is DateTime nightIn
                        && nowUtc - nightIn < TimeSpan.FromMinutes(MinCheckoutMinutes))
                        return await KeepTooSoonAsync(openNight, nowUtc, ip);
                    // The same «are you leaving?» the day path asks (EarlyCheckOutRules). A night can now be
                    // opened AFTER midnight — an arrival filed under last night — and a «did it work?» tap
                    // twenty minutes later used to land here and close the whole night in silence; the real
                    // exit at 08:00 was then refused as a repeat. Nothing is written; the check-in stands.
                    // From the phone's queue nobody can be asked: the scan is kept for a person (KeepUnconfirmedExitAsync).
                    if (EarlyCheckOutRules.NeedsConfirmation(openNight.CheckInAtUtc, nowUtc, request.ConfirmEarlyCheckOut))
                    {
                        if (request.Offline)
                            return await KeepUnconfirmedExitAsync(openNight, nowUtc, ip, flexible: false);
                        await WriteAuditAsync(employee.Id, AuditEventType.CheckOutRejected, "EarlyCheckOutUnconfirmed", ip);
                        return Conflict(new
                        {
                            error = "ConfirmEarlyCheckOut",
                            checkInAtUtc = openNight.CheckInAtUtc,
                            minutes = EarlyCheckOutRules.ConfirmWithinMinutes,
                        });
                    }
                    // Closed against the shift the NIGHT was worked under — the hours, the early-leave
                    // test and the overnight arithmetic all belong to that shift, not to today's.
                    return await CheckOutAsync(openNight, employee, location, nightShift, nowUtc, ip,
                        request.ClientScanId, request.Offline, serverNow);
                }
            }

            // A night worker's MORNING scan can only ever be a check-out. If there was nothing left to
            // close — because their night was already closed earlier the same morning — then this is a
            // repeat of an exit that is already on the books, and opening a fresh day for it is how a
            // whole night gets eaten: the stray sits there all day, the evening arrival is read as its
            // check-out, and the shift the person actually works that night is never recorded at all.
            // Measured over forty days: eleven night workers, about one such day every day and a half.
            //
            // This blocks nobody's check-in. Their shift starts in the evening, so it refuses only a
            // scan that could not have been an arrival — and only once THEIR OWN check-out for that
            // same morning exists. Without that condition it would silence somebody whose night was
            // never recorded, which is the opposite of what this is for.
            // Yesterday's shift counts too. For a standing night rota the two are the same question,
            // but the split crew's night belongs to YESTERDAY's shift and their own today is an
            // ordinary day — so after their 07:00 exit, a second tap found no guard and opened a
            // stray day on a morning they were not due to work at all.
            if (nowLocal.Hour < NightScanRules.MorningBefore
                && (shift.IsOvernightOn(today) || nightShift.CrossesIntoNextMorningOn(yesterday)))
            {
                // The LATEST exit of yesterday's stretches. A day can hold two — a split crew's
                // 07:00–11:00 and 22:00–07:00, or a morning stretch and the night opened after it —
                // and an unordered pick could return the earlier one, dated yesterday, so a repeat of
                // THIS morning's exit went unrecognised and opened a stray day.
                var lastNightClosed = await _db.AttendanceRecords.AsNoTracking()
                    .Where(r => r.EmployeeId == employee.Id && r.AttendanceDate == yesterday
                                && r.CheckOutAtUtc != null)
                    .OrderByDescending(r => r.CheckOutAtUtc)
                    .FirstOrDefaultAsync();
                var closedAtUtc = lastNightClosed?.CheckOutAtUtc;
                var closedOn = closedAtUtc is DateTime closed
                    ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(closed, _timeZone))
                    : (DateOnly?)null;

                // Today's own MORNING shift claims a scan after the exit, from its early tolerance on — last night was a
                // cover or a split day's second window, and this is the arrival for the day the person is due to work
                // (NightScanRules.TodaysMorningShiftClaims). Never one from before that exit: it would lie over the night.
                if (NightScanRules.IsRepeatOfThisMorningsExit(
                        TimeOnly.FromDateTime(nowLocal), today,
                        shift.IsOvernightOn(today) || nightShift.CrossesIntoNextMorningOn(yesterday),
                        closedOn)
                    && !(NightScanRules.TodaysMorningShiftClaims(
                             TimeOnly.FromDateTime(nowLocal), shift.IsWorkingDay(today), shift.HoursOn(today).Start)
                         && nowUtc > closedAtUtc!.Value))
                {
                    // Inside the exit's cool-off it is the double tap: the exit it repeats is on the books.
                    var exit = closedAtUtc!.Value;
                    if ((nowUtc - exit).Duration() < TimeSpan.FromMinutes(MinCheckoutMinutes))
                    {
                        await WriteAuditAsync(employee.Id, AuditEventType.CheckOutRejected, "NightAlreadyClosed", ip);
                        return Conflict(new { error = "AlreadyCompleted" });
                    }
                    // Beyond it, a second morning scan is most often a repeat — but not always (an exit tapped again
                    // because the first seemed not to work, an earlier exit sent late from the queue, a morning's work
                    // nobody planned). It is refused nothing and decided nothing: kept for a person (08.12.2026, round 2).
                    var (keptNight, nightAnswer) = await KeepScanAsync(KeptScanReason.AfterNightClosed, lastNightClosed, nowUtc,
                        $"skan {Local(nowUtc)}, gecə {Local(lastNightClosed!.CheckInAtUtc)} – {Local(exit)} bağlanıb", ip);
                    if (nightAnswer is not null)
                        return nightAnswer;
                    return Conflict(new
                    {
                        error = "AlreadyCompleted", kept = true, keptScanId = keptNight!.Id,
                        keptReason = KeptScanReason.AfterNightClosed, scanAtUtc = nowUtc,
                    });
                }
            }

            // A scan within the check-out cool-off of a RECENT check-out is the mirror of the double-tap
            // the check-out path already rejects — but here, finding no open record, it would instead
            // open a brand-new shift. Offline sync makes this real: two morning scans arrive in one
            // batch, the first checks the night shift out, and without this the second creates a stray,
            // never-closed check-in (which then reads as "Çıxış yoxdur" and fouls that night's shift).
            // Their real attendance — the check-out — is already recorded, so nothing is lost. Absolute
            // difference because an offline batch can process the two out of client-time order.
            var lastCheckOutUtc = await _db.AttendanceRecords
                .Where(r => r.EmployeeId == employee.Id && r.CheckOutAtUtc != null)
                .OrderByDescending(r => r.CheckOutAtUtc)
                .Select(r => r.CheckOutAtUtc)
                .FirstOrDefaultAsync();
            if (lastCheckOutUtc is DateTime co && (nowUtc - co).Duration() < TimeSpan.FromMinutes(MinCheckoutMinutes))
            {
                await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "TooSoonAfterCheckOut", ip);
                return Conflict(new { error = "AlreadyCompleted" });
            }

            // The ARRIVAL for last night's shift, made after midnight in the FIRST HALF of that shift:
            // filed under last night's date, the working day it belongs to, at its real time. Before this
            // a 00:03 arrival for a 23:50 shift opened the new day, and the night it was for stayed empty
            // and became a Qayıb once its grace ran out. A scan in the night's second half is not its
            // arrival and falls through to today's ordinary check-in below, as it always did — see
            // NightScanRules for why. The timetable is asked first and costs nothing (NightScanRules.
            // MayBeArrivalForLastNightsShift) — at the morning peak a day-shift arrival never reaches the
            // database here. Only then is last night checked to be free (LastNightIsFreeAsync). Reached
            // only after every guard above has passed, so it can never write a second record for a day,
            // and never touches a night the close or repeat rules own. QR, QR-less and offline scans all
            // come through here with nowLocal = the scan's own time.
            if (nowLocal.Hour < NightScanRules.MorningBefore)
            {
                var (nightStart, nightEnd) = nightShift.HoursOn(yesterday);
                if (NightScanRules.MayBeArrivalForLastNightsShift(
                        TimeOnly.FromDateTime(nowLocal),
                        nightShift.IsWorkingDay(yesterday), nightStart, nightEnd,
                        shift.IsWorkingDay(today), shift.HoursOn(today).Start)
                    && await LastNightIsFreeAsync(employee, yesterday))
                {
                    return await CheckInAsync(employee, location, nightShift, yesterday, nowUtc, ip, request.PhotoBase64,
                        request.Latitude, request.Longitude, request.ClientScanId, request.Offline, serverNow, qrless: qrless);
                }
            }

            // At or after noon with LAST NIGHT's stretch still open — a shift that ran into today (08.12.2026, the owner's
            // item 3: lawful 24-hour duties and late exits). Until now such a scan was always read as today's arrival: a
            // 14:00–13:59 duty's 14:05 exit opened a «new day» on the person's rest day and the duty stayed at zero hours, and
            // a relief who came after noon left a phantom arrival behind for the next morning's scan to close. Read now by
            // NightScanRules.ReadAfterNoonOverOpenNight: today's own shift claims its scans; within the handover margin
            // after last night's planned end it is that stretch's end; otherwise it is kept beside the stretch for a person
            // (DeferCheckOutAsync) — recorded, never refused, no record opened or closed on a guess. One indexed probe for
            // the usual evening arrival (nothing open from yesterday); the shift is resolved only when something is.
            if (nowLocal.Hour >= NightScanRules.MorningBefore
                && await _db.AttendanceRecords.FirstOrDefaultAsync(r =>
                    r.EmployeeId == employee.Id && r.AttendanceDate == yesterday
                    && r.CheckInAtUtc != null && r.CheckOutAtUtc == null) is { } lastNight)
            {
                var lastNightShift = await ResolveShiftAsync(employee, location, yesterday);
                if (lastNightShift.CrossesIntoNextMorningOn(yesterday))
                {
                    var reading = NightScanRules.ReadAfterNoonOverOpenNight(
                        TimeOnly.FromDateTime(nowLocal), lastNightShift.LastEndOn(yesterday),
                        shift.IsWorkingDay(today), shift.HoursOn(today).Start);
                    if (reading == NightScanRules.AfterNoonOverOpenNight.LastNightsEnd)
                    {
                        // Taken before the stretch it would close had even begun — see OutOfOrderAsync. (The morning close's
                        // «too soon» and «are you leaving?» questions are about minutes after an arrival; this stretch began
                        // yesterday.)
                        if (request.Offline && lastNight.CheckInAtUtc is DateTime lastNightOpened && nowUtc < lastNightOpened)
                            return await OutOfOrderAsync(lastNight, nowUtc, lastNightOpened, ip);
                        // Closed against the shift the stretch was worked under; past the hand-typed limit CheckOutAsync
                        // keeps it for a person instead.
                        return await CheckOutAsync(lastNight, employee, location, lastNightShift, nowUtc, ip,
                            request.ClientScanId, request.Offline, serverNow);
                    }
                    if (reading == NightScanRules.AfterNoonOverOpenNight.Review)
                        return await DeferCheckOutAsync(lastNight, employee, nowUtc, ip, request.ClientScanId, serverNow,
                            "AfterHandover");
                    // TodaysArrival: today's check-in below, as it always was. Last night stays open for a person.
                }
            }

            // A queued evening arrival that tomorrow morning's live exit overtook: kept, never a second open stretch
            // (AUD-03 — see QueuedNightOvertakenAsync).
            if (request.Offline && nowLocal.Hour >= NightScanRules.MorningBefore
                && await QueuedNightOvertakenAsync(employee, location, shift, today, nowUtc) is { } overtookNight)
                return await OutOfOrderAsync(overtookNight, nowUtc, overtookNight.CheckInAtUtc!.Value, ip);

            return await CheckInAsync(employee, location, shift, today, nowUtc, ip, request.PhotoBase64,
                request.Latitude, request.Longitude, request.ClientScanId, request.Offline, serverNow, qrless: qrless);
        }

        if (record.CheckOutAtUtc is null)
        {
            // The same queued evening arrival, on a day that still holds an open stretch — yesterday's night kept the same
            // way, its morning not decided yet. Neither that stretch's exit nor a night opened beside tomorrow's open morning
            // (AUD-03, the second night in a row with no signal — independent review of 10.12.2026).
            if (request.Offline && nowLocal.Hour >= NightScanRules.MorningBefore
                && await QueuedNightOvertakenAsync(employee, location, shift, today, nowUtc) is { } overtookNight)
                return await OutOfOrderAsync(overtookNight, nowUtc, overtookNight.CheckInAtUtc!.Value, ip);

            // The evening arrival of a night worker is an ARRIVAL — even when a stray open record is
            // sitting there from this morning.
            //
            // Without this, that stray swallows the night. One night worker closed her night at 06:05,
            // scanned once more at 09:35, and that scan opened a day; her 21:30 arrival would then have
            // been written as its check-out — «09:35 → 21:30», twelve hours she spent asleep at home —
            // and the night she actually worked would have had no check-in at all. The morning half of
            // this is refused above; this is the belt to that pair of braces, and it also rescues the
            // days already carrying a stray from before the fix.
            //
            // Deliberately narrow: it only ever rewrites a check-in from the MORNING, on a shift that
            // crosses midnight and starts in the afternoon or later, once that shift has begun. An
            // early arrival at 20:30 for a 21:00 start is not a morning scan and never reaches this.
            // The morning scan is not lost either — every scan of it is in the audit log.
            var openedLocal = record.CheckInAtUtc is DateTime strayIn
                ? TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(strayIn, _timeZone))
                : (TimeOnly?)null;
            if (NightScanRules.IsEveningArrivalOverStrayDay(
                    TimeOnly.FromDateTime(nowLocal), shift.HoursOn(today).Start,
                    shift.IsOvernightOn(today), openedLocal))
            {
                // NEVER deleted (08.12.2026, the owner's item 1). The morning may be a repeat of the night's exit — what
                // this rule was written for — but it may as well be real morning work whose exit was not scanned, a
                // morning an admin typed in, or a day with a «çıxışı unutdum» claim waiting (docs/dat-001-skan-qeydi-
                // silir.md). Deleting it took its hours, its selfie, its claims and presence checks (a cascade) with it,
                // and left an audit line that did not even say which record. It is PARKED instead (ParkStrayMorning):
                // closed at its own check-in, which frees the day's one open slot for tonight's arrival, and set aside as a
                // system void, so it counts for nothing until a person decides — what the deletion did to the day, minus
                // the deletion. It waits on «Problemlər» with this evening's time; a claim filed for it can still be
                // approved, and the employee can still file one.
                var parkedIn = record.CheckInAtUtc;
                ParkStrayMorning(record, nowUtc, serverNow);
                await _db.SaveChangesAsync();
                await WriteAuditAsync(employee.Id, AuditEventType.CheckInSuccess,
                    $"StrayMorningParked|record {record.Id}|{record.AttendanceDate:yyyy-MM-dd} giriş {parkedIn:HH:mm} UTC"
                    + $"|axşam gəlişi {nowUtc:HH:mm} UTC", ip);
                return await CheckInAsync(employee, location, shift, today, nowUtc, ip, request.PhotoBase64,
                    request.Latitude, request.Longitude, request.ClientScanId, request.Offline, serverNow, qrless: qrless);
            }

            // An offline scan taken BEFORE the arrival that is already on the books. Without this the
            // minus sign fell into the double-tap test below, and «TooSoonToCheckOut» is what the phone
            // files as «already recorded»: the earlier arrival and its selfie were dropped in silence,
            // and the person stayed late on the tabel. See OutOfOrderAsync.
            // Kept under the day it would have been filed under had it come in order: an after-midnight arrival in the
            // first half of last night's shift is last night's (LastNightsArrivalDayAsync), so the decision that makes it
            // the arrival writes that night, not this morning (independent review of 10.12.2026).
            if (request.Offline && record.CheckInAtUtc is DateTime openedAt && nowUtc < openedAt)
                return await OutOfOrderAsync(record, nowUtc, openedAt, ip,
                    await LastNightsArrivalDayAsync(employee, location, shift, today, nowLocal));

            // Reject an accidental rapid second scan instead of checking the employee straight back
            // out. A genuine check-out is many minutes/hours later; a scan seconds after check-in is
            // a double-tap ("did it work?"), so keep them checked IN and tell them. The tap itself is
            // kept for a person, in case it was a real exit (KeepTooSoonAsync).
            if (record.CheckInAtUtc is DateTime checkIn
                && nowUtc - checkIn < TimeSpan.FromMinutes(MinCheckoutMinutes))
                return await KeepTooSoonAsync(record, nowUtc, ip);

            // Soon after arriving, a scan is a check-out only when the employee said so — the phone asks
            // and sends the answer. Without it this is a «did it work?» retry, most often one queued with
            // no signal and replayed later, and it used to close the day at 07:44 and refuse the real
            // exit that evening. Nothing is written; the check-in stands. See EarlyCheckOutRules. From the phone's queue
            // nobody can be asked, and it may as well have been a real early exit: kept for a person.
            if (EarlyCheckOutRules.NeedsConfirmation(record.CheckInAtUtc, nowUtc, request.ConfirmEarlyCheckOut))
            {
                if (request.Offline)
                    return await KeepUnconfirmedExitAsync(record, nowUtc, ip, flexible: false);
                await WriteAuditAsync(employee.Id, AuditEventType.CheckOutRejected, "EarlyCheckOutUnconfirmed", ip);
                return Conflict(new
                {
                    error = "ConfirmEarlyCheckOut",
                    checkInAtUtc = record.CheckInAtUtc,
                    minutes = EarlyCheckOutRules.ConfirmWithinMinutes,
                });
            }
            return await CheckOutAsync(record, employee, location, shift, nowUtc, ip,
                request.ClientScanId, request.Offline, serverNow);
        }

        // A day worked in TWO stretches — «əlavə qüvvə» washing an area 07:00–11:00, going home, and
        // coming back at 22:00 until morning. Before this, the 11:00 check-out closed the day and the
        // 22:00 arrival was refused right here: nine hours of night work recorded nowhere at all.
        //
        // Reached ONLY by a shift that declares a second window, which no ordinary shift does — so for
        // everybody else this is still the refusal below, unchanged. SplitShiftRules holds the rest of
        // the conditions and is tested on its own; the point of asking it here rather than inlining is
        // that a stray afternoon retry must never open a block that then stays open all night.
        //
        // The OTHER way a day ends up with a finished stretch and more work still to come: a field
        // visit closed it. Somebody sent out in the morning has their poster check-in closed at the
        // moment they left the site — see TryCloseOpenAttendanceAsync, which exists so that a day
        // spent away does not score zero hours. Coming BACK was then refused right here: the day read
        // as finished, and the afternoon they went on to work at the centre was recorded nowhere at
        // all. «Ezamiyyəti bitirib mərkəzə qayıdır, QR vurа bilmir» is exactly this.
        //
        // Narrow by construction, and deliberately not a time window: the only record it reopens is
        // one THIS PRODUCT closed on the employee's behalf, stamped with the visit's id. A day the
        // employee themselves closed at the poster is left alone — the evidence that they left and
        // came back is the visit, not a second tap — and a day with no field visit cannot reach it.
        var reopenAfterFieldVisit = record is { CheckOutAtUtc: not null }
            && SplitShiftRules.MayReopenAfterFieldVisit(record.ClosedByFieldVisitId is not null, blocks.Count);

        // A night worker's evening arrival after a stretch that was opened this MORNING and is closed —
        // a scan in the second half of last night, filed today and closed at the morning exit, or a
        // morning tap confirmed as a check-out, or a day's cover worked before the night. Refusing it would
        // leave tonight unrecorded and start the morning-stray cascade. Since 08.12.2026 (the owner's item,
        // round 2) that stretch may have closed after noon: it was refused then, online, and dropped in
        // silence from the phone's queue. NightScanRules.MayOpenNightAfterMorningBlocks holds the conditions.
        var nightAfterMorning = NightScanRules.MayOpenNightAfterMorningBlocks(
            TimeOnly.FromDateTime(nowLocal), shift.HoursOn(today).Start, shift.IsOvernightOn(today),
            shift.HasSecondWindow, LocalBlocks(blocks.Select(b => (b.CheckInAtUtc, b.CheckOutAtUtc))));

        // The day's last exit: every rule below that opens another stretch opens it only AFTER it, and never inside
        // its cool-off. A scan from before it — sent late from the phone's queue — would lay a new stretch over one
        // already on the books, paying the same hours twice: it is kept for a person instead (below).
        var dayLastOut = blocks.Max(b => b.CheckOutAtUtc);
        if (reopenAfterFieldVisit
            || nightAfterMorning
            || SplitShiftRules.MayOpenSecondBlock(
                TimeOnly.FromDateTime(nowLocal), shift.HasSecondWindow,
                shift.SecondStart, shift.SecondEnd, blocks.Count, anyOpen: false))
        {
            // The same cool-off the first check-in has. Two scans a minute apart at 22:00 are one
            // arrival and a "did it work?" — the second must not open a stretch of its own.
            if (dayLastOut is DateTime lastOut
                && (nowUtc - lastOut).Duration() < TimeSpan.FromMinutes(MinCheckoutMinutes))
            {
                await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "TooSoonAfterCheckOut", ip);
                return Conflict(new { error = "AlreadyCompleted" });
            }

            if (dayLastOut is null || nowUtc > dayLastOut.Value)
            {
                // The same queued evening arrival, after a morning stretch on its own day (AUD-03).
                if (request.Offline && nowLocal.Hour >= NightScanRules.MorningBefore
                    && await QueuedNightOvertakenAsync(employee, location, shift, today, nowUtc) is { } overtookNight)
                    return await OutOfOrderAsync(overtookNight, nowUtc, overtookNight.CheckInAtUtc!.Value, ip);
                await WriteAuditAsync(employee.Id, AuditEventType.CheckInSuccess,
                    reopenAfterFieldVisit ? "ReopenedAfterFieldVisit"
                    : nightAfterMorning ? "NightOpenedAfterMorningBlock" : "SecondBlockOpened", ip);
                return await CheckInAsync(employee, location, shift, today, nowUtc, ip, request.PhotoBase64,
                    request.Latitude, request.Longitude, request.ClientScanId, request.Offline, serverNow, qrless: qrless);
            }
        }

        // A finished day, and an offline scan from before it began: not a repeat of anything on the books,
        // and «AlreadyCompleted» would have the phone drop it as one. Asked only here, after every rule that
        // may legitimately open another stretch has had its turn.
        var firstBlock = blocks.Where(b => b.CheckInAtUtc != null).MinBy(b => b.CheckInAtUtc);
        if (request.Offline && firstBlock?.CheckInAtUtc is DateTime dayBegan && nowUtc < dayBegan)
            return await OutOfOrderAsync(firstBlock, nowUtc, dayBegan, ip);

        // Within the cool-off of an arrival or an exit already on the day's books, the scan repeats it: what it
        // repeats is recorded, and the phone files the answer as «already recorded» — rightly.
        var coolOff = TimeSpan.FromMinutes(MinCheckoutMinutes);
        bool Near(DateTime? t) => t is DateTime x && (nowUtc - x).Duration() < coolOff;
        if (blocks.Any(b => b.VoidedAtUtc is null && (Near(b.CheckInAtUtc) || Near(b.CheckOutAtUtc))))
        {
            await WriteAuditAsync(employee.Id, AuditEventType.CheckOutRejected, "AlreadyCompleted", ip);
            return Conflict(new { error = "AlreadyCompleted" });
        }

        // Everything else on a finished day used to be «AlreadyCompleted» too — refused at the poster, and from the
        // phone's queue dropped in silence as «already recorded». It may be a confused tap; it may as well be a person
        // who came back to work, or an exit sent late. The scan path cannot tell, so it decides nothing: the scan is
        // KEPT as it came for a person (08.12.2026, the owner's rule, round 2), and the answer is still the one an
        // older phone understands, with kept = true beside it.
        var after = dayLastOut is null || nowUtc > dayLastOut.Value;
        var reason = after ? KeptScanReason.AfterDayClosed : KeptScanReason.InsideDay;
        var related = after
            ? blocks.Where(b => b.CheckOutAtUtc != null).MaxBy(b => b.CheckOutAtUtc) ?? record
            : blocks.Where(b => b.CheckInAtUtc <= nowUtc).MaxBy(b => b.CheckInAtUtc) ?? record;
        var day = string.Join(", ", blocks.Where(b => b.VoidedAtUtc is null)
            .Select(b => $"{Local(b.CheckInAtUtc)} – {Local(b.CheckOutAtUtc)}"));
        var (kept, answer) = await KeepScanAsync(reason, related, nowUtc,
            $"skan {Local(nowUtc)}, günün qeydləri: {(day.Length > 0 ? day : "—")}", ip);
        if (answer is not null)
            return answer;
        return Conflict(new { error = "AlreadyCompleted", kept = true, keptScanId = kept!.Id, keptReason = reason, scanAtUtc = nowUtc });
    }

    /// <summary>
    /// An offline scan that reached the server AFTER a later one: taken at the poster with no signal, and by the time
    /// the phone sent it the day already began later — a second tap once the signal came back, another phone, a queue
    /// that could not drain. It cannot close a day that had not begun, and nothing is guessed: «OutOfOrder», the
    /// answer a flexible schedule already gives, is one the phone does NOT file as «already recorded». Since 08.12.2026
    /// (round 2) the scan itself is kept beside the stretch it came before (KeepScanAsync) — most often it is the real
    /// arrival — and a person makes it the arrival with one decision, or dismisses it; it can decide whether somebody
    /// was late. The audit line carries both times, in Baku.
    /// </summary>
    private async Task<IActionResult> OutOfOrderAsync(AttendanceRecord related, DateTime scanUtc, DateTime recordedUtc, string? ip,
        DateOnly? day = null)
    {
        var scan = TimeZoneInfo.ConvertTimeFromUtc(scanUtc, _timeZone);
        var recorded = TimeZoneInfo.ConvertTimeFromUtc(recordedUtc, _timeZone);
        var detail = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"skan {scan:dd.MM HH:mm}, qeyddəki giriş {recorded:HH:mm}");
        var (kept, answer) = await KeepScanAsync(KeptScanReason.OutOfOrder, related, scanUtc, detail, ip, day);
        if (answer is not null)
            return answer;
        return Conflict(new
        {
            error = "OutOfOrder", kept = true, keptScanId = kept!.Id, keptReason = KeptScanReason.OutOfOrder, scanAtUtc = scanUtc,
        });
    }

    /// <summary>
    /// An offline scan soon after an arrival (EarlyCheckOutRules), with no «yes, I am leaving» from the person: online the
    /// phone asks, but a replay from the queue cannot be asked. It used to be answered «ConfirmEarlyCheckOut» and dropped
    /// by the phone as «already recorded» — most often rightly (a «did it work?» retry), sometimes a real early exit lost
    /// without a trace. It is KEPT for a person now, and the stretch stays open exactly as before. A later scan that closes
    /// the stretch does not settle it: that scan may be the real end, or the person coming back after a real early exit —
    /// only a person can tell, with both times in front of them.
    /// </summary>
    private async Task<IActionResult> KeepUnconfirmedExitAsync(AttendanceRecord open, DateTime nowUtc, string? ip, bool flexible)
    {
        var (kept, answer) = await KeepScanAsync(KeptScanReason.EarlyExitUnconfirmed, open, nowUtc,
            $"skan {Local(nowUtc)}, giriş {Local(open.CheckInAtUtc)} — çıxış təsdiqlənməyib", ip);
        if (answer is not null)
            return answer;
        if (flexible)
            return Conflict(new
            {
                error = "ConfirmEarlyCheckOut", checkInAtUtc = open.CheckInAtUtc, minutes = EarlyCheckOutRules.ConfirmWithinMinutes,
                flexible = true, kept = true, keptScanId = kept!.Id, keptReason = KeptScanReason.EarlyExitUnconfirmed,
                scanAtUtc = nowUtc,
            });
        return Conflict(new
        {
            error = "ConfirmEarlyCheckOut", checkInAtUtc = open.CheckInAtUtc, minutes = EarlyCheckOutRules.ConfirmWithinMinutes,
            kept = true, keptScanId = kept!.Id, keptReason = KeptScanReason.EarlyExitUnconfirmed, scanAtUtc = nowUtc,
        });
    }

    /// <summary>
    /// A new tap inside the five-minute cool-off after <paramref name="arrival"/> (MinCheckoutMinutes). The cool-off
    /// stands: the tap is never the exit, and the answer is still «TooSoonToCheckOut», which every phone explains. But it
    /// was recorded nowhere, and it may have been a real exit — so it is kept for a person (independent audit 09.12.2026,
    /// RQ-01). The same tap sent again is answered by the ledger, never kept twice.
    /// </summary>
    private async Task<IActionResult> KeepTooSoonAsync(AttendanceRecord arrival, DateTime nowUtc, string? ip)
    {
        var (kept, answer) = await KeepScanAsync(KeptScanReason.TooSoonAfterArrival, arrival, nowUtc,
            $"skan {Local(nowUtc)}, giriş {Local(arrival.CheckInAtUtc)} — {MinCheckoutMinutes} dəqiqə keçməyib", ip);
        if (answer is not null)
            return answer;
        return Conflict(new
        {
            error = "TooSoonToCheckOut", minutes = MinCheckoutMinutes,
            kept = true, keptScanId = kept!.Id, keptReason = KeptScanReason.TooSoonAfterArrival, scanAtUtc = nowUtc,
        });
    }

    /// <summary>
    /// An offline scan timed more than ten minutes ahead of this server: the phone's clock runs fast, and its time cannot
    /// be written. It used to be refused («OfflineTooOld») and the scan was lost. Now it is KEPT for a person (independent
    /// audit 09.12.2026, AUD-13) — never written to the attendance by itself — at the best estimate of when it was taken:
    /// when the phone says when it SENT the scan (SEC-003, ClientSentAtUtc), its clock's lead at sending is taken off the
    /// scan's time; that estimate is used only when it falls inside the offline window and not after this receipt, else
    /// the receipt itself. Its offline marks always carry ClockSkew; the audit line keeps the phone's own two times.
    /// The answer keeps the code an older phone reads.
    /// </summary>
    private async Task<IActionResult> KeepClockAheadAsync(
        ScanRequest request, Guid employeeId, DateTime phoneScanUtc, DateTime serverNow, string? ip)
    {
        var phoneSentUtc = AsUtc(request.ClientSentAtUtc);
        var scanAt = serverNow;
        if (phoneSentUtc is DateTime sent)
        {
            // In ticks: a crafted time must not overflow into a 500 — it only fails to give an estimate.
            var estimate = phoneScanUtc.Ticks - (sent - serverNow).Ticks;
            if (estimate >= serverNow.AddHours(-OfflineTrustWindowHours).Ticks && estimate <= serverNow.Ticks)
                scanAt = new DateTime(estimate, DateTimeKind.Utc);
        }
        var assessed = await AssessOfflineAsync(employeeId, request, scanAt, serverNow);
        _offline = assessed with { Flags = assessed.Flags | OfflineScanFlags.ClockSkew };
        // The phone's own times with their year: a clock set ahead may be a year ahead.
        string Phone(DateTime? utc) => utc is DateTime u
            ? TimeZoneInfo.ConvertTimeFromUtc(u, _timeZone).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : "—";
        var detail = $"skan ~{Local(scanAt)}, telefonun saatı ilə: skan {Phone(phoneScanUtc)}, göndərmə {Phone(phoneSentUtc)}; "
                     + $"server aldı {Local(serverNow)}";
        var (kept, answer) = await KeepScanAsync(KeptScanReason.ClockAhead, null, scanAt, detail, ip);
        if (answer is not null)
            return answer;
        return Conflict(new
        {
            error = "OfflineTooOld", kept = true, keptScanId = kept!.Id, keptReason = KeptScanReason.ClockAhead, scanAtUtc = scanAt,
        });
    }

    /// <summary>
    /// A queued arrival filed under <paramref name="night"/> that the NEXT morning's live scan overtook (independent audit
    /// 09.12.2026, AUD-03). A night worker's 19:50 arrival waits on a phone with no signal; at 08:05 the exit goes out live,
    /// finds no night open and opens a stretch on the new day; at 08:06 the queue sends the 19:50 — which opened the night
    /// as a second open stretch beside it, and the night's real exit stayed an arrival. Returns that morning's stretch when
    /// all of these hold, and the caller keeps the scan beside it (OutOfOrderAsync) — a person makes the two one night with
    /// one decision; otherwise null, and the arrival is written as it always was:
    ///   • <paramref name="nightShift"/> crosses into the next morning on <paramref name="night"/>;
    ///   • the next day holds an OPEN, non-voided stretch whose arrival is later than this scan and on that morning (before
    ///     NightScanRules.MorningBefore);
    ///   • the next day's own morning shift does not claim that arrival (NightScanRules.TodaysMorningShiftClaims) — then it
    ///     is that day's start, not this night's exit.
    /// Asked only for an offline scan, which alone can arrive after a later one.
    /// </summary>
    private async Task<AttendanceRecord?> QueuedNightOvertakenAsync(
        Employee employee, Location location, EffectiveShift nightShift, DateOnly night, DateTime scanUtc)
    {
        if (!nightShift.CrossesIntoNextMorningOn(night))
            return null;
        var morning = night.AddDays(1);
        var opened = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => r.EmployeeId == employee.Id && r.AttendanceDate == morning && r.CheckOutAtUtc == null
                        && r.VoidedAtUtc == null && r.CheckInAtUtc != null && r.CheckInAtUtc > scanUtc)
            .OrderBy(r => r.CheckInAtUtc)
            .FirstOrDefaultAsync();
        if (opened is null)
            return null;
        var openedLocal = TimeZoneInfo.ConvertTimeFromUtc(opened.CheckInAtUtc!.Value, _timeZone);
        if (DateOnly.FromDateTime(openedLocal) != morning || openedLocal.Hour >= NightScanRules.MorningBefore)
            return null;
        var morningShift = await ResolveShiftAsync(employee, location, morning);
        return NightScanRules.TodaysMorningShiftClaims(
            TimeOnly.FromDateTime(openedLocal), morningShift.IsWorkingDay(morning), morningShift.HoursOn(morning).Start)
            ? null
            : opened;
    }

    /// <summary>
    /// The owner's rule of 08.12.2026 (round 2): «real skan heç bir halda səssizcə itirilməsin; sistem avtomatik qərar
    /// verə bilmirsə, orijinal skanı saxlasın və adminin yoxlamasına göndərsin». Where the scan path cannot decide by
    /// itself what a scan means, it decides nothing: the scan is KEPT as it came (KeptScan — its time, the branch, the
    /// position and its accuracy, the offline marks, the selfie, and the stretch it was judged against), it waits on
    /// «Problemlər» for a person, and nothing on the person's attendance is opened, closed or moved.
    ///
    /// Written with its ledger row and its audit line in one commit — all three, or none — so a replay of the same tap is
    /// answered as recorded («KeptForReview») and never kept twice. Returns the kept row; or, when ANOTHER request
    /// recorded this very scan id in the meantime (a different person — this person's own are serialised by the scan
    /// lock), the ledger's answer for it, and nothing is kept.
    ///
    /// Every NEW tap is a row of its own — minutes after a scan already kept too, with its own time, position and selfie
    /// (independent audit 09.12.2026, RQ-08). It used to be answered as a repeat of the kept one, its selfie dropped,
    /// while the phone deleted its copy on that answer. A repeat is only the same tap sent again (its ClientScanId), which
    /// the ledger answers before the scan reaches here.
    /// </summary>
    private async Task<(KeptScan? Kept, IActionResult? Answer)> KeepScanAsync(
        string reason, AttendanceRecord? related, DateTime nowUtc, string detail, string? ip, DateOnly? day = null)
    {
        var (request, employee, _, _, _) = _scan
            ?? throw new InvalidOperationException("A scan is kept only once it is known who, where and when");
        var (kept, photoNotKept) = await StageKeptScanAsync(reason, related, nowUtc, day);
        var ledger = StageLedgerRow(request.ClientScanId, employee.Id, KeptForReview, related?.Id, nowUtc);
        var line = StageAudit(employee.Id, AuditEventType.ScanKeptForReview,
            AttendanceQR.Domain.SafeText.Truncate($"Kept|{reason}|{detail}{PhotoNotKeptNote(photoNotKept)}", 1000), ip);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (request.ClientScanId is not null
                                           && Approvals.ChangeRequestDesk.UniqueViolation(ex) is { } index
                                           && (index.Contains(nameof(AppDbContext.ProcessedScans))
                                               || index.Contains(nameof(AppDbContext.KeptScans))))
        {
            Detach(kept);
            Detach(ledger);
            Detach(line);
            if (await LedgerAnswerAsync(employee.Id, ip) is { } answered)
                return (null, answered);
            throw;
        }
        await CommitScanWorkAsync();
        _keptPhotoNotKept = photoNotKept;
        return (kept, null);
    }

    /// <summary>The audit line's note that a kept scan's selfie was not stored, and why («» when it was, or none came).</summary>
    private static string PhotoNotKeptNote(string? why) => why switch
    {
        null => "",
        KeptScanBudget.PhotoLimit => $"|şəkil saxlanılmadı: qərar gözləyən {KeptScanBudget.MaxWaitingPhotos} şəkil həddi",
        KeptScanBudget.PhotoTooLarge => $"|şəkil saxlanılmadı: {KeptScanBudget.MaxPhotoBytes / 1024} KB-dan böyükdür",
        _ => "|şəkil saxlanılmadı: oxunmadı",
    };

    /// <summary>
    /// The kept row for this request's scan, added to the next save (not saved here) — within the person's budget
    /// (KeptScanBudget, independent re-audit 10.12.2026, YENİ-1), counted here under the person's scan lock, so scans sent
    /// side by side are counted one after another. Throws <see cref="KeptScanLimitException"/>, before anything is staged,
    /// when the person already has KeptScanBudget.MaxPerWindow kept scans within its window. Returns, beside the row, why the
    /// selfie the scan carried was not stored with it, if it was not.
    /// </summary>
    private async Task<(KeptScan Kept, string? PhotoNotKept)> StageKeptScanAsync(
        string reason, AttendanceRecord? related, DateTime nowUtc, DateOnly? day = null)
    {
        var (request, employee, location, qrless, serverNow) = _scan
            ?? throw new InvalidOperationException("A scan is kept only once it is known who, where and when");

        var since = serverNow - KeptScanBudget.Window;
        var recent = _db.KeptScans.Where(k => k.EmployeeId == employee.Id && k.ReceivedAtUtc > since);
        if (await recent.CountAsync() >= KeptScanBudget.MaxPerWindow)
            throw new KeptScanLimitException(await recent.MinAsync(k => k.ReceivedAtUtc) + KeptScanBudget.Window - serverNow);

        byte[]? photo = null;
        string? photoNotKept = null;
        if (!string.IsNullOrWhiteSpace(request.PhotoBase64))
        {
            var waitingPhotos = await _db.KeptScans.CountAsync(
                k => k.EmployeeId == employee.Id && k.ResolvedAtUtc == null && k.Photo != null);
            if (waitingPhotos >= KeptScanBudget.MaxWaitingPhotos)
            {
                photoNotKept = KeptScanBudget.PhotoLimit;
                _logger.LogWarning("Kept scan of {EmployeeId}: photo not stored, {Waiting} kept photos await a decision",
                    employee.Id, waitingPhotos);
            }
            else
                (photo, photoNotKept) = KeptPhoto(request.PhotoBase64, employee.Id);
        }

        var kept = new KeptScan
        {
            EmployeeId = employee.Id,
            LocationId = location.Id,
            AttendanceDate = day ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone)),
            ScanAtUtc = nowUtc,
            ReceivedAtUtc = serverNow,
            Offline = request.Offline,
            OfflineFlags = request.Offline ? _offline?.Flags ?? OfflineScanFlags.None : OfflineScanFlags.None,
            ClientScanId = request.ClientScanId,
            Qrless = qrless,
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            AccuracyMeters = _place.Accuracy,
            MockLocation = _place.Mock,
            Reason = reason,
            RelatedRecordId = related?.Id,
            Photo = photo,
            // Said now, while it is known which app sent it: the decision comes later, from a manager's browser.
            PhotoNotCompared = photo is not null && !FaceConsent.MayCompare(Request, employee),
        };
        _db.KeptScans.Add(kept);
        return (kept, photoNotKept);
    }

    /// <summary>
    /// The selfie a kept scan carried, as bytes for its row, as it came — up to KeptScanBudget.MaxPhotoBytes (the app's
    /// own selfie is 30–60 KB, see there), else not stored: «TooLarge», and a payload whose base64 alone says so is not
    /// even decoded. Never throws: a photo that cannot be read costs the photo («Unreadable»), never the kept scan.
    /// </summary>
    private (byte[]? Photo, string? NotKept) KeptPhoto(string photoBase64, Guid employeeId)
    {
        // Base64 is 4 characters for 3 bytes; the slack covers a «data:image/jpeg;base64,» prefix and line breaks.
        if (photoBase64.Length / 4L * 3 > KeptScanBudget.MaxPhotoBytes + 1024)
        {
            _logger.LogWarning("Kept scan of {EmployeeId}: photo not stored, ~{Bytes} bytes", employeeId, photoBase64.Length / 4L * 3);
            return (null, KeptScanBudget.PhotoTooLarge);
        }
        try
        {
            var bytes = DecodeImage(photoBase64);
            if (bytes.Length > KeptScanBudget.MaxPhotoBytes)
            {
                _logger.LogWarning("Kept scan of {EmployeeId}: photo not stored, {Bytes} bytes", employeeId, bytes.Length);
                return (null, KeptScanBudget.PhotoTooLarge);
            }
            if (bytes.Length > 0)
                return (bytes, null);
            _logger.LogWarning("Kept scan of {EmployeeId}: photo skipped (nothing decoded)", employeeId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Kept scan of {EmployeeId}: photo could not be read", employeeId);
        }
        return (null, KeptScanBudget.PhotoUnreadable);
    }

    /// <summary>A day's stretches as the clock on the wall reads them — what NightScanRules.MayOpenNightAfterMorningBlocks
    /// weighs.</summary>
    private List<(TimeOnly? In, TimeOnly? Out)> LocalBlocks(IEnumerable<(DateTime? In, DateTime? Out)> blocks) =>
        blocks.Select(b => (
                b.In is DateTime i ? TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(i, _timeZone)) : (TimeOnly?)null,
                b.Out is DateTime o ? TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(o, _timeZone)) : (TimeOnly?)null))
            .ToList();

    /// <summary>An instant as Baku reads it, «dd.MM HH:mm» — for the audit lines of kept scans.</summary>
    private string Local(DateTime? utc) => utc is DateTime u
        ? TimeZoneInfo.ConvertTimeFromUtc(u, _timeZone).ToString("dd.MM HH:mm", System.Globalization.CultureInfo.InvariantCulture)
        : "—";

    /// <summary>
    /// A scan by somebody on «Elastik qrafik»: close the session they have open, or open a new one — see
    /// <see cref="FlexibleScanRules"/>. Reuses the ordinary check-in and check-out, so the selfie, the face match, the
    /// offline de-duplication, the past-day summary rebuild and the audit are exactly the fixed shift's.
    /// </summary>
    private async Task<IActionResult> FlexibleScanAsync(
        Employee employee, Location location, EffectiveShift shift, DateOnly today, DateTime nowUtc, string? ip,
        ScanRequest request, DateTime serverNow, bool qrless)
    {
        // The person's latest open session from the last couple of days; anything older is a forgotten check-out
        // whatever happens, and stays open for the admin. Voided (fraud) records are not sessions.
        var open = await _db.AttendanceRecords
            .Where(r => r.EmployeeId == employee.Id && r.CheckInAtUtc != null && r.CheckOutAtUtc == null
                        && r.VoidedAtUtc == null && r.AttendanceDate >= today.AddDays(-2))
            .OrderByDescending(r => r.CheckInAtUtc)
            .FirstOrDefaultAsync();

        var outcome = FlexibleScanRules.Decide(open?.CheckInAtUtc, open?.AttendanceDate, nowUtc, today);

        // A long session: the end of a long night, or a new arrival after a forgotten check-out. Only the person knows,
        // so the phone asks and sends the answer back with the same scan (same id, same selfie).
        var reportedForgotten = false;
        if (outcome == FlexibleScanRules.Outcome.AskLongSession)
        {
            var sameDay = open!.AttendanceDate >= today;
            var answer = request.LongSession?.Trim().ToLowerInvariant();
            if (answer == "close")
                outcome = FlexibleScanRules.Outcome.CheckOut;
            else if (answer == "new" && !sameDay)
            {
                outcome = FlexibleScanRules.Outcome.CheckIn;
                reportedForgotten = true;
            }
            else if (answer == "new")
            {
                // One day may hold only one open session, so an arrival cannot be opened beside this morning's
                // forgotten one — and closing that one at this scan would pay the gap. Neither is guessed. The person has
                // said this is an arrival, so the scan is KEPT as it came beside the open session (08.12.2026, round 2):
                // the admin puts in the real exit and makes the arrival from it with one decision.
                var (kept, keptAnswer) = await KeepScanAsync(KeptScanReason.ForgottenCheckOutToday, open, nowUtc,
                    $"skan {Local(nowUtc)}, bu günün açıq sessiyası {Local(open.CheckInAtUtc)}", ip);
                if (keptAnswer is not null)
                    return keptAnswer;
                return Conflict(new
                {
                    error = "ForgottenCheckOutToday", checkInAtUtc = open.CheckInAtUtc,
                    kept = true, keptScanId = kept!.Id, keptReason = KeptScanReason.ForgottenCheckOutToday, scanAtUtc = nowUtc,
                });
            }
            else if (request.Offline)
            {
                // An offline replay, which nobody can answer any more. The open session stays as it is, and the scan is
                // KEPT for a person (08.12.2026, round 2) — the end of a long night, or an arrival after a forgotten exit.
                var (kept, keptAnswer) = await KeepScanAsync(KeptScanReason.LongSessionUnanswered, open, nowUtc,
                    $"skan {Local(nowUtc)}, açıq sessiya {Local(open.CheckInAtUtc)}", ip);
                if (keptAnswer is not null)
                    return keptAnswer;
                return Conflict(new
                {
                    error = "ConfirmLongSession",
                    checkInAtUtc = open.CheckInAtUtc,
                    hours = Math.Round((nowUtc - open.CheckInAtUtc!.Value).TotalHours, 1),
                    sameDay,
                    kept = true, keptScanId = kept!.Id, keptReason = KeptScanReason.LongSessionUnanswered, scanAtUtc = nowUtc,
                });
            }
            else
            {
                // Not answered: the phone asks the person and sends the same scan back with the answer. Nothing is written.
                await WriteAuditAsync(employee.Id, AuditEventType.CheckOutRejected, "FlexibleLongSessionAsked", ip);
                return Conflict(new
                {
                    error = "ConfirmLongSession",
                    checkInAtUtc = open.CheckInAtUtc,
                    hours = Math.Round((nowUtc - open.CheckInAtUtc!.Value).TotalHours, 1),
                    sameDay,
                });
            }
        }

        switch (outcome)
        {
            case FlexibleScanRules.Outcome.OutOfOrder:
                // Only an offline replay can be earlier than a session already on the books. Not guessed at: kept beside
                // that session for a person (OutOfOrderAsync), who can make it the session's real start.
                return await OutOfOrderAsync(open!, nowUtc, open!.CheckInAtUtc!.Value, ip);

            case FlexibleScanRules.Outcome.CheckOut:
                // The same two guards a fixed shift's check-out has: a double-tap minutes after arriving is not an
                // exit, and within two hours the phone asks «are you leaving?» first (EarlyCheckOutRules).
                if (nowUtc - open!.CheckInAtUtc!.Value < TimeSpan.FromMinutes(MinCheckoutMinutes))
                    return await KeepTooSoonAsync(open, nowUtc, ip);
                if (EarlyCheckOutRules.NeedsConfirmation(open.CheckInAtUtc, nowUtc, request.ConfirmEarlyCheckOut))
                {
                    // From the phone's queue nobody can be asked: kept for a person (KeepUnconfirmedExitAsync).
                    if (request.Offline)
                        return await KeepUnconfirmedExitAsync(open, nowUtc, ip, flexible: true);
                    await WriteAuditAsync(employee.Id, AuditEventType.CheckOutRejected, "EarlyCheckOutUnconfirmed", ip);
                    return Conflict(new
                    {
                        error = "ConfirmEarlyCheckOut",
                        checkInAtUtc = open.CheckInAtUtc,
                        minutes = EarlyCheckOutRules.ConfirmWithinMinutes,
                        // The phone says «iş sessiyanız bağlanacaq», not «iş gününüz»: a flexible day is never closed,
                        // only this one session — another may start in a few minutes.
                        flexible = true,
                    });
                }
                // Closed against the session's OWN day's shift — the night that began yesterday is yesterday's.
                var sessionShift = open.AttendanceDate == today
                    ? shift
                    : await ResolveShiftAsync(employee, location, open.AttendanceDate);
                return await CheckOutAsync(open, employee, location, sessionShift, nowUtc, ip,
                    request.ClientScanId, request.Offline, serverNow);

            default:
                // A queued scan sent late, beside sessions already on the books. A session opened at its time is closed by
                // the person's next scan — which may come after sessions recorded since, and then lies over them and pays
                // the same hours twice: a scan in the gap between two sessions, or before the first one, or inside one.
                // Opened only when nothing recorded lies inside or after it within a session's reach
                // (FlexibleScanRules.MaxSession); otherwise a tap inside the cool-off of a recorded arrival or exit repeats
                // it, and anything else is kept for a person (independent review, 08.12.2026 round 2).
                if (request.Offline && await FlexibleQueuedScanClashAsync(employee, today, nowUtc, ip) is { } clash)
                    return clash;

                // A stale session (a forgotten check-out from an earlier day) is left exactly as it is: no exit is
                // invented for it. It is noted so the audit shows why a second open day exists — and whether the person
                // said so themselves.
                if (open is not null)
                    await WriteAuditAsync(employee.Id, AuditEventType.CheckInSuccess,
                        $"{(reportedForgotten ? "FlexibleForgottenReported" : "FlexibleStaleSessionLeftOpen")}|{open.AttendanceDate:yyyy-MM-dd}", ip);

                // The same cool-off every check-in has: a tap a minute after a check-out is the «did it work?» retry,
                // not a new session. Absolute difference — an offline batch can arrive out of client-time order.
                var lastCheckOutUtc = await _db.AttendanceRecords
                    .Where(r => r.EmployeeId == employee.Id && r.CheckOutAtUtc != null)
                    .OrderByDescending(r => r.CheckOutAtUtc)
                    .Select(r => r.CheckOutAtUtc)
                    .FirstOrDefaultAsync();
                if (lastCheckOutUtc is DateTime co && (nowUtc - co).Duration() < TimeSpan.FromMinutes(MinCheckoutMinutes))
                {
                    // Its own answer, not «AlreadyCompleted»: a flexible day is never «completed» — the person may
                    // start another session in a few minutes, and «Bu gün tamamlanıb» told them they could not.
                    await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "TooSoonAfterCheckOut", ip);
                    return Conflict(new { error = "TooSoonAfterCheckOut", minutes = MinCheckoutMinutes });
                }

                return await CheckInAsync(employee, location, shift, today, nowUtc, ip, request.PhotoBase64,
                    request.Latitude, request.Longitude, request.ClientScanId, request.Offline, serverNow, qrless: qrless);
        }
    }

    /// <summary>
    /// «Elastik qrafik», a queued scan about to open a session at its own time: the answer when that would clash with
    /// sessions already on the books, or null when the session may open. Looks at the person's non-voided sessions that
    /// hold the scan's time (closed ones — an open stale session is left beside, as ever) or begin after it within a
    /// session's reach:
    ///   • inside the cool-off of one's exit — the double tap of that event, which is on the books; of one's arrival — the
    ///     same, but the tap is kept for a person too (TooSoonAfterArrival — KeepTooSoonAsync);
    ///   • inside a closed session — kept for a person (InsideDay);
    ///   • a session beginning after it — kept for a person (OutOfOrder): that session's earlier arrival, or a stretch of
    ///     its own before it (a queued night sent after the next morning's live session); a person decides, with both.
    /// </summary>
    private async Task<IActionResult?> FlexibleQueuedScanClashAsync(Employee employee, DateOnly today, DateTime nowUtc, string? ip)
    {
        var coolOff = TimeSpan.FromMinutes(MinCheckoutMinutes);
        var reach = nowUtc + FlexibleScanRules.MaxSession;
        var near = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => r.EmployeeId == employee.Id && r.VoidedAtUtc == null && r.CheckInAtUtc != null
                        && r.AttendanceDate >= today.AddDays(-2) && r.AttendanceDate <= today.AddDays(1)
                        && ((r.CheckOutAtUtc != null && r.CheckInAtUtc <= nowUtc && r.CheckOutAtUtc >= nowUtc - coolOff)
                            || (r.CheckInAtUtc > nowUtc - coolOff && r.CheckInAtUtc <= reach)))
            .OrderBy(r => r.CheckInAtUtc)
            .ToListAsync();
        if (near.Count == 0)
            return null;

        bool Near(DateTime? t) => t is DateTime x && (nowUtc - x).Duration() < coolOff;
        if (near.FirstOrDefault(r => Near(r.CheckInAtUtc)) is { } arrival)
            return await KeepTooSoonAsync(arrival, nowUtc, ip);
        if (near.FirstOrDefault(r => Near(r.CheckOutAtUtc)) is not null)
        {
            await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "TooSoonAfterCheckOut", ip);
            return Conflict(new { error = "TooSoonAfterCheckOut", minutes = MinCheckoutMinutes });
        }

        var around = near.FirstOrDefault(r => r.CheckInAtUtc <= nowUtc && r.CheckOutAtUtc >= nowUtc);
        // ANY session recorded after it within a session's reach, the next day's too. Whether the new session would be
        // closed before that one begins — by its own queued exit — or over it, by a later scan, cannot be known while this
        // scan is decided: a queued 23:30 before a live 00:30–06:00 was opened, and the 08:00 scan closed it over the whole
        // stretch (re-review, round 2 — a same-day narrowing tried in between paid those hours twice). Kept for a person,
        // with both times, it is decided once — by somebody who can see the whole night.
        var later = near.FirstOrDefault(r => r.CheckInAtUtc > nowUtc);
        var related = around ?? later;
        if (related is null)
            return null;
        var reason = around is not null ? KeptScanReason.InsideDay : KeptScanReason.OutOfOrder;
        var (kept, answer) = await KeepScanAsync(reason, related, nowUtc,
            $"skan {Local(nowUtc)}, qeyddəki sessiya {Local(related.CheckInAtUtc)} – {Local(related.CheckOutAtUtc)}", ip);
        if (answer is not null)
            return answer;
        return Conflict(new { error = "OutOfOrder", kept = true, keptScanId = kept!.Id, keptReason = reason, scanAtUtc = nowUtc });
    }

    /// <summary>
    /// Last night's date when a scan taken at <paramref name="nowLocal"/> on <paramref name="today"/> would have been last
    /// night's arrival had it come in order — the very rule the scan path files such an arrival by (the after-midnight
    /// branch: NightScanRules.MayBeArrivalForLastNightsShift and LastNightIsFreeAsync); otherwise null. For a queued scan
    /// kept beside a stretch it came before (OutOfOrderAsync): a 00:30 arrival for a 22:00 shift, sent after the 06:10 exit
    /// went out live and opened this morning, belongs to last night, and so does the stretch a person makes of it
    /// (independent review of 10.12.2026). Reads nothing for a scan from noon on.
    /// </summary>
    private async Task<DateOnly?> LastNightsArrivalDayAsync(
        Employee employee, Location location, EffectiveShift shift, DateOnly today, DateTime nowLocal)
    {
        if (nowLocal.Hour >= NightScanRules.MorningBefore)
            return null;
        var yesterday = today.AddDays(-1);
        var nightShift = await ResolveShiftAsync(employee, location, yesterday);
        var (nightStart, nightEnd) = nightShift.HoursOn(yesterday);
        return NightScanRules.MayBeArrivalForLastNightsShift(
                   TimeOnly.FromDateTime(nowLocal), nightShift.IsWorkingDay(yesterday), nightStart, nightEnd,
                   shift.IsWorkingDay(today), shift.HoursOn(today).Start)
               && await LastNightIsFreeAsync(employee, yesterday)
            ? yesterday
            : null;
    }

    /// <summary>
    /// The database half of «is this last night's arrival?» (NightScanRules.MayBeArrivalForLastNightsShift
    /// is the timetable half): last night carries nothing that already decides it — no attendance record of
    /// any kind, no leave, no holiday for the person's own branch, no field visit. The facts the nightly
    /// summary reads to decide whether a day was a working day, so a night somebody was on sick leave is
    /// never turned into a worked night by a morning tap.
    /// </summary>
    private async Task<bool> LastNightIsFreeAsync(Employee employee, DateOnly night)
    {
        if (await _db.AttendanceRecords.AnyAsync(r => r.EmployeeId == employee.Id && r.AttendanceDate == night))
            return false;
        if (await _db.LeaveRecords.AnyAsync(l => l.EmployeeId == employee.Id && l.FromDate <= night && l.ToDate >= night))
            return false;
        if (await _db.NonWorkingDays.AnyAsync(n => n.Date == night && (n.LocationId == null || n.LocationId == employee.LocationId)))
            return false;
        return !await _db.FieldVisits.AnyAsync(v => v.EmployeeId == employee.Id && v.VisitDate == night
                                                    && v.Status != FieldVisitStatus.Cancelled && v.CheckInAtUtc != null);
    }

    private async Task<IActionResult> CheckInAsync(
        Employee employee, Location location, EffectiveShift shift, DateOnly today, DateTime nowUtc, string? ip, string? photoBase64,
        double latitude, double longitude, Guid? clientScanId = null, bool wasOffline = false, DateTime? submittedAtUtc = null,
        bool qrless = false)
    {
        // Judged on the day the record is FILED under, not on the clock's time of day alone: a 23:50
        // start with fifteen minutes of grace is due at 00:05 the next morning, and comparing times
        // of day wrapped that to 00:05 the same evening — so a 23:55 arrival read as late.
        var arrivalStatus = DetermineStatus(today, shift.HoursOn(today).Start, shift.LateThresholdMinutes, nowUtc, _timeZone);
        // An approved hourly leave covering the shift's start moves the hour they were due at (the day's figures say
        // the same — AttendanceCalculator.ApplyHourlyLeave). Asked only when the plain rule would say late, so the
        // ordinary scan pays nothing for it.
        if (arrivalStatus == AttendanceStatus.Late
            && AttendanceCalculator.HourlyLeaveMovedStart(shift, today, await ApprovedHourlyLeavesAsync(employee.Id, today), _timeZone)
                is DateTime dueAfterLeave)
            arrivalStatus = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), _timeZone)
                            > dueAfterLeave.AddMinutes(shift.LateThresholdMinutes)
                ? AttendanceStatus.Late
                : AttendanceStatus.OnTime;

        var record = new AttendanceRecord
        {
            EmployeeId = employee.Id,
            LocationId = location.Id,
            AttendanceDate = today,
            CheckInAtUtc = nowUtc,
            Status = arrivalStatus,
            WasOffline = wasOffline,
            SubmittedAtUtc = wasOffline ? submittedAtUtc : null,
            // SEC-003: the phone's time is CheckInAtUtc above; when the server received it, and what is in doubt about it.
            CheckInReceivedAtUtc = wasOffline ? _offline?.ReceivedAtUtc ?? submittedAtUtc : null,
            CheckInOfflineFlags = wasOffline ? _offline?.Flags ?? OfflineScanFlags.None : OfflineScanFlags.None,
            // The position their scan passed the geofence with — for the dashboard map.
            CheckInLatitude = latitude,
            CheckInLongitude = longitude,
            // How sure the phone was of it, and whether a mock-location app supplied it (see _place).
            CheckInAccuracyMeters = _place.Accuracy,
            CheckInMockLocation = _place.Mock,
        };
        _db.AttendanceRecords.Add(record);
        // Commits with the record or not at all (NotificationOutbox); nothing is written when nobody wants it. Its one
        // read runs on a savepoint while the scan's transaction is open (Faza 1.1, review N1): see LookupGuard.
        var notice = _outbox is null ? null
            : await _outbox.StageAsync(_db, NotificationEventKinds.CheckIn, record, nowUtc, guardLookup: LookupGuard());
        // The idempotency row and the audit line ride in the record's own commit — all three, or none (Faza 1, audit P2-b
        // and P2-c). They were commits of their own after it: when one of them failed, an arrival that WAS saved was
        // answered «Serverdə xəta», or stood without the row that tells its replay it is a replay.
        var ledger = StageLedger(clientScanId, employee.Id, "CheckIn", record, nowUtc);
        var line = StageAudit(employee.Id, AuditEventType.CheckInSuccess, qrless ? "Qrless" : null, ip);
        // In the same commit: a doubtful offline arrival is on «Problemlər» exactly when it is on the books.
        var doubt = StageOfflineDoubt(record, checkOut: false, nowUtc, ip);

        bool saved;
        try
        {
            saved = await SaveCheckInAsync(record, ip);
        }
        catch (DbUpdateException ex) when (notice is not null && _db.Entry(record).State == EntityState.Added
                                           // A lock wait is not the event's fault; retrying would wait it out twice (Faza 1.1, review N5).
                                           && !DbWaits.IsLockTimeout(ex))
        {
            // The save failed outright with the notification event in the same commit. The event gets no say in
            // whether the person is checked in: once more without it, below — and if the check-in cannot be saved on
            // its own either, that failure is thrown, not swallowed.
            saved = false;
        }
        if (!saved && notice is not null && _db.Entry(record).State == EntityState.Added)
        {
            // If the outbox row is what the database refused, that would cost the person their check-in for a
            // notification — so once more without it: a genuine duplicate is refused again, anything the event
            // caused is not.
            _db.Entry(notice).State = EntityState.Detached;
            notice = null;
            saved = await SaveCheckInAsync(record, ip);
            if (saved)
                _logger.LogWarning("Check-in {RecordId}: saved without its notification event", record.Id);
        }
        if (!saved)
        {
            // Concurrent check-in for the same (EmployeeId, AttendanceDate) hit the unique
            // index. Detach the failed insert so the audit write below can persist cleanly.
            _db.Entry(record).State = EntityState.Detached;
            if (notice is not null)
                _db.Entry(notice).State = EntityState.Detached;
            Detach(ledger);
            Detach(line);
            Detach(doubt);
            // What the database refused may be the scan id rather than the day: another request recorded this very scan.
            // The ledger answers that one, with what it did.
            if (await LedgerAnswerAsync(employee.Id, ip) is { } recorded)
                return recorded;
            await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected, "DuplicateCheckIn", ip);
            return Conflict(new { error = "DuplicateCheckIn" });
        }

        // Photo audit — strictly best-effort and AFTER the check-in has been committed, so a storage
        // failure can never block or roll back attendance. The photo is persisted to the DURABLE
        // queue here (one insert); the R2 upload itself runs in PhotoUploadWorker with retries,
        // because 2000 phones at shift start must never wait on object storage for a scan that is
        // already committed — and a deploy or crash must never lose an accepted selfie.
        //
        // Held back in one case: a QR-less check-in by somebody with no reference photo yet. The worker makes THIS
        // photo the reference, and the face check below is what says whether it is fit to be one — so the worker is
        // only told once that check has written its verdict (ReleaseHeldPhotoAsync). Told at once, as before, it
        // loaded the record milliseconds after the scan, long before the verdict, and seeded the reference from a
        // ceiling or a crowd anyway.
        var holdForFaceCheck = qrless && _faceMatch.Enabled && string.IsNullOrEmpty(employee.ReferencePhotoKey);
        // Queued inside the scan's transaction, on a savepoint of its own: committed with the check-in — never a recorded
        // arrival whose accepted selfie was lost between two commits — and when the insert fails, only that savepoint is
        // rolled back and the arrival is committed without it.
        var pendingPhoto = await TryQueueCheckInPhotoAsync(employee, record, photoBase64, holdForFaceCheck);
        var photoAccepted = pendingPhoto is not null;

        // Last before the commit: the note's row is locked from its upsert to the commit, and every scan on the same past
        // day — a crew's offline replays at 08:00 — queues on that lock, so it is held for the commit and nothing else.
        await NoteStaleDayAsync(today);

        // Saved. From here on nothing can change the answer: what follows either succeeds or is left out of it.
        await CommitScanWorkAsync();
        if (notice is not null)
            _outbox!.Hint(_db.CurrentTenantId);
        // The worker has no request to resolve a tenant from, so hand it the one this record was just written under —
        // after the commit, so it never looks for a row it cannot see yet. Losing the hint costs one poll, nothing more.
        if (pendingPhoto is not null && !holdForFaceCheck)
            _photoQueue.HintReady(new PhotoUploadHint(_db.CurrentTenantId, pendingPhoto.Id));

        FaceMatchStatus? faceVerdict = null;
        int? faceScore = null;
        int? openDays = null;
        try
        {
            // With no poster there was no walk to a fixed point, so the selfie is the only anchor left —
            // and an anchor nobody sees does not hold. On a QR-less check-in the face is compared NOW and
            // the verdict goes back to the screen the person is looking at. It is still not a gate: a
            // mismatch is recorded and flagged red for the manager, through the same board flag and
            // warning tools any other flag gets, because a hard block turns one bad photograph into a lost
            // day of pay. The background worker re-runs the same comparison after the upload; one
            // duplicate Rekognition call for the handful of people this applies to is the price of keeping
            // a single code path for the stored verdict.
            if (qrless)
                (faceVerdict, faceScore) = await CompareFaceNowAsync(employee, record, photoAccepted ? photoBase64 : null);
            if (holdForFaceCheck && pendingPhoto is not null)
                await ReleaseHeldPhotoAsync(pendingPhoto);

            // How many PAST days this employee left open (checked in, never out). Those days count as zero
            // hours, so the check-in card can show the running cost — the nudge that breaks the habit
            // without auto-closing anything or asking for a reason.
            openDays = await _db.AttendanceRecords.CountAsync(r =>
                r.EmployeeId == employee.Id && r.AttendanceDate < today
                && r.CheckInAtUtc != null && r.CheckOutAtUtc == null);
        }
        catch (Exception ex)
        {
            // The arrival is committed. A count or a verdict that could not be had is left out of the card; it is never
            // turned into an error for an arrival that was recorded (Faza 1, audit P2-c). The face verdict is still
            // decided — by FaceMatchWorker, after the upload.
            _logger.LogWarning(ex, "Check-in {RecordId} is saved; an after-step failed and was left out of the answer", record.Id);
        }

        return Ok(new
        {
            action = "CheckIn",
            recordId = record.Id,
            status = record.Status.ToString(),
            // Tells the app to prompt for a late-arrival reason (skippable). Uses the employee's own
            // hours when set (EffectiveShiftStart).
            late = record.Status == AttendanceStatus.Late,
            checkInAtUtc = nowUtc,
            // "Accepted for upload" — the actual R2 write happens out-of-band moments later.
            photoStored = photoAccepted,
            openDays,
            // QR-less only (null otherwise): the face verdict, so the screen can say it was checked.
            faceMatch = faceVerdict?.ToString(),
            faceScore
        });
    }

    /// <summary>
    /// The savepoint an optional READ inside the scan's transaction runs on (Faza 1.1, review N1). On PostgreSQL a
    /// statement that fails on the server aborts the whole transaction — swallowing the error does not undo that, and the
    /// check-in's own save then fails with «current transaction is aborted». A savepoint rolled back is the one way to
    /// keep the transaction alive. Null when no transaction is open (committed already, or the in-memory store), where
    /// the read cannot hurt anything but itself.
    /// </summary>
    private Func<Func<Task>, Task<Exception?>>? LookupGuard() =>
        _scanWork is { IsOpen: true } work ? read => work.TryOnSavepointAsync("optional_read", read) : null;

    /// <summary>
    /// Saves a new check-in. False when the day's one open slot (IX_AttendanceRecords_OneOpenPerDay) is taken — a
    /// double tap, or an online scan racing its own offline replay — which the caller answers DuplicateCheckIn.
    ///
    /// One clash is not a duplicate: the slot held by a VOIDED session. A void stamps no check-out, so a session an
    /// admin voided while it was still open keeps the slot, and the index knows nothing about voids. The fixed-shift
    /// scan never gets here — it takes the day's open row, voided or not, as the one to close — but «Elastik qrafik»
    /// rightly does not count a voided row as a session, so it opened a new one and got 23505 on every scan until
    /// midnight: online the phone showed DuplicateCheckIn with a retry that could never work, and an offline replay was
    /// dropped as «already recorded». The person's genuine arrival could not be recorded at all.
    ///
    /// So the voided session is closed at this arrival — it ended, at the latest, when the next one began — and the
    /// insert is tried once more. That check-out adds no hours: everything that computes a day skips voided rows
    /// (DailySummaryService, ReportQueryService.LoadDayRows), and an un-void restores a session that ends where the
    /// next one starts. It is deliberately not closed at the void itself: the fixed-shift scan closes a voided session
    /// with the person's real exit, and an un-void restores that day exactly; a check-out invented at the moment of the
    /// void would have replaced it, and turned the evening scan into «AlreadyCompleted». Postgres only — the in-memory
    /// test store has no filtered unique index, so the tests stand one in with an interceptor.
    /// </summary>
    private async Task<bool> SaveCheckInAsync(AttendanceRecord record, string? ip)
    {
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException ex)
        {
            var violated = Approvals.ChangeRequestDesk.UniqueViolation(ex);
            // Not a unique violation at all: the database FAILED — a dropped connection, a timeout, a full disk. It did
            // not refuse a duplicate. This used to return false like everything else here, the caller answered
            // «DuplicateCheckIn», and a phone replaying an offline scan files that code as "already recorded" and
            // drops the tap (offlineSync.ts): a check-in lost to a moment's database trouble, with nothing anywhere to
            // show for it. Thrown, it reaches the phone as a 5xx — which the replay keeps in its queue and sends again,
            // safely, because the tap carries its own id; and somebody standing at the poster sees an error they can
            // retry, instead of a refusal that is not true.
            if (violated is null)
                throw;
            if (!violated.Contains("OneOpenPerDay"))
                return false;
            var voided = await _db.AttendanceRecords.FirstOrDefaultAsync(r =>
                r.EmployeeId == record.EmployeeId && r.AttendanceDate == record.AttendanceDate
                && r.CheckOutAtUtc == null && r.VoidedAtUtc != null && r.Id != record.Id);
            if (voided is null)
                return false;

            // Never before its own check-in: an offline replay can be older than the session it replaces.
            var arrival = record.CheckInAtUtc!.Value;
            voided.CheckOutAtUtc = voided.CheckInAtUtc is DateTime began && began > arrival ? began : arrival;
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Another tap took the slot in between: an ordinary duplicate after all. The voided row stays as it was.
                _db.Entry(voided).State = EntityState.Detached;
                return false;
            }
            await WriteAuditAsync(record.EmployeeId, AuditEventType.CheckInSuccess, $"VoidedSessionClosed|{voided.Id}", ip);
            return true;
        }
    }

    /// <summary>
    /// How long the request will wait on AWS for the face verdict. The phone gives up at 20 s and files
    /// the tap as "saved offline" — for a check-in that is already committed — so a compare that runs
    /// past this is worse than no compare: the verdict is decided later by the worker, exactly as it is
    /// for a poster scan, and the screen says so instead of blaming the network.
    /// </summary>
    private static readonly TimeSpan FaceCheckBudget = TimeSpan.FromSeconds(6);

    /// <summary>
    /// The same comparison <see cref="FaceMatchWorker"/> makes, done inside the request. Never throws
    /// and never decides anything: it writes the verdict onto the record and hands it back, and the
    /// check-in above has already been committed whatever it says.
    ///
    /// Returns NotChecked when there was nothing to compare (feature off, photo refused by the queue),
    /// and null when the answer is merely LATE — the budget ran out and the worker will write it.
    /// </summary>
    private async Task<(FaceMatchStatus? Status, int? Score)> CompareFaceNowAsync(
        Employee employee, AttendanceRecord record, string? photoBase64)
    {
        // Kept with the photo when it was queued (TryQueueCheckInPhotoAsync): this one is never compared.
        if (record.FaceMatchStatus == FaceMatchStatus.Skipped)
            return (FaceMatchStatus.Skipped, null);
        if (!_faceMatch.Enabled || string.IsNullOrWhiteSpace(photoBase64))
            return (FaceMatchStatus.NotChecked, null);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(FaceCheckBudget);
        var ct = cts.Token;
        try
        {
            var bytes = DecodeImage(photoBase64);
            if (bytes.Length is <= 0 or > 2 * 1024 * 1024)
                return (FaceMatchStatus.NotChecked, null);

            // No reference yet: the upload worker seeds one from this very photo — so this is the one
            // moment to look at what it is seeding. Seventeen of the nineteen people this path is for
            // have no reference at all, and a first selfie of the ceiling would have become the face
            // every later morning is judged against: NoFace on every row, forever, with the fault
            // pinned on the wrong photo. One detection call now, and an unfit photo is simply not
            // promoted (PhotoUploadWorker reads the verdict); the next good one seeds instead.
            if (string.IsNullOrEmpty(employee.ReferencePhotoKey))
            {
                var faces = await _faceMatch.DetectFaceCountAsync(bytes, ct);
                record.FaceMatchStatus = faces switch
                {
                    // -1 is «the service could not say» (an AWS error). It fell into the last arm and was written as
                    // MultiFace — somebody accused of bringing a crowd for a network blip (audit 03.12.2026, P2-7). An
                    // error is not a verdict: the photo worker looks again before promoting anything.
                    < 0 => FaceMatchStatus.Error,
                    0 => FaceMatchStatus.NoFace,
                    1 => FaceMatchStatus.NoReference,
                    _ => FaceMatchStatus.MultiFace,
                };
                await _db.SaveChangesAsync(ct);
                return (record.FaceMatchStatus, null);
            }

            var reference = await _photoStorage.GetBytesAsync(employee.ReferencePhotoKey, ct);
            var outcome = await _faceMatch.CompareAsync(reference, bytes, ct);
            record.FaceMatchScore = outcome.Status is FaceMatchStatus.NoFace or FaceMatchStatus.Error
                ? null
                : outcome.Score;
            record.FaceMatchStatus = outcome.Status;
            await _db.SaveChangesAsync(ct);
            return (outcome.Status, record.FaceMatchScore);
        }
        catch (OperationCanceledException)
        {
            // Out of budget (or the phone hung up). The record keeps NotChecked; the worker decides.
            _logger.LogInformation("Face check in request: past budget for record {RecordId}, left to the worker", record.Id);
            return (null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Face check in request: failed for record {RecordId}", record.Id);
            return (FaceMatchStatus.Error, null);
        }
    }

    // How many photos may sit in the durable queue at once before new ones are refused: ~180MB of
    // bytea at the observed 45KB/photo — a full 2000-employee morning through an outage fits twice
    // over, and the cap is what keeps a week-long outage from eating the disk.
    private const int MaxPendingPhotos = 4000;

    // How long a held photo (see CheckInAsync) waits if the request never releases it — a crash or a deploy in the
    // middle of the face check. Comfortably past FaceCheckBudget, so by then the verdict is written or never will be;
    // the poller then uploads it like any other row.
    private static readonly TimeSpan HeldPhotoGrace = TimeSpan.FromSeconds(30);

    // Validates the check-in selfie and persists it to the DURABLE upload queue (PendingPhotoUploads);
    // PhotoUploadWorker uploads it with retry/backoff, seeds the reference selfie when none exists
    // yet, and queues the face match. Never throws: any failure is logged and swallowed so check-in
    // still succeeds. Returns the queued row when the photo was accepted (= safely persisted, not yet
    // uploaded), null otherwise. A held photo is queued but not yet handed to the worker.
    private async Task<PendingPhotoUpload?> TryQueueCheckInPhotoAsync(
        Employee employee, AttendanceRecord record, string? photoBase64, bool hold)
    {
        if (string.IsNullOrWhiteSpace(photoBase64))
            return null;

        PendingPhotoUpload? pending = null;
        try
        {
            var bytes = DecodeImage(photoBase64);
            // Sanity bound: the client sends ~30–60 KB WebP. Reject empty or absurdly large payloads.
            if (bytes.Length == 0 || bytes.Length > 2 * 1024 * 1024)
            {
                _logger.LogWarning(
                    "Photo audit: skipping check-in photo for employee {EmployeeId} (decoded {Bytes} bytes)", employee.Id, bytes.Length);
                return null;
            }

            // Disk guard: past the cap the NEW photo is refused (counted + logged, never silent).
            // PendingApprox is -1 until the worker's first reconcile — treated as "no data, allow".
            if (_photoQueue.PendingApprox >= MaxPendingPhotos)
            {
                _photoQueue.MarkDropped();
                _logger.LogWarning(
                    "Photo audit: durable queue at cap ({Cap}), dropping check-in photo for record {RecordId}",
                    MaxPendingPhotos, record.Id);
                return null;
            }

            pending = new PendingPhotoUpload
            {
                RecordId = record.Id,
                EmployeeId = employee.Id,
                Bytes = bytes,
                NextAttemptUtc = hold ? DateTime.UtcNow + HeldPhotoGrace : DateTime.UtcNow,
            };
            _db.PendingPhotoUploads.Add(pending);
            // Not to be compared (FaceConsent): written with the photo, in the same save, so there is no moment at which a
            // worker can read this photo as one still to be compared.
            if (!FaceConsent.MayCompare(Request, employee))
                record.FaceMatchStatus = FaceMatchStatus.Skipped;
            await _db.SaveChangesAsync();
            _photoQueue.MarkEnqueued();
            _photoQueue.PendingDelta(+1);
            // The worker is told by the caller once the scan's transaction is committed (CheckInAsync).
            return pending;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Photo audit: failed to queue check-in photo for employee {EmployeeId}, record {RecordId}", employee.Id, record.Id);
            // The row that would not save must not stay behind as a pending insert: the very next save in this request
            // — the audit line of a check-in that IS committed — would try it again, fail the same way, and answer 500
            // for an arrival that was recorded. "Never throws" has to hold for what this leaves in the context too.
            if (pending is not null && _db.Entry(pending).State == EntityState.Added)
                _db.Entry(pending).State = EntityState.Detached;
            // «Not compared» is said of a photo, and this check-in has none.
            if (record.FaceMatchStatus == FaceMatchStatus.Skipped)
                record.FaceMatchStatus = FaceMatchStatus.NotChecked;
            return null;
        }
    }

    /// <summary>
    /// Hands a held photo to the worker once the face check has written its verdict. Never throws: if this fails the
    /// row is still safe in the table, and the poller uploads it once its held time has passed.
    /// </summary>
    private async Task ReleaseHeldPhotoAsync(PendingPhotoUpload pending)
    {
        try
        {
            pending.NextAttemptUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            _photoQueue.HintReady(new PhotoUploadHint(_db.CurrentTenantId, pending.Id));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Photo audit: held photo {PendingId} not released; the poller will take it", pending.Id);
        }
    }

    // Accepts a data URL ("data:image/webp;base64,AAAA…") or a bare base64 string.
    private static byte[] DecodeImage(string input)
    {
        var comma = input.IndexOf(',');
        var b64 = input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0
            ? input[(comma + 1)..]
            : input;
        try
        {
            return Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            return Array.Empty<byte>();
        }
    }

    private async Task<IActionResult> CheckOutAsync(
        AttendanceRecord record, Employee employee, Location location, EffectiveShift shift, DateTime nowUtc, string? ip,
        Guid? clientScanId = null, bool wasOffline = false, DateTime? submittedAtUtc = null)
    {
        // 08.12.2026 (the owner's item 3): a scan never closes a stretch into more than a hand-typed one may be
        // (ManualTimeRules.MaxSpan — a 24-hour duty and four hours of handover). Every fixed-shift close comes through
        // here, so this is the one place: the time is kept beside the open stretch for a person (DeferCheckOutAsync).
        if (record.CheckInAtUtc is DateTime began && nowUtc - began > ManualTimeRules.MaxSpan)
            return await DeferCheckOutAsync(record, employee, nowUtc, ip, clientScanId,
                submittedAtUtc ?? _clock.GetUtcNow().UtcDateTime, "OverMaxSpan");

        record.CheckOutAtUtc = nowUtc;
        // How sure the phone was of where it stood when it left, and whether a mock-location app supplied it (_place).
        record.CheckOutAccuracyMeters = _place.Accuracy;
        record.CheckOutMockLocation = _place.Mock;
        // OR-in the offline flag: a record is "offline" if EITHER its check-in or check-out was.
        if (wasOffline)
        {
            record.WasOffline = true;
            record.SubmittedAtUtc = submittedAtUtc;
        }
        // SEC-003: this side's own received time and doubts — the check-in's stay as they were. Written on EVERY check-out,
        // online ones too: a record whose earlier check-out was cleared must not lend that scan's receipt and doubts to
        // this one.
        record.CheckOutReceivedAtUtc = wasOffline ? _offline?.ReceivedAtUtc ?? submittedAtUtc : null;
        record.CheckOutOfflineFlags = wasOffline ? _offline?.Flags ?? OfflineScanFlags.None : OfflineScanFlags.None;
        // «Çıxış selfisi» (TenantFeatures.ExitFaceCheck): where the company has it on, the check-out carries its own selfie
        // or the phone's reason for having none, written in this same row update. Whatever became of the camera, the
        // check-out is saved exactly as it always was; the face is judged later, out of band (CheckOutPhotoWorker).
        var exit = await ExitPhotoAsync(employee);
        if (exit.Applies)
        {
            // Without the person's agreement (FaceConsent) the selfie is kept and not compared; a missing one is NotChecked
            // with its reason, as ever.
            record.CheckOutFaceMatchStatus = exit.Bytes is not null && !FaceConsent.MayCompare(Request, employee)
                ? FaceMatchStatus.Skipped
                : FaceMatchStatus.NotChecked;
            record.CheckOutFaceMatchScore = null;
            record.CheckOutPhotoKey = null;
            record.CheckOutPhotoTakenAtUtc = null;
            record.CheckOutPhotoMissing = exit.Bytes is null ? exit.Missing : null;
        }
        // Commits with the check-out (NotificationOutbox); nothing is written when nobody wants it. Its read on a savepoint,
        // as the check-in's (LookupGuard).
        var notice = _outbox is null ? null
            : await _outbox.StageAsync(_db, NotificationEventKinds.CheckOut, record, nowUtc, guardLookup: LookupGuard());
        // With the check-out, in its commit: the idempotency row and the audit line (Faza 1 — see CheckInAsync).
        var ledger = StageLedger(clientScanId, employee.Id, "CheckOut", record, nowUtc);
        var line = StageAudit(employee.Id, AuditEventType.CheckOutSuccess, null, ip);
        var doubt = StageOfflineDoubt(record, checkOut: true, nowUtc, ip);
        // An early exit kept beside this stretch unconfirmed (KeptScan — EarlyExitUnconfirmed) is NOT settled by this
        // close: a later scan may be the real end (the tap was a retry) or the person coming BACK after a real early exit
        // (then this «exit» is their return). Only a person can tell — the kept scan waits on «Problemlər» with the
        // stretch as it now stands (independent review, 08.12.2026 round 2).
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ledger is not null
                                           && Approvals.ChangeRequestDesk.UniqueViolation(ex) is { } index
                                           && index.Contains(nameof(AppDbContext.ProcessedScans)))
        {
            // Faza 1.1, review N3: the scan id was recorded by ANOTHER request between this scan's ledger read and this save
            // — another person's (a different lock), so never a replay of this check-out. Answered as the check-in answers
            // it, by the ledger (ClientScanIdConflict), and nothing of this check-out is kept. It used to be a 500, and the
            // phone's retry then got the conflict anyway.
            var entry = _db.Entry(record);
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
            Detach(notice);
            Detach(ledger);
            Detach(line);
            Detach(doubt);
            if (await LedgerAnswerAsync(employee.Id, ip) is { } answered)
                return answered;
            throw;
        }
        catch (DbUpdateException ex) when (notice is not null && !DbWaits.IsLockTimeout(ex))
        {
            // The check-out must never depend on its notification: without the event the save is what it always was.
            // (A lock wait is not the event's fault, and a retry would wait it out twice: it goes up as «busy».)
            _logger.LogWarning(ex, "Check-out {RecordId}: saved without its notification event", record.Id);
            _db.Entry(notice).State = EntityState.Detached;
            notice = null;
            await _db.SaveChangesAsync();
        }

        // The exit selfie goes into its durable queue in this transaction, on a savepoint of its own — committed with the
        // check-out, or recorded as missing (NotStored) with the check-out still standing.
        var exitStored = exit.Bytes is not null && await TryQueueCheckOutPhotoAsync(employee, record, exit.Bytes);

        await NoteStaleDayAsync(record.AttendanceDate);

        // Saved: nothing after this changes the answer.
        await CommitScanWorkAsync();
        if (notice is not null)
            _outbox!.Hint(_db.CurrentTenantId);

        return Ok(new
        {
            action = "CheckOut",
            recordId = record.Id,
            // When the stretch being closed began — so the phone can say «N saat işlədiniz» from this
            // reply. It used to fetch the person's whole history to work that out, a second round
            // trip between the scan and the green card.
            checkInAtUtc = record.CheckInAtUtc,
            checkOutAtUtc = nowUtc,
            // Tells the app to prompt for an early-departure reason (skippable).
            earlyDeparture = await EarlyDepartureAsync(record, shift, nowUtc),
            // «Elastik qrafik»: the phone's card then does not say «Sabaha qədər!» — another session may start today.
            flexible = shift.IsFlexible,
            // The exit face check: null where it does not apply; otherwise whether the selfie was kept for the check
            // (false = recorded as missing, with its reason, for the manager to see).
            exitPhotoStored = exit.Applies ? exitStored : (bool?)null,
        });
    }

    // How many exit selfies may wait at once in one company before a new one is refused — and recorded as missing: about
    // 100 MB of bytea at the observed 50 KB, a morning's check-outs through a storage outage many times over.
    private const int MaxPendingCheckOutPhotos = 2000;

    /// <summary>
    /// What this check-out's exit selfie is: whether the check applies — the company has it on, and the person is not
    /// exempt from photos — and then either the validated photo or the reason there is none. Whether the company has the
    /// module comes from CompanySwitches: a «no» is kept for 30 seconds, so a company without the module pays no read of its
    /// own on every check-out; a «yes» is read every time, so a module switched off is obeyed by the next check-out on every
    /// server, not only the one the operator's switch ran on. The read runs on a savepoint while the scan's transaction is
    /// open (LookupGuard): a read that fails costs this one exit check, never the check-out.
    /// </summary>
    private async Task<(bool Applies, byte[]? Bytes, string? Missing)> ExitPhotoAsync(Employee employee)
    {
        if (employee.PhotoExempt)
            return (false, null, null);

        var (on, failed) = await CompanySwitches.IsOnAsync(
            _db, _cache, TenantFeatures.ExitFaceCheck, LookupGuard() ?? GuardedAsync);
        if (failed is not null)
        {
            _logger.LogWarning(failed, "Check-out: the company's switches could not be read; no exit face check this time");
            return (false, null, null);
        }
        if (!on)
            return (false, null, null);

        if (string.IsNullOrWhiteSpace(_exitAsk.Photo))
            return (true, null, ExitPhotoMissing.FromClient(_exitAsk.Reason));
        // A photograph by its first bytes and its size, as a site visit's selfie is held to: anything else is not stored,
        // not sent to storage as a JPEG and not offered to the face service seven times — the check-out reads «invalid».
        var bytes = DecodeImage(_exitAsk.Photo);
        return bytes.Length is >= SiteVisits.SiteVisitRules.PhotoMinBytes and <= SiteVisits.SiteVisitRules.PhotoMaxBytes
               && SiteVisits.SiteVisitRules.LooksLikeImage(bytes)
            ? (true, bytes, null)
            : (true, null, ExitPhotoMissing.Invalid);
    }

    /// <summary>
    /// Keeps the exit selfie for CheckOutPhotoWorker, in the check-out's transaction on a savepoint of its own. Never
    /// throws: a selfie that cannot be kept — the company's queue at its cap, the write refused — is recorded as missing
    /// (NotStored) and the check-out stands. A check-out undone and made again brings its new selfie to the row the first
    /// one left, never a second row.
    /// </summary>
    private async Task<bool> TryQueueCheckOutPhotoAsync(Employee employee, AttendanceRecord record, byte[] bytes)
    {
        PendingCheckOutPhoto? row = null;
        var added = false;
        async Task Queue()
        {
            if (await _db.PendingCheckOutPhotos.CountAsync() >= MaxPendingCheckOutPhotos)
                throw new InvalidOperationException($"The exit selfie queue is at its cap ({MaxPendingCheckOutPhotos})");
            row = await _db.PendingCheckOutPhotos.FirstOrDefaultAsync(p => p.RecordId == record.Id);
            if (row is null)
            {
                row = new PendingCheckOutPhoto { RecordId = record.Id, EmployeeId = employee.Id };
                _db.PendingCheckOutPhotos.Add(row);
                added = true;
            }
            row.Bytes = bytes;
            row.Attempts = 0;
            row.UploadedAtUtc = null;
            row.NextAttemptUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        var failed = _scanWork is { } work ? await work.TryOnSavepointAsync("exit_photo", Queue) : await GuardedAsync(Queue);
        if (failed is null)
            return true;

        _logger.LogWarning(failed, "Check-out {RecordId}: the exit selfie could not be kept; recorded as missing", record.Id);
        // Nothing of the refused write may stay behind as a pending change: the next save in this request would try it
        // again and fail the same way.
        if (row is not null)
        {
            var entry = _db.Entry(row);
            if (added)
            {
                entry.State = EntityState.Detached;
            }
            else
            {
                entry.CurrentValues.SetValues(entry.OriginalValues);
                entry.State = EntityState.Unchanged;
            }
        }
        record.CheckOutPhotoMissing = ExitPhotoMissing.NotStored;
        record.CheckOutFaceMatchStatus = FaceMatchStatus.NotChecked;
        Task SaveMissing() => _db.SaveChangesAsync();
        var unsaved = _scanWork is { } again
            ? await again.TryOnSavepointAsync("exit_photo_missing", SaveMissing)
            : await GuardedAsync(SaveMissing);
        if (unsaved is not null)
        {
            // The check-out is saved; its exit check reads «no verdict yet» with no photo — said in the log, loudly.
            var missing = _db.Entry(record).Property(r => r.CheckOutPhotoMissing);
            missing.CurrentValue = missing.OriginalValue;
            missing.IsModified = false;
            var verdict = _db.Entry(record).Property(r => r.CheckOutFaceMatchStatus);
            verdict.CurrentValue = verdict.OriginalValue;
            verdict.IsModified = false;
            _logger.LogError(unsaved, "Check-out {RecordId}: the missing exit selfie could not be recorded either", record.Id);
        }
        return false;
    }

    /// <summary>
    /// The scan would close <paramref name="record"/>, but it may not decide that by itself (08.12.2026, the owner's item 3):
    /// the stretch would run past the hand-typed limit (<paramref name="why"/> = OverMaxSpan), or the scan came after noon,
    /// past last night's handover margin, and may as well be an arrival (AfterHandover). Nothing is refused, and nothing is
    /// closed or opened on a guess. The scan's time is kept beside the open stretch (AttendanceReview.CheckOutDeferred) —
    /// which stays on «Çıxışı unudulan günlər» like any forgotten check-out and is listed on «Problemlər» — and the phone
    /// is told the scan was recorded and the time will be confirmed by a person (docs/dat-001-skan-28-saat-plani.md §5).
    ///
    /// The FIRST time proposed stays: a «did it work?» retry must not replace the real exit. Every one is in the audit log,
    /// and the ledger keeps each scan for 31 days and answers a replay of it with the same «recorded» (CheckOutDeferred
    /// fits ProcessedScans.RecordedAction's 16 characters exactly).
    /// </summary>
    private async Task<IActionResult> DeferCheckOutAsync(
        AttendanceRecord record, Employee employee, DateTime nowUtc, string? ip, Guid? clientScanId, DateTime serverNow,
        string why)
    {
        var waiting = record.ReviewReason == AttendanceReview.CheckOutDeferred
                      && record.ReviewResolvedAtUtc is null && record.ProposedCheckOutAtUtc is not null;
        if (!waiting)
        {
            record.ReviewReason = AttendanceReview.CheckOutDeferred;
            record.ReviewRaisedAtUtc = serverNow;
            record.ProposedCheckOutAtUtc = nowUtc;
            record.ProposedCheckOutScanId = clientScanId;
            record.ReviewResolvedAtUtc = null;
            record.ReviewResolvedByEmployeeId = null;
        }
        // The first time proposed stays — but a LATER scan may be the real exit, and the review shows only the first. So
        // each further one is kept too (KeptScan — DeferredAgain, 08.12.2026, round 2): every candidate time is in front of
        // the person who decides, not only in the audit log. Every NEW scan, minutes after the last one too (independent
        // audit 09.12.2026, RQ-08); the same scan sent again is answered by the ledger before it reaches here.
        // The FIRST one is kept as well (CheckOutDeferred, AUD-22): the review holds its time, the kept row what it
        // carried — the selfie when one was sent, the position, its accuracy, the mock-location mark, the offline marks —
        // so the first candidate reaches the person deciding with the same evidence as a later one. The answer is the
        // same 200 «CheckOutDeferred» older phones read.
        // Within the person's budget (YENİ-1): at the window's limit this throws before anything is saved, and the scan —
        // this deferral too — is answered «try again later», never «recorded» (Scan's KeptScanLimitException).
        KeptScan? another = null;
        string? photoNotKept = null;
        if (_scan is not null)
            (another, photoNotKept) = await StageKeptScanAsync(
                waiting ? KeptScanReason.DeferredAgain : KeptScanReason.CheckOutDeferred, record, nowUtc);
        var span = record.CheckInAtUtc is DateTime began ? nowUtc - began : TimeSpan.Zero;
        var ledger = StageLedger(clientScanId, employee.Id, AttendanceReview.CheckOutDeferred, record, nowUtc);
        var line = StageAudit(employee.Id, AuditEventType.CheckOutDeferred,
            $"CheckOutDeferred|{why}|record {record.Id}|{record.AttendanceDate:yyyy-MM-dd} giriş {record.CheckInAtUtc:yyyy-MM-dd HH:mm} UTC"
            + $"|skan {nowUtc:yyyy-MM-dd HH:mm} UTC|{(int)span.TotalHours} saat {span.Minutes} dəq"
            + (_offline is { } off ? $"|oflayn, server {off.ReceivedAtUtc:yyyy-MM-dd HH:mm} UTC, {off.Flags}" : "")
            + (waiting ? "|əvvəlki təklif saxlanıldı" : "") + PhotoNotKeptNote(photoNotKept), ip);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ledger is not null
                                           && Approvals.ChangeRequestDesk.UniqueViolation(ex) is { } index
                                           && (index.Contains(nameof(AppDbContext.ProcessedScans))
                                               || index.Contains(nameof(AppDbContext.KeptScans))))
        {
            // The scan id was recorded by ANOTHER request between this scan's ledger read and this save — the same answer
            // the check-out gives (CheckOutAsync), and nothing of this deferral is kept.
            var entry = _db.Entry(record);
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
            Detach(another);
            Detach(ledger);
            Detach(line);
            if (await LedgerAnswerAsync(employee.Id, ip) is { } answered)
                return answered;
            throw;
        }
        await CommitScanWorkAsync();
        _keptPhotoNotKept = photoNotKept;

        return Ok(new
        {
            action = AttendanceReview.CheckOutDeferred,
            recordId = record.Id,
            checkInAtUtc = record.CheckInAtUtc,
            // What this scan was, and the time a person will look at first.
            scanAtUtc = nowUtc,
            proposedCheckOutAtUtc = record.ProposedCheckOutAtUtc,
        });
    }

    /// <summary>
    /// Sets a stray open morning aside (08.12.2026, the owner's item 1) — see the call. Closed at its own check-in: zero
    /// hours, and the day's one open slot (IX_AttendanceRecords_OneOpenPerDay) free for the evening's arrival. Not closed at
    /// the evening's time, which is the very error the rule exists for (hours spent asleep at home). A system void
    /// (VoidedByEmployeeId null), so every computation skips it as they skipped the deleted row; on the review list with
    /// the evening's time, the latest its real end can have been. An admin's void already on it stays as it was.
    /// </summary>
    private static void ParkStrayMorning(AttendanceRecord record, DateTime eveningUtc, DateTime serverNow)
    {
        record.CheckOutAtUtc = record.CheckInAtUtc;
        if (record.VoidedAtUtc is not null)
            return;
        record.VoidedAtUtc = serverNow;
        record.VoidedByEmployeeId = null;
        record.VoidReason = AttendanceReview.ParkedVoidReason;
        record.ReviewReason = AttendanceReview.MorningParked;
        record.ReviewRaisedAtUtc = serverNow;
        record.ProposedCheckOutAtUtc = eveningUtc;
        record.ProposedCheckOutScanId = null;
        record.ReviewResolvedAtUtc = null;
        record.ReviewResolvedByEmployeeId = null;
    }

    /// <summary>
    /// A scan landed on a day that is already summarised — an offline one sent late, or a night's
    /// check-out in the morning. Ask for that day's stored summary to be rebuilt, or the tabel and the
    /// payroll keep reading it as it was at 00:30. See <see cref="ISummaryRebuildQueue"/>.
    ///
    /// Durable since Faza 1 (04.12.2026, audit P2-h). The request lived only in memory, and a deploy or a restart in
    /// the seconds before its rebuild lost it: the day stayed Qayıb with the record on the books. It is now ALSO a
    /// <see cref="PendingSummaryRebuild"/> note, written in the scan's own transaction — the same note a plan change
    /// leaves, which SummaryRebuildWorker sweeps until the day is rebuilt. On a savepoint of its own: a note that cannot
    /// be written never costs the scan (the in-memory request still rebuilds the day). An existing note is touched, so a
    /// rebuild that began before this scan does not clear it (PlanRebuilds.RunAsync).
    /// </summary>
    private async Task NoteStaleDayAsync(DateOnly date)
    {
        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone));
        if (date >= localToday)
            return;
        var tenantId = _db.CurrentTenantId;

        Exception? failed;
        if (_db.Database.IsNpgsql())
        {
            // The stamp is touched, the attempt count is not (Faza 1.1, review N6): resetting it let a day whose rebuild
            // always fails be retried for ever, never reaching the «GAVE UP» alarm, as long as late scans kept landing on it.
            Task Upsert() => _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "PendingSummaryRebuilds" ("Id", "TenantId", "Date", "RequestedAtUtc", "Attempts")
                VALUES ({Guid.NewGuid()}, {tenantId}, {date}, {nowUtc}, 0)
                ON CONFLICT ("TenantId", "Date") DO UPDATE SET "RequestedAtUtc" = EXCLUDED."RequestedAtUtc"
                """);
            failed = _scanWork is { } work
                ? await work.TryOnSavepointAsync("stale_day", Upsert)
                : await GuardedAsync(Upsert);
        }
        else
        {
            failed = await GuardedAsync(async () =>
            {
                var note = await _db.PendingSummaryRebuilds.FirstOrDefaultAsync(r => r.Date == date);
                if (note is null)
                    _db.PendingSummaryRebuilds.Add(new PendingSummaryRebuild { Date = date, RequestedAtUtc = nowUtc });
                else
                    note.RequestedAtUtc = nowUtc;
                await _db.SaveChangesAsync();
            });
        }
        if (failed is not null)
            _logger.LogWarning(failed, "Stale day {Date}: the durable note could not be written; the in-memory request still rebuilds it", date);

        _summaryRebuild?.Request(tenantId, date);
    }

    private static async Task<Exception?> GuardedAsync(Func<Task> work)
    {
        try
        {
            await work();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// The answer for a scan id this server has already recorded: what the first send did — «AlreadyRecorded» with its
    /// action and time, so a phone whose answer was lost learns what happened — or, when the id comes back with another
    /// person or another scan, a refusal by name («ClientScanIdConflict»), never «recorded» for a tap that recorded
    /// nothing of theirs. Null when the id is new, or the scan carries none. The lookup is the company's own: the ledger
    /// is tenant-filtered like everything else (Faza 1, audit P2-d).
    /// </summary>
    private async Task<IActionResult?> LedgerAnswerAsync(Guid employeeId, string? ip)
    {
        if (_ledger.Id is not Guid id)
            return null;
        var row = await _db.ProcessedScans.AsNoTracking().FirstOrDefaultAsync(p => p.ClientScanId == id);
        if (row is null)
            return null;
        // A row written before 04.12.2026 carries no digest: it is answered by the person alone, as it always was.
        if (row.EmployeeId != employeeId || (row.RequestHash is not null && row.RequestHash != _ledger.Hash))
        {
            await WriteAuditAsync(employeeId, AuditEventType.CheckInRejected, "ClientScanIdConflict", ip);
            return Conflict(new { error = "ClientScanIdConflict" });
        }
        return Ok(new
        {
            action = "AlreadyRecorded",
            alreadyProcessed = true,
            recordedAction = row.RecordedAction,
            recordedAtUtc = row.RecordedAtUtc,
        });
    }

    /// <summary>What a scan asked for, as the ledger compares it: the poster's code and the device. Not the position or the
    /// photo — a replay sends those again exactly as they were, and they say nothing about WHICH scan this is.</summary>
    private static string LedgerHash(ScanRequest request) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{request.QrToken ?? ""}\n{request.DeviceFingerprint}"))).ToLowerInvariant();

    /// <summary>Adds the idempotency row for this scan to the save that writes its record (not saved here).</summary>
    private ProcessedScan? StageLedger(Guid? clientScanId, Guid employeeId, string action, AttendanceRecord record, DateTime atUtc)
        => StageLedgerRow(clientScanId, employeeId, action, record.Id, atUtc);

    /// <summary>The ledger row itself — for a scan that wrote a record, or one kept beside a record or none
    /// (KeepScanAsync).</summary>
    private ProcessedScan? StageLedgerRow(Guid? clientScanId, Guid employeeId, string action, Guid? recordId, DateTime atUtc)
    {
        if (clientScanId is not Guid id)
            return null;
        var row = new ProcessedScan
        {
            ClientScanId = id,
            EmployeeId = employeeId,
            RecordedAction = action,
            RecordId = recordId,
            RecordedAtUtc = atUtc,
            RequestHash = _ledger.Hash,
            // When the SERVER took it — the clock this controller reads (TimeProvider.System in production, so the same as
            // the constructor's default). SEC-003 reads it as «this person's phone was online then» (OnlineSinceScan).
            ProcessedAtUtc = _clock.GetUtcNow().UtcDateTime,
        };
        _db.ProcessedScans.Add(row);
        return row;
    }

    /// <summary>
    /// SEC-003: weighs an offline scan's phone time (OfflineScanRules). The one thing it asks the database — did another
    /// scan of this person reach the server after this scan's time, long before this one? — is optional, so it runs on
    /// the scan's savepoint (LookupGuard): a read that fails costs the mark, never the check-in.
    /// </summary>
    private async Task<OfflineAssessment> AssessOfflineAsync(
        Guid employeeId, ScanRequest request, DateTime scanAtUtc, DateTime receivedAtUtc)
    {
        DateTime? otherScan = null;
        var (from, to) = OfflineScanRules.OnlineEvidenceWindow(scanAtUtc, receivedAtUtc);
        if (from < to)
        {
            var thisScan = request.ClientScanId;
            var ct = HttpContext.RequestAborted;
            // ONLINE evidence only: a scan timed when it reached the server (its recorded time within the clock tolerance of
            // its receipt). Another scan from the same queue — sent by a drain that stopped halfway and went on later — was
            // timed by the phone long before it arrived and proves nothing about the phone being online.
            var tolerance = OfflineScanRules.ClockTolerance;
            async Task Ask() => otherScan = await _db.ProcessedScans.AsNoTracking()
                .Where(p => p.EmployeeId == employeeId && p.ProcessedAtUtc > from && p.ProcessedAtUtc < to
                            && p.RecordedAtUtc != null && p.RecordedAtUtc >= p.ProcessedAtUtc - tolerance
                            && (thisScan == null || p.ClientScanId != thisScan.Value))
                .OrderBy(p => p.ProcessedAtUtc)
                .Select(p => (DateTime?)p.ProcessedAtUtc)
                .FirstOrDefaultAsync(ct);
            Exception? failed = null;
            if (LookupGuard() is { } guard)
                failed = await guard(Ask);
            else
            {
                try { await Ask(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { failed = ex; }
            }
            if (failed is not null)
                _logger.LogWarning(failed, "Offline scan: could not look for later scans of {EmployeeId}; not marked for it", employeeId);
        }

        var flags = OfflineScanRules.Assess(scanAtUtc, receivedAtUtc,
            AsUtc(request.ClientSentAtUtc), AsUtc(request.LastServerTimeUtc), otherScan);
        if (flags != OfflineScanFlags.None)
            _logger.LogInformation("Offline scan of {EmployeeId} at {ScanAt:o} received {ReceivedAt:o}: {Flags}",
                employeeId, scanAtUtc, receivedAtUtc, flags);
        return new OfflineAssessment(receivedAtUtc, flags);
    }

    /// <summary>A time the phone stated, as UTC. The app sends ISO strings with «Z»; one sent with an offset binds as Local
    /// and is converted, not relabelled.</summary>
    private static DateTime? AsUtc(DateTime? t) => t is DateTime v
        ? v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc)
        : null;

    /// <summary>
    /// SEC-003: when this request is a doubtful offline scan, re-opens the record's review (a doubtful side arrived that
    /// nobody has looked at) and stages the «OfflineSuspicious» line for «Problemlər» into the record's own save. Null —
    /// nothing staged — for an online scan and an ordinary offline one.
    /// </summary>
    private AuditLog? StageOfflineDoubt(AttendanceRecord record, bool checkOut, DateTime scanAtUtc, string? ip)
    {
        if (_offline is not { Flags: not OfflineScanFlags.None } doubt)
            return null;
        record.OfflineReviewedAtUtc = null;
        record.OfflineReviewedByEmployeeId = null;
        return StageAudit(record.EmployeeId, AuditEventType.OfflineScanSuspicious,
            "OfflineSuspicious|" + OfflineScanRules.Describe(
                checkOut, record.AttendanceDate, scanAtUtc, doubt.ReceivedAtUtc, doubt.Flags, _timeZone), ip);
    }

    /// <summary>Adds an audit line to the next save (not saved here).</summary>
    private AuditLog StageAudit(Guid? employeeId, AuditEventType eventType, string? reason, string? ip)
    {
        var line = new AuditLog { EmployeeId = employeeId, EventType = eventType, Reason = reason, IpAddress = ip };
        _db.AuditLogs.Add(line);
        return line;
    }

    private void Detach(object? entity)
    {
        if (entity is not null && _db.Entry(entity).State == EntityState.Added)
            _db.Entry(entity).State = EntityState.Detached;
    }

    /// <summary>Commits the scan's transaction once its record is saved (see ScanUnitOfWork); a no-op outside a scan.</summary>
    private Task CommitScanWorkAsync() => _scanWork?.CommitAsync() ?? Task.CompletedTask;

    /// <summary>
    /// The hours that apply to this employee ON THIS DATE: the shift they covered that day if an
    /// «əvəzləmə» says so, else their assigned shift ("növbə"), else their own WorkStart/WorkEnd, else
    /// the location's. The rule itself lives in
    /// <see cref="EffectiveShift.Resolve(Employee, Schedule?, Location)"/> — the scan must judge a day
    /// exactly the way the reports later will, so neither side is allowed its own copy of it.
    ///
    /// The DATE is not decoration. A cover shift belongs to one day, and the morning scan that closes
    /// a night has to ask about the night BEFORE — see the overnight branch in Scan, which resolves
    /// yesterday rather than reusing today's answer.
    /// </summary>
    internal async Task<EffectiveShift> ResolveShiftAsync(Employee employee, Location location, DateOnly date)
    {
        var schedule = await ShiftResolver.ScheduleOnAsync(_db, employee.Id, employee.ScheduleId, date, HttpContext.RequestAborted);
        return EffectiveShift.Resolve(employee, schedule, location);
    }

    /// <summary>
    /// OnTime unless the instant is past <paramref name="attendanceDate"/>'s shift start + late threshold —
    /// measured on the calendar, not on the time of day. The two agree whenever start + threshold stays inside
    /// the day; when it does not (23:50 + 15 is 00:05 TOMORROW) only this is right, and an arrival filed under
    /// the night it belongs to may be made after midnight. The ONE lateness verdict: the scan, an admin's edit,
    /// a hand-written day and an approved self-correction all ask it. Internal so AdminAttendanceController can.
    /// </summary>
    internal static AttendanceStatus DetermineStatus(
        DateOnly attendanceDate, TimeOnly shiftStart, int lateThresholdMinutes, DateTime nowUtc, TimeZoneInfo timeZone)
    {
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), timeZone);
        var due = attendanceDate.ToDateTime(shiftStart).AddMinutes(lateThresholdMinutes);
        return nowLocal > due ? AttendanceStatus.Late : AttendanceStatus.OnTime;
    }

    /// <summary>
    /// The check-out card's «Tez çıxdınız». An approved hourly leave covering the shift's END moves the moment the person
    /// was free to go to the leave's start — asked only when the plain rule would say early.
    /// </summary>
    private async Task<bool> EarlyDepartureAsync(AttendanceRecord record, EffectiveShift shift, DateTime nowUtc)
    {
        if (!IsEarlyDeparture(shift.HoursOn(record.AttendanceDate).End, shift.LateThresholdMinutes, nowUtc, _timeZone))
            return false;
        var freeFrom = AttendanceCalculator.HourlyLeaveMovedEnd(
            shift, record.AttendanceDate, await ApprovedHourlyLeavesAsync(record.EmployeeId, record.AttendanceDate), _timeZone);
        if (freeFrom is not DateTime free)
            return true;
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), _timeZone);
        return nowLocal < free.AddMinutes(-shift.LateThresholdMinutes);
    }

    private async Task<List<AttendanceCalculator.HourlyLeaveSpan>> ApprovedHourlyLeavesAsync(Guid employeeId, DateOnly date) =>
        await _db.HourlyLeaves.AsNoTracking()
            .Where(h => h.EmployeeId == employeeId && h.Date == date && h.Status == HourlyLeaveStatus.Approved)
            .Select(h => new AttendanceCalculator.HourlyLeaveSpan(h.StartsAtUtc, h.EndsAtUtc, h.IsPaid))
            .ToListAsync(HttpContext.RequestAborted);

    /// <summary>True when the check-out is more than lateThreshold minutes before shiftEnd — the same
    /// grace as late arrival, applied to early departure.</summary>
    internal static bool IsEarlyDeparture(TimeOnly shiftEnd, int lateThresholdMinutes, DateTime nowUtc, TimeZoneInfo timeZone)
        => LocalTimeOfDay(nowUtc, timeZone) < shiftEnd.AddMinutes(-lateThresholdMinutes);

    // Shift times are stored as LOCAL wall-clock (Asia/Baku = UTC+4); the scan time is UTC. Convert
    // before comparing — otherwise a 15:00Z (= 19:00 local) check-out reads as "before 18:00" and is
    // wrongly flagged early. This was the bug that asked a worker why he left early at 19:00.
    internal static TimeOnly LocalTimeOfDay(DateTime nowUtc, TimeZoneInfo timeZone)
        => TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), timeZone));

    // Decides whether this device may scan, adopting it if the rules allow. Returns null when the
    // scan may proceed, or the rejection to send back. Callers MUST have passed the geofence first —
    // being physically at the location is the whole evidence behind an automatic binding.
    private async Task<IActionResult?> ResolveDeviceAsync(Employee employee, string fingerprint, string? ip)
    {
        var nowUtc = _clock.GetUtcNow().UtcDateTime;

        var known = employee.DeviceBindings.FirstOrDefault(d =>
            d.IsActive && string.Equals(d.DeviceFingerprint, fingerprint, StringComparison.Ordinal));
        if (known is not null)
        {
            // Keeps this context out of the eviction queue. Not a commit of its own any more: every way the scan goes on
            // from here ends in one — the record's, or the audit row of a refusal — and this rides along with it. It
            // was one more round trip and one more commit on every scan (audit 03.12.2026, P2-1), for a timestamp
            // whose only use is «seen within the last weeks».
            known.LastSeenAtUtc = nowUtc;
            return null;
        }

        // An admin killed this context. Re-adopting it on the next scan would make "revoke" a no-op,
        // so it stays dead until an admin approves a device-change request for it.
        var revoked = employee.DeviceBindings.FirstOrDefault(d =>
            d.RevokedAtUtc != null && string.Equals(d.DeviceFingerprint, fingerprint, StringComparison.Ordinal));
        if (revoked is not null)
            return await RejectDeviceAsync(employee, ip, fingerprint: fingerprint, cause: "DeviceRevoked");

        // Strict mode: the pre-rollout behaviour, one binding and an admin approves any change.
        if (!_deviceOptions.AutoBind)
            return await RejectDeviceAsync(employee, ip, fingerprint: fingerprint);

        // Private browsing hands out a fresh storage context per session — uncapped, it would mint a
        // binding on every scan. Hitting this limit means "talk to this employee", not "attack" — and
        // an admin approving their request starts the count again (DeviceBindingRules.AutoBindWindowStart).
        var used = await DeviceBindingAllowance.UsedAsync(_db, employee.Id, nowUtc);
        if (used >= _deviceOptions.MaxBindsPer30Days)
            return await RejectDeviceAsync(employee, ip, fingerprint: fingerprint, cause: "DeviceBindLimit");

        // Somebody ELSE'S device. Adopting it is what turns a phone into a brigade's shared handset,
        // and it is the moment the "one phone, one employee" control is given up for this person — so
        // it is the moment to ask whether the company agreed to that.
        //
        // Every other limit above is per employee, which left this axis unbounded: one phone could
        // quietly accumulate the whole company, and no screen showed it. Both halves are checked here.
        //
        // Already-bound employees never reach this code (their binding is found earlier), so switching
        // the flag on does not strand a brigade that is already working this way.
        var othersOnDevice = await _db.DeviceBindings
            .Where(d => d.DeviceFingerprint == fingerprint
                        && d.EmployeeId != employee.Id
                        && d.RevokedAtUtc == null)
            .Select(d => d.EmployeeId)
            .Distinct()
            .CountAsync();

        // Not a mistake to hide: the employee is standing at the poster and cannot clock in, so the
        // refusal has to reach the Problems screen with a reason an admin can act on rather than the
        // generic device mismatch. The rule itself lives in DeviceBindingRules, where it is tested.
        var refusal = DeviceBindingRules.MayJoinDevice(
            employee.CanShareDevice, othersOnDevice, _deviceOptions.MaxAccountsPerDevice);
        if (refusal is DeviceBindingRules.ShareRefusal.NotAllowed)
            return await RejectDeviceAsync(employee, ip, "SharedDeviceNotAllowed", fingerprint);
        if (refusal is DeviceBindingRules.ShareRefusal.AccountLimit)
            return await RejectDeviceAsync(employee, ip, "DeviceAccountLimit", fingerprint);

        var binding = DeviceBindingRules.Bind(
            employee.DeviceBindings.ToList(),
            employee.Id,
            fingerprint,
            DeviceLabels.FromUserAgent(Request.Headers.UserAgent.ToString()),
            DeviceBindingOrigin.AutoBind,
            _deviceOptions.MaxActiveDevices,
            nowUtc);

        // Must go through the DbSet, NOT employee.DeviceBindings.Add(). The DeviceBinding constructor
        // assigns its own Guid, so a new entity discovered through a navigation property looks to
        // change-tracking like an existing row (key already set) — EF then issues an UPDATE that
        // matches nothing, throws DbUpdateConcurrencyException, and the scan dies as a "network
        // error" on the phone. DbSet.Add marks it Added explicitly.
        if (!employee.DeviceBindings.Contains(binding))
            _db.DeviceBindings.Add(binding);

        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = employee.Id,
            EventType = AuditEventType.DeviceAutoBound,
            Reason = binding.DeviceLabel,
            IpAddress = ip
        });
        await _db.SaveChangesAsync();

        _logger.LogInformation("Auto-bound device for employee {EmployeeId} ({Label})", employee.Id, binding.DeviceLabel);
        return null;
    }

    /// <param name="overrideReason">
    /// A more specific cause than "wrong device". The two generic reasons tell an employee what to do
    /// next but tell the admin almost nothing; a shared-phone refusal has an exact, actionable fix
    /// ("give this person shared-device permission") which is lost if it arrives as DeviceMismatch.
    /// </param>
    /// <param name="cause">
    /// Why a phone the account does not know was refused, when a person can act on it:
    /// <c>DeviceBindLimit</c> (the allowance of automatic adoptions is spent) or <c>DeviceRevoked</c>
    /// (an admin removed this phone). Both used to arrive as a bare DeviceMismatch, so the employee read
    /// «Bu cihaz hesabınıza bağlı deyil» whatever had happened and the Problems screen could not tell a
    /// stolen phone from a forgetful one — eleven people at Bakı Abadlıq were locked out by the
    /// allowance for twelve days before anybody could see that it was the allowance.
    ///
    /// The wire error deliberately stays DeviceMismatch / NoDeviceBound, with the cause beside it. An
    /// installed app can run a bundle from before this for days; that copy matches on <c>error</c>, and
    /// a code it has never heard of would reach it as a yellow «QR kod qəbul edilmədi» with a retry
    /// button while its offline queue resent the scan every minute (lib/scanReject.ts tells that
    /// story). The audit records the cause itself, because the admin is the one who acts on it.
    /// </param>
    private async Task<IActionResult> RejectDeviceAsync(
        Employee employee, string? ip, string? overrideReason = null, string? fingerprint = null,
        string? cause = null)
    {
        // "No device at all" and "the wrong device" send the employee down different paths in the
        // app — the first is an admin problem, the second offers "this is my new phone".
        var reason = overrideReason
                     ?? (employee.DeviceBindings.Any(d => d.IsActive) ? "DeviceMismatch" : "NoDeviceBound");

        // Record WHICH phone was refused, and whose it is. The audit used to carry only the reason, so
        // "which device did they try?" had no answer — only the IP, which a mobile carrier shares
        // across hundreds of subscribers. The names come from the OTHER accounts already bound to this
        // handset, which for a SharedDeviceNotAllowed refusal is exactly what the admin needs: it is
        // somebody's crew phone, and this tells them whose. Stored as "Reason|detail", the shape the
        // Problems screen already splits on.
        string? detail = null;
        if (fingerprint is not null)
        {
            var owners = await _db.DeviceBindings
                .Where(d => d.DeviceFingerprint == fingerprint && d.RevokedAtUtc == null && d.EmployeeId != employee.Id)
                .Join(_db.Employees, d => d.EmployeeId, e => e.Id, (d, e) => e.FullName)
                .Distinct().Take(3).ToListAsync();
            detail = owners.Count == 0 ? "naməlum telefon" : $"{string.Join(", ", owners)} telefonu";
        }

        var code = cause ?? reason;
        await WriteAuditAsync(employee.Id, AuditEventType.CheckInRejected,
            detail is null ? code : $"{code}|{detail}", ip);
        _alerts?.Enqueue(new StaffAlert(employee.TenantId, employee.Id, code, _clock.GetUtcNow().UtcDateTime));
        // The wire error stays the BARE code — the app matches on it, and the detail is for the admin.
        return StatusCode(StatusCodes.Status403Forbidden, new { error = reason, cause });
    }

    private async Task WriteAuditAsync(Guid? employeeId, AuditEventType eventType, string? reason, string? ip)
    {
        StageAudit(employeeId, eventType, reason, ip);
        await _db.SaveChangesAsync();
    }
}
