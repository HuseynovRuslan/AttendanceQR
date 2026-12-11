using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Application.Reporting;

/// <summary>
/// What unpaid hourly leave («ödənişsiz saatlıq icazə») is worth in DAYS, for the payroll — which pays a fixed monthly
/// salary by working days and deducts by the day.
///
/// Each day is measured against its OWN shift: two hours off a ten-hour day is a fifth of that day, off an eight-hour
/// day a quarter. Only the unpaid leave that was not spent at work counts (DailySummary.UnpaidLeaveMinutes), so a
/// person who came back early is not docked for time they worked. Read only for the few days that have such leave.
/// </summary>
public static class HourlyLeaveShare
{
    /// <summary>Used when a day has no hours to measure against (a flexible shift with no daily norm).</summary>
    public const int FallbackDayMinutes = 8 * 60;

    /// <summary>The minutes the shift asks for that day: its window(s), or a flexible shift's daily norm.</summary>
    public static int ShiftMinutes(EffectiveShift shift, DateOnly date)
    {
        if (shift.IsFlexible)
            return shift.IsNormDay(date) && shift.NormMinutes is int norm and > 0 ? norm : FallbackDayMinutes;

        static int Span(TimeOnly from, TimeOnly to)
        {
            var m = (int)(to.ToTimeSpan() - from.ToTimeSpan()).TotalMinutes;
            return m > 0 ? m : m + 24 * 60;
        }
        var (start, end) = shift.HoursOn(date);
        var minutes = Span(start, end);
        if (shift.SecondStart is TimeOnly s2 && shift.SecondEnd is TimeOnly e2)
            minutes += Span(s2, e2);
        return minutes > 0 ? minutes : FallbackDayMinutes;
    }

    /// <summary>Per employee: the sum over their days of unpaid leave minutes ÷ that day's shift minutes.</summary>
    public static async Task<Dictionary<Guid, decimal>> UnpaidDayShareAsync(
        AppDbContext db, IReadOnlyCollection<(Guid EmployeeId, DateOnly Date, int UnpaidMinutes)> days, CancellationToken ct)
    {
        var result = new Dictionary<Guid, decimal>();
        foreach (var ((employeeId, _), share) in await UnpaidDayShareByDayAsync(db, days, ct))
            result[employeeId] = result.GetValueOrDefault(employeeId) + share;
        foreach (var key in result.Keys.ToList())
            result[key] = Math.Round(result[key], 4, MidpointRounding.AwayFromZero);
        return result;
    }

    /// <summary>
    /// The same share day by day (unrounded): the payroll charges each calendar month on its own norm (PayrollMath), so
    /// it needs to know which month a day's share belongs to, and whether the day is inside the person's employment.
    /// </summary>
    public static async Task<Dictionary<(Guid EmployeeId, DateOnly Date), decimal>> UnpaidDayShareByDayAsync(
        AppDbContext db, IReadOnlyCollection<(Guid EmployeeId, DateOnly Date, int UnpaidMinutes)> days, CancellationToken ct)
    {
        var result = new Dictionary<(Guid EmployeeId, DateOnly Date), decimal>();
        var relevant = days.Where(d => d.UnpaidMinutes > 0).ToList();
        if (relevant.Count == 0)
            return result;

        var people = relevant.Select(d => d.EmployeeId).Distinct().ToList();
        var (from, to) = (relevant.Min(d => d.Date), relevant.Max(d => d.Date));
        var employees = await db.Employees.AsNoTracking().Where(e => people.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var locationIds = employees.Values.Select(e => e.LocationId).Distinct().ToList();
        var locations = await db.Locations.AsNoTracking().Where(l => locationIds.Contains(l.Id)).ToDictionaryAsync(l => l.Id, ct);
        var schedules = await db.Schedules.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        var plan = await ShiftOverrideMap.LoadAsync(db, from, to, people, ct);

        foreach (var (employeeId, date, unpaid) in relevant)
        {
            if (!employees.TryGetValue(employeeId, out var e) || !locations.TryGetValue(e.LocationId, out var location))
                continue;
            var shift = EffectiveShift.Resolve(e, plan.ScheduleFor(e.Id, date, e.ScheduleId, schedules), location);
            var share = Math.Min(1m, (decimal)unpaid / ShiftMinutes(shift, date));
            // Added up as the per-person sum always was; the payroll hands in one row per person and day.
            result[(employeeId, date)] = result.GetValueOrDefault((employeeId, date)) + share;
        }
        return result;
    }
}
