using AttendanceQR.Api.Approvals;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Jobs;

/// <summary>
/// The three attendance reminders, swept every 5 minutes per tenant:
///
///   • CheckInSoon    — the shift starts shortly and there is still no check-in.
///   • CheckOutSoon   — the shift ends shortly and they are still checked in. Sent BEFORE the end on
///                      purpose: after it, the employee is already home and can no longer scan out.
///   • MissedCheckOut — a day that never closed, reported the MORNING AFTER rather than the same
///                      evening: people routinely scan out well past their nominal end, so an evening
///                      message accused the hardest workers of forgetting.
///
/// Each send is recorded as an <see cref="EmployeeNotification"/>, which does double duty: one row per
/// (employee, type, day) is what stops a 5-minute sweep nagging twice — each sweep skips the reminders already
/// on record, and the unique index behind them catches two sweeps racing — and the rows are the employee's
/// in-app notification list, since a push banner is gone the moment it's swiped away.
///
/// Nothing is ever auto-closed, and no reason is ever asked. Days off (WorkDaysMask / NonWorkingDay)
/// are skipped so nobody is told to come to work on their rest day.
/// </summary>
public sealed class ReminderJob : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    // "You never checked out" is told the MORNING AFTER, not the same evening.
    //
    // It used to fire 45 minutes past the shift end, which accused precisely the people who work
    // longest: over 14 days, half of all check-outs land within a minute of the nominal end but a
    // tenth are still more than an hour and a half later. On 22 July it went to 27 people and 21 of
    // them had simply not finished yet — one worker's shift ended at 18:00, the message went at 18:45,
    // he scanned out at 19:46. By the next morning anyone merely working late has long since scanned
    // out, so what remains is a genuine open day, and saying so is both true and actionable.
    //
    // The shift must also be well over before it counts, which keeps a night shift ending at 07:00
    // from being reported at 09:00 the same morning.
    private static readonly TimeSpan MissedMinAge = TimeSpan.FromHours(8);
    private static readonly TimeSpan MissedGiveUpAfter = TimeSpan.FromHours(48);
    // A civil hour: the message is informational, so it waits for the working day to start.
    private static readonly TimeOnly MissedWindowFrom = new(9, 0);
    private static readonly TimeOnly MissedWindowTo = new(10, 0);

    /// <summary>The unique (company, employee, type, day) index on EmployeeNotifications — the guard against two
    /// sweeps sending the same reminder at once. Its 23505 is the one refusal SendAsync expects.</summary>
    internal const string OneReminderIndex = "IX_EmployeeNotifications_TenantId_EmployeeId_Type_RelatedDate";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly PushOptions _push;
    private readonly TimeZoneInfo _timeZone;
    private readonly ILogger<ReminderJob> _logger;
    private readonly TimeProvider _clock;

    public ReminderJob(
        IServiceScopeFactory scopeFactory, PushOptions push, AppOptions appOptions, ILogger<ReminderJob> logger,
        TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _push = push;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(appOptions.TimeZone);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ReminderJob: sweep failed");
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<List<Guid>> ActiveTenantIdsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Tenants.Where(t => t.IsActive).Select(t => t.Id).ToListAsync(ct);
    }

    /// <summary>One sweep over every active company. Internal so a test can run one at a pinned clock.</summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        foreach (var tenantId in await ActiveTenantIdsAsync(ct))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                scope.ServiceProvider.GetRequiredService<ITenantContext>().Resolve(tenantId);
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var notifier = scope.ServiceProvider.GetRequiredService<IPushNotifier>();

                var nowUtc = _clock.GetUtcNow().UtcDateTime;
                var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone);
                // One day for everything here: the shift, the holidays and the record. It used to
                // resolve the shift by the company day and look the record up by the UTC day, which
                // agree for twenty hours out of twenty-four — see AttendanceController.Scan.
                var todayLocal = DateOnly.FromDateTime(nowLocal);

                var employees = await db.Employees.Where(e => e.IsActive).ToListAsync(ct);
                if (employees.Count == 0) continue;

                var locations = await db.Locations.ToDictionaryAsync(l => l.Id, ct);
                var schedules = await db.Schedules.ToDictionaryAsync(sc => sc.Id, ct);
                // Today's cover shifts, so a reminder is about the shift the person is actually on.
                var overrides = await ShiftOverrideMap.LoadAsync(db, todayLocal, todayLocal, null, ct);
                var records = await db.AttendanceRecords
                    .Where(r => r.AttendanceDate >= todayLocal.AddDays(-1))
                    .ToListAsync(ct);
                var byEmployee = records
                    .GroupBy(r => r.EmployeeId)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.AttendanceDate).ToList());

                // Rest days: a company/branch holiday shouldn't produce a "come to work" nudge.
                var holidays = await db.NonWorkingDays
                    .Where(d => d.Date == todayLocal)
                    .ToListAsync(ct);

                // The reminders already on record for the days this sweep can name — today's check-in, and the
                // open day behind a check-out nudge, which is today or yesterday (a day further back for margin).
                // Each is skipped before any INSERT. The sweep used to insert every time a reminder's condition
                // still held and leave the unique index to refuse the repeat: the 10-minute windows span two
                // 5-minute sweeps and the 09:00-10:00 missed-checkout hour twelve, so that was ~930 refused
                // INSERTs a day — 99.7% of every database error the application raised, each with two error-level
                // stack traces in the backend log, burying the failures that mattered.
                var recordedFrom = todayLocal.AddDays(-2);
                var onRecord = (await db.EmployeeNotifications
                        .Where(n => n.RelatedDate >= recordedFrom)
                        .Select(n => new { n.EmployeeId, n.Type, n.RelatedDate })
                        .ToListAsync(ct))
                    .Select(n => (n.EmployeeId, n.Type, n.RelatedDate))
                    .ToHashSet();

                foreach (var employee in employees)
                {
                    if (!locations.TryGetValue(employee.LocationId, out var location)) continue;

                    // Same resolution the scan and the reports use — a nudge sent against different
                    // hours than the ones the day is judged by is worse than no nudge at all.
                    // Through the day's cover shift: nudging somebody at 22:50 because their own rota
                    // ends at 23:00, on a night they are working 21:00–07:00 for somebody else, is a
                    // reminder that is wrong twice — too early, and about the wrong shift.
                    var shift = EffectiveShift.Resolve(
                        employee,
                        overrides.ScheduleFor(employee.Id, todayLocal, employee.ScheduleId, schedules),
                        location);
                    // Today's hours. The comment above is the reason this matters: the nudge is timed
                    // ten minutes before the end of the shift, and on a day the crew finishes to a
                    // different clock the ordinary pair would fire at the wrong hour.
                    var (shiftStart, shiftEnd) = shift.HoursOn(todayLocal);
                    var mine = byEmployee.GetValueOrDefault(employee.Id) ?? new List<AttendanceRecord>();
                    var todayRecord = mine.FirstOrDefault(r => r.AttendanceDate == todayLocal);

                    var offToday =
                        holidays.Any(h => h.LocationId == null || h.LocationId == employee.LocationId) ||
                        !shift.IsWorkingDay(todayLocal);

                    // 1) Shift starts soon and nobody has checked in.
                    if (!offToday && todayRecord?.CheckInAtUtc is null)
                    {
                        var startUtc = ToUtc(todayLocal, shiftStart);
                        var until = startUtc - nowUtc;
                        if (until > TimeSpan.Zero && until <= TimeSpan.FromMinutes(_push.CheckInReminderLeadMinutes))
                        {
                            await SendAsync(db, notifier, onRecord, employee.Id, EmployeeNotificationType.CheckInSoon, todayLocal,
                                "İş vaxtınız başlayır",
                                location.QrlessCheckIn
                                    ? $"{_push.CheckInReminderLeadMinutes} dəqiqəyə növbəniz başlayır. Gələndə ana ekranda «Giriş et»ə toxunmağı unutmayın."
                                    : $"{_push.CheckInReminderLeadMinutes} dəqiqəyə növbəniz başlayır. Gələndə QR kodu skan edib giriş etməyi unutmayın.",
                                ct);
                        }
                    }

                    // 2 & 3) An open day — the shift is running or already over.
                    var open = mine.FirstOrDefault(r => r.CheckInAtUtc != null && r.CheckOutAtUtc == null);
                    if (open?.CheckInAtUtc is not DateTime checkInUtc) continue;

                    var checkInLocal = TimeZoneInfo.ConvertTimeFromUtc(checkInUtc, _timeZone);
                    var endDate = DateOnly.FromDateTime(checkInLocal);
                    if (shiftEnd < shiftStart) endDate = endDate.AddDays(1);   // overnight shift
                    var endUtc = ToUtc(endDate, shiftEnd);
                    var openDay = DateOnly.FromDateTime(checkInLocal);

                    // «Elastik qrafik» has no end to remind anybody of — a session may rightly run past midnight. Its
                    // «çıxış qeyd olunmayıb» clock starts when a scan could no longer close the session
                    // (FlexibleScanRules.MaxSession after the check-in), not at a shift end it does not have.
                    if (shift.IsFlexible)
                        endUtc = checkInUtc + FlexibleScanRules.MaxSession;

                    // 2) The shift ends shortly and they are still checked in — the one nudge that can
                    //    still change the outcome, so it goes out BEFORE the end while they can scan.
                    var untilEnd = endUtc - nowUtc;
                    if (!shift.IsFlexible
                        && untilEnd > TimeSpan.Zero && untilEnd <= TimeSpan.FromMinutes(_push.CheckoutReminderLeadMinutes))
                    {
                        await SendAsync(db, notifier, onRecord, employee.Id, EmployeeNotificationType.CheckOutSoon, openDay,
                            "İş vaxtınız bitir",
                            location.QrlessCheckIn
                                ? $"{_push.CheckoutReminderLeadMinutes} dəqiqəyə növbəniz bitir. «Çıxış et»ə toxunmağı unutmayın — yoxsa bu gün 0 saat sayılacaq."
                                : $"{_push.CheckoutReminderLeadMinutes} dəqiqəyə növbəniz bitir. Çıxışı skan etməyi unutmayın — yoxsa bu gün 0 saat sayılacaq.",
                            ct);
                    }

                    // 3) The day never closed. Reported the next morning (see MissedMinAge) — by then
                    //    working late is no longer an explanation, so the message is finally true.
                    var since = nowUtc - endUtc;
                    if (since >= MissedMinAge && since <= MissedGiveUpAfter
                        && nowLocal.TimeOfDay >= MissedWindowFrom.ToTimeSpan()
                        && nowLocal.TimeOfDay < MissedWindowTo.ToTimeSpan())
                    {
                        await SendAsync(db, notifier, onRecord, employee.Id, EmployeeNotificationType.MissedCheckOut, openDay,
                            "Çıxış qeyd olunmayıb",
                            $"{openDay:dd.MM.yyyy} tarixində çıxışınız qeyd olunmayıb — həmin gün 0 saat sayılır. " +
                            "Düzəldilməsi üçün rəhbərinizlə əlaqə saxlayın.",
                            ct);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ReminderJob: tenant {Tenant} failed", tenantId);
            }
        }
    }

    private DateTime ToUtc(DateOnly localDate, TimeOnly localTime)
        => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localDate.ToDateTime(localTime), DateTimeKind.Unspecified), _timeZone);

    /// <summary>Writes the notification row first and only pushes if the insert went in, so the same reminder
    /// never reaches a phone twice. One already on record is skipped without a write; the unique index stays as
    /// the guard for two sweeps inserting the same one at the same moment.</summary>
    private async Task SendAsync(
        AppDbContext db, IPushNotifier notifier, HashSet<(Guid, EmployeeNotificationType, DateOnly)> onRecord,
        Guid employeeId, EmployeeNotificationType type, DateOnly relatedDate, string title, string body, CancellationToken ct)
    {
        var key = (employeeId, type, relatedDate);
        if (onRecord.Contains(key))
            return;   // sent by an earlier sweep

        var row = new EmployeeNotification
        {
            EmployeeId = employeeId,
            Type = type,
            RelatedDate = relatedDate,
            Title = title,
            Body = body,
        };
        var entry = db.EmployeeNotifications.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            onRecord.Add(key);
        }
        catch (DbUpdateException ex) when (ChangeRequestDesk.UniqueViolation(ex) == OneReminderIndex)
        {
            // Another sweep inserted it between this one's read and this write (two instances overlapping
            // during a deploy): that one pushed it.
            entry.State = EntityState.Detached;
            onRecord.Add(key);
            return;
        }
        catch (DbUpdateException ex)
        {
            // Anything else is a real failure, and it used to be swallowed here as "already sent" with nothing in
            // the application's own log. Detached so the rest of the sweep's saves do not retry it; the next
            // sweep tries again while the reminder's window is still open.
            entry.State = EntityState.Detached;
            _logger.LogError(ex, "ReminderJob: could not record {Type} for employee {Employee} on {Date}",
                type, employeeId, relatedDate);
            return;
        }

        // Best-effort: the row (and so the in-app list) stands even if the phone can't be reached.
        if (_push.IsConfigured)
            await notifier.NotifyEmployeesAsync(new[] { employeeId }, title, body, "/scan", ct);
    }
}
