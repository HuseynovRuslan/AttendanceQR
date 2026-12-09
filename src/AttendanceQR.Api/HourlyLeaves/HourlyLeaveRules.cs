using System.Globalization;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.HourlyLeaves;

/// <summary>
/// The rules of an hourly leave («saatlıq icazə»), in one place for both the employee's request and the manager's
/// desk entry: what a valid interval is, how it becomes absolute instants against the person's shift, what it may not
/// collide with, and who decides it.
/// </summary>
public static class HourlyLeaveRules
{
    public const int MinMinutes = 15;
    public const int MaxMinutes = 12 * 60;

    /// <summary>How far back and ahead an EMPLOYEE may ask: a forgotten request for last week still fits, a holiday
    /// next year is not an hourly leave.</summary>
    public const int RequestDaysBack = 7;
    public const int RequestDaysAhead = 60;

    /// <summary>A manager entering one directly may reach further back (a correction for the month being closed).</summary>
    public const int DeskDaysBack = 62;
    public const int DeskDaysAhead = 365;

    public const int ReasonMin = 3;
    public const int ReasonMax = 500;

    // Error codes — the screens turn each into a sentence.
    public const string TimeInvalid = "TimeInvalid";
    public const string TooShort = "TooShort";
    public const string TooLong = "TooLong";
    public const string OutOfWindow = "OutOfWindow";
    public const string NotAWorkingDay = "NotAWorkingDay";
    public const string OutsideShift = "OutsideShift";
    public const string CoversWholeShift = "CoversWholeShift";
    public const string DayLeaveExists = "DayLeaveExists";
    public const string Overlaps = "Overlaps";
    public const string ReasonRequired = "ReasonRequired";
    public const string ReasonTooLong = "ReasonTooLong";

    /// <summary>A lock space of its own for one person's hourly leaves: the overlap check and the decision run under it.</summary>
    public const int LockSpace = 0x484C_5645; // "HLVE"

    public sealed record Interval(DateTime StartUtc, DateTime EndUtc, int Minutes);

    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact((text ?? string.Empty).Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>Is <paramref name="date"/> inside the window a request (or a desk entry) may name?</summary>
    public static bool InWindow(DateOnly date, DateOnly today, bool desk) =>
        date >= today.AddDays(-(desk ? DeskDaysBack : RequestDaysBack))
        && date <= today.AddDays(desk ? DeskDaysAhead : RequestDaysAhead);

    /// <summary>
    /// «From–to» on <paramref name="date"/> as absolute instants. On an overnight shift (22:00–06:00) a time before noon
    /// is the next calendar morning — the same noon pivot the day arithmetic uses — and an end at or before the start
    /// crosses midnight.
    /// </summary>
    public static Interval ToInstants(DateOnly date, TimeOnly from, TimeOnly to, bool overnightShift, TimeZoneInfo timeZone)
    {
        var startDay = overnightShift && from < new TimeOnly(12, 0) ? date.AddDays(1) : date;
        var endDay = to > from ? startDay : startDay.AddDays(1);
        var start = ToUtc(startDay.ToDateTime(from), timeZone);
        var end = ToUtc(endDay.ToDateTime(to), timeZone);
        return new Interval(start, end, (int)Math.Round((end - start).TotalMinutes));
    }

    /// <summary>
    /// Builds and checks the interval for one person on one day against their shift for that day (the plan row if
    /// there is one). Null error means valid. Flexible schedules have no hours: only the length rules apply there.
    /// </summary>
    public static async Task<(Interval? Interval, string? Error)> ResolveAsync(
        AppDbContext db, Employee employee, DateOnly date, string? from, string? to, TimeZoneInfo timeZone, CancellationToken ct)
    {
        if (!TryParseTime(from, out var fromTime) || !TryParseTime(to, out var toTime) || fromTime == toTime)
            return (null, TimeInvalid);

        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Id == employee.LocationId, ct);
        if (location is null)
            return (null, NotAWorkingDay);
        var schedule = await ShiftResolver.ScheduleOnAsync(db, employee.Id, employee.ScheduleId, date, ct);
        var shift = EffectiveShift.Resolve(
            employee.WorkStart, employee.WorkEnd, employee.WorkCycleDays, employee.WorkCycleOnDays, employee.WorkCycleAnchor,
            schedule, location);

        var (shiftStart, shiftEnd) = shift.HoursOn(date);
        var overnight = !shift.IsFlexible && shiftEnd < shiftStart;
        var interval = ToInstants(date, fromTime, toTime, overnight, timeZone);
        if (interval.Minutes < MinMinutes)
            return (null, TooShort);
        if (interval.Minutes > MaxMinutes)
            return (null, TooLong);

        if (shift.IsFlexible)
            return (interval, null);

        var holiday = await db.NonWorkingDays.AsNoTracking()
            .AnyAsync(n => n.Date == date && (n.LocationId == null || n.LocationId == location.Id), ct);
        if (!shift.IsWorkingDay(date) || holiday)
            return (null, NotAWorkingDay);

        // The shift's window(s) on the day's timeline — minutes since its local midnight, noon-pivoted like the
        // calculator's — and the leave on the same timeline.
        int OnTimeline(TimeOnly t)
        {
            var m = (int)t.ToTimeSpan().TotalMinutes;
            return overnight && m < 12 * 60 ? m + 24 * 60 : m;
        }
        var windows = new List<(int From, int To)> { (OnTimeline(shiftStart), OnTimeline(shiftEnd)) };
        if (shift.SecondStart is TimeOnly s2 && shift.SecondEnd is TimeOnly e2)
        {
            var a = (int)s2.ToTimeSpan().TotalMinutes;
            var b = (int)e2.ToTimeSpan().TotalMinutes;
            windows.Add((a, b > a ? b : b + 24 * 60));
        }
        var midnight = date.ToDateTime(TimeOnly.MinValue);
        int Offset(DateTime utc) =>
            (int)Math.Round((TimeZoneInfo.ConvertTimeFromUtc(utc, timeZone) - midnight).TotalMinutes);
        var leaveFrom = Offset(interval.StartUtc);
        var leaveTo = Offset(interval.EndUtc);

        if (!windows.Any(w => leaveFrom < w.To && w.From < leaveTo))
            return (null, OutsideShift);
        if (windows.All(w => leaveFrom <= w.From && leaveTo >= w.To))
            return (null, CoversWholeShift);

        return (interval, null);
    }

    /// <summary>What the interval may not collide with: a whole-day leave that day, or another pending/approved hourly
    /// leave of the same person (touching end-to-start is fine).</summary>
    public static async Task<string?> ConflictAsync(
        AppDbContext db, Guid employeeId, DateOnly date, Interval interval, Guid? except, CancellationToken ct)
    {
        if (await db.LeaveRecords.AnyAsync(l => l.EmployeeId == employeeId && l.FromDate <= date && l.ToDate >= date, ct))
            return DayLeaveExists;
        var overlaps = await db.HourlyLeaves.AnyAsync(h =>
            h.EmployeeId == employeeId
            && (h.Status == HourlyLeaveStatus.Pending || h.Status == HourlyLeaveStatus.Approved)
            && h.Id != except
            && h.StartsAtUtc < interval.EndUtc && interval.StartUtc < h.EndsAtUtc, ct);
        return overlaps ? Overlaps : null;
    }

    public static string? CheckReason(string? reason, out string clean)
    {
        clean = (reason ?? string.Empty).Trim();
        if (clean.Length < ReasonMin)
            return ReasonRequired;
        return clean.Length > ReasonMax ? ReasonTooLong : null;
    }

    /// <summary>
    /// Who is asked to decide a request: the people who manage the person's branch, and the company's admins only where
    /// the branch has nobody — the same recipients a staff alert has (Legacy). In a company switched to Enforced,
    /// whoever holds «leaves.manage» over the branch, the ones at the branch level first.
    /// </summary>
    public static async Task<List<Guid>> ApproversAsync(AppDbContext db, Employee subject, CancellationToken ct)
    {
        var mode = await db.Tenants.AsNoTracking()
            .Where(t => t.Id == db.CurrentTenantId).Select(t => t.AuthzMode).FirstOrDefaultAsync(ct);
        if (mode == AuthzMode.Enforced)
        {
            var graph = await AccessGraph.LoadAsync(db, ct);
            var people = await db.Employees.AsNoTracking()
                .Where(e => e.IsActive && e.Id != subject.Id).Select(e => e.Id).ToListAsync(ct);
            var local = new List<Guid>();
            var company = new List<Guid>();
            foreach (var id in people)
            {
                var access = graph.For(id);
                if (!access.Permissions.Contains(AccessPermissions.LeavesManage))
                    continue;
                if (access.HasAtCompany(AccessPermissions.LeavesManage))
                    company.Add(id);
                else if (access.BranchesFor(AccessPermissions.LeavesManage)?.Contains(subject.LocationId) == true)
                    local.Add(id);
            }
            return local.Count > 0 ? local : company;
        }

        var managers = await (
            from ml in db.ManagedLocations
            join m in db.Employees on ml.EmployeeId equals m.Id
            where ml.LocationId == subject.LocationId && m.IsActive && m.Role == EmployeeRole.Manager && m.Id != subject.Id
            select m.Id).Distinct().ToListAsync(ct);
        if (managers.Count > 0 && subject.Role == EmployeeRole.Employee)
            return managers;
        return await db.Employees.AsNoTracking()
            .Where(e => e.IsActive && e.Role == EmployeeRole.Admin && e.Id != subject.Id)
            .Select(e => e.Id).ToListAsync(ct);
    }

    private static DateTime ToUtc(DateTime local, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), timeZone);
}
