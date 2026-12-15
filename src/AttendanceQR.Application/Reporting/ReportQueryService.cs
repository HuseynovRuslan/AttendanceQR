using System.Linq.Expressions;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Application.Reporting;

public interface IReportQueryService
{
    /// <summary>
    /// Reads pre-computed summaries for the period, scoped to what the caller may see. Returns
    /// (Forbidden, null) when the caller requests a location outside their scope.
    /// </summary>
    Task<(ReportAccess Access, AttendanceReport? Report)> GetSummaryAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// «İşçi Statistikaları»: per-person and per-branch figures over [from..to] for the leadership
    /// section of the dashboard, plus today's live counts. Same scope as the other reports.
    /// </summary>
    Task<(ReportAccess Access, HrStatsReport? Report)> GetHrStatsAsync(
        DateOnly? from, DateOnly? to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>Locations the caller may see/filter by (Admin=all, Manager=managed, Employee=own).</summary>
    Task<IReadOnlyList<LocationDto>> GetVisibleLocationsAsync(
        Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>One employee's day-by-day rows for [from..to] — the breakdown behind the profile
    /// summary tiles. Same scope authority as the reports (a manager only their own staff).</summary>
    Task<(ReportAccess Access, IReadOnlyList<EmployeeDayRow> Days)> GetEmployeeDaysAsync(
        Guid employeeId, DateOnly from, DateOnly to, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// Live "today" board computed from raw AttendanceRecords (NOT DailySummary, which only exists
    /// for past days after the nightly job). One row per in-scope active employee.
    /// </summary>
    Task<IReadOnlyList<DayAttendanceRow>> GetTodayAttendanceAsync(
        Guid requesterId, EmployeeRole role, DateOnly? date = null, CancellationToken ct = default);

    /// <summary>The whole company's board for a day — the daily management report's source (no requester scoping).</summary>
    Task<IReadOnlyList<DayAttendanceRow>> GetBoardForCompanyAsync(DateOnly? date = null, CancellationToken ct = default);

    /// <summary>
    /// KPI tiles, trend/weekday charts, and a top-5-late list over a date range — the richer
    /// dashboard view. Same scope rules as GetSummaryAsync (built on the same DailySummary rows).
    /// </summary>
    Task<(ReportAccess Access, DashboardReport? Report)> GetDashboardAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// Every rejected scan on a local day (from AuditLogs) — who could not check in/out and why.
    /// Admin sees all; a Manager only employees in their managed locations; an Employee: Forbidden.
    /// </summary>
    Task<(ReportAccess Access, ProblemsReport? Report)> GetProblemsAsync(
        DateOnly from, DateOnly to, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// People whose real arrival times disagree with the shift they are assigned to — see
    /// <see cref="ShiftFit"/>. Same scope authority as every other report.
    /// </summary>
    Task<(ReportAccess Access, GeofenceFitReport? Report)> GetGeofenceFitAsync(
        int days, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    Task<(ReportAccess Access, ShiftMismatchReport? Report)> GetShiftMismatchAsync(
        int days, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>People whose phones are refusing to scan (GPS/camera family) with no success since.</summary>
    Task<(ReportAccess Access, IReadOnlyList<StuckDeviceRow> Rows)> GetStuckDevicesAsync(
        Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// SEC-003: records whose offline (phone) time is in doubt and that nobody has checked or voided yet — the list at the
    /// top of «Problemlər». Same scope as the other reports.
    /// </summary>
    Task<(ReportAccess Access, IReadOnlyList<OfflineSuspectRow> Rows)> GetOfflineSuspectsAsync(
        Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// Payroll for the period on the fixed-monthly-salary model: each employee's salary, minus a
    /// per-day share for every unexcused absence. Built on top of <see cref="GetSummaryAsync"/>, so it
    /// shares the same scope authority and day-counting.
    /// </summary>
    Task<(ReportAccess Access, PayrollReport? Report)> GetPayrollAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// The role an Excel export of the summary or the tabel runs under. Today's role in Legacy and Shadow; in a
    /// company switched to Enforced, «attendance.export»'s — and the report built for the file is held under it
    /// (LocationScopeRules.EffectiveRoleAsync), so a role that may look at the days but not take them away as a
    /// file gets its own rows only.
    /// </summary>
    Task<EmployeeRole> ExportRoleAsync(Guid requesterId, EmployeeRole role, CancellationToken ct = default);

    /// <summary>
    /// Whether this company has a «Elastik qrafik» shift — a current one, or a past revision of one that was switched
    /// back to fixed hours. The day's Excel adds its «İşlənmiş» and «Sessiyalar» columns only then: a company that has
    /// only ever run fixed hours gets exactly the file it always got, column for column (owner's decision, 17.11).
    /// A revision counts on purpose, so an old day exported again after a switch back keeps the shape it was made in.
    /// Scoped to the caller's company by the query filter, like every other read here.
    /// </summary>
    Task<bool> UsesFlexibleSchedulesAsync(CancellationToken ct = default);

    /// <summary>
    /// The monthly timesheet grid ("Aylıq Tabel"): one row per in-scope employee, one code per day.
    /// Built on the same per-day computation as the summary, so it shares its scope authority and its
    /// day-counting — the tabel and the summary can never disagree about who worked when.
    /// </summary>
    Task<(ReportAccess Access, TabelReport? Report)> GetTabelAsync(
        int year, int month, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default);
}

public sealed class ReportQueryService : IReportQueryService
{
    private readonly AppDbContext _db;
    private readonly TimeZoneInfo _timeZone;
    private readonly string[] _hiddenEmails;
    // The wall clock, so a test can pin it. In production TimeProvider.System (registered in Program.cs),
    // which reads exactly what DateTime.UtcNow did. Every "now" and "today" in this class comes from here:
    // «Gözlənilir» turns on the minute, and a rule about the minute cannot be tested against a real clock.
    private readonly TimeProvider _clock;

    public ReportQueryService(AppDbContext db, AppOptions options, TimeProvider? clock = null)
    {
        _db = db;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone);
        _hiddenEmails = options.HiddenEmailList();
        _clock = clock ?? TimeProvider.System;
    }

    private DateTime NowUtc() => _clock.GetUtcNow().UtcDateTime;

    /// <summary>Now in company time (Asia/Baku in production).</summary>
    private DateTime NowLocal() => TimeZoneInfo.ConvertTimeFromUtc(NowUtc(), _timeZone);

    /// <summary>One employee-day's computed figures — the shape DailySummary persists, and the shape
    /// every reporting aggregate here consumes. A finished day is read from the table; today is
    /// computed into the same shape on demand, so the aggregates never need to know the difference.</summary>
    private sealed record DayRow(
        Guid EmployeeId,
        Guid LocationId,
        DateOnly Date,
        DateTime? CheckInAtUtc,
        DateTime? CheckOutAtUtc,
        DailySummaryStatus Status,
        int WorkedMinutes,
        int OvertimeMinutes,
        int LateMinutes,
        int EarlyLeaveMinutes = 0,
        int EarlyArriveMinutes = 0,
        // «Gözlənilir» (PendingRule): Status stays Absent — the day IS a scheduled working day, and the
        // payroll's count of working days must not move — but it is not an absence yet. Every reader
        // that counts or prints an absence asks this first. Only a live day can carry it; a row read
        // from DailySummaries never does.
        bool Pending = false,
        // Approved hourly leave («saatlıq icazə») — see DailySummary.LeaveMinutes. The day is paid for
        // WorkedMinutes + PaidLeaveMinutes; UnpaidLeaveMinutes is what payroll deducts for.
        int LeaveMinutes = 0,
        int PaidLeaveMinutes = 0,
        int UnpaidLeaveMinutes = 0);

    /// <summary>An in-scope employee plus the fields the day computation needs.</summary>
    private sealed record ScopedEmployee(
        Guid Id, string FullName, Guid LocationId, Guid? ScheduleId,
        TimeOnly? WorkStart, TimeOnly? WorkEnd,
        int? WorkCycleDays, int WorkCycleOnDays, DateOnly? WorkCycleAnchor,
        // Carried so the board can show this person's selfie on every scan, not only a flagged one:
        // once their account may ride on a shared phone, the face is the control that remains.
        bool CanShareDevice = false,
        // The job title, so the board can show it and be filtered by it — «bütün bağbanlar» is a
        // question somebody asks of a morning, and the answer was one the screen could not give.
        string? Position = null,
        // Whose books this person is on, when it is not the company they are recorded in. Carried so
        // the daily workbook can say it: the leadership reads that file every morning, and «why is a
        // Bakı Abadlıq employee on Green Garden's list» is exactly the question it kept raising.
        string? PaperEmployer = null,
        string? PaperSite = null);

    /// <summary>One employee's computed day with everything it was computed from still attached — so
    /// the two callers can each project what they need (the board wants the record's photo/face/reason
    /// fields; the reports want only the figures) without computing the day twice.</summary>
    private sealed record LiveDay(
        ScopedEmployee Employee, Location Location, AttendanceRecord? Record, DayComputation Computed,
        EffectiveShift Shift, LeaveType? Leave, string? LeaveAssignedBy = null, Guid? LeaveId = null,
        string? ManualBy = null,
        // Field/mobile attendance for the same day, when there is any: earliest arrival, and a
        // departure only once EVERY visit that day is closed (otherwise they are still on site).
        // Deliberately kept OUT of Record: the board tells a field day apart precisely by the absence
        // of an office record, and Record also carries scan-only things (photo, face match, id).
        DateTime? FieldIn = null, DateTime? FieldOut = null,
        double? FieldLat = null, double? FieldLng = null,
        // The visit behind that arrival, so a row on a board can open the visit itself — its map,
        // its selfies, its checklist — rather than only saying that one happened.
        Guid? FieldVisitId = null,
        // A day worked in TWO stretches: how many there were, and when the LAST one ended. The board
        // shows the first arrival and this departure, so a split day reads «07:00 → 07:00» with a
        // «2 blok» mark instead of «07:00 → 11:00», which would look like the night was never
        // recorded — the exact thing the feature was built to stop.
        int BlockCount = 1,
        DateTime? LastCheckOutAtUtc = null,
        IReadOnlyList<DayBlock>? BlockSpans = null,
        // An approved hourly leave covering the shift's start moves the moment the person is due (local), and with it
        // the moment their absence becomes real (PendingRule). Null on every other day.
        DateTime? LeaveMovedStartLocal = null);

    private DateOnly LocalToday() => DateOnly.FromDateTime(NowLocal());

    /// <summary>
    /// The active employees this caller may see — the live-path twin of
    /// <see cref="LocationScope.ApplyLocationScopeAsync"/>, which narrows persisted summaries. Both
    /// must select the same people: a day computed live and a day read from DailySummary have to
    /// cover the same population, or the totals shift depending on which side of midnight you ask.
    /// </summary>
    private async Task<(ReportAccess Access, List<ScopedEmployee> Employees)> ScopedEmployeesAsync(
        Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct)
    {
        // For an ADMIN, admins/managers who also clock in ARE included (e.g. a director who scans);
        // only the system/root accounts in HiddenEmails are left out. Same rule as the nightly job.
        // A MANAGER sees everyone at the branches they manage, including other managers and an admin
        // who clocks in there. It used to stop at Role==Employee, which made a two-manager site report
        // a headcount short by one with nothing on screen to explain it. Acting on those people is a
        // separate question and still refused — see LocationScopeRules.CanManageEmployeeAsync.
        // AsNoTracking, and the projection below stays a projection: this list is read, counted and
        // thrown away on every thirty-second poll of the today board and the dashboard, and nothing
        // in it is ever written back. Tracking nine hundred entities for that is pure cost — and on a
        // context that lives for the whole request it is a hazard too, since a tracked entity shadows
        // what a later query in the same request reads. The reads inside ComputeDayLiveAsync carry it
        // for the same two reasons.
        var query = _db.Employees.AsNoTracking().Where(ReportPopulation.Members(_hiddenEmails));

        switch (role)
        {
            case EmployeeRole.Admin:
                if (locationId is Guid adminLoc)
                    query = query.Where(e => e.LocationId == adminLoc);
                break;

            case EmployeeRole.Manager:
                var managed = await LocationScopeRules.ManagedLocationIdsAsync(_db, requesterId, ct);
                if (locationId is Guid reqLoc)
                {
                    if (!managed.Contains(reqLoc))
                        return (ReportAccess.Forbidden, []);
                    query = query.Where(e => e.LocationId == reqLoc);
                }
                else
                {
                    query = query.Where(e => managed.Contains(e.LocationId) || e.Id == requesterId);
                }
                break;

            default: // Employee — only themselves, whatever locationId was passed.
                query = query.Where(e => e.Id == requesterId);
                break;
        }

        var employees = await query
            .Select(ToScopedEmployee)
            .ToListAsync(ct);
        return (ReportAccess.Allowed, employees);
    }

    /// <summary>An employee as the day computation needs them — one projection for every reader of a live day.</summary>
    private static readonly Expression<Func<Employee, ScopedEmployee>> ToScopedEmployee = e => new ScopedEmployee(
        e.Id, e.FullName, e.LocationId, e.ScheduleId, e.WorkStart, e.WorkEnd,
        e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor, e.CanShareDevice, e.Position,
        e.PaperEmployer, e.PaperSite);

    /// <summary>
    /// Computes one date for the given employees straight from raw AttendanceRecords — the same
    /// inputs and the same <see cref="AttendanceCalculator"/> the nightly job uses, so a day computed
    /// here and the row the job writes for it later agree.
    /// </summary>
    private async Task<List<LiveDay>> ComputeDayLiveAsync(
        DateOnly date, List<ScopedEmployee> employees, CancellationToken ct)
    {
        var rows = new List<LiveDay>(employees.Count);
        if (employees.Count == 0)
            return rows;

        var employeeIds = employees.Select(e => e.Id).ToList();
        var locationIds = employees.Select(e => e.LocationId).Distinct().ToList();

        var locations = await _db.Locations.AsNoTracking()
            .Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, ct);
        // A voided record is not a day. It stays in the table with its selfie — that photograph is
        // the evidence behind the disciplinary action — but every computation of what a day WAS has
        // to skip it, or the fraudulent scan keeps paying for itself. Filtered at the load, in both
        // the nightly path and the live one, so the stored summary and today's board agree.
        // Grouped, not keyed — the same change as in DailySummaryService, and for the same reason: a
        // day is no longer guaranteed to be one row. The FIRST block is the day's record (arrival,
        // selfie, lateness all belong to it); the rest are folded in as extra spans below, so the
        // board and the nightly job add a split day up identically.
        var recordRows = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => r.VoidedAtUtc == null)
            .Where(r => r.AttendanceDate == date && employeeIds.Contains(r.EmployeeId))
            .ToListAsync(ct);
        var blocksByEmployee = recordRows
            .GroupBy(r => r.EmployeeId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.CheckInAtUtc ?? DateTime.MaxValue).ToList());
        var records = blocksByEmployee.ToDictionary(kv => kv.Key, kv => kv.Value[0]);

        // Field visits for the same day. Loaded HERE, once, because every consumer of this method
        // needs them: the board labels such a day "Sahədə", and the reports/tabel must count it as
        // worked (a day in the field is work, and the payroll deducts for anything that reads Qayıb).
        // The nightly job applies the identical rule in DailySummaryService, so a day computed live
        // and the row written for it tonight agree.
        var fieldRaw = await _db.FieldVisits
            .Where(v => v.VisitDate == date && employeeIds.Contains(v.EmployeeId)
                        && v.Status != FieldVisitStatus.Cancelled && v.CheckInAtUtc != null)
            .Select(v => new { v.Id, v.EmployeeId, v.CheckInAtUtc, v.CheckOutAtUtc, v.CheckInLatitude, v.CheckInLongitude })
            .ToListAsync(ct);
        var fieldByEmployee = fieldRaw
            .GroupBy(v => v.EmployeeId)
            .ToDictionary(g => g.Key, g =>
            {
                var first = g.OrderBy(x => x.CheckInAtUtc).First();
                return (
                    // The EARLIEST visit of the day — the same one In/Lat/Lng describe.
                    Id: first.Id,
                    In: first.CheckInAtUtc,
                    Out: g.All(x => x.CheckOutAtUtc != null) ? g.Max(x => x.CheckOutAtUtc) : (DateTime?)null,
                    Lat: first.CheckInLatitude,
                    Lng: first.CheckInLongitude,
                    // The visits as individual stretches, not just their outer bounds — two short
                    // visits hours apart must not be measured as one long one.
                    Spans: g.Where(x => x.CheckInAtUtc != null && x.CheckOutAtUtc != null)
                        .Select(x => new AttendanceCalculator.WorkSpan(x.CheckInAtUtc!.Value, x.CheckOutAtUtc!.Value))
                        .ToList(),
                    AnyOpen: g.Any(x => x.CheckOutAtUtc == null));
            });

        // A handful of rows per tenant; loaded whole and looked up in memory.
        var schedules = await _db.Schedules.AsNoTracking().ToDictionaryAsync(sc => sc.Id, ct);
        // Whoever covered somebody else's shift on THIS date is judged by that shift — one query, and
        // the day's arithmetic downstream is untouched.
        var dayOverrides = await ShiftOverrideMap.LoadAsync(_db, date, date, null, ct);

        var nonWorkingLocationIds = await _db.NonWorkingDays
            .Where(n => n.Date == date && (n.LocationId == null || locationIds.Contains(n.LocationId.Value)))
            .Select(n => n.LocationId)
            .ToListAsync(ct);
        var isGloballyNonWorking = nonWorkingLocationIds.Contains(null);
        var nonWorkingLocationIdSet = nonWorkingLocationIds
            .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();

        var leaveRows = await _db.LeaveRecords
            .Where(l => l.FromDate <= date && l.ToDate >= date && employeeIds.Contains(l.EmployeeId))
            .Select(l => new { l.Id, l.EmployeeId, l.Type, l.CreatedByEmployeeId, l.FromDate, l.ToDate })
            .ToListAsync(ct);
        var leaveByEmployee = leaveRows
            .GroupBy(l => l.EmployeeId)
            .ToDictionary(g => g.Key, g => g.First());
        // Approved hourly leave — the same load and the same rule (AttendanceCalculator.ApplyHourlyLeave) as the
        // nightly job, so today's board and tonight's stored row agree to the minute.
        var hourlyByEmployee = (await _db.HourlyLeaves.AsNoTracking()
                .Where(h => h.Date == date && h.Status == HourlyLeaveStatus.Approved && employeeIds.Contains(h.EmployeeId))
                .Select(h => new { h.EmployeeId, h.StartsAtUtc, h.EndsAtUtc, h.IsPaid })
                .ToListAsync(ct))
            .GroupBy(h => h.EmployeeId)
            .ToDictionary(g => g.Key, g => g
                .Select(h => new AttendanceCalculator.HourlyLeaveSpan(h.StartsAtUtc, h.EndsAtUtc, h.IsPaid))
                .ToList());
        // Who pinned each leave — surfaced on the board so an assigned reason is attributable to the
        // admin/manager who set it, not an anonymous status flip.
        var creatorIds = leaveRows.Select(l => l.CreatedByEmployeeId).Distinct().ToList();
        var creatorNames = await _db.Employees.AsNoTracking()
            .Where(e => creatorIds.Contains(e.Id))
            .Select(e => new { e.Id, e.FullName })
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);

        // Who set an attendance record by hand (open-record close, time fix, undo-checkout) — resolved
        // once so the board can flag a manually-entered day the same way it names a leave's assigner.
        var manualByIds = records.Values
            .Where(r => r.ManualByEmployeeId != null).Select(r => r.ManualByEmployeeId!.Value).Distinct().ToList();
        var manualByNames = manualByIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Employees.AsNoTracking().Where(e => manualByIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);

        foreach (var e in employees)
        {
            if (!locations.TryGetValue(e.LocationId, out var location))
                continue; // defensive: the employee's location vanished

            var shift = EffectiveShift.Resolve(
                e.WorkStart, e.WorkEnd, e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                dayOverrides.ScheduleFor(e.Id, date, e.ScheduleId, schedules), location);

            var isWorkingDay = shift.IsWorkingDay(date)
                               && !isGloballyNonWorking
                               && !nonWorkingLocationIdSet.Contains(location.Id);
            LeaveType? leaveType = null;
            string? leaveAssignedBy = null;
            Guid? leaveId = null;
            if (leaveByEmployee.TryGetValue(e.Id, out var lr))
            {
                leaveType = lr.Type;
                leaveAssignedBy = creatorNames.GetValueOrDefault(lr.CreatedByEmployeeId);
                // Only a single-day leave is undoable from the board — deleting a multi-day vacation
                // here would silently wipe its other days. Multi-day leaves are managed in /admin/leaves.
                leaveId = lr.FromDate == lr.ToDate ? lr.Id : null;
            }
            var noRecordStatus = AttendanceCalculator.ResolveNoRecordStatus(isWorkingDay, leaveType);

            records.TryGetValue(e.Id, out var record);
            // Judged against the same resolved shift the scan endpoint used.
            var c = AttendanceCalculator.Compute(record, shift, _timeZone, isWorkingDay, noRecordStatus);

            // No office scan but they were in the field → the day is worked, not Qayıb. An office scan
            // always wins (folding field minutes into it would double-count overlapping time), and this
            // overrides DayOff/OnLeave for the same reason a scan on a leave day does: turning up is
            // worked time. Lateness is never invented — a field arrival has no fixed hour to miss.
            fieldByEmployee.TryGetValue(e.Id, out var fv);
            // A field day with no office scan is WORKED, not Qayıb — and it overrides DayOff/OnLeave
            // for the same reason a scan on a leave day does: turning up is worked time. Lateness is
            // never invented; a field arrival has no fixed hour to miss.
            if (fv.In is not null && record?.CheckInAtUtc is null)
            {
                c = fv.AnyOpen
                    ? new DayComputation(DailySummaryStatus.Incomplete, 0, 0, 0)
                    : new DayComputation(DailySummaryStatus.OnTime, 0, 0, 0);
            }

            // Minutes across BOTH halves — the same shared decision the nightly job makes, so the
            // board and the stored summary can never disagree. Status, lateness and overtime stay as
            // resolved above: only the office half has an hour it was due at.
            // Field visits AND the day's further office blocks — one list, one answer. See the
            // matching block in DailySummaryService; the two must agree to the minute or the board
            // and tonight's stored row will disagree about the same day.
            var extraSpans = new List<AttendanceCalculator.WorkSpan>(fv.Spans ?? []);
            var anyExtraOpen = fv.AnyOpen;
            // Tracked apart from the field flag: a LATER office block still running means the person
            // is at work right now, and the board has to say so.
            var laterBlockOpen = false;
            if (blocksByEmployee.TryGetValue(e.Id, out var blocks) && blocks.Count > 1)
            {
                foreach (var extra in blocks.Skip(1))
                {
                    if (extra.CheckInAtUtc is DateTime bIn && extra.CheckOutAtUtc is DateTime bOut)
                        extraSpans.Add(new AttendanceCalculator.WorkSpan(bIn, bOut, RosteredReturn: true));
                    else
                    {
                        anyExtraOpen = true;
                        laterBlockOpen = true;
                    }
                }
            }
            var merged = AttendanceCalculator.MergedWorkedMinutes(record, extraSpans, anyExtraOpen);
            if (merged is int minutes)
                c = c with { WorkedMinutes = minutes };

            // Somebody in the middle of their night is AT WORK, whatever the morning block says.
            // The status is computed from the FIRST stretch — which on a split day is closed by
            // eleven in the morning — so without this the board announced «Tamamlayıb» over a man
            // who was out washing a road at two in the morning. Worked minutes stay as merged: an
            // unfinished stretch contributes nothing until it is closed, exactly as on any other day.
            if (laterBlockOpen)
                c = c with { Status = DailySummaryStatus.Incomplete };

            // Approved hourly leave, last — see the matching block in DailySummaryService.
            DateTime? leaveMovedStart = null;
            if (hourlyByEmployee.TryGetValue(e.Id, out var hourly))
            {
                c = AttendanceCalculator.ApplyHourlyLeave(c, record,
                    AttendanceCalculator.PresenceOf(record, extraSpans), shift, _timeZone, isWorkingDay, date, hourly);
                leaveMovedStart = AttendanceCalculator.HourlyLeaveMovedStart(shift, date, hourly, _timeZone);
            }

            var manualBy = record?.ManualByEmployeeId is Guid mby ? manualByNames.GetValueOrDefault(mby) : null;
            var dayBlocks = blocksByEmployee.GetValueOrDefault(e.Id);
            rows.Add(new LiveDay(e, location, record, c, shift, leaveType, leaveAssignedBy, leaveId, manualBy,
                fv.In, fv.Out, fv.Lat, fv.Lng, fv.Id,
                dayBlocks?.Count ?? (record is null ? 0 : 1),
                dayBlocks is { Count: > 1 } ? dayBlocks[^1].CheckOutAtUtc : record?.CheckOutAtUtc,
                // Only for a split day: an ordinary row already says everything in its two cells.
                dayBlocks is { Count: > 1 }
                    ? dayBlocks.Select(b => new DayBlock(
                        b.CheckInAtUtc, b.CheckOutAtUtc, b.Id, b.WasOffline,
                        b.CheckInReceivedAtUtc, b.CheckOutReceivedAtUtc,
                        OfflineScanRules.Names(b.CheckInOfflineFlags), OfflineScanRules.Names(b.CheckOutOfflineFlags),
                        b.OfflineNeedsReview)).ToList()
                    : null,
                LeaveMovedStartLocal: leaveMovedStart));
        }

        return rows;
    }

    // Times fall back to the field visit's, so a day worked in the field shows real hours in the
    // reports instead of an empty "—" beside a worked status.
    private static DayRow ToDayRow(LiveDay d, DateOnly date) => new(
        d.Employee.Id, d.Employee.LocationId, date,
        d.Record?.CheckInAtUtc ?? d.FieldIn, d.Record?.CheckOutAtUtc ?? d.FieldOut,
        d.Computed.Status, d.Computed.WorkedMinutes, d.Computed.OvertimeMinutes, d.Computed.LateMinutes,
        d.Computed.EarlyLeaveMinutes, d.Computed.EarlyArriveMinutes,
        LeaveMinutes: d.Computed.LeaveMinutes, PaidLeaveMinutes: d.Computed.PaidLeaveMinutes,
        UnpaidLeaveMinutes: d.Computed.UnpaidLeaveMinutes);

    /// <summary>
    /// The computed rows for [from..to], scoped to the caller.
    ///
    /// DailySummary is the record of a FINISHED day — the nightly job writes yesterday and never
    /// today. So today is computed live here, and any row that happens to exist for today in the
    /// table is ignored: several admin actions (an attendance edit, a leave entry, a non-working-day
    /// change) call GenerateForDateAsync with today's date and freeze a half-finished snapshot into
    /// it. The dashboard was reading that snapshot — showing, hours later, whatever the day looked
    /// like when an admin last touched it, or zeros where no admin had.
    /// </summary>
    private async Task<(ReportAccess Access, List<DayRow> Rows, string Label)> LoadDayRowsAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct,
        DayRowsCoverage? coverage = null)
    {
        // One reading of the clock for the whole call, so «today», «yesterday» and every «Gözlənilir»
        // below are judged at the same instant.
        var nowLocal = NowLocal();
        var today = DateOnly.FromDateTime(nowLocal);
        var yesterday = today.AddDays(-1);
        var rows = new List<DayRow>();

        // Finished days: straight from the table.
        var persistedTo = to < today ? to : yesterday;
        var scoped = await LocationScope.ApplyLocationScopeAsync(
            _db, _db.DailySummaries.Where(s => s.SummaryDate >= from && s.SummaryDate <= persistedTo),
            requesterId, role, locationId, ct);
        if (scoped.Access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, rows, scoped.Label);
        if (coverage is not null)
        {
            coverage.NowLocal = nowLocal;
            coverage.PersistedTo = persistedTo;
            coverage.CompanyWide = scoped.CompanyWide;
            coverage.Branches = scoped.Branches;
        }

        if (persistedTo >= from)
        {
            rows.AddRange(await scoped.Query
                .Select(s => new DayRow(
                    s.EmployeeId, s.LocationId, s.SummaryDate, s.CheckInAtUtc, s.CheckOutAtUtc,
                    s.Status, s.WorkedMinutes, s.OvertimeMinutes, s.LateMinutes, s.EarlyLeaveMinutes, s.EarlyArriveMinutes,
                    false, s.LeaveMinutes, s.PaidLeaveMinutes, s.UnpaidLeaveMinutes))
                .ToListAsync(ct));
        }

        // Yesterday is not always finished. Two cases, both computed live like today instead of read:
        //   • the nightly job (00:30) has not written it yet — the table holds nothing for it, and every
        //     reader fell back to the calendar: the tabel printed Q for everybody, people who worked
        //     included, for half an hour each night;
        //   • a shift that began late last night may still be inside its grace, which is not cut at
        //     midnight (23:50 + 15 → 00:05). A stored row cannot know the clock, so until the longest
        //     late threshold in the company has passed since midnight, yesterday is judged live.
        var liveYesterday = from <= yesterday && yesterday <= to
            && (!rows.Any(r => r.Date == yesterday)
                || nowLocal.TimeOfDay.TotalMinutes <= await LongestGraceMinutesAsync(ct));

        var liveDays = new List<DateOnly>();
        if (liveYesterday) liveDays.Add(yesterday);
        if (from <= today && today <= to) liveDays.Add(today);

        if (liveDays.Count > 0)
        {
            var (access, employees) = await ScopedEmployeesAsync(locationId, requesterId, role, ct);
            if (access == ReportAccess.Forbidden)
                return (ReportAccess.Forbidden, [], "Forbidden");

            if (liveYesterday)
                rows.RemoveAll(r => r.Date == yesterday);
            // Who is still being set up, and since when each account exists: read once for both live days
            // (the dashboard polls this between midnight and the nightly job, when there are two).
            var ids = employees.Select(e => e.Id).ToList();
            var isOnboarding = await OnboardingCheckerAsync(ids, ct);
            var activatedOn = await ActivatedOnAsync(ids, ct);
            foreach (var day in liveDays)
                rows.AddRange(await LiveReportRowsAsync(day, employees, isOnboarding, activatedOn, nowLocal, ct));
            if (coverage is not null)
            {
                coverage.LiveDays.AddRange(liveDays);
                coverage.LivePeople.UnionWith(ids);
            }
        }

        return (ReportAccess.Allowed, rows, scoped.Label);
    }

    /// <summary>The company-local day each account was activated on — a live day before it is no day at all.</summary>
    private async Task<Dictionary<Guid, DateOnly>> ActivatedOnAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        (await _db.Employees.AsNoTracking()
            .Where(e => ids.Contains(e.Id) && e.ActivatedAtUtc != null)
            .Select(e => new { e.Id, e.ActivatedAtUtc })
            .ToListAsync(ct))
        .ToDictionary(e => e.Id, e => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(e.ActivatedAtUtc!.Value, _timeZone)));

    /// <summary>
    /// What one load of day rows covered — filled in by <see cref="LoadDayRowsAsync"/> for a caller that asks. The payroll
    /// reads it to tell which of a person's days were left out of the report because their row is at a branch outside
    /// its scope (decision list Q-12), against the very load its money was priced from: the same clock, the same days
    /// computed live, the same people.
    /// </summary>
    private sealed class DayRowsCoverage
    {
        /// <summary>The instant the load judged «today», «yesterday» and «Gözlənilir» by.</summary>
        public DateTime NowLocal { get; set; }
        /// <summary>The last day read from the table; a day after it, or one in <see cref="LiveDays"/>, was computed live.</summary>
        public DateOnly PersistedTo { get; set; }
        /// <summary>The scope kept every branch's stored days.</summary>
        public bool CompanyWide { get; set; }
        /// <summary>Otherwise the branches it kept; null for own records only (<see cref="ScopedSummaryQuery.Branches"/>).</summary>
        public IReadOnlyCollection<Guid>? Branches { get; set; }
        /// <summary>The days computed live (today; yesterday until it is settled) instead of read from the table.</summary>
        public List<DateOnly> LiveDays { get; } = [];
        /// <summary>The people the live days were computed for — those at a branch in scope NOW.</summary>
        public HashSet<Guid> LivePeople { get; } = [];
    }

    /// <summary>
    /// The report rows for a day that is still open — today, or yesterday until it is settled — made the
    /// way the nightly job (DailySummaryService.GenerateForDateAsync) will store it tonight, plus the one
    /// thing a stored row cannot know: the clock. Mirrors the job's three decisions, in its order:
    ///   1. a day before the account was activated is no day at all;
    ///   2. somebody still being set up is left out — unless a manager marked the day «Qayıb yaz», or
    ///      a leave covers it; both are somebody's decision, not an inference from silence;
    ///   3. «Qayıb yaz» with no scan, no leave and no field visit is Q — at once, never «Gözlənilir».
    /// Then <see cref="PendingRule"/>: an inferred absence that is not yet due is «Gözlənilir».
    ///
    /// The onboarding filter lives HERE and not inside ComputeDayLiveAsync on purpose: the live board
    /// shares that method and must keep showing these people, because "hasn't scanned yet" is exactly
    /// what an admin needs to see today. The board reports presence; this path feeds the summary, the
    /// tabel and the payroll, which decide money.
    /// </summary>
    private async Task<List<DayRow>> LiveReportRowsAsync(
        DateOnly date, List<ScopedEmployee> employees, Func<Guid, DateOnly, bool> isOnboarding,
        IReadOnlyDictionary<Guid, DateOnly> activatedOn, DateTime nowLocal, CancellationToken ct)
    {
        var rows = new List<DayRow>(employees.Count);
        if (employees.Count == 0)
            return rows;

        var ids = employees.Select(e => e.Id).ToList();
        var marked = (await _db.AbsenceMarks.AsNoTracking()
                .Where(a => a.Date == date && ids.Contains(a.EmployeeId))
                .Select(a => a.EmployeeId)
                .ToListAsync(ct))
            .ToHashSet();

        foreach (var d in await ComputeDayLiveAsync(date, employees, ct))
        {
            var id = d.Employee.Id;
            if (activatedOn.TryGetValue(id, out var activated) && activated > date)
                continue;
            var isMarked = marked.Contains(id);
            if (!isMarked && d.Leave is null && isOnboarding(id, date))
                continue;

            var row = ToDayRow(d, date);
            if (isMarked && d.Record is null && d.Leave is null && d.FieldIn is null)
                row = row with { Status = DailySummaryStatus.Absent };
            else if (PendingRule.IsPending(row.Status, d.Shift, date, nowLocal, d.LeaveMovedStartLocal))
                row = row with { Pending = true };
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>
    /// The longest late threshold any shift in this company has — the furthest past midnight a grace that
    /// began yesterday can reach. Branch hours and named shifts (every version) are the only two places a
    /// threshold lives. Two small reads, made only when yesterday is in the asked range.
    /// </summary>
    private async Task<int> LongestGraceMinutesAsync(CancellationToken ct)
    {
        var branch = await _db.Locations.AsNoTracking().Select(l => (int?)l.LateThresholdMinutes).MaxAsync(ct) ?? 0;
        var named = await _db.Schedules.AsNoTracking().Select(s => (int?)s.LateThresholdMinutes).MaxAsync(ct) ?? 0;
        return Math.Max(branch, named);
    }

    /// <summary>
    /// Loads once, answers many: is this employee still being set up on that date? — see
    /// <see cref="AttendanceCalculator.IsStillOnboarding"/> for the rule and why it exists. Returned
    /// as a closure because the tabel asks the question per employee-day across a whole month, and
    /// thirty per-date queries would be thirty times the same three lookups.
    /// </summary>
    private async Task<Func<Guid, DateOnly, bool>> OnboardingCheckerAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var activated = await _db.Employees
            .Where(e => ids.Contains(e.Id))
            .Select(e => new { e.Id, e.ActivatedAtUtc })
            .ToDictionaryAsync(x => x.Id, x => x.ActivatedAtUtc, ct);

        var firstPresence = await FirstPresenceAsync(ids, ct);

        return (employeeId, date) => AttendanceCalculator.IsStillOnboarding(
            date, activated.GetValueOrDefault(employeeId), firstPresence.GetValueOrDefault(employeeId), _timeZone);
    }

    /// <summary>
    /// Each person's first day of presence ever — the first scan with a check-in, or the first field visit that was
    /// started and not cancelled, whichever is earlier. Absent from the map: never turned up yet. The onboarding rule
    /// reads it, and so does the payroll (a first day inside the period with no hire date entered is said on the line).
    /// </summary>
    private async Task<Dictionary<Guid, DateOnly?>> FirstPresenceAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var firstScan = await _db.AttendanceRecords
            .Where(r => ids.Contains(r.EmployeeId) && r.CheckInAtUtc != null)
            .GroupBy(r => r.EmployeeId)
            .Select(g => new { EmployeeId = g.Key, First = g.Min(r => r.AttendanceDate) })
            .ToDictionaryAsync(x => x.EmployeeId, x => x.First, ct);

        var firstField = await _db.FieldVisits
            .Where(v => ids.Contains(v.EmployeeId) && v.CheckInAtUtc != null
                        && v.Status != FieldVisitStatus.Cancelled)
            .GroupBy(v => v.EmployeeId)
            .Select(g => new { EmployeeId = g.Key, First = g.Min(v => v.VisitDate) })
            .ToDictionaryAsync(x => x.EmployeeId, x => x.First, ct);

        var first = new Dictionary<Guid, DateOnly?>();
        foreach (var id in firstScan.Keys.Concat(firstField.Keys).Distinct())
        {
            var a = firstScan.TryGetValue(id, out var s1) ? s1 : (DateOnly?)null;
            var b = firstField.TryGetValue(id, out var s2) ? s2 : (DateOnly?)null;
            first[id] = a is null ? b : b is null ? a : (a < b ? a : b);
        }
        return first;
    }

    // The Azerbaijani T-13 codes the tabel prints. Kept here so the legend the UI shows and the codes
    // the grid fills always come from one place — a legend that disagrees with the cells is worse than
    // no legend.
    private const string CodeWorked = "İ";      // işlədi — turned up
    private const string CodeAbsent = "Q";      // qayıb — unexcused absence on a working day
    private const string CodeVacation = "M";    // məzuniyyət — annual leave
    private const string CodeSick = "X";        // xəstəlik
    private const string CodeUnpaid = "ÖM";     // ödənişsiz məzuniyyət
    private const string CodePermission = "İC"; // icazə — short excused absence
    private const string CodeBusinessTrip = "Ez"; // ezamiyyət — work trip, no scan but working & paid
    private const string CodeHoliday = "B";     // bayram / admin-declared non-working day
    private const string CodeWeekend = "H";     // həftələrarası istirahət — off per the work-day mask
    // A rest day somebody GRANTED, as opposed to the calendar's own H. They are different facts: H is
    // "the roster says this person is not due today", İs is "a manager decided this person is off".
    // Printing both as H lost the second one entirely — and, worse, an İstirahət for anyone still
    // inside the onboarding window fell through LeaveCodeFor's default and printed «M», turning a
    // rest day into a day of annual leave on the timesheet the accountant reconciles.
    private const string CodeRest = "İs";       // təyin edilmiş istirahət — a granted day off
    private const string CodeFuture = "";       // a day that has not happened yet this month
    // «Gözlənilir» — a working day whose start + late grace has not passed yet (PendingRule). Only ever
    // today's column, or yesterday's for the minutes a late-night grace runs past midnight; a finished
    // month never prints it. Counted in neither İş nor Qayıb.
    private const string CodePending = "G";
    // İmport olunub, hələ ilk skanı yoxdur (bax IsStillOnboarding). Qayıb DEYİL: telefon hələ
    // paylanmayıb — bu günlər tabeldə də, maaşda da heç kimin əleyhinə işləmir.
    private const string CodeNotActivated = "–";

    /// <summary>A flexible day's hours as the tabel prints them: «8», «7.5» — one decimal, none when whole.</summary>
    private static string FormatHours(int minutes)
        => Math.Round(minutes / 60.0, 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private static readonly IReadOnlyList<TabelLegendItem> TabelLegend = new[]
    {
        new TabelLegendItem(CodeWorked, "İşlədi"),
        new TabelLegendItem(CodeAbsent, "Qayıb (icazəsiz)"),
        new TabelLegendItem(CodeVacation, "Məzuniyyət"),
        new TabelLegendItem(CodeSick, "Xəstəlik"),
        new TabelLegendItem(CodeUnpaid, "Ödənişsiz məzuniyyət"),
        new TabelLegendItem(CodePermission, "İcazə"),
        new TabelLegendItem(CodeBusinessTrip, "Ezamiyyət"),
        new TabelLegendItem(CodeHoliday, "Bayram / qeyri-iş günü"),
        new TabelLegendItem(CodeWeekend, "Həftəlik istirahət"),
        new TabelLegendItem(CodeRest, "İstirahət (təyin edilmiş)"),
        new TabelLegendItem(CodeNotActivated, "Aktivləşdirməyib (ilk skana qədər)"),
        new TabelLegendItem(CodePending, "Gözlənilir — növbə və gecikmə həddi hələ bitməyib"),
    };

    public async Task<(ReportAccess Access, TabelReport? Report)> GetTabelAsync(
        int year, int month, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        if (month is < 1 or > 12)
            return (ReportAccess.Forbidden, null);

        var daysInMonth = DateTime.DaysInMonth(year, month);
        var from = new DateOnly(year, month, 1);
        var to = new DateOnly(year, month, daysInMonth);
        var today = LocalToday();

        // The same computed day rows the summary uses — status + worked minutes per employee per day,
        // scoped to the caller. Reusing it is what keeps the tabel honest against every other report.
        var (access, dayRows, label) = await LoadDayRowsAsync(from, to, locationId, requesterId, role, ct);
        // The cells a person corrected themselves (the single-admin rule) — marked on the grid and in the file.
        var selfDays = await SelfCorrection.DaysAsync(_db, from, to, null, ct);
        if (access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, null);

        // The roster itself, so an employee who was absent all month still gets a row — reports that
        // only list who showed up hide exactly the people a timesheet exists to catch.
        var (empAccess, employees) = await ScopedEmployeesAsync(locationId, requesterId, role, ct);
        if (empAccess == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, null);

        var employeeIds = employees.Select(e => e.Id).ToList();
        var isOnboarding = await OnboardingCheckerAsync(employeeIds, ct);
        var meta = await _db.Employees
            .Where(e => employeeIds.Contains(e.Id))
            .Select(e => new { e.Id, e.Position, e.LocationId })
            .ToListAsync(ct);
        var positionById = meta.ToDictionary(m => m.Id, m => m.Position);
        var locationById = meta.ToDictionary(m => m.Id, m => m.LocationId);
        var allLocations = await _db.Locations.ToListAsync(ct);
        var locationNames = allLocations.ToDictionary(l => l.Id, l => l.Name);
        var locationEntityById = allLocations.ToDictionary(l => l.Id);
        var tabelSchedules = await _db.Schedules.ToDictionaryAsync(sc => sc.Id, ct);
        // The whole month's cover shifts in one query — the grid walks every employee-day, and a
        // per-cell lookup is how a tabel becomes a minute.
        var tabelOverrides = await ShiftOverrideMap.LoadAsync(_db, from, to, employeeIds, ct);

        // DailySummaryStatus collapses every kind of approved leave into OnLeave; the tabel has to
        // tell M from X from ÖM, so the leave type comes straight from the LeaveRecords for the month.
        // «Elastik qrafik» with a WEEKLY norm is compared over whole Monday-to-Sunday weeks, so the weeks at the month's
        // edges reach into the months beside it. Every month-only question below still asks only the month's dates.
        var weekFrom = from.AddDays(-(((int)from.DayOfWeek + 6) % 7));
        var weekTo = to.AddDays(6 - (((int)to.DayOfWeek + 6) % 7));
        var anyWeeklyNorm = tabelSchedules.Values.Any(sc =>
            sc.IsFlexible && sc.FlexibleNormPeriod == FlexibleNormPeriod.Week && sc.FlexibleNormMinutes is > 0);

        var leaves = await _db.LeaveRecords
            .Where(l => employeeIds.Contains(l.EmployeeId) && l.FromDate <= weekTo && l.ToDate >= weekFrom)
            .Select(l => new { l.EmployeeId, l.FromDate, l.ToDate, l.Type })
            .ToListAsync(ct);

        // Is there an approved leave covering this person on this day at all? Asked separately from
        // the code below because an explicitly recorded leave has to BEAT the onboarding guard — see
        // the loop. LeaveCodeFor cannot answer it: its fallback deliberately returns «M».
        bool HasLeave(Guid employeeId, DateOnly date) =>
            leaves.Any(l => l.EmployeeId == employeeId && l.FromDate <= date && l.ToDate >= date);

        // «Qayıb yaz» for the month. A manager's mark is precisely how somebody who has never scanned
        // gets a Qayıb (see AbsenceMark) — the nightly job writes it, and the payroll deducts it. The
        // onboarding guard below swallowed it all the same and printed «–», so the tabel showed no
        // absence on a day the payroll was charging for. Like a leave, the mark is somebody's
        // decision, and it beats the guard (owner, 2026-11-14: «Qayıb yaz» is Q in every calculation).
        var marks = (await _db.AbsenceMarks.AsNoTracking()
                .Where(a => employeeIds.Contains(a.EmployeeId) && a.Date >= from && a.Date <= to)
                .Select(a => new { a.EmployeeId, a.Date })
                .ToListAsync(ct))
            .Select(a => (a.EmployeeId, a.Date))
            .ToHashSet();
        // …but only from the day the account existed: the nightly job skips a day before activation
        // outright, mark or not, so nothing is stored or deducted for it and the tabel must not invent it.
        var activatedOn = (await _db.Employees.AsNoTracking()
                .Where(x => employeeIds.Contains(x.Id) && x.ActivatedAtUtc != null)
                .Select(x => new { x.Id, x.ActivatedAtUtc })
                .ToListAsync(ct))
            .ToDictionary(x => x.Id, x => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(x.ActivatedAtUtc!.Value, _timeZone)));
        bool HasMark(Guid employeeId, DateOnly date) =>
            marks.Contains((employeeId, date))
            && (!activatedOn.TryGetValue(employeeId, out var activated) || date >= activated);

        string LeaveCodeFor(Guid employeeId, DateOnly date)
        {
            var leave = leaves.FirstOrDefault(l => l.EmployeeId == employeeId && l.FromDate <= date && l.ToDate >= date);
            return leave?.Type switch
            {
                LeaveType.Vacation => CodeVacation,
                LeaveType.Sick => CodeSick,
                LeaveType.Unpaid => CodeUnpaid,
                LeaveType.Permission => CodePermission,
                LeaveType.BusinessTrip => CodeBusinessTrip,
                // Rest reached this switch through the onboarding branch below and, having no arm of
                // its own, fell into the default and printed «M» — the owner's complaint, literally:
                // a rest day became a day of annual leave. Two thirds of every leave ever filed here
                // is an İstirahət, and 227 people have never scanned, so the two populations meet.
                LeaveType.Rest => CodeRest,
                _ => CodeVacation, // OnLeave with no matching row (shouldn't happen) — treat as leave, not absence
            };
        }

        // «H» or «İs»: the calendar's own day off, or one somebody granted. Both are days off and
        // neither costs pay — the difference is whether a human decided it, which is exactly what the
        // manager who filed it wants to see again afterwards.
        string RestCodeFor(Guid employeeId, DateOnly date) =>
            leaves.Any(l => l.EmployeeId == employeeId && l.FromDate <= date && l.ToDate >= date
                            && l.Type == LeaveType.Rest)
                ? CodeRest
                : CodeWeekend;

        // Fast lookup of the computed day per (employee, date).
        var byKey = dayRows.ToDictionary(r => (r.EmployeeId, r.Date));

        // SEC-003: the days whose offline (phone) time nobody has checked yet — «!» on those cells.
        var offlineDays = await OfflineDaysAsync(from, to, employeeIds, ct);

        // Company holidays, for the flexible norm: a bayram is not a day anybody is expected to make hours on.
        var monthHolidays = await _db.NonWorkingDays
            .Where(n => n.Date >= weekFrom && n.Date <= weekTo)
            .Select(n => new { n.Date, n.LocationId })
            .ToListAsync(ct);

        // The hours of the edge weeks' days outside the month — only when somebody has a weekly norm, and only up to
        // today. The same computed rows as the month's, so a week's total cannot disagree with its own cells.
        var edgeMinutes = new Dictionary<(Guid, DateOnly), int>();
        if (anyWeeklyNorm)
        {
            foreach (var (edgeFrom, edgeTo) in new[] { (weekFrom, from.AddDays(-1)), (to.AddDays(1), weekTo < today ? weekTo : today) })
            {
                if (edgeFrom > edgeTo) continue;
                var (_, edgeRows, _) = await LoadDayRowsAsync(edgeFrom, edgeTo, locationId, requesterId, role, ct);
                foreach (var er in edgeRows)
                    edgeMinutes[(er.EmployeeId, er.Date)] = er.WorkedMinutes;
            }
        }

        var rows = new List<TabelRow>(employees.Count);
        foreach (var e in employees.OrderBy(e => e.FullName))
        {
            var codes = new string[daysInMonth];
            int worked = 0, absent = 0, leave = 0, workedMinutes = 0;
            // «Elastik qrafik»: the hours to print on a flexible day instead of its code, and the norm so far.
            string?[]? flexCells = null;
            double normMinutes = 0;
            var anyNorm = false;
            // Weekly norm: the week (by its Monday) and the norm in force in it, the latest day winning.
            Dictionary<DateOnly, int>? weekNorms = null;

            for (var day = 1; day <= daysInMonth; day++)
            {
                var date = new DateOnly(year, month, day);

                // A day that hasn't arrived yet is not an absence — the month isn't over.
                if (date > today)
                {
                    codes[day - 1] = CodeFuture;
                    continue;
                }

                // Still being set up: the summary rows for these days were deliberately never written
                // (or were removed), but the fallback below re-derives Q from the CALENDAR — "a work
                // day with no record is absent" — so without this guard the tabel resurrects every
                // absence the onboarding rule just cleared. Checked before both branches for the same
                // reason, and it does not touch the absent counter.
                // A recorded leave BEATS the onboarding guard.
                //
                // Both say "do not judge this day", and when they disagree the tabel must print the
                // one somebody asserted. «Aktivləşdirməyib» is an inference drawn from silence — this
                // person has never scanned, so we cannot know; «Məzuniyyət» is a fact an admin
                // entered. The guard ran first and swallowed it: a man on annual leave from 3 August
                // to 6 September, activated on the 25th and therefore still inside the grace window,
                // printed «–» on every cell of his holiday instead of «M». His employer had recorded
                // the leave and the timesheet denied it.
                if (isOnboarding(e.Id, date) && !HasLeave(e.Id, date) && !HasMark(e.Id, date))
                {
                    codes[day - 1] = CodeNotActivated;
                    continue;
                }
                if (isOnboarding(e.Id, date) && !HasMark(e.Id, date))
                {
                    // On leave and still onboarding: print the leave. Falls through to no summary row
                    // (none was written for these days), which the branch below would otherwise read
                    // from the calendar as absence.
                    var onboardingCode = LeaveCodeFor(e.Id, date);
                    codes[day - 1] = onboardingCode;
                    // A rest day is NOT leave and must not be counted as one — the same rule the
                    // summary already follows by keeping RestDays out of LeaveDays. Counting it here
                    // was how one İstirahət became one day of annual leave on the row's total.
                    if (onboardingCode != CodeRest) leave++;
                    continue;
                }

                string code;
                if (byKey.TryGetValue((e.Id, date), out var d))
                {
                    code = d.Status switch
                    {
                        // Any activity is worked time, including a missing check-out — that is a
                        // check-out problem for another screen, not an absence here.
                        DailySummaryStatus.OnTime or DailySummaryStatus.Late or DailySummaryStatus.Incomplete => CodeWorked,
                        DailySummaryStatus.Absent when d.Pending => CodePending,
                        DailySummaryStatus.Absent => CodeAbsent,
                        DailySummaryStatus.OnLeave => LeaveCodeFor(e.Id, date),
                        DailySummaryStatus.Permission => CodePermission,
                        // DayOff carries two different facts under one value: the roster's own day
                        // off, and a rest day a manager granted. Only the leave record can tell them
                        // apart, and it is right here — so ask it instead of printing both as «H».
                        DailySummaryStatus.DayOff => RestCodeFor(e.Id, date),
                        _ => CodeAbsent,
                    };
                    workedMinutes += d.WorkedMinutes;
                }
                else
                {
                    // No computed row (e.g. an employee added mid-month): fall back to the calendar —
                    // a work day with no record is absent, a non-work day is rest. Resolved through
                    // the same shift rule as everything else, so a rotation still reads correctly here.
                    var loc = locationEntityById.GetValueOrDefault(locationById.GetValueOrDefault(e.Id));
                    code = loc is null
                        ? CodeAbsent
                        : EffectiveShift.Resolve(
                              e.WorkStart, e.WorkEnd, e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                              tabelOverrides.ScheduleFor(e.Id, date, e.ScheduleId, tabelSchedules), loc)
                          .IsWorkingDay(date) ? CodeAbsent : CodeWeekend;
                }

                codes[day - 1] = code;
                if (code == CodeWorked) worked++;
                else if (code == CodeAbsent) absent++;
                else if (code is CodeVacation or CodeSick or CodeUnpaid or CodePermission or CodeBusinessTrip) leave++;

                // «Elastik qrafik» — asked of the shift THIS DAY was worked under (a revision answers for a day before
                // the company switched), so a month that changed mode mid-way prints codes up to the switch and
                // hours after it.
                var dayLocation = locationEntityById.GetValueOrDefault(locationById.GetValueOrDefault(e.Id));
                if (dayLocation is not null)
                {
                    var dayShift = EffectiveShift.Resolve(
                        e.WorkStart, e.WorkEnd, e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                        tabelOverrides.ScheduleFor(e.Id, date, e.ScheduleId, tabelSchedules), dayLocation);
                    if (dayShift.IsFlexible)
                    {
                        flexCells ??= new string?[daysInMonth];
                        var dayMinutes = byKey.TryGetValue((e.Id, date), out var fd) ? fd.WorkedMinutes : 0;
                        flexCells[day - 1] = code switch
                        {
                            // A session nobody closed is not «0 saat»: it is an open question for the admin.
                            CodeWorked when byKey.TryGetValue((e.Id, date), out var od)
                                            && od.Status == DailySummaryStatus.Incomplete => "Açıq",
                            CodeWorked => FormatHours(dayMinutes),
                            // No scan on a flexible day: nothing was due, nothing was missed — just no hours.
                            CodeWeekend => "0",
                            // Leave, a granted rest day, «–»: the code says it.
                            _ => null,
                        };

                        // The norm, for comparison only.
                        // - Daily: summed over the norm's days; leave and holidays are not days anybody is expected to
                        //   make hours on.
                        // - Weekly: NEVER divided into days. The week's whole total is set against it, week by week,
                        //   below: 40 hours is 40 hours however the person spreads them.
                        if (dayShift.NormMinutes is int norm)
                        {
                            if (dayShift.NormPeriod == FlexibleNormPeriod.Week)
                            {
                                weekNorms ??= new Dictionary<DateOnly, int>();
                                weekNorms[date.AddDays(-(((int)date.DayOfWeek + 6) % 7))] = norm;
                            }
                            else if (dayShift.IsNormDay(date) && !HasLeave(e.Id, date)
                                     && !monthHolidays.Any(h => h.Date == date && (h.LocationId == null || h.LocationId == dayLocation.Id)))
                            {
                                anyNorm = true;
                                normMinutes += norm;
                            }
                        }
                    }
                }
            }

            // The weekly norm, week by week: the norm as set, against everything worked Monday to Sunday.
            List<TabelNormWeek>? normWeeks = null;
            if (weekNorms is not null)
            {
                var homeLocation = locationById.GetValueOrDefault(e.Id);
                normWeeks = weekNorms.OrderBy(w => w.Key).Select(w =>
                {
                    var monday = w.Key;
                    var sunday = monday.AddDays(6);
                    var minutes = 0;
                    var interrupted = false;
                    for (var dd = monday; dd <= sunday && dd <= today; dd = dd.AddDays(1))
                    {
                        minutes += dd >= from && dd <= to
                            ? (byKey.TryGetValue((e.Id, dd), out var wr) ? wr.WorkedMinutes : 0)
                            : edgeMinutes.GetValueOrDefault((e.Id, dd));
                        interrupted |= HasLeave(e.Id, dd)
                            || monthHolidays.Any(h => h.Date == dd && (h.LocationId == null || h.LocationId == homeLocation));
                    }
                    return new TabelNormWeek(monday, sunday, Math.Round(w.Value / 60.0, 1), Math.Round(minutes / 60.0, 1),
                        Finished: sunday < today, HasLeaveOrHoliday: interrupted);
                }).ToList();
            }

            // Admin-declared holidays turn a weekend/absent cell into B. Applied last so it wins over
            // the calendar but never over a real check-in.
            rows.Add(new TabelRow(
                e.Id, e.FullName,
                positionById.GetValueOrDefault(e.Id),
                locationNames.GetValueOrDefault(e.LocationId, ""),
                codes, worked, absent, leave, Math.Round(workedMinutes / 60.0, 1),
                selfDays.Where(x => x.EmployeeId == e.Id).Select(x => x.Date.Day).Order().ToList(),
                flexCells,
                anyNorm ? Math.Round(normMinutes / 60.0, 1) : null,
                normWeeks,
                normWeeks is { Count: > 0 } ? normWeeks[^1].NormHours : null,
                OfflineSuspectDays: SuspectDaysOf(offlineDays, e.Id)));
        }

        // Overlay admin-declared non-working days (bayram) as B, on the cells that are otherwise empty
        // rest days — done once for the whole grid rather than per employee-day.
        await ApplyHolidaysAsync(rows, employees, year, month, daysInMonth, today, ct);

        return (ReportAccess.Allowed, new TabelReport(year, month, label, daysInMonth, rows, TabelLegend));
    }

    /// <summary>Marks admin-declared non-working days as B (bayram) across the grid, on rest cells
    /// only — a holiday someone still came in for stays İ.</summary>
    private async Task ApplyHolidaysAsync(
        List<TabelRow> rows, List<ScopedEmployee> employees, int year, int month, int daysInMonth,
        DateOnly today, CancellationToken ct)
    {
        var from = new DateOnly(year, month, 1);
        var to = new DateOnly(year, month, daysInMonth);
        var holidays = await _db.NonWorkingDays
            .Where(n => n.Date >= from && n.Date <= to)
            .Select(n => new { n.Date, n.LocationId })
            .ToListAsync(ct);
        if (holidays.Count == 0) return;

        var locationByEmployee = employees.ToDictionary(e => e.Id, e => e.LocationId);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var empLoc = locationByEmployee.GetValueOrDefault(row.EmployeeId);
            var codes = row.Days.ToArray();
            var flex = row.FlexibleCells?.ToArray();
            foreach (var h in holidays)
            {
                if (h.Date > today) continue;
                if (h.LocationId is Guid hl && hl != empLoc) continue; // location-specific holiday
                var idx = h.Date.Day - 1;
                // Only the CALENDAR's own rest cell → holiday. Never worked time, leave or an absence
                // (recolouring an absence would silently drop it from the AbsentDays total above) —
                // and deliberately never CodeRest either: a bayram falling on a day somebody was
                // granted off does not undo the granting, and overwriting it lost the day twice, first
                // into the weekend and then into the holiday.
                if (codes[idx] == CodeWeekend)
                {
                    codes[idx] = CodeHoliday;
                    // A flexible day with no scan that is a bayram reads «B», not «0».
                    if (flex is not null && flex[idx] == "0")
                        flex[idx] = null;
                }
            }
            rows[i] = row with { Days = codes, FlexibleCells = flex };
        }
    }

    /// <summary>
    /// A «late» longer than this is not lateness — it is the wrong shift on file (a night worker judged
    /// against a day shift). Production, October 2026: 102 «late» days of more than eight hours, one
    /// person averaging 13.8 hours a day, more than half of all late minutes. Such a day still counts as
    /// worked; it just carries no lateness verdict, so the ranking shows people who came late, not
    /// people whose schedule is wrong.
    /// </summary>
    public const int HrStatsLateCapMinutes = 240;

    public async Task<(ReportAccess Access, HrStatsReport? Report)> GetHrStatsAsync(
        DateOnly? from, DateOnly? to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        var today = LocalToday();
        var end = to is DateOnly t && t < today ? t : today;
        var start = from ?? new DateOnly(today.Year, today.Month, 1);
        if (start > end) start = end;

        var (access, employees) = await ScopedEmployeesAsync(locationId, requesterId, role, ct);
        if (access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, null);
        var ids = employees.Select(e => e.Id).ToList();

        // Finished days only — DailySummary is the record of a day that has ended. Aggregated in the
        // database: one row per person, whatever the length of the period.
        var countedTo = end < today ? end : today.AddDays(-1);
        var scoped = await LocationScope.ApplyLocationScopeAsync(
            _db, _db.DailySummaries.AsNoTracking().Where(s => s.SummaryDate >= start && s.SummaryDate <= countedTo),
            requesterId, role, locationId, ct);
        if (scoped.Access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, null);
        var days = countedTo >= start
            ? await scoped.Query
                .GroupBy(s => s.EmployeeId)
                .Select(g => new
                {
                    EmployeeId = g.Key,
                    OnTime = g.Count(s => s.Status == DailySummaryStatus.OnTime),
                    // Every late day still counts as worked; only a believable one counts as late.
                    LateAll = g.Count(s => s.Status == DailySummaryStatus.Late),
                    Late = g.Count(s => s.Status == DailySummaryStatus.Late && s.LateMinutes <= HrStatsLateCapMinutes),
                    LateMinutes = g.Sum(s => s.Status == DailySummaryStatus.Late && s.LateMinutes <= HrStatsLateCapMinutes ? s.LateMinutes : 0),
                    Open = g.Count(s => s.Status == DailySummaryStatus.Incomplete),
                    Absent = g.Count(s => s.Status == DailySummaryStatus.Absent),
                })
                .ToDictionaryAsync(x => x.EmployeeId, ct)
            : new();

        // «Elastik qrafik»: nobody is DUE on a flexible day, so it has no place in an attendance or a punctuality
        // rate. Counted as worked with nothing ever absent, every flexible person read 100 %. Their flexible days
        // come out of both rates and are counted on their own (FlexibleWorkedDays); fixed days before or after a
        // switch still count as they always did. Only a company that has a flexible shift pays for this pass.
        var flexibleWorked = new Dictionary<Guid, int>();
        if (countedTo >= start && await _db.Schedules.AnyAsync(sc => sc.IsFlexible, ct))
        {
            var hrSchedules = await _db.Schedules.AsNoTracking().ToDictionaryAsync(sc => sc.Id, ct);
            var hrOverrides = await ShiftOverrideMap.LoadAsync(_db, start, countedTo, ids, ct);
            var flexDates = new Dictionary<Guid, HashSet<DateOnly>>();
            foreach (var e in employees)
                for (var date = start; date <= countedTo; date = date.AddDays(1))
                    if (hrOverrides.ScheduleFor(e.Id, date, e.ScheduleId, hrSchedules) is { IsFlexible: true })
                    {
                        if (!flexDates.TryGetValue(e.Id, out var set))
                            flexDates[e.Id] = set = new HashSet<DateOnly>();
                        set.Add(date);
                    }

            if (flexDates.Count > 0)
            {
                var flexPeople = flexDates.Keys.ToList();
                var theirDays = await scoped.Query
                    .Where(sm => flexPeople.Contains(sm.EmployeeId))
                    .Select(sm => new { sm.EmployeeId, sm.SummaryDate, sm.Status, sm.LateMinutes })
                    .ToListAsync(ct);
                foreach (var g in theirDays.GroupBy(sm => sm.EmployeeId))
                {
                    var flex = flexDates[g.Key];
                    flexibleWorked[g.Key] = g.Count(sm => flex.Contains(sm.SummaryDate)
                        && sm.Status is DailySummaryStatus.OnTime or DailySummaryStatus.Late or DailySummaryStatus.Incomplete);
                    var fixedDays = g.Where(sm => !flex.Contains(sm.SummaryDate)).ToList();
                    // The same shape as the database aggregate above, recounted over the fixed-hours days only.
                    days[g.Key] = new
                    {
                        EmployeeId = g.Key,
                        OnTime = fixedDays.Count(sm => sm.Status == DailySummaryStatus.OnTime),
                        LateAll = fixedDays.Count(sm => sm.Status == DailySummaryStatus.Late),
                        Late = fixedDays.Count(sm => sm.Status == DailySummaryStatus.Late && sm.LateMinutes <= HrStatsLateCapMinutes),
                        LateMinutes = fixedDays.Sum(sm => sm.Status == DailySummaryStatus.Late && sm.LateMinutes <= HrStatsLateCapMinutes ? sm.LateMinutes : 0),
                        Open = fixedDays.Count(sm => sm.Status == DailySummaryStatus.Incomplete),
                        Absent = fixedDays.Count(sm => sm.Status == DailySummaryStatus.Absent),
                    };
                }
            }
        }

        // Sick leave and permissions from the leave register — DailySummary folds every leave type
        // into one status, so it cannot tell a sick day from a holiday. Type and dates only.
        var leaves = await _db.LeaveRecords.AsNoTracking()
            .Where(l => (l.Type == LeaveType.Sick || l.Type == LeaveType.Permission)
                        && l.FromDate <= end && l.ToDate >= start && ids.Contains(l.EmployeeId))
            .Select(l => new { l.EmployeeId, l.Type, l.FromDate, l.ToDate })
            .ToListAsync(ct);
        static int Overlap(DateOnly a, DateOnly b, DateOnly from, DateOnly to)
        {
            var lo = a > from ? a : from;
            var hi = b < to ? b : to;
            return hi >= lo ? hi.DayNumber - lo.DayNumber + 1 : 0;
        }
        var leaveBy = leaves.GroupBy(l => l.EmployeeId).ToDictionary(g => g.Key, g => new
        {
            SickCount = g.Count(l => l.Type == LeaveType.Sick && l.FromDate <= countedTo),
            SickDays = g.Where(l => l.Type == LeaveType.Sick).Sum(l => Overlap(l.FromDate, l.ToDate, start, countedTo)),
            PermCount = g.Count(l => l.Type == LeaveType.Permission && l.FromDate <= countedTo),
            PermDays = g.Where(l => l.Type == LeaveType.Permission).Sum(l => Overlap(l.FromDate, l.ToDate, start, countedTo)),
            SickToday = g.Any(l => l.Type == LeaveType.Sick && l.FromDate <= today && l.ToDate >= today),
            PermToday = g.Any(l => l.Type == LeaveType.Permission && l.FromDate <= today && l.ToDate >= today),
        });

        // Today, live — the same computation as the board, never a stored snapshot.
        var (_, todayRows, _) = await LoadDayRowsAsync(today, today, locationId, requesterId, role, ct);
        var todayBy = todayRows.GroupBy(r => r.EmployeeId).ToDictionary(g => g.Key, g => g.First());

        var locationIds = employees.Select(e => e.LocationId).Distinct().ToList();
        var locationNames = await _db.Locations.AsNoTracking()
            .Where(l => locationIds.Contains(l.Id))
            .Select(l => new { l.Id, l.Name })
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        static double? Percent(int part, int whole) => whole > 0 ? Math.Round(100.0 * part / whole, 1) : null;

        var rows = employees.Select(e =>
        {
            var d = days.GetValueOrDefault(e.Id);
            var lv = leaveBy.GetValueOrDefault(e.Id);
            var worked = (d?.OnTime ?? 0) + (d?.LateAll ?? 0) + (d?.Open ?? 0);
            var absent = d?.Absent ?? 0;
            string? now = null;
            if (lv?.SickToday == true) now = "sick";
            else if (lv?.PermToday == true) now = "permission";
            else if (todayBy.TryGetValue(e.Id, out var r))
                now = r.Status switch
                {
                    DailySummaryStatus.Late => r.LateMinutes <= HrStatsLateCapMinutes ? "late" : "present",
                    DailySummaryStatus.OnTime or DailySummaryStatus.Incomplete => "present",
                    DailySummaryStatus.Permission => "permission",
                    DailySummaryStatus.OnLeave => "leave",
                    DailySummaryStatus.DayOff => "dayOff",
                    DailySummaryStatus.Absent when r.Pending => "pending",
                    DailySummaryStatus.Absent => "absent",
                    _ => null,
                };
            return new HrStatsEmployee(
                e.Id, e.FullName, e.LocationId, locationNames.GetValueOrDefault(e.LocationId) ?? "—", e.Position,
                worked, d?.OnTime ?? 0, d?.Late ?? 0, d?.LateMinutes ?? 0, absent,
                lv?.PermCount ?? 0, lv?.PermDays ?? 0, lv?.SickCount ?? 0, lv?.SickDays ?? 0,
                Percent(worked, worked + absent), Percent(d?.OnTime ?? 0, (d?.OnTime ?? 0) + (d?.Late ?? 0)), now,
                flexibleWorked.GetValueOrDefault(e.Id));
        }).OrderBy(r => r.Name).ToList();

        var byLocation = rows.GroupBy(r => r.LocationId)
            .Select(g => new HrStatsLocation(
                g.Key, g.First().LocationName, g.Count(),
                Percent(g.Sum(r => r.WorkedDays), g.Sum(r => r.WorkedDays + r.AbsentDays)),
                g.Sum(r => r.LateDays), g.Sum(r => r.PermissionCount), g.Sum(r => r.SickDays)))
            .OrderBy(l => l.Name)
            .ToList();

        return (ReportAccess.Allowed, new HrStatsReport(
            start, end, countedTo,
            rows.Count,
            rows.Count(r => r.Today is "present" or "late"),
            rows.Count(r => r.Today == "late"),
            rows.Count(r => r.Today == "permission"),
            rows.Count(r => r.Today == "sick"),
            Percent(rows.Sum(r => r.WorkedDays), rows.Sum(r => r.WorkedDays + r.AbsentDays)),
            rows, byLocation));
    }

    public async Task<(ReportAccess Access, AttendanceReport? Report)> GetSummaryAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        var (access, report, _) = await SummaryWithDaysAsync(from, to, locationId, requesterId, role, ct);
        return (access, report);
    }

    /// <summary>
    /// The summary AND the day rows it was counted from. The payroll prices those same rows day by day (which month a
    /// day falls in, whether it was a working day, whether it was inside the person's employment), and it must read
    /// the very rows the totals beside it were counted from: a second load would read the clock a second time, and a
    /// «Gözlənilir» turning «Qayıb» between the two would put one absence in the column and another in the money.
    /// Only rows of people on the report come back.
    ///
    /// <paramref name="daysFrom"/>, when earlier than <paramref name="from"/>, loads the rows from that day on in the
    /// SAME load (one reading of the clock) and returns them too — the payroll's running count from the 1st of the
    /// month. The summary itself is counted from <paramref name="from"/> only.
    /// </summary>
    private async Task<(ReportAccess Access, AttendanceReport? Report, List<DayRow> Days)> SummaryWithDaysAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct,
        DateOnly? daysFrom = null, DayRowsCoverage? coverage = null)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        // Same scope authority for JSON and Excel — export cannot bypass it. Today is computed live
        // rather than read from DailySummary; see LoadDayRowsAsync.
        var loadFrom = daysFrom is DateOnly early && early < from ? early : from;
        var (access, loadedRows, label) = await LoadDayRowsAsync(loadFrom, to, locationId, requesterId, role, ct, coverage);
        if (access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, null, []);
        var dayRows = loadFrom < from ? loadedRows.Where(r => r.Date >= from).ToList() : loadedRows;

        var (employeeNames, locationNames) = await NamesForAsync(dayRows, ct);
        var rows = dayRows
            .Where(r => employeeNames.ContainsKey(r.EmployeeId))
            .Select(r => new
            {
                r.EmployeeId,
                FullName = employeeNames[r.EmployeeId],
                // The row's OWN location, not the employee's current one: a day belongs to wherever
                // they were working that day, and this report is history.
                LocationName = locationNames.GetValueOrDefault(r.LocationId, string.Empty),
                r.Status,
                r.Pending,
                // Carried so an Ezamiyyət day can be told from an annual-leave one below; both arrive
                // here as OnLeave and the status alone cannot separate them.
                r.Date,
                r.WorkedMinutes,
                r.OvertimeMinutes,
                r.EarlyLeaveMinutes,
                r.EarlyArriveMinutes,
                r.LeaveMinutes,
                r.PaidLeaveMinutes,
                r.UnpaidLeaveMinutes,
            })
            .ToList();

        // Unpaid hourly leave as days, each day against its own shift — read only for the days that have it.
        var unpaidShare = await HourlyLeaveShare.UnpaidDayShareAsync(_db,
            rows.Where(x => x.UnpaidLeaveMinutes > 0).Select(x => (x.EmployeeId, x.Date, x.UnpaidLeaveMinutes)).ToList(), ct);

        // Which of those OnLeave days were Ezamiyyət. DailySummary stores only the status, so the
        // type comes from LeaveRecords — the same source and the same shape as the tabel's
        // LeaveCodeFor and the profile's LeaveTypeFor, rather than threading a field through the
        // shared DayRow that the persisted path cannot fill.
        // Every leave in range, with its TYPE — not just the business trips.
        //
        // It used to load only Ezamiyyət, because that was the only distinction anyone had asked for.
        // Everything else fell into one LeaveDays bucket read off DailySummary.Status == OnLeave,
        // which is a status, not a type: «Məzuniyyət», «Xəstəlik», «Ödənişsiz» and «İstirahət» are
        // all stored as OnLeave and became indistinguishable the moment they were counted. That is
        // the trap this codebase has hit before — reading the label from the status.
        var leaveSpans = await _db.LeaveRecords
            .Where(l => l.FromDate <= to && l.ToDate >= from)
            .Select(l => new { l.EmployeeId, l.FromDate, l.ToDate, l.Type })
            .ToListAsync(ct);

        // The type covering this person on this day, or null when nothing does. Same shape and same
        // source as the tabel's LeaveCodeFor, so the T-13 grid and these totals cannot disagree about
        // what a day was.
        LeaveType? LeaveTypeOn(Guid employeeId, DateOnly date) => leaveSpans
            .Where(l => l.EmployeeId == employeeId && l.FromDate <= date && l.ToDate >= date)
            .Select(l => (LeaveType?)l.Type)
            .FirstOrDefault();

        // Was this person scheduled to work on this date at all?
        //
        // AttendanceCalculator.IsScheduledWorkingDay is the ONE place that decides it — a rotation
        // (WorkCycleDays) if they have one, otherwise their location's 7-day WorkDaysMask — and
        // holidays (NonWorkingDay) apply on top of either. Asked here for exactly one purpose: to
        // take the weekends and bayrams that fall INSIDE a leave back out of the payroll's divisor.
        var reportEmployeeIds = rows.Select(r => r.EmployeeId).Distinct().ToList();
        var scheduleOf = (await _db.Employees
                .Where(e => reportEmployeeIds.Contains(e.Id))
                // PaperEmployer/PaperSite ride along on a read that was already happening — the
                // report must not grow a second query to print two mostly-null columns.
                .Select(e => new
                {
                    e.Id, e.LocationId, e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                    e.PaperEmployer, e.PaperSite,
                })
                .ToListAsync(ct))
            .ToDictionary(e => e.Id);
        var maskOf = await _db.Locations
            .Select(l => new { l.Id, l.WorkDaysMask })
            .ToDictionaryAsync(x => x.Id, x => x.WorkDaysMask, ct);
        var holidays = await _db.NonWorkingDays
            .Where(n => n.Date >= from && n.Date <= to)
            .Select(n => new { n.Date, n.LocationId })
            .ToListAsync(ct);

        bool IsScheduledDay(Guid employeeId, DateOnly date)
        {
            if (!scheduleOf.TryGetValue(employeeId, out var e)) return true;   // unknown → assume it counted
            // A holiday for the whole company, or for this person's location.
            if (holidays.Any(h => h.Date == date && (h.LocationId == null || h.LocationId == e.LocationId)))
                return false;
            return AttendanceCalculator.IsScheduledWorkingDay(
                e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                maskOf.GetValueOrDefault(e.LocationId, 126), date);
        }

        bool OnTrip(Guid employeeId, DateOnly date) =>
            LeaveTypeOn(employeeId, date) == LeaveType.BusinessTrip;

        // One OnLeave day of a given type. A day the summary marked OnLeave but no LeaveRecord covers
        // is counted nowhere here and still counted in LeaveDays — the total keeps its old meaning
        // even when the detail cannot be recovered, so no day silently disappears from the payroll's
        // divisor.
        bool IsLeaveOfType(Guid employeeId, DateOnly date, LeaveType type) =>
            LeaveTypeOn(employeeId, date) == type;

        // "Checked in, never out" means two different things and the difference is whether the day is
        // over. On a finished day it is a forgotten check-out: that day scores zero hours until
        // somebody closes it, and the person needs telling. On TODAY it means they are AT WORK — and
        // the employee's own «Saatlarım» greeted them with a red «1 gün çıxış etməmisiniz» the moment
        // they clocked in, about a shift they were in the middle of. The dashboard already drew this
        // distinction (GetDashboardAsync); the report it shares its rows with never did.
        var todayLocal = LocalToday();

        // SEC-003: which of these days rest on a phone's clock, and which of those nobody has checked yet.
        var offlineDays = await OfflineDaysAsync(from, to, reportEmployeeIds, ct);

        var grouped = rows
            .GroupBy(x => new { x.EmployeeId, x.FullName })
            .Select(g => new EmployeeReportRow(
                g.Key.EmployeeId,
                g.Key.FullName,
                // One label for a person whose days may sit under two branches (moved mid-period): the branch
                // of their LATEST day in the range — where the period left them. It was the first row's,
                // and the rows come from DailySummaries in no order: Postgres returns them as the plan and
                // the table's layout fall, and every rebuild of a day moves its row. So the same month's
                // export put a moved person under the old branch in one download and the new one in the
                // next, and the summary Excel's per-branch subtotals (grouped on this label) and the payroll
                // (which copies it) moved with them.
                g.OrderByDescending(x => x.Date).ThenBy(x => x.LocationName, StringComparer.Ordinal).First().LocationName,
                WorkDays: g.Count(x => x.Status is DailySummaryStatus.OnTime or DailySummaryStatus.Late or DailySummaryStatus.Incomplete),
                LateCount: g.Count(x => x.Status == DailySummaryStatus.Late),
                // «Gözlənilir» is not an absence (PendingRule) — counted apart, so the payroll can keep it
                // in its count of working days without deducting it.
                AbsentDays: g.Count(x => x.Status == DailySummaryStatus.Absent && !x.Pending),
                // Today is excluded: a shift still running is not a missed check-out. It stays inside
                // WorkDays above — the day IS being worked — and its hours land when they scan out.
                IncompleteDays: g.Count(x => x.Status == DailySummaryStatus.Incomplete && x.Date != todayLocal),
                TotalWorkedHours: Math.Round(g.Sum(x => x.WorkedMinutes) / 60.0, 2),
                OvertimeHours: Math.Round(g.Sum(x => x.OvertimeMinutes) / 60.0, 2),
                EarlyLeaveHours: Math.Round(g.Sum(x => x.EarlyLeaveMinutes) / 60.0, 2),
                EarlyArriveHours: Math.Round(g.Sum(x => x.EarlyArriveMinutes) / 60.0, 2),
                LeaveDays: g.Count(x => x.Status == DailySummaryStatus.OnLeave && !OnTrip(x.EmployeeId, x.Date)),
                TripDays: g.Count(x => x.Status == DailySummaryStatus.OnLeave && OnTrip(x.EmployeeId, x.Date)),
                PermissionDays: g.Count(x => x.Status == DailySummaryStatus.Permission),
                VacationDays: g.Count(x => x.Status == DailySummaryStatus.OnLeave && IsLeaveOfType(x.EmployeeId, x.Date, LeaveType.Vacation)),
                SickDays: g.Count(x => x.Status == DailySummaryStatus.OnLeave && IsLeaveOfType(x.EmployeeId, x.Date, LeaveType.Sick)),
                UnpaidDays: g.Count(x => x.Status == DailySummaryStatus.OnLeave && IsLeaveOfType(x.EmployeeId, x.Date, LeaveType.Unpaid)),
                // İstirahət resolves to DayOff, NOT OnLeave — AttendanceCalculator.ResolveNoRecordStatus
                // maps Rest => DayOff and every other type => OnLeave. Counting it against OnLeave
                // (as the first cut of this column did) is an unsatisfiable conjunction that exports
                // a permanent zero. It is also why RestDays is NOT part of LeaveDays and must never
                // be added into it: a rest day is not leave, and folding it into the payroll's
                // divisor would change what people are paid.
                RestDays: g.Count(x => x.Status == DailySummaryStatus.DayOff && IsLeaveOfType(x.EmployeeId, x.Date, LeaveType.Rest)),
                // Leave/permission/trip days that were not working days for this person. Only these
                // three statuses can land on a non-working day: an approved leave overrides the
                // day-off rule, while OnTime/Late/Incomplete/Absent are only ever assigned on days
                // the person was scheduled.
                OffDayLeaveDays: g.Count(x =>
                    x.Status is DailySummaryStatus.OnLeave or DailySummaryStatus.Permission
                    && !IsScheduledDay(x.EmployeeId, x.Date)),
                PaperEmployer: scheduleOf.GetValueOrDefault(g.Key.EmployeeId)?.PaperEmployer,
                PaperSite: scheduleOf.GetValueOrDefault(g.Key.EmployeeId)?.PaperSite,
                PendingDays: g.Count(x => x.Status == DailySummaryStatus.Absent && x.Pending),
                OfflineDays: g.Select(x => x.Date).Distinct().Count(d => offlineDays.ContainsKey((g.Key.EmployeeId, d))),
                OfflineSuspectDays: g.Select(x => x.Date).Distinct()
                    .Count(d => offlineDays.TryGetValue((g.Key.EmployeeId, d), out var suspect) && suspect),
                HourlyLeaveHours: Math.Round(g.Sum(x => x.LeaveMinutes) / 60.0, 2),
                PaidLeaveHours: Math.Round(g.Sum(x => x.PaidLeaveMinutes) / 60.0, 2),
                UnpaidLeaveHours: Math.Round(g.Sum(x => x.UnpaidLeaveMinutes) / 60.0, 2),
                UnpaidLeaveDayShare: unpaidShare.GetValueOrDefault(g.Key.EmployeeId)))
            .OrderBy(r => r.EmployeeName)
            .ToList();

        var totals = new ReportTotals(
            WorkDays: grouped.Sum(r => r.WorkDays),
            LateCount: grouped.Sum(r => r.LateCount),
            AbsentDays: grouped.Sum(r => r.AbsentDays),
            IncompleteDays: grouped.Sum(r => r.IncompleteDays),
            TotalWorkedHours: Math.Round(grouped.Sum(r => r.TotalWorkedHours), 2),
            OvertimeHours: Math.Round(grouped.Sum(r => r.OvertimeHours), 2),
            EarlyLeaveHours: Math.Round(grouped.Sum(r => r.EarlyLeaveHours), 2),
            EarlyArriveHours: Math.Round(grouped.Sum(r => r.EarlyArriveHours), 2),
            LeaveDays: grouped.Sum(r => r.LeaveDays),
            TripDays: grouped.Sum(r => r.TripDays),
            PermissionDays: grouped.Sum(r => r.PermissionDays),
            VacationDays: grouped.Sum(r => r.VacationDays),
            SickDays: grouped.Sum(r => r.SickDays),
            UnpaidDays: grouped.Sum(r => r.UnpaidDays),
            RestDays: grouped.Sum(r => r.RestDays),
            OffDayLeaveDays: grouped.Sum(r => r.OffDayLeaveDays),
            HourlyLeaveHours: Math.Round(grouped.Sum(r => r.HourlyLeaveHours), 2),
            PaidLeaveHours: Math.Round(grouped.Sum(r => r.PaidLeaveHours), 2),
            UnpaidLeaveHours: Math.Round(grouped.Sum(r => r.UnpaidLeaveHours), 2));

        return (ReportAccess.Allowed, new AttendanceReport(from, to, label, grouped, totals),
            loadedRows.Where(r => employeeNames.ContainsKey(r.EmployeeId)).ToList());
    }

    public async Task<(ReportAccess Access, IReadOnlyList<EmployeeDayRow> Days)> GetEmployeeDaysAsync(
        Guid employeeId, DateOnly from, DateOnly to, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        // Same rows the summary is built from, filtered to one person. LoadDayRowsAsync applies the
        // caller's scope, so a manager asking for someone outside their branches simply gets nothing.
        var (access, dayRows, _) = await LoadDayRowsAsync(from, to, null, requesterId, role, ct);
        if (access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, Array.Empty<EmployeeDayRow>());

        // The day rows collapse every leave into OnLeave; the profile breakdown wants to say WHICH
        // (Xəstəlik vs Ezamiyyət vs Məzuniyyət). Resolve it from LeaveRecords here — the same source and
        // approach the tabel's LeaveCodeFor uses — instead of threading a field through the shared DayRow
        // (which the persisted path reads from DailySummaries, where the leave type isn't stored).
        var leaves = await _db.LeaveRecords
            .Where(l => l.EmployeeId == employeeId && l.FromDate <= to && l.ToDate >= from)
            .Select(l => new { l.FromDate, l.ToDate, l.Type })
            .ToListAsync(ct);
        string? LeaveTypeFor(DateOnly date) =>
            leaves.FirstOrDefault(l => l.FromDate <= date && l.ToDate >= date)?.Type.ToString();

        var days = dayRows
            .Where(r => r.EmployeeId == employeeId)
            .OrderBy(r => r.Date)
            .Select(r => new EmployeeDayRow(
                r.Date, r.Pending ? "Pending" : r.Status.ToString(), r.CheckInAtUtc, r.CheckOutAtUtc, r.WorkedMinutes, r.LateMinutes,
                // Sent for EVERY day a leave record explains, not only the OnLeave ones. İstirahət
                // resolves to DayOff — the same status an ordinary Sunday carries — so withholding
                // the type here left every screen downstream unable to tell a granted rest day from
                // the weekend, and the admin who granted it could not find it again on the card. The
                // type is the only thing that separates them; it has to travel.
                LeaveTypeFor(r.Date),
                HourlyLeaveMinutes: r.LeaveMinutes))
            .ToList();
        return (ReportAccess.Allowed, days);
    }

    public Task<EmployeeRole> ExportRoleAsync(Guid requesterId, EmployeeRole role, CancellationToken ct = default) =>
        LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceExport, ct);

    public Task<bool> UsesFlexibleSchedulesAsync(CancellationToken ct = default) =>
        _db.Schedules.AnyAsync(s => s.IsFlexible, ct);

    public async Task<(ReportAccess Access, PayrollReport? Report)> GetPayrollAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.PayrollView, ct);
        // The company's today: the money is what has been earned up to it, and a day after it is only forecast. Read
        // BEFORE the rows — should midnight pass while they load, a day the rows already hold is taken for one still to
        // come (forecast, nothing charged), never the other way round: a passed day with no row, paid unrecorded.
        var today = LocalToday();
        // Reuse the summary — same scope check, same day-counting — then price it. Nothing here can see
        // a wider scope than GetSummaryAsync already allowed. The day rows come with it: the money is priced
        // from the very rows the columns beside it were counted from (SummaryWithDaysAsync). They start on the 1st of
        // the period's first month: each month's money is rounded on a running count from its 1st (PayrollMath), and
        // the days before the period are that count — read in the same load, so no «Gözlənilir» can turn «Qayıb» in
        // between.
        var monthStart = new DateOnly(from.Year, from.Month, 1);
        // What that load covered — its scope, its live days — for the branch check below (decision list Q-12).
        var coverage = new DayRowsCoverage();
        var (access, summary, dayRows) = await SummaryWithDaysAsync(
            from, to, locationId, requesterId, role, ct, daysFrom: monthStart, coverage: coverage);
        if (access == ReportAccess.Forbidden || summary is null)
            return (ReportAccess.Forbidden, null);

        var ids = summary.Rows.Select(r => r.EmployeeId).ToList();
        // Days a person corrected themselves (the single-admin rule) — counted on their line, so the
        // accountant sees them before paying.
        var selfDays = (await SelfCorrection.DaysAsync(_db, from, to, ids, ct))
            .GroupBy(x => x.EmployeeId).ToDictionary(g => g.Key, g => g.Count());

        // A MANAGER sees what their own staff are owed — and not what their peers or the admin at the
        // same branch are paid. The scope this is built on deliberately carries every role (it feeds
        // the boards, where a headcount that quietly omitted the managers read short), so the ceiling
        // has to be applied here rather than by narrowing the shared helper.
        //
        // The controller's comment claimed this already happened. It did not: the scope has no role
        // filter, so a manager's payroll table listed a peer manager's and a same-branch admin's
        // salary. One pay figure is the most sensitive number in this product.
        if (role == EmployeeRole.Manager)
        {
            var ownStaff = await _db.Employees
                .Where(e => ids.Contains(e.Id) && (e.Role == EmployeeRole.Employee || e.Id == requesterId))
                .Select(e => e.Id)
                .ToListAsync(ct);
            var allowed = ownStaff.ToHashSet();
            summary = summary with { Rows = summary.Rows.Where(r => allowed.Contains(r.EmployeeId)).ToList() };
            ids = summary.Rows.Select(r => r.EmployeeId).ToList();
        }

        var people = await _db.Employees.AsNoTracking()
            .Where(e => ids.Contains(e.Id))
            .Select(e => new PayrollPerson(
                e.Id, e.MonthlySalary, e.LocationId, e.ScheduleId, e.WorkStart, e.WorkEnd,
                e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                e.HireDate, e.TerminationDate, e.IsActive, e.ActivatedAtUtc))
            .ToDictionaryAsync(e => e.Id, ct);

        // Everything that decides «was this a working day for this person», for every day of every month the period
        // touches — the norm is the WHOLE month's, so a report from the 1st to the 7th still divides by 22.
        var dayKind = await PayrollNormDaysAsync(from, to, ids, people, dayRows, ct);
        // Which OnLeave days were «Ödənişsiz». The status alone cannot say (every leave type is stored as OnLeave);
        // the type comes from the leave records — read with the summary's own query and its own rule (the first record
        // covering the day), so a day the «Ödənişsiz» column counts and a day the money charges are the same days.
        // From the 1st of the month, like the rows: the running count before the period charges by the same rule.
        var leaveSpans = (await _db.LeaveRecords
                .Where(l => l.FromDate <= to && l.ToDate >= monthStart)
                .Select(l => new { l.EmployeeId, l.FromDate, l.ToDate, l.Type })
                .ToListAsync(ct))
            .ToLookup(l => l.EmployeeId);
        bool UnpaidOn(Guid employeeId, DateOnly date) => leaveSpans[employeeId]
            .Where(l => l.FromDate <= date && l.ToDate >= date)
            .Select(l => (LeaveType?)l.Type)
            .FirstOrDefault() == LeaveType.Unpaid;
        var daysBy = dayRows.ToLookup(d => d.EmployeeId);
        // The first day each person turned up at all — a first day inside the period, with no hire date entered, is a
        // likely new hire paid from the period's start (said on the line, never guessed into a date).
        var firstPresence = await FirstPresenceAsync(ids, ct);
        // A day the nightly job writes no row for ON PURPOSE: the account was still being set up (the tabel prints
        // «–» for it, and it costs nobody anything). The same rule the job, the live rows and the tabel use.
        bool Onboarding(Guid employeeId, DateOnly date) =>
            people.TryGetValue(employeeId, out var p)
            && AttendanceCalculator.IsStillOnboarding(date, p.ActivatedAtUtc, firstPresence.GetValueOrDefault(employeeId), _timeZone);
        // SEC-003: per person, the dates whose presence rests on a doubtful, unchecked offline arrival alone — the
        // warning's money side, priced below by voiding them.
        var doubtfulPresence = await DoubtfulPresenceDatesAsync(from, to, ids, ct);
        // Decision list Q-12 — a warning beside the pay, never in it. Per person, the days whose row sits at a branch
        // outside this report's scope: PayrollCalendar pays a working day that has no row HERE, so the line carries the
        // salary for those days, and that branch's table carries it again. Counts only; the money below is untouched.
        var otherBranch = await OtherBranchDaysAsync(from, to, today, ids, dayRows, coverage, ct);
        var partialScope = await PartialScopeAsync(coverage, ct);
        // Independent audit 09.12.2026, AUD-05 — a warning beside the pay, never in it: per person, what in the period still
        // waits for somebody's decision (a kept scan, a record a scan set aside). Counts only; the money below is untouched.
        var pending = await PendingDecisionsAsync(from, to, ids, dayRows, coverage, ct);

        // Unpaid hourly leave («ödənişsiz saatlıq icazə») as a share of each day, against that day's own shift
        // (HourlyLeaveShare) — charged month by month by PayrollMath, beside the absences and unpaid days. Only the
        // period's days: the rows start on the 1st of the month for the running count, the leave is charged in the period.
        var hourShare = (await HourlyLeaveShare.UnpaidDayShareByDayAsync(_db,
                dayRows.Where(d => d.Date >= from && d.Date <= to && d.UnpaidLeaveMinutes > 0)
                    .GroupBy(d => (d.EmployeeId, d.Date)).Select(g => g.First())   // one row per day
                    .Select(d => (d.EmployeeId, d.Date, d.UnpaidLeaveMinutes)).ToList(), ct))
            .ToLookup(kv => kv.Key.EmployeeId, kv => (kv.Key.Date, Share: kv.Value));

        var rows = summary.Rows.Select(r =>
        {
            var person = people.GetValueOrDefault(r.EmployeeId);
            var salary = person?.MonthlySalary;
            // The person's day rows as the payroll reads them. Given `voided`, those dates read as the nightly job would
            // write them had their record been voided: «Qayıb» on a working day, a day off otherwise, and a flexible day
            // neither (a flexible day without a scan is a day off whatever the schedule) — SEC-003's «at stake» below.
            List<PayrollCalendar.Day> DaysOf(IReadOnlySet<DateOnly>? voided) => daysBy[r.EmployeeId]
                .GroupBy(d => d.Date).Select(g => g.First())   // one row per day; a duplicate must not count twice
                .Select(d =>
                {
                    var kind = dayKind(d.EmployeeId, d.Date);
                    return voided is not null && voided.Contains(d.Date)
                        ? new PayrollCalendar.Day(
                            d.Date,
                            Absent: kind.Working && !kind.Flexible,
                            Unpaid: false,
                            Worked: false,
                            DayOff: !kind.Working && !kind.Flexible)
                        : new PayrollCalendar.Day(
                            d.Date,
                            Absent: d.Status == DailySummaryStatus.Absent && !d.Pending,
                            Unpaid: d.Status == DailySummaryStatus.OnLeave && UnpaidOn(d.EmployeeId, d.Date),
                            Worked: d.Status is DailySummaryStatus.OnTime or DailySummaryStatus.Late or DailySummaryStatus.Incomplete,
                            // A flexible day without a scan is written as a day off whatever the schedule — not a
                            // judgement about the schedule, so not one the payroll can disagree with.
                            DayOff: d.Status == DailySummaryStatus.DayOff && !kind.Flexible);
                })
                .ToList();
            PayrollCalendar.Result CalendarOf(IReadOnlySet<DateOnly>? voided) => PayrollCalendar.Build(
                from, to, person?.HireDate, person?.TerminationDate,
                date => dayKind(r.EmployeeId, date).Working,
                DaysOf(voided),
                unpaidLeaveOn: date => UnpaidOn(r.EmployeeId, date),
                today: today,
                onboardingOn: date => Onboarding(r.EmployeeId, date));
            var calendar = CalendarOf(null);
            // The months as PayrollMath prices them: the calendar's days, and each month's unpaid hourly leave inside the
            // employment (the opt-in modules' rule). A voided day is charged whole as «Qayıb», so its hours are not charged again.
            IReadOnlyList<PayrollMath.MonthInput> Priced(PayrollCalendar.Result cal, IReadOnlySet<DateOnly>? voided) =>
                cal.Months.Select(m => m with
                {
                    UnpaidHourShare = Math.Round(hourShare[r.EmployeeId]
                        .Where(x => x.Date.Year == m.Year && x.Date.Month == m.Month
                                    && (person?.HireDate is not { } hired || x.Date >= hired)
                                    && (person?.TerminationDate is not { } left || x.Date <= left)
                                    && (voided is null || !voided.Contains(x.Date)))
                        .Sum(x => x.Share), 4, MidpointRounding.AwayFromZero),
                }).ToList();

            // The arithmetic lives in PayrollMath — tested, with the trip-day, unpaid-leave and mid-month stories on it.
            var priced = salary is > 0m ? PayrollMath.ComputePeriod(salary.Value, Priced(calendar, null)) : null;
            var months = calendar.Months.Select((m, i) =>
                {
                    var pm = priced?.Months[i];
                    return new PayrollMonthLine(
                        m.Year, m.Month, m.NormDays, m.PaidDays, m.AbsentDays, m.UnpaidDays,
                        pm?.PerDay ?? 0m, pm?.Accrued ?? 0m, pm?.Deduction ?? 0m,
                        ForecastDays: m.Forecast ? m.ForecastPaidDays : null,
                        ForecastUnpaidDays: m.Forecast ? m.ForecastUnpaidDays : null,
                        ForecastAccrued: pm?.Forecast?.Accrued,
                        ForecastDeduction: pm?.Forecast?.Deduction,
                        ForecastPayable: pm?.Forecast?.Payable);
                })
                .ToList();
            // Kept apart from the figures above, always: what the whole period comes to if every remaining working
            // day is paid. Null when the period does not run past today.
            var forecast = priced?.Forecast;

            // Read beside the pay, never into it (the owner's payroll rule is unchanged): a doubtful day stays a worked
            // day until a person voids it. Capped at the worked days — only a day counted as worked can turn into Qayıb.
            // The money at stake is the line priced AGAIN with those days voided: exact under the month-count rounding
            // and the per-month floor (PayrollMath), which «days × PerDay» is not — and there is no single PerDay when a
            // period spans two months.
            var doubtfulDates = doubtfulPresence.GetValueOrDefault(r.EmployeeId);
            var presenceInDoubt = Math.Min(doubtfulDates?.Count ?? 0, r.WorkDays);
            var atStake = 0m;
            if (priced is not null && salary is > 0m && doubtfulDates is { Count: > 0 })
            {
                var repriced = PayrollMath.ComputePeriod(salary.Value, Priced(CalendarOf(doubtfulDates), doubtfulDates));
                atStake = Math.Max(0m, priced.Payable - repriced.Payable);
            }
            var otherBranchDays = otherBranch.GetValueOrDefault(r.EmployeeId);
            var waiting = pending.GetValueOrDefault(r.EmployeeId);
            return new PayrollRow(
                r.EmployeeId, r.EmployeeName, r.LocationName, salary,
                ScheduledDays: months.Sum(m => m.PaidDays),
                r.WorkDays, r.AbsentDays, r.LeaveDays, r.PermissionDays, r.OvertimeHours,
                // Zero when the months of the period are priced at different daily rates: no single figure is the
                // one that was charged, so none is printed (the per-month lines carry each).
                PerDay: priced?.PerDay ?? 0m,
                Deduction: priced?.Deduction ?? 0m,
                Payable: priced?.Payable ?? 0m,
                r.EarlyLeaveHours, r.EarlyArriveHours,
                r.VacationDays, r.SickDays, r.UnpaidDays, r.RestDays, r.TripDays,
                selfDays.GetValueOrDefault(r.EmployeeId),
                OfflineSuspectDays: r.OfflineSuspectDays,
                OfflineDoubtfulPresenceDays: presenceInDoubt,
                OfflineAtStake: atStake,
                NormDays: months.Sum(m => m.NormDays),
                Accrued: priced?.Accrued ?? 0m,
                UnpaidWorkingDays: months.Sum(m => m.UnpaidWorkingDays),
                DeductedAbsentDays: months.Sum(m => m.AbsentDays),
                HireDate: person?.HireDate,
                TerminationDate: person?.TerminationDate,
                Notes: PayrollNotes(from, person, calendar, firstPresence.GetValueOrDefault(r.EmployeeId), otherBranchDays,
                    waiting.KeptScans + waiting.Reviews),
                Months: months,
                MissingDayRows: calendar.MissingDayRows,
                UnpaidLeaveWithoutDayRows: calendar.UnpaidWithoutDays,
                ForecastDays: calendar.HasForecast ? calendar.Months.Sum(m => m.ForecastPaidDays) : null,
                ForecastUnpaidDays: calendar.HasForecast ? calendar.Months.Sum(m => m.ForecastUnpaidDays) : null,
                ForecastAccrued: forecast?.Accrued,
                ForecastDeduction: forecast?.Deduction,
                ForecastPayable: forecast?.Payable,
                OtherBranchDays: otherBranchDays,
                PendingKeptScans: waiting.KeptScans,
                PendingReviews: waiting.Reviews,
                HourlyLeaveHours: r.HourlyLeaveHours, UnpaidLeaveHours: r.UnpaidLeaveHours);
        })
        .OrderBy(r => r.EmployeeName)
        .ToList();

        // What the figures cover and where the forecast starts — the screen and the sheet print both, so nobody reads
        // a month-to-date total for a month's pay, or a forecast for money earned.
        var runsPastToday = to > today;
        var report = new PayrollReport(
            from, to, summary.ScopeLabel, rows,
            TotalMonthlySalary: rows.Sum(r => r.MonthlySalary ?? 0m),
            TotalDeduction: rows.Sum(r => r.Deduction),
            TotalPayable: rows.Sum(r => r.Payable),
            TotalOfflineSuspectDays: rows.Sum(r => r.OfflineSuspectDays),
            TotalOfflineAtStake: rows.Sum(r => r.OfflineAtStake),
            TotalAccrued: rows.Sum(r => r.Accrued),
            ActualTo: from > today ? null : runsPastToday ? today : to,
            ForecastFrom: runsPastToday ? (from > today ? from : today.AddDays(1)) : null,
            TotalForecastAccrued: runsPastToday ? rows.Sum(r => r.ForecastAccrued ?? 0m) : null,
            TotalForecastDeduction: runsPastToday ? rows.Sum(r => r.ForecastDeduction ?? 0m) : null,
            TotalForecastPayable: runsPastToday ? rows.Sum(r => r.ForecastPayable ?? 0m) : null,
            PartialScope: partialScope,
            // Item 4 of 08.12.2026: only the company-level «Hamısı» is the final payroll — a label, the figures as above.
            FinalPayroll: coverage.CompanyWide,
            TotalPendingDecisions: rows.Sum(r => r.PendingDecisions));

        return (ReportAccess.Allowed, report);
    }

    /// <summary>
    /// Decision list Q-12. Per person on the payroll, the days of the period — up to today — on which they have a day row
    /// OUTSIDE this report's scope: a stored row at another branch, or, on a day still computed live, a live day at the
    /// branch they are at now. The line pays such a day all the same (PayrollCalendar pays a working day with no row
    /// here), and that branch's table pays it as well: the same salary twice. A warning beside the pay — nothing here
    /// moves money — and a count only: no branch is named or returned, so a manager learns how many days, never where.
    ///
    /// Measured against the (person, day) pairs the money itself was priced from — <paramref name="dayRows"/>, the load's
    /// own rows — and not against branch ids. A day can change branch while the payroll reads it: a rebuild of a past day
    /// (DailySummaryService) stamps it with the person's branch of THAT moment. Keyed on what the money read, the warning
    /// describes the same snapshot as the money in either order. Every read goes through the tenant's query filters and
    /// is limited to the people already on the report's lines.
    /// </summary>
    private async Task<Dictionary<Guid, int>> OtherBranchDaysAsync(
        DateOnly from, DateOnly to, DateOnly today, List<Guid> ids, List<DayRow> dayRows, DayRowsCoverage coverage,
        CancellationToken ct)
    {
        var counts = new Dictionary<Guid, int>();
        var upTo = to < today ? to : today;
        if (ids.Count == 0 || upTo < from)
            return counts;

        // The days this report has a row for, person by person.
        var here = dayRows
            .Where(d => d.Date >= from && d.Date <= upTo)
            .Select(d => (d.EmployeeId, d.Date))
            .ToHashSet();
        var elsewhere = new HashSet<(Guid EmployeeId, DateOnly Date)>();

        // Finished days, as the table holds them: every row these people have in the period, whichever branch it is at.
        // A company-wide scope already kept every one of them.
        var storedTo = coverage.PersistedTo < upTo ? coverage.PersistedTo : upTo;
        if (!coverage.CompanyWide && storedTo >= from)
        {
            var stored = await _db.DailySummaries.AsNoTracking()
                .Where(s => ids.Contains(s.EmployeeId) && s.SummaryDate >= from && s.SummaryDate <= storedTo)
                .Select(s => new { s.EmployeeId, s.SummaryDate })
                .ToListAsync(ct);
            foreach (var s in stored)
                // A day the load computed live is judged by the live rule below, never by a stored row.
                if (!coverage.LiveDays.Contains(s.SummaryDate) && !here.Contains((s.EmployeeId, s.SummaryDate)))
                    elsewhere.Add((s.EmployeeId, s.SummaryDate));
        }

        // Days still open (today; yesterday until it is settled) are computed at the branch each person is at NOW. The
        // load computed them for the people whose branch is in scope; anybody on a line who was not among them is at
        // another branch now, and their day is in that branch's table — if they have one at all, by the same rules.
        var openDays = coverage.LiveDays.Where(d => d >= from && d <= upTo).Distinct().ToList();
        var away = ids.Where(id => !coverage.LivePeople.Contains(id)).ToList();
        if (openDays.Count > 0 && away.Count > 0)
        {
            var employees = await _db.Employees.AsNoTracking()
                .Where(ReportPopulation.Members(_hiddenEmails))
                .Where(e => away.Contains(e.Id))
                .Select(ToScopedEmployee)
                .ToListAsync(ct);
            if (employees.Count > 0)
            {
                var awayIds = employees.Select(e => e.Id).ToList();
                var isOnboarding = await OnboardingCheckerAsync(awayIds, ct);
                var activatedOn = await ActivatedOnAsync(awayIds, ct);
                foreach (var day in openDays)
                    foreach (var row in await LiveReportRowsAsync(day, employees, isOnboarding, activatedOn, coverage.NowLocal, ct))
                        if (!here.Contains((row.EmployeeId, row.Date)))
                            elsewhere.Add((row.EmployeeId, row.Date));
            }
        }

        foreach (var (employeeId, _) in elsewhere)
            counts[employeeId] = counts.GetValueOrDefault(employeeId) + 1;
        return counts;
    }

    /// <summary>
    /// Independent audit 09.12.2026, AUD-05. Per person on the payroll, what in [from..to] still waits for somebody's
    /// decision: kept scans (KeptScan) nobody has decided, whose day is in the period, and records of the period a scan set
    /// aside (AttendanceReview.IsWaiting — a deferred check-out, a parked morning) nobody has decided. The «Problemlər»
    /// lists hold the same two (unresolved kept scans; records with a review reason and no decision).
    ///
    /// A warning beside the pay — nothing here moves money, and it blocks nothing: the line is priced as the days stand
    /// now, and a decision rebuilds its day. Every read goes through the tenant's query filters and is limited to the
    /// people already on the report's lines. In a branch view (anything narrower than the company) only the days the line
    /// holds HERE count — the day rows the money was priced from — as SEC-003's OfflineSuspectDays are counted: a decision
    /// on a day whose row is at another branch moves that branch's table, not this one. The company-wide report counts
    /// every one of the period, a day with no row at all included.
    /// </summary>
    private async Task<Dictionary<Guid, (int KeptScans, int Reviews)>> PendingDecisionsAsync(
        DateOnly from, DateOnly to, List<Guid> ids, List<DayRow> dayRows, DayRowsCoverage coverage, CancellationToken ct)
    {
        var counts = new Dictionary<Guid, (int KeptScans, int Reviews)>();
        if (ids.Count == 0)
            return counts;

        var kept = await _db.KeptScans.AsNoTracking()
            .Where(k => k.ResolvedAtUtc == null
                        && k.AttendanceDate >= from && k.AttendanceDate <= to && ids.Contains(k.EmployeeId))
            .Select(k => new { k.EmployeeId, k.AttendanceDate })
            .ToListAsync(ct);
        // AttendanceReview.IsWaiting, spelt out for the query. A parked morning is voided by the system and still waits.
        var reviews = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => (r.ReviewReason == AttendanceReview.MorningParked || r.ReviewReason == AttendanceReview.CheckOutDeferred)
                        && r.ReviewResolvedAtUtc == null
                        && r.AttendanceDate >= from && r.AttendanceDate <= to && ids.Contains(r.EmployeeId))
            .Select(r => new { r.EmployeeId, r.AttendanceDate })
            .ToListAsync(ct);
        if (kept.Count == 0 && reviews.Count == 0)
            return counts;

        var here = coverage.CompanyWide
            ? null
            : dayRows.Where(d => d.Date >= from && d.Date <= to).Select(d => (d.EmployeeId, d.Date)).ToHashSet();
        bool InScope(Guid employeeId, DateOnly date) => here is null || here.Contains((employeeId, date));

        foreach (var k in kept.Where(k => InScope(k.EmployeeId, k.AttendanceDate)))
        {
            var c = counts.GetValueOrDefault(k.EmployeeId);
            counts[k.EmployeeId] = (c.KeptScans + 1, c.Reviews);
        }
        foreach (var r in reviews.Where(r => InScope(r.EmployeeId, r.AttendanceDate)))
        {
            var c = counts.GetValueOrDefault(r.EmployeeId);
            counts[r.EmployeeId] = (c.KeptScans, c.Reviews + 1);
        }
        return counts;
    }

    /// <summary>
    /// Whether the report covers less than the whole company (decision list Q-12): a branch picked, a «Hamısı» that
    /// reaches only some branches, or own records only. A scope that holds every branch there is — a manager over all of
    /// them, the one branch of a one-branch company — covers it all.
    /// </summary>
    private async Task<bool> PartialScopeAsync(DayRowsCoverage coverage, CancellationToken ct)
    {
        if (coverage.CompanyWide)
            return false;
        if (coverage.Branches is not { Count: > 0 } branches)
            return true;
        var all = await _db.Locations.AsNoTracking().Select(l => l.Id).ToListAsync(ct);
        return all.Any(id => !branches.Contains(id));
    }

    /// <summary>What the payroll needs to know about a person, read in one projection.</summary>
    private sealed record PayrollPerson(
        Guid Id, decimal? MonthlySalary, Guid LocationId, Guid? ScheduleId, TimeOnly? WorkStart, TimeOnly? WorkEnd,
        int? WorkCycleDays, int WorkCycleOnDays, DateOnly? WorkCycleAnchor,
        DateOnly? HireDate, DateOnly? TerminationDate, bool IsActive, DateTime? ActivatedAtUtc);

    /// <summary>
    /// «Was this a working day for this person?» for every day of every month [from, to] touches — the payroll's norm.
    ///
    /// Decided exactly as the nightly job decides it for a day it judges (DailySummaryService): the shift that day
    /// resolves to — the day's plan, else the standing shift, else the person's own hours, else the branch's
    /// (<see cref="ShiftOverrideMap.ScheduleFor"/>, <see cref="EffectiveShift.Resolve(TimeOnly?, TimeOnly?, int?, int, DateOnly?, Schedule?, Location)"/>)
    /// — less the company's and the branch's holidays. On top of the job's rule, a granted «İstirahət» (a Rest leave) is
    /// not a working day either: the job writes it as a day off, and the plan's own «İstirahət» is one already.
    ///
    /// It used to be decided in the summary from the person's rotation and the BRANCH's weekly mask alone, which
    /// misjudged everyone on a named shift whose days differ from the branch's — a six-day crew at a five-day branch
    /// had its Saturdays called days off.
    ///
    /// A «Elastik qrafik» has no working days (nothing is due), so its norm is the days its daily hour norm applies
    /// to, or — without one — the branch's working days. The branch for a day is the one the day row was written
    /// under, where there is one: a person moved mid-month is judged by each branch's calendar in turn.
    ///
    /// The settings read are today's. A shift's own edits keep their history (revisions) and so does the plan, but a
    /// branch's working week, a person's rotation and which shift they are assigned do not: a month re-run after one of
    /// those changed is priced on the new settings, while its stored days keep the old judgement. Where the two visibly
    /// disagree — a stored day off on what is now a working day, an absence on what is now a day off — the line says
    /// so (DayOffOnWorkingDay, AbsentOnNonWorkingDay) rather than the norm guessing at a past it was never told.
    /// </summary>
    private async Task<Func<Guid, DateOnly, PayrollDayKind>> PayrollNormDaysAsync(
        DateOnly from, DateOnly to, List<Guid> ids, IReadOnlyDictionary<Guid, PayrollPerson> people,
        List<DayRow> dayRows, CancellationToken ct)
    {
        var monthsFrom = new DateOnly(from.Year, from.Month, 1);
        var monthsTo = new DateOnly(to.Year, to.Month, 1).AddMonths(1).AddDays(-1);

        var schedules = await _db.Schedules.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        var overrides = await ShiftOverrideMap.LoadAsync(_db, monthsFrom, monthsTo, ids, ct);
        var locations = await _db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);
        var holidays = (await _db.NonWorkingDays.AsNoTracking()
                .Where(n => n.Date >= monthsFrom && n.Date <= monthsTo)
                .Select(n => new { n.Date, n.LocationId })
                .ToListAsync(ct))
            .Select(n => (n.Date, n.LocationId))
            .ToHashSet();
        var restSpans = (await _db.LeaveRecords.AsNoTracking()
                .Where(l => ids.Contains(l.EmployeeId) && l.Type == LeaveType.Rest
                            && l.FromDate <= monthsTo && l.ToDate >= monthsFrom)
                .Select(l => new { l.EmployeeId, l.FromDate, l.ToDate })
                .ToListAsync(ct))
            .ToLookup(l => l.EmployeeId);
        var rowLocation = new Dictionary<(Guid, DateOnly), Guid>();
        foreach (var d in dayRows)
            rowLocation.TryAdd((d.EmployeeId, d.Date), d.LocationId);

        return (employeeId, date) =>
        {
            if (!people.TryGetValue(employeeId, out var p))
                return default;
            var locationId = rowLocation.TryGetValue((employeeId, date), out var dayLocation) ? dayLocation : p.LocationId;
            if (holidays.Contains((date, null)) || holidays.Contains((date, locationId)))
                return default;
            if (restSpans[employeeId].Any(l => l.FromDate <= date && l.ToDate >= date))
                return default;
            if (!locations.TryGetValue(locationId, out var location))
                // The branch is gone (defensive — the job skips such a person). Their own rotation or a Mon–Sat week,
                // the default the summary used for the same case.
                return new PayrollDayKind(
                    AttendanceCalculator.IsScheduledWorkingDay(p.WorkCycleDays, p.WorkCycleOnDays, p.WorkCycleAnchor, 126, date),
                    Flexible: false);

            var schedule = overrides.ScheduleFor(employeeId, date, p.ScheduleId, schedules);
            // A planned «İstirahət» is a day off on any shift. A fixed shift says so through its empty mask; a flexible
            // one keeps no mask to say it with, and the branch's week below would have counted the rest day as work.
            if (schedule?.IsRestDay == true)
                return default;
            var shift = EffectiveShift.Resolve(
                p.WorkStart, p.WorkEnd, p.WorkCycleDays, p.WorkCycleOnDays, p.WorkCycleAnchor, schedule, location);
            if (!shift.IsFlexible)
                return new PayrollDayKind(shift.IsWorkingDay(date), Flexible: false);
            return new PayrollDayKind(
                shift.NormPeriod == FlexibleNormPeriod.Day && shift.NormMinutes is > 0
                    ? AttendanceCalculator.IsWorkingDayOfWeek(shift.WorkDaysMask, date.DayOfWeek)
                    : AttendanceCalculator.IsWorkingDayOfWeek(location.WorkDaysMask, date.DayOfWeek),
                Flexible: true);
        };
    }

    /// <summary>One person-day as the payroll's norm sees it.</summary>
    /// <param name="Working">A norm day: one the salary is spread over.</param>
    /// <param name="Flexible">Judged by a «Elastik qrafik». The night job calls no flexible day a working day — it
    /// writes a day without a scan as a day off — so such a row says nothing about the schedule and is never taken for a
    /// disagreement with it.</param>
    private readonly record struct PayrollDayKind(bool Working, bool Flexible);

    /// <summary>The codes on <see cref="PayrollRow.Notes"/>: what the accountant should look at before paying.</summary>
    private List<string>? PayrollNotes(
        DateOnly from, PayrollPerson? person, PayrollCalendar.Result calendar, DateOnly? firstPresence, int otherBranchDays,
        int pendingDecisions)
    {
        if (person is null)
            return null;
        var notes = new List<string>();

        // Paid for fewer of the period's working days than the period holds: the entered dates cut it short.
        if (calendar.Prorated)
            notes.Add("Prorated");

        // The two cases the audit found, where nothing is entered: said, never guessed. An account that came alive —
        // or a person who first turned up — inside the period may be a new hire, or a re-sent invite, a bulk import,
        // a replaced phone, a first month on the system; one that is switched off may have left — or have a lost
        // phone, or be switched off by mistake, or be away on a long leave.
        var activatedInside = person.ActivatedAtUtc is DateTime activated
                              && DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(activated, _timeZone)) > from;
        if (person.HireDate is null && (activatedInside || firstPresence > from))
            notes.Add("NoHireDate");
        // No hire date and nothing to suggest a start inside the period: the line assumes the person was employed
        // before it — said on every such line, because it is an assumption nobody made (owner, 2026-12: an employment
        // period nobody entered is shown as unknown, never guessed).
        else if (person.HireDate is null)
            notes.Add("EmploymentUnknown");
        if (person.TerminationDate is null && !person.IsActive)
            notes.Add("NoTerminationDate");

        if (calendar.WorkedOutside > 0) notes.Add("WorkedOutsideEmployment");
        if (calendar.AbsentOutside > 0) notes.Add("AbsentOutsideEmployment");
        if (calendar.CalendarNormMonths > 0) notes.Add("CalendarNorm");
        // What the day rows and the schedule disagree about — charged or not exactly as before, but worth a look.
        if (calendar.AbsentOffNorm > 0) notes.Add("AbsentOnNonWorkingDay");
        if (calendar.DayOffOnNorm > 0) notes.Add("DayOffOnWorkingDay");
        if (calendar.UnpaidWithoutDays > 0) notes.Add("UnpaidLeaveWithoutDays");
        // Working days that passed with no day row at all and nothing on record to explain it — paid, never charged,
        // and printed «Q» by the tabel (docs/maas-tabel-uygunsuzlugu.md).
        if (calendar.MissingDayRows > 0) notes.Add("MissingDayRows");
        // Days whose row is at a branch outside this report: paid here and in that branch's table (decision list Q-12).
        if (otherBranchDays > 0) notes.Add("OtherBranchDays");
        // Kept scans and set-aside records nobody has decided yet: a decision rebuilds the day (AUD-05).
        if (pendingDecisions > 0) notes.Add("PendingDecisions");
        return notes.Count == 0 ? null : notes;
    }

    /// <summary>Employee and location names for a set of computed rows. The rows carry ids only:
    /// they come from two sources (the summary table and a live computation) and only one of those
    /// could join.</summary>
    private async Task<(Dictionary<Guid, string> Employees, Dictionary<Guid, string> Locations)> NamesForAsync(
        List<DayRow> rows, CancellationToken ct)
    {
        var employeeIds = rows.Select(r => r.EmployeeId).Distinct().ToList();
        var locationIds = rows.Select(r => r.LocationId).Distinct().ToList();

        var locations = await _db.Locations
            .Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var employees = await _db.Employees
            .Where(e => employeeIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);

        return (employees, locations);
    }

    public async Task<IReadOnlyList<LocationDto>> GetVisibleLocationsAsync(
        Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        IQueryable<Domain.Entities.Location> query = _db.Locations;

        if (role == EmployeeRole.Manager)
        {
            var managed = await LocationScopeRules.ManagedLocationIdsAsync(_db, requesterId, ct);
            query = query.Where(l => managed.Contains(l.Id));
        }
        else if (role == EmployeeRole.Employee)
        {
            var ownLocation = await _db.Employees
                .Where(e => e.Id == requesterId)
                .Select(e => (Guid?)e.LocationId)
                .FirstOrDefaultAsync(ct);
            query = query.Where(l => ownLocation != null && l.Id == ownLocation);
        }
        // Admin → all locations.

        return await query
            .OrderBy(l => l.Name)
            .Select(l => new LocationDto(l.Id, l.Name))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DayAttendanceRow>> GetTodayAttendanceAsync(
        Guid requesterId, EmployeeRole role, DateOnly? date = null, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        // Defaults to the local "today"; a past date shows that day's board (same computation, so the
        // live board and any historical day read identically).
        var day = date ?? LocalToday();

        // No location filter here: the board has its own client-side one, and a Manager is already
        // narrowed to their locations by scope.
        var (access, employees) = await ScopedEmployeesAsync(null, requesterId, role, ct);
        if (access == ReportAccess.Forbidden)
            return [];

        return await BoardRowsAsync(day, date is null || date == LocalToday(), employees, ct);
    }

    /// <summary>
    /// The whole company's board for a day, for a caller that is not a person: the daily management report's
    /// job. Same population and the same computation as an admin opening the board (everyone active and
    /// activated, hidden system accounts excluded) — only the requester-based scoping is skipped, because
    /// the report narrows to its recipient's branches itself.
    /// </summary>
    public async Task<IReadOnlyList<DayAttendanceRow>> GetBoardForCompanyAsync(DateOnly? date = null, CancellationToken ct = default)
    {
        var day = date ?? LocalToday();
        var (_, employees) = await ScopedEmployeesAsync(null, Guid.Empty, EmployeeRole.Admin, ct);
        return await BoardRowsAsync(day, date is null || date == LocalToday(), employees, ct);
    }

    private async Task<IReadOnlyList<DayAttendanceRow>> BoardRowsAsync(
        DateOnly day, bool isToday, List<ScopedEmployee> employees, CancellationToken ct)
    {
        var computed = await ComputeDayLiveAsync(day, employees, ct);

        // A night shift is still running when the calendar turns over. Records are keyed by the day
        // the shift STARTED, so at 01:00 someone who scanned in at 21:00 has a record dated yesterday
        // and simply vanished from "today" — the board showed them as absent while they were at work.
        // Only for the live board: a past day must stay exactly what it was.
        if (isToday)
            computed = await CarryOverOpenShiftsAsync(day, employees, computed, ct);

        var nowLocal = NowLocal();

        // Who is still being set up (imported, no first scan yet — see IsStillOnboarding). Their
        // "Absent" is relabelled "Onboarding" for the BOARD ONLY, the same way "Pending" and "Field"
        // are board-only strings the stored enum never carries. Why it matters at this scale: the
        // morning 290 people were imported, the Qayıb tile read ~350 and the 67 genuinely missing
        // people were invisible inside the noise. The admin still sees every one of them — under an
        // honest name, on their own tile — and the Qayıb count means something again.
        var isOnboarding = await OnboardingCheckerAsync(employees.Select(e => e.Id).ToList(), ct);

        // «Qayıb yaz»: the people a manager has stated did not come today. Absence is no longer
        // inferred for anyone who has never recorded any attendance, so this is what puts a Qayıb on
        // such a day — a person who watched it, rather than a silence.
        var markRows = await _db.AbsenceMarks
            .Where(a => a.Date == day)
            .Select(a => new { a.EmployeeId, a.CreatedByEmployeeId })
            .ToListAsync(ct);
        var markedAbsent = markRows.Select(m => m.EmployeeId).ToHashSet();
        // Days the person corrected themselves (the single-admin rule) — «öz düzəlişi» on the row.
        var selfCorrected = (await SelfCorrection.DaysAsync(_db, day, day, null, ct)).Select(x => x.EmployeeId).ToHashSet();
        // Who said so — a day that costs somebody a day's pay carries the name of whoever decided it,
        // exactly as an assigned leave does.
        var markerIds = markRows.Where(m => m.CreatedByEmployeeId != null)
            .Select(m => m.CreatedByEmployeeId!.Value).Distinct().ToList();
        var markerNames = await _db.Employees
            .Where(e => markerIds.Contains(e.Id))
            .Select(e => new { e.Id, e.FullName })
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        var markedBy = markRows.ToDictionary(
            m => m.EmployeeId,
            m => m.CreatedByEmployeeId is Guid by ? markerNames.GetValueOrDefault(by) : null);

        // Field/mobile attendance rides along on LiveDay — ComputeDayLiveAsync loaded it once, and has
        // already counted such a day as worked so the reports and the payroll agree with this board.
        return computed
            .Select(d =>
            {
                var status = BoardDisplayStatus(d.Computed.Status, d.Shift, nowLocal, day, d.LeaveMovedStartLocal);
                var hours = d.Shift.HoursOn(day);
                // A field check-in with no office record → "Sahədə". Checked before the status is read
                // for anything else, because ComputeDayLiveAsync now scores such a day as worked, so
                // it arrives here as OnTime/Incomplete rather than Absent/Pending.
                if (d.FieldIn != null && d.Record?.CheckInAtUtc == null)
                    status = "Field";
                // Only the Absent reading is overridden: a scan ends onboarding by definition, and
                // Pending ("shift not started yet") is already neutral.
                if (status == "Absent" && isOnboarding(d.Employee.Id, day))
                    status = "Onboarding";
                // …unless somebody said otherwise. Testimony, so it yields to evidence: a scan or an
                // approved leave on the same day wins, exactly as in the stored summary.
                if (markedAbsent.Contains(d.Employee.Id) && d.Record?.CheckInAtUtc is null && d.Leave is null)
                    status = "Absent";
                return new DayAttendanceRow(
                    d.Employee.Id, d.Employee.FullName, d.Location.Id, d.Location.Name,
                    status,
                    d.Record?.CheckInAtUtc, d.Record?.CheckOutAtUtc,
                    d.Record?.Id, d.Record?.CheckInPhotoKey != null,
                    d.Record?.FaceMatchScore, d.Record?.FaceMatchStatus.ToString() ?? "NotChecked",
                    d.Record?.LateArrivalReason, d.Record?.EarlyDepartureReason,
                    d.Record?.WasOffline ?? false,
                    d.Record?.CheckInLatitude, d.Record?.CheckInLongitude,
                    d.Leave?.ToString(), d.LeaveAssignedBy, d.LeaveId,
                    d.Employee.Position, d.ManualBy,
                    d.FieldIn, d.FieldOut, d.FieldLat, d.FieldLng,
                    d.Record?.ClosedByFieldVisitId != null,
                    d.Employee.CanShareDevice,
                    d.FieldVisitId,
                    markedAbsent.Contains(d.Employee.Id) ? markedBy.GetValueOrDefault(d.Employee.Id) ?? "—" : null,
                    d.Employee.PaperEmployer, d.Employee.PaperSite,
                    d.BlockCount, d.BlockSpans, d.LastCheckOutAtUtc,
                    // The window the status above was judged against — HoursOn, not Start/End, so a
                    // day with its own hours shows the clock it was actually measured by.
                    hours.Start.ToString("HH:mm"), hours.End.ToString("HH:mm"), d.Shift.ScheduleName,
                    d.Shift.HasSecondWindow ? d.Shift.SecondStart!.Value.ToString("HH:mm") : null,
                    d.Shift.HasSecondWindow ? d.Shift.SecondEnd!.Value.ToString("HH:mm") : null,
                    selfCorrected.Contains(d.Employee.Id),
                    d.Shift.IsFlexible,
                    d.Computed.WorkedMinutes,
                    // How sure the phone was of its place, and whether the app caught a mock-location app (P1-3, P1-6).
                    d.Record?.CheckInAccuracyMeters, d.Record?.CheckOutAccuracyMeters,
                    d.Record?.CheckInMockLocation, d.Record?.CheckOutMockLocation,
                    // SEC-003: the server's receipt beside each offline (phone) time, and what is in doubt about it.
                    d.Record?.CheckInReceivedAtUtc, d.Record?.CheckOutReceivedAtUtc,
                    d.Record is null ? null : OfflineScanRules.Names(d.Record.CheckInOfflineFlags),
                    d.Record is null ? null : OfflineScanRules.Names(d.Record.CheckOutOfflineFlags),
                    d.Record?.OfflineNeedsReview ?? false,
                    // The exit face check («çıxış selfisi») — from the same record, nothing read for it.
                    d.Record?.CheckOutFaceMatchStatus?.ToString(), d.Record?.CheckOutFaceMatchScore,
                    d.Record?.CheckOutPhotoKey != null, d.Record?.CheckOutPhotoMissing);
            })
            .OrderBy(r => r.EmployeeName)
            .ToList();
    }

    /// <summary>
    /// Keeps a NIGHT worker on today's board when their shift began yesterday and crosses midnight.
    ///
    /// A record is keyed by the UTC day, but the board reads the local (Baku) day, and Baku is UTC+4 —
    /// so between 00:00 and 04:00 local a night worker who checked in at 21:00 is dated "yesterday" and
    /// would otherwise vanish from today's board while they are still standing at work. For anyone with
    /// nothing today, yesterday's row is substituted instead.
    ///
    /// Two guards, both essential, or this does more harm than the bug it fixes:
    ///   • Only OVERNIGHT shifts. A day worker who simply forgot to check out yesterday is not at work
    ///     today — carrying their open record over showed them "İşdə" with yesterday's check-in time,
    ///     a time that then reads as being in the future. Their unclosed day belongs on yesterday's
    ///     board and in /admin/open-records, not on today's.
    ///   • Only while the shift could still be running — up to its end time plus a couple of hours of
    ///     grace. Past that, even a night worker's open record is a forgotten check-out, not a shift in
    ///     progress, and must not sit on the board all day.
    ///
    /// Live board only; a historical day must never borrow from its neighbour.
    /// </summary>
    private async Task<List<LiveDay>> CarryOverOpenShiftsAsync(
        DateOnly day, List<ScopedEmployee> employees, List<LiveDay> computed, CancellationToken ct)
    {
        var withoutToday = computed
            .Where(d => d.Record?.CheckInAtUtc is null)
            .Select(d => d.Employee)
            .ToList();
        if (withoutToday.Count == 0)
            return computed;

        var nowLocal = TimeOnly.FromDateTime(NowLocal());

        var yesterday = await ComputeDayLiveAsync(day.AddDays(-1), withoutToday, ct);
        var stillOpen = yesterday
            .Where(d => d.Record?.CheckInAtUtc is not null && d.Record.CheckOutAtUtc is null)
            // Yesterday's date on both counts: the shift that is still running started then, and on a
            // schedule with per-day hours it is yesterday's pair that says whether it crosses midnight
            // and when it ends.
            .Where(d => d.Shift.IsFlexible
                // «Elastik qrafik»: last night's session is still running for as long as a scan could still close
                // it — the same rule the scan applies (FlexibleScanRules), so the board and the poster agree.
                ? !FlexibleScanRules.IsForgotten(d.Record!.CheckInAtUtc!.Value, day.AddDays(-1), NowUtc(), day)
                : d.Shift.CrossesIntoNextMorningOn(day.AddDays(-1))
                  && WithinOvernightWindow(d.Shift, nowLocal, day.AddDays(-1)))
            .ToDictionary(d => d.Employee.Id);
        if (stillOpen.Count == 0)
            return computed;

        return computed
            .Select(d => stillOpen.TryGetValue(d.Employee.Id, out var open) ? open : d)
            .ToList();
    }

    /// <summary>
    /// The status the LIVE board should show — the same as the computed one, except that a scheduled
    /// worker whose shift has not started yet reads "Pending" rather than "Absent".
    ///
    /// "Qayıb" (absent) on the board could not tell two very different things apart: someone who was
    /// due and did not come, and someone whose shift begins later today. A night worker on 21:00–07:00
    /// showed up red "Qayıb" all morning, indistinguishable from a real no-show, when their shift was
    /// still ten hours away. Until their start time plus its late grace has passed, that is not an
    /// absence — it is "not due yet". Once the grace passes with no check-in, it becomes a real Qayıb.
    ///
    /// It was board-only until 2026-11-14, and that was the problem: the tabel, the payroll and every
    /// report kept calling the same person Qayıb from midnight. The rule now lives in
    /// <see cref="PendingRule"/> and the reports read it too (LoadDayRowsAsync), so this is only the
    /// board's spelling of it. A past day is never «Gözlənilir» because its due moment has passed —
    /// except yesterday while a shift that began late last night is still inside its grace, which is
    /// no longer cut at midnight (23:50 + 15 → 00:05).
    /// </summary>
    internal static string BoardDisplayStatus(
        DailySummaryStatus computed, EffectiveShift shift, DateTime nowLocal, DateOnly date,
        DateTime? leaveMovedStartLocal = null) =>
        PendingRule.IsPending(computed, shift, date, nowLocal, leaveMovedStartLocal) ? "Pending" : computed.ToString();

    /// <summary>
    /// Whether an overnight shift that started yesterday could still be running at <paramref name="nowLocal"/>.
    /// True from midnight up to the shift's end time plus two hours of grace — so a 21:00–07:00 shift
    /// carries over until 09:00, covering both the "still working" window and a late check-out, then
    /// stops so a forgotten check-out does not linger on the board into the evening.
    /// </summary>
    internal static bool WithinOvernightWindow(EffectiveShift shift, TimeOnly nowLocal, DateOnly startedOn)
    {
        // The LAST window's end: on a split day the shift that is still running at 02:00 is the
        // 22:00–07:00 one, and measuring from the morning window's 11:00 would have dropped the crew
        // off the board hours before they went home.
        var cutoff = shift.LastEndOn(startedOn).AddHours(2);
        // End is a morning time for an overnight shift, so the window is simply [00:00, end+2h].
        return nowLocal <= cutoff;
    }

    public async Task<(ReportAccess Access, ProblemsReport? Report)> GetProblemsAsync(
        DateOnly from, DateOnly to, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        // An employee has no business seeing everyone else's failed scans.
        if (role == EmployeeRole.Employee)
            return (ReportAccess.Forbidden, null);

        if (to < from) (from, to) = (to, from);

        // Audit rows are stamped in UTC; translate the requested LOCAL range into a UTC window
        // [from 00:00, to+1 00:00).
        var localStart = from.ToDateTime(TimeOnly.MinValue);
        var localEnd = to.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localStart, DateTimeKind.Unspecified), _timeZone);
        var endUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localEnd, DateTimeKind.Unspecified), _timeZone);

        // A week of audit rows is still small — pull them once and shape in memory.
        var dayLogs = await _db.AuditLogs
            .Where(a => a.CreatedAtUtc >= startUtc && a.CreatedAtUtc < endUtc)
            .OrderByDescending(a => a.CreatedAtUtc) // newest first — a range reads best most-recent-down
            .ToListAsync(ct);

        var empIds = dayLogs.Where(a => a.EmployeeId.HasValue).Select(a => a.EmployeeId!.Value).Distinct().ToList();
        var empById = await _db.Employees
            .Where(e => empIds.Contains(e.Id))
            .Select(e => new { e.Id, e.FullName, e.LocationId, e.Role })
            .ToDictionaryAsync(e => e.Id, e => (e.FullName, e.LocationId, e.Role), ct);
        var allLocations = await _db.Locations.ToListAsync(ct);
        var locationById = allLocations.ToDictionary(l => l.Id);
        var locationNames = allLocations.ToDictionary(l => l.Id, l => l.Name);

        // Manager scope: only Role==Employee workers in the locations they manage (plus their own
        // rejected scans) — same boundary as the boards. Admin: everything.
        List<Guid>? managed = role == EmployeeRole.Manager
            ? await LocationScopeRules.ManagedLocationIdsAsync(_db, requesterId, ct)
            : null;

        bool InScope(Guid? employeeId) =>
            managed is null
            || (employeeId is Guid id && empById.TryGetValue(id, out var e)
                && (id == requesterId || (managed.Contains(e.LocationId) && e.Role == EmployeeRole.Employee)));

        string NameOf(Guid? employeeId) =>
            employeeId is Guid id && empById.TryGetValue(id, out var e) ? e.FullName : "(naməlum)";

        string LocationOf(Guid? employeeId) =>
            employeeId is Guid id && empById.TryGetValue(id, out var e)
                ? locationNames.GetValueOrDefault(e.LocationId, "—") : "—";

        static string ActionOf(AuditEventType type) => type switch
        {
            // A check-IN rejection is really "the scan was rejected", direction unknown: geofence,
            // device and token checks all run before we decide in vs out, so an evening OutsideRadius
            // logged as CheckInRejected was a check-OUT attempt mislabelled "Giriş".
            AuditEventType.CheckInRejected => "Scan",
            AuditEventType.CheckInOutsideFence => "Scan",
            AuditEventType.OfflineScanSuspicious => "Scan",
            AuditEventType.CheckOutRejected => "CheckOut",
            _ => "Device"
        };

        // Client-reported reasons may carry a "|detail" suffix (e.g. "GpsInaccurate|520"); strip it
        // off so the per-reason tally below still groups on the bare code.
        static (string Code, string? Detail) SplitReason(string? reason)
        {
            if (string.IsNullOrEmpty(reason)) return ("Unknown", null);
            var sep = reason.IndexOf('|');
            return sep < 0 ? (reason, null) : (reason[..sep], reason[(sep + 1)..]);
        }

        var problems = dayLogs
            // CheckInOutsideFence is not a problem — it is the measurement a branch with its fence
            // switched off exists to produce. It rides this screen because this is where the map is,
            // and the map is the only way to turn those points into the right radius.
            .Where(a => a.EventType is AuditEventType.CheckInRejected
                or AuditEventType.CheckOutRejected
                or AuditEventType.ScanBlockedOnDevice
                or AuditEventType.CheckInOutsideFence
                // SEC-003: recorded, not refused — but at a phone time that is in doubt. Its detail says which side,
                // the day, both times and why; the list above the table is where it is checked or voided.
                or AuditEventType.OfflineScanSuspicious)
            .Where(a => InScope(a.EmployeeId))
            .Select(a =>
            {
                var (code, detail) = SplitReason(a.Reason);
                return new ProblemRow(
                    a.CreatedAtUtc, a.EmployeeId, NameOf(a.EmployeeId), LocationOf(a.EmployeeId),
                    ActionOf(a.EventType), code, detail);
            })
            .ToList();

        var successCount = dayLogs.Count(a =>
            (a.EventType is AuditEventType.CheckInSuccess or AuditEventType.CheckOutSuccess)
            && InScope(a.EmployeeId));

        var summary = problems
            .GroupBy(p => p.Reason)
            .Select(g => new ReasonCount(g.Key, g.Count()))
            .OrderByDescending(s => s.Count)
            .ThenBy(s => s.Reason)
            .ToList();

        // Geofence circles for the sites that actually had an OutsideRadius rejection — the map only
        // needs those. The employee's assigned location is the site they scanned (they scan their own
        // poster), so its centre + radius is the boundary their rejected point fell outside.
        var geofences = problems
            .Where(p => (p.Reason == "OutsideRadius" || p.Reason == "OutsideFenceAllowed") && p.EmployeeId is Guid)
            .Select(p => empById.TryGetValue(p.EmployeeId!.Value, out var e) ? e.LocationId : (Guid?)null)
            .Where(id => id.HasValue)
            .Distinct()
            .Select(id => locationById.GetValueOrDefault(id!.Value))
            .Where(l => l is not null)
            .Select(l => new MapGeofence(l!.Name, l.Latitude, l.Longitude, l.RadiusMeters))
            .ToList();

        return (ReportAccess.Allowed, new ProblemsReport(from, to, problems.Count, successCount, summary, problems, geofences));
    }

    public async Task<(ReportAccess Access, DashboardReport? Report)> GetDashboardAsync(
        DateOnly from, DateOnly to, Guid? locationId, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.DashboardView, ct);
        // Same scope authority as GetSummaryAsync — one rule for every reporting view. Today is
        // computed live rather than read from DailySummary; see LoadDayRowsAsync.
        var (access, summaries, label) = await LoadDayRowsAsync(from, to, locationId, requesterId, role, ct);
        if (access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, null);

        // Everything below is scoped to exactly these employees — derived from the same
        // already-scoped rows, rather than re-deriving scope rules a second time.
        var scopedEmployeeIds = summaries.Select(s => s.EmployeeId).Distinct().ToList();

        var totalCheckIns = summaries.Count(s => s.CheckInAtUtc != null);
        var totalCheckOuts = summaries.Count(s => s.CheckOutAtUtc != null);
        var lateCount = summaries.Count(s => s.Status == DailySummaryStatus.Late);
        // «Gözlənilir» is neither absent nor yet expected (PendingRule) — the board's own reading.
        var absentCount = summaries.Count(s => s.Status == DailySummaryStatus.Absent && !s.Pending);

        // Incomplete means "checked in, never out". On a finished day that is a forgotten check-out —
        // the day reads as zero hours until an admin closes it, so it needs attention. On TODAY it
        // just means the person is still at work, which needs nothing. The dashboard used to lump
        // them together and reported everyone currently on shift as having forgotten to leave.
        var todayLocal = LocalToday();
        var incompleteCount = summaries.Count(s => s.Status == DailySummaryStatus.Incomplete && s.Date != todayLocal);
        var stillAtWorkCount = summaries.Count(s => s.Status == DailySummaryStatus.Incomplete && s.Date == todayLocal);
        var dayOffCount = summaries.Count(s => s.Status == DailySummaryStatus.DayOff);
        var leaveCount = summaries.Count(s => s.Status == DailySummaryStatus.OnLeave);
        var permissionCount = summaries.Count(s => s.Status == DailySummaryStatus.Permission);
        var totalWorkedHours = Math.Round(summaries.Sum(s => s.WorkedMinutes) / 60.0, 2);
        var overtimeHours = Math.Round(summaries.Sum(s => s.OvertimeMinutes) / 60.0, 2);

        // DateOnly.ToDateTime returns Kind=Unspecified; Npgsql refuses anything but Kind=Utc for a
        // "timestamptz" column (AuditLog.CreatedAtUtc) — SpecifyKind is required, not cosmetic.
        var rangeStartUtc = DateTime.SpecifyKind(from.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var rangeEndUtc = DateTime.SpecifyKind(to.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var outsideRadiusCount = await _db.AuditLogs
            .Where(a => a.EventType == AuditEventType.CheckInRejected && a.Reason == "OutsideRadius"
                        && a.CreatedAtUtc >= rangeStartUtc && a.CreatedAtUtc < rangeEndUtc
                        && a.EmployeeId != null && scopedEmployeeIds.Contains(a.EmployeeId.Value))
            .CountAsync(ct);

        // Employees WITH a device, not rows: one person can now hold several bindings (Safari, the
        // installed PWA), and the dashboard tile means "how many staff can scan".
        var activeDeviceCount = await _db.DeviceBindings
            .Where(d => d.IsActive && scopedEmployeeIds.Contains(d.EmployeeId))
            .Select(d => d.EmployeeId)
            .Distinct()
            .CountAsync(ct);

        var trend = summaries
            .GroupBy(s => s.Date)
            .Select(g =>
            {
                // Attended = showed up at all (in and/or out); expected excludes days off, leave and
                // permission so a holiday-heavy day doesn't read as poor attendance. Same rule as the
                // live "today" rate, one day at a time.
                var attended = g.Count(x => x.Status is DailySummaryStatus.OnTime or DailySummaryStatus.Late or DailySummaryStatus.Incomplete);
                var expected = g.Count(x => x.Status is not (DailySummaryStatus.DayOff or DailySummaryStatus.OnLeave or DailySummaryStatus.Permission)
                                            && !x.Pending);
                var rate = expected > 0 ? Math.Round(attended * 100.0 / expected, 1) : 0;
                return new DailyTrendPoint(g.Key, g.Count(x => x.CheckInAtUtc != null), g.Count(x => x.CheckOutAtUtc != null), rate);
            })
            .OrderBy(p => p.Date)
            .ToList();

        var weekday = summaries
            .GroupBy(s => (int)s.Date.DayOfWeek)
            .Select(g => new WeekdayPoint(g.Key, g.Count(x => x.CheckInAtUtc != null), g.Count(x => x.CheckOutAtUtc != null)))
            .OrderBy(p => p.DayOfWeek)
            .ToList();

        // Entities, keyed to a name dictionary and thrown away — the dashboard is the admin landing
        // screen, so this ran for the whole company every time anybody opened the panel.
        var employeeNames = await _db.Employees.AsNoTracking()
            .Where(e => scopedEmployeeIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        var topLate = summaries
            .Where(s => s.Status == DailySummaryStatus.Late)
            .GroupBy(s => s.EmployeeId)
            .Select(g => new TopLateRow(g.Key, employeeNames.GetValueOrDefault(g.Key, "—"), g.Count(), g.Sum(x => x.LateMinutes)))
            .OrderByDescending(r => r.TotalLateMinutes)
            .Take(5)
            .ToList();

        var checkInOutRatio = totalCheckIns > 0 ? Math.Round(totalCheckOuts * 100.0 / totalCheckIns, 1) : 0;
        var lateRate = totalCheckIns > 0 ? Math.Round(lateCount * 100.0 / totalCheckIns, 1) : 0;
        var outsideRadiusRate = totalCheckIns > 0 ? Math.Round(outsideRadiusCount * 100.0 / totalCheckIns, 1) : 0;
        var daySpan = Math.Max(1, to.DayNumber - from.DayNumber + 1);
        var avgDailyOperations = Math.Round((totalCheckIns + totalCheckOuts) / (double)daySpan, 1);

        // Still-onboarding headcount, TODAY only. It cannot come from `summaries` — LoadDayRowsAsync
        // deliberately filters these people out of today's rows — so the roster is asked directly.
        var onboardingCount = 0;
        if (from <= todayLocal && todayLocal <= to)
        {
            var (rosterAccess, roster) = await ScopedEmployeesAsync(locationId, requesterId, role, ct);
            if (rosterAccess == ReportAccess.Allowed)
            {
                var isOnboarding = await OnboardingCheckerAsync(roster.Select(e => e.Id).ToList(), ct);
                onboardingCount = roster.Count(e => isOnboarding(e.Id, todayLocal));
            }
        }

        var report = new DashboardReport(
            from, to, label,
            totalCheckIns, totalCheckOuts, lateCount, absentCount, incompleteCount, stillAtWorkCount,
            dayOffCount, leaveCount, permissionCount,
            totalWorkedHours, overtimeHours, outsideRadiusCount, activeDeviceCount,
            checkInOutRatio, lateRate, outsideRadiusRate, avgDailyOperations,
            trend, weekday, topLate, onboardingCount);

        return (ReportAccess.Allowed, report);
    }

    /// <summary>
    /// Which sites are refusing people who are standing at them.
    ///
    /// Every refusal is already recorded — «OutsideRadius|lat,lng,distance» in the audit log — and
    /// until now none of it was on a screen. A site stored as one point and one radius fits a shop and
    /// does not fit a park, a bridge or a stretch of road, and when it does not fit, the failure is
    /// silent: the scan is refused, the worker taps four more times, gives up, and the day is written
    /// as Qayıb. Qafur Məmmədov Parkı had refused 133 scans that way, the nearest from 466 metres.
    ///
    /// Only sites with the wall switched ON can refuse anybody, so only those are judged.
    /// </summary>
    public async Task<(ReportAccess Access, GeofenceFitReport? Report)> GetGeofenceFitAsync(
        int days, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.LocationsView, ct);
        if (role != EmployeeRole.Admin && role != EmployeeRole.Manager)
            return (ReportAccess.Forbidden, null);

        var from = NowUtc().AddDays(-Math.Clamp(days, 1, 120));

        var locations = await _db.Locations
            .Where(l => l.IsActive && l.RequireGeofence)
            .Select(l => new { l.Id, l.Name, l.RadiusMeters })
            .ToListAsync(ct);

        if (role == EmployeeRole.Manager)
        {
            var managed = await LocationScopeRules.ManagedLocationIdsAsync(_db, requesterId, ct);
            locations = locations.Where(l => managed.Contains(l.Id)).ToList();
        }

        var locationIds = locations.Select(l => l.Id).ToHashSet();

        // The refusals, mapped to the site the person belongs to. Reason is «OutsideRadius|lat,lng,m».
        var refusals = await _db.AuditLogs
            .Where(a => a.CreatedAtUtc >= from && a.Reason != null && a.Reason.StartsWith("OutsideRadius|"))
            .Join(_db.Employees, a => a.EmployeeId, e => e.Id, (a, e) => new { a.Reason, e.Id, e.LocationId })
            .ToListAsync(ct);

        // How far each site already accepts people from — the evidence for how much room is needed.
        // Coordinates come back raw and the distance is computed here: Haversine has no SQL
        // translation, and asking EF for one silently turns the whole query client-side anyway.
        var accepted = await _db.AttendanceRecords
            .Where(r => r.CheckInAtUtc >= from && r.CheckInLatitude != null && r.CheckInLongitude != null
                        && locationIds.Contains(r.LocationId))
            .Join(_db.Locations, r => r.LocationId, l => l.Id, (r, l) => new
            {
                l.Id, l.Latitude, l.Longitude,
                Lat = r.CheckInLatitude!.Value, Lng = r.CheckInLongitude!.Value,
            })
            .ToListAsync(ct);

        var farthestAccepted = accepted
            .GroupBy(x => x.Id)
            .ToDictionary(
                g => g.Key,
                g => (int)Math.Round(g.Max(x => GeoCalculator.DistanceMeters(x.Latitude, x.Longitude, x.Lat, x.Lng))));

        var byLocation = refusals
            .Where(x => locationIds.Contains(x.LocationId))
            .Select(x => new { x.LocationId, x.Id, Meters = ParseMeters(x.Reason!) })
            .Where(x => x.Meters is not null)
            .GroupBy(x => x.LocationId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var rows = new List<GeofenceFitRow>();
        foreach (var l in locations)
        {
            byLocation.TryGetValue(l.Id, out var refused);
            var metres = refused?.Select(x => x.Meters!.Value).OrderBy(m => m).ToList() ?? [];
            var nearest = metres.Count > 0 ? metres[0] : (double?)null;
            var median = metres.Count > 0 ? metres[metres.Count / 2] : (double?)null;

            var verdict = GeofenceFit.Judge(l.RadiusMeters, metres.Count, nearest);
            if (verdict == GeofenceFit.Verdict.Ok)
                continue;

            rows.Add(new GeofenceFitRow(
                l.Id, l.Name, l.RadiusMeters,
                metres.Count,
                refused!.Select(x => x.Id).Distinct().Count(),
                nearest is double n ? (int)Math.Round(n) : null,
                median is double m ? (int)Math.Round(m) : null,
                farthestAccepted.GetValueOrDefault(l.Id) is int f and > 0 ? f : null,
                verdict.ToString()));
        }

        // Worst first: the site costing the most refused scans is the one to look at this morning.
        rows.Sort((a, b) => b.Rejections.CompareTo(a.Rejections));

        return (ReportAccess.Allowed, new GeofenceFitReport(days, locations.Count, rows));
    }

    /// <summary>«OutsideRadius|40.42719,49.91938,152» → 152. Null on anything unexpected — an audit
    /// row from an older shape must not take the report down with it.</summary>
    private static double? ParseMeters(string reason)
    {
        var parts = reason.Split('|');
        if (parts.Length < 2) return null;
        var fields = parts[1].Split(',');
        return fields.Length >= 3 && double.TryParse(
            fields[2], System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var m)
            ? m
            : null;
    }

    public async Task<(ReportAccess Access, ShiftMismatchReport? Report)> GetShiftMismatchAsync(
        int days, Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.SchedulesView, ct);
        // Whose shift is wrong is a scheduling question about other people; an employee has no
        // business with it, the same boundary the other reports draw.
        if (role == EmployeeRole.Employee)
            return (ReportAccess.Forbidden, null);

        days = Math.Clamp(days, 7, 90);
        var today = DateOnly.FromDateTime(NowLocal());
        var from = today.AddDays(-days);

        // Manager scope: their branches, plain employees only — identical to the boards. Read BEFORE
        // the employee query so the database does the narrowing rather than the loop below.
        List<Guid>? managed = role == EmployeeRole.Manager
            ? await LocationScopeRules.ManagedLocationIdsAsync(_db, requesterId, ct)
            : null;

        var employees = await _db.Employees
            .Where(e => e.IsActive)
            .Where(e => managed == null || (managed.Contains(e.LocationId) && e.Role == EmployeeRole.Employee))
            .Select(e => new
            {
                e.Id, e.FullName, e.Position, e.LocationId, e.ScheduleId,
                e.WorkStart, e.WorkEnd, e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
            })
            .ToListAsync(ct);

        var locations = await _db.Locations.ToDictionaryAsync(l => l.Id, ct);
        var schedules = await _db.Schedules.ToDictionaryAsync(s => s.Id, ct);

        var empIds = employees.Select(e => e.Id).ToHashSet();
        // The check-out comes too: the second fingerprint is the SPAN between the two scans, not
        // either one of them (ShiftFit.IsSplitNight).
        var scans = await _db.AttendanceRecords
            .Where(a => a.AttendanceDate >= from && a.CheckInAtUtc != null)
            .Select(a => new { a.EmployeeId, a.AttendanceDate, a.CheckInAtUtc, a.CheckOutAtUtc })
            .ToListAsync(ct);

        var byEmployee = scans
            .Where(a => empIds.Contains(a.EmployeeId))
            .GroupBy(a => a.EmployeeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var rows = new List<ShiftMismatchRow>();
        var judged = 0;

        foreach (var e in employees)
        {
            if (!byEmployee.TryGetValue(e.Id, out var mine) || mine.Count < ShiftFit.MinScans) continue;
            if (!locations.TryGetValue(e.LocationId, out var location)) continue;

            var schedule = e.ScheduleId is Guid sid ? schedules.GetValueOrDefault(sid) : null;
            var shift = EffectiveShift.Resolve(
                e.WorkStart, e.WorkEnd, e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor,
                schedule, location);
            // «Elastik qrafik» has no hours for arrivals to disagree with — every arrival fits.
            if (shift.IsFlexible) continue;

            judged++;
            var off = 0;
            var worst = 0;
            var splitNights = 0;
            TimeOnly? earliest = null, latest = null;

            foreach (var a in mine)
            {
                var local = TimeZoneInfo.ConvertTimeFromUtc(a.CheckInAtUtc!.Value, _timeZone);
                var at = TimeOnly.FromDateTime(local);
                var day = DateOnly.FromDateTime(local);
                // The hours that applied ON THAT DAY — a crew whose weekend starts later must not be
                // flagged every Saturday for keeping to the shift it was actually given.
                var (expected, expectedEnd) = shift.HoursOn(day);

                if (ShiftFit.IsOff(at, expected)) off++;
                worst = Math.Max(worst, ShiftFit.GapHours(at, expected));
                if (earliest is null || at < earliest) earliest = at;
                if (latest is null || at > latest) latest = at;

                // A shift that already crosses midnight explains its own long span, so it is never a
                // split night — the shape only means anything against hours that do not.
                if (a.CheckOutAtUtc is DateTime outUtc && expectedEnd > expected)
                {
                    var outAt = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(outUtc, _timeZone));
                    if (ShiftFit.IsSplitNight(at, outAt, expectedEnd - expected)) splitNights++;
                }
            }

            // Either signature is enough. The arrival rule needs a majority because an odd arrival is
            // ordinary; a split night is not ordinary at all, so two of them speak for themselves.
            if (!ShiftFit.ShouldFlag(mine.Count, off) && splitNights < ShiftFit.MinSplitNightDays)
                continue;

            var (start, end) = (shift.Start, shift.End);
            rows.Add(new ShiftMismatchRow(
                e.Id, e.FullName, e.Position ?? string.Empty,
                location.Name,
                $"{start.Hour:D2}:{start.Minute:D2}–{end.Hour:D2}:{end.Minute:D2}",
                shift.ScheduleName,
                mine.Count, off, worst,
                earliest!.Value, latest!.Value, splitNights));
        }

        // Split nights first — that shape is not a person keeping odd hours, it is a shift that is
        // wrong and days that are being stored wrong because of it. Then the widest arrival gap.
        rows.Sort((a, b) => b.SplitNightDays != a.SplitNightDays
            ? b.SplitNightDays.CompareTo(a.SplitNightDays)
            : b.WorstGapHours.CompareTo(a.WorstGapHours));

        return (ReportAccess.Allowed, new ShiftMismatchReport(days, judged, rows));
    }


    /// <summary>How far back the «Problemlər» list looks for an unchecked offline record: twice the thirty days an
    /// offline scan may still arrive in, so the last scan the window lets through has a month to be looked at.</summary>
    internal const int OfflineSuspectLookbackDays = 60;

    public async Task<(ReportAccess Access, IReadOnlyList<OfflineSuspectRow> Rows)> GetOfflineSuspectsAsync(
        Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.AttendanceView, ct);
        if (role == EmployeeRole.Employee)
            return (ReportAccess.Forbidden, []);

        var (access, employees) = await ScopedEmployeesAsync(null, requesterId, role, ct);
        if (access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, []);
        var names = employees.ToDictionary(e => e.Id, e => (e.FullName, e.LocationId));
        var ids = names.Keys.ToList();
        var since = LocalToday().AddDays(-OfflineSuspectLookbackDays);

        // The partial index IX_AttendanceRecords_OfflineToReview is exactly this filter.
        var records = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => (r.CheckInOfflineFlags != OfflineScanFlags.None || r.CheckOutOfflineFlags != OfflineScanFlags.None)
                        && r.OfflineReviewedAtUtc == null && r.VoidedAtUtc == null
                        && r.AttendanceDate >= since && ids.Contains(r.EmployeeId))
            .ToListAsync(ct);
        if (records.Count == 0)
            return (ReportAccess.Allowed, []);

        var manualIds = records.Where(r => r.ManualByEmployeeId != null).Select(r => r.ManualByEmployeeId!.Value).Distinct().ToList();
        var manualNames = manualIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Employees.AsNoTracking().Where(e => manualIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        var locationNames = await _db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        var rows = records
            // Newest arrival first: what came in last is what nobody has seen yet.
            .OrderByDescending(r => Max(r.CheckInReceivedAtUtc, r.CheckOutReceivedAtUtc) ?? r.SubmittedAtUtc)
            .ThenBy(r => r.AttendanceDate)
            .Select(r => new OfflineSuspectRow(
                r.Id, r.EmployeeId,
                names.TryGetValue(r.EmployeeId, out var who) ? who.FullName : "(naməlum)",
                // The branch the scan was recorded at — that is where the poster was.
                locationNames.GetValueOrDefault(r.LocationId, "—"),
                r.AttendanceDate,
                r.CheckInAtUtc, r.CheckInReceivedAtUtc, OfflineScanRules.Names(r.CheckInOfflineFlags),
                r.CheckOutAtUtc, r.CheckOutReceivedAtUtc, OfflineScanRules.Names(r.CheckOutOfflineFlags),
                r.ManualByEmployeeId is Guid by ? manualNames.GetValueOrDefault(by, "—") : null,
                IsOwn: r.EmployeeId == requesterId))
            .ToList();
        return (ReportAccess.Allowed, rows);

        static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
    }

    /// <summary>
    /// SEC-003: per (employee, day) in [from..to], whether the day has a record scanned offline (the key is there) and
    /// whether one of them is in doubt and still unchecked (the value). Voided records count for neither — a voided day
    /// is already decided. One query for the whole range.
    /// </summary>
    private async Task<Dictionary<(Guid EmployeeId, DateOnly Date), bool>> OfflineDaysAsync(
        DateOnly from, DateOnly to, IReadOnlyCollection<Guid> employeeIds, CancellationToken ct)
    {
        var result = new Dictionary<(Guid, DateOnly), bool>();
        if (employeeIds.Count == 0)
            return result;
        var ids = employeeIds.ToList();
        var offline = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => r.WasOffline && r.VoidedAtUtc == null
                        && r.AttendanceDate >= from && r.AttendanceDate <= to && ids.Contains(r.EmployeeId))
            .Select(r => new { r.EmployeeId, r.AttendanceDate, r.CheckInOfflineFlags, r.CheckOutOfflineFlags, r.OfflineReviewedAtUtc })
            .ToListAsync(ct);
        foreach (var r in offline)
        {
            var suspect = (r.CheckInOfflineFlags | r.CheckOutOfflineFlags) != OfflineScanFlags.None
                          && r.OfflineReviewedAtUtc is null;
            var key = (r.EmployeeId, r.AttendanceDate);
            result[key] = (result.TryGetValue(key, out var already) && already) || suspect;
        }
        return result;
    }

    /// <summary>
    /// SEC-003 — per person, the days in [from..to] whose presence rests on a doubtful offline ARRIVAL alone: an unvoided
    /// record with a doubtful check-in nobody has checked, and no other unvoided arrival that day that is ordinary or
    /// already checked. Only such a day could turn into Qayıb if the doubt proved right; a doubtful departure, or a
    /// doubtful evening block behind an honest morning, moves hours, not the day. A field visit is not looked at, so
    /// this is an upper bound — which is what a warning should be. The DATES, not a count: the payroll prices its warning
    /// by voiding exactly these days (GetPayrollAsync).
    /// </summary>
    private async Task<Dictionary<Guid, IReadOnlySet<DateOnly>>> DoubtfulPresenceDatesAsync(
        DateOnly from, DateOnly to, IReadOnlyCollection<Guid> employeeIds, CancellationToken ct)
    {
        if (employeeIds.Count == 0)
            return [];
        var ids = employeeIds.ToList();
        var doubtful = await _db.AttendanceRecords.AsNoTracking()
            .Where(r => r.VoidedAtUtc == null && r.OfflineReviewedAtUtc == null
                        && r.CheckInAtUtc != null && r.CheckInOfflineFlags != OfflineScanFlags.None
                        && r.AttendanceDate >= from && r.AttendanceDate <= to && ids.Contains(r.EmployeeId))
            .Select(r => new { r.EmployeeId, r.AttendanceDate })
            .Distinct()
            .ToListAsync(ct);
        if (doubtful.Count == 0)
            return [];

        var who = doubtful.Select(d => d.EmployeeId).Distinct().ToList();
        var when = doubtful.Select(d => d.AttendanceDate).Distinct().ToList();
        var vouched = (await _db.AttendanceRecords.AsNoTracking()
                .Where(r => r.VoidedAtUtc == null && r.CheckInAtUtc != null
                            && (r.CheckInOfflineFlags == OfflineScanFlags.None || r.OfflineReviewedAtUtc != null)
                            && who.Contains(r.EmployeeId) && when.Contains(r.AttendanceDate))
                .Select(r => new { r.EmployeeId, r.AttendanceDate })
                .ToListAsync(ct))
            .Select(r => (r.EmployeeId, r.AttendanceDate))
            .ToHashSet();

        return doubtful
            .Where(d => !vouched.Contains((d.EmployeeId, d.AttendanceDate)))
            .GroupBy(d => d.EmployeeId)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<DateOnly>)g.Select(d => d.AttendanceDate).ToHashSet());
    }

    /// <summary>The 1-based days of the month with an unchecked doubtful offline time, or null when there are none.</summary>
    private static IReadOnlyList<int>? SuspectDaysOf(Dictionary<(Guid EmployeeId, DateOnly Date), bool> offlineDays, Guid employeeId)
    {
        var days = offlineDays.Where(kv => kv.Value && kv.Key.EmployeeId == employeeId)
            .Select(kv => kv.Key.Date.Day).Order().ToList();
        return days.Count == 0 ? null : days;
    }

    public async Task<(ReportAccess Access, IReadOnlyList<StuckDeviceRow> Rows)> GetStuckDevicesAsync(
        Guid requesterId, EmployeeRole role, CancellationToken ct = default)
    {
        // Enforced (Phase 5): the role the model gives for this report; today's role otherwise.
        role = await LocationScopeRules.EffectiveRoleAsync(_db, requesterId, role, AccessPermissions.DevicesView, ct);
        // The register behind "kimdir, necə tapaq": measured on 02.09, twenty-odd people were still
        // GPS-blocked and the only way to name them was a hand-written SQL. A stuck phone loses a
        // recorded day EVERY day until a human touches it, so the list has to be a screen an admin
        // opens, not a query an engineer runs.
        if (role == EmployeeRole.Employee)
            return (ReportAccess.Forbidden, []);

        var (access, employees) = await ScopedEmployeesAsync(null, requesterId, role, ct);
        if (access == ReportAccess.Forbidden)
            return (ReportAccess.Forbidden, []);

        var ids = employees.Select(e => e.Id).ToList();
        var since = NowUtc().AddDays(-30);

        // Device-family failures only: things a phone setting fixes. OutsideRadius or a shared-device
        // refusal are different problems with different screens.
        var failures = await _db.AuditLogs
            .Where(a => a.EmployeeId != null && ids.Contains(a.EmployeeId.Value)
                        && a.CreatedAtUtc >= since && a.Reason != null
                        && (a.Reason.StartsWith("Gps") || a.Reason.StartsWith("Camera")
                            || a.Reason.StartsWith("ScannerLoadFailed")))
            .Select(a => new { EmployeeId = a.EmployeeId!.Value, a.CreatedAtUtc, a.Reason })
            .ToListAsync(ct);
        if (failures.Count == 0)
            return (ReportAccess.Allowed, []);

        var byEmployee = failures.GroupBy(f => f.EmployeeId).ToDictionary(g => g.Key, g => g.ToList());
        var affected = byEmployee.Keys.ToList();

        var lastScans = await _db.AttendanceRecords
            .Where(r => affected.Contains(r.EmployeeId) && r.CheckInAtUtc != null)
            .GroupBy(r => r.EmployeeId)
            .Select(g => new { EmployeeId = g.Key, Last = g.Max(r => r.CheckInAtUtc) })
            .ToDictionaryAsync(x => x.EmployeeId, x => x.Last, ct);

        var phones = await _db.Employees
            .Where(e => affected.Contains(e.Id))
            .Select(e => new { e.Id, e.PhoneNumber })
            .ToDictionaryAsync(x => x.Id, x => x.PhoneNumber, ct);

        var locationNames = await _db.Locations.ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var nameById = employees.ToDictionary(e => e.Id, e => (e.FullName, e.LocationId));
        // Enforced: the phone rides only where the caller may see it (an observer reads the register without
        // the numbers). Today's rows elsewhere.
        var enforced = await EnforcedRows.LoadAsync(_db, requesterId, ct);

        var rows = new List<StuckDeviceRow>();
        foreach (var (employeeId, evts) in byEmployee)
        {
            var lastFailure = evts.Max(e => e.CreatedAtUtc);
            var lastScan = lastScans.TryGetValue(employeeId, out var l) ? l : null;

            // Not stuck if they have scanned successfully SINCE the last failure — a one-off hiccup
            // that resolved itself is exactly the row this list must not drown in.
            if (lastScan is DateTime ok && ok > lastFailure)
                continue;

            var reasons = evts.Select(e => e.Reason!.Split('|')[0]).Distinct().OrderBy(r => r).ToList();
            // Newest report that carried a platform tag, if any ("...|84·ios·denied" or "...|ios").
            var platform = evts.OrderByDescending(e => e.CreatedAtUtc)
                .Select(e => e.Reason!.Split('|').ElementAtOrDefault(1))
                .Where(d => d != null)
                .SelectMany(d => d!.Split('·'))
                .FirstOrDefault(t => t is "ios" or "android");

            var (fullName, locationId) = nameById.TryGetValue(employeeId, out var n) ? n : ("?", Guid.Empty);
            rows.Add(new StuckDeviceRow(
                employeeId, fullName,
                locationNames.TryGetValue(locationId, out var ln) ? ln : "-",
                phones.TryGetValue(employeeId, out var ph) && enforced?.SeesContacts(employeeId, locationId) != false ? ph : null,
                lastFailure, evts.Count,
                string.Join(", ", reasons),
                platform,
                lastScan));
        }

        return (ReportAccess.Allowed, rows.OrderByDescending(r => r.FailureCount30d).ToList());
    }

}
