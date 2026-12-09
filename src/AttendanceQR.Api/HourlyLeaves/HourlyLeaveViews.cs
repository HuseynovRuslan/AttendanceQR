using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.HourlyLeaves;

/// <summary>What the screens are sent about hourly leaves, and the pushes that go with a request and a decision.</summary>
public static class HourlyLeaveViews
{
    public sealed record View(
        Guid Id, Guid EmployeeId, string EmployeeName, string? LocationName, DateOnly Date, string From, string To,
        int Minutes, bool IsPaid, string Reason, string Status, DateTime CreatedAtUtc,
        string? RequestedByName, string? DecidedByName, DateTime? DecidedAtUtc, string? DecisionNote,
        // The caller's own leave: shown, never decided by them.
        bool Own);

    /// <summary>Rows with the people's and branches' names, local times — one query per kind of name, not per row.</summary>
    public static async Task<List<View>> ToViewsAsync(
        AppDbContext db, IReadOnlyList<HourlyLeave> rows, TimeZoneInfo timeZone, Guid caller, CancellationToken ct)
    {
        var ids = rows.SelectMany(r => new[] { (Guid?)r.EmployeeId, r.RequestedByEmployeeId, r.DecidedByEmployeeId })
            .Where(x => x != null).Select(x => x!.Value).Distinct().ToList();
        var people = await db.Employees.AsNoTracking()
            .Where(e => ids.Contains(e.Id))
            .Select(e => new { e.Id, e.FullName, e.LocationId })
            .ToDictionaryAsync(e => e.Id, ct);
        var locationIds = people.Values.Select(p => p.LocationId).Distinct().ToList();
        var branches = await db.Locations.AsNoTracking()
            .Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        return rows.Select(r =>
        {
            var person = people.GetValueOrDefault(r.EmployeeId);
            return new View(
                r.Id, r.EmployeeId, person?.FullName ?? "—",
                person is null ? null : branches.GetValueOrDefault(person.LocationId),
                r.Date, Local(r.StartsAtUtc, timeZone), Local(r.EndsAtUtc, timeZone),
                r.Minutes, r.IsPaid, r.Reason, r.Status.ToString(), r.CreatedAtUtc,
                r.RequestedByEmployeeId == r.EmployeeId ? null : people.GetValueOrDefault(r.RequestedByEmployeeId)?.FullName,
                r.DecidedByEmployeeId is Guid d ? people.GetValueOrDefault(d)?.FullName : null,
                r.DecidedAtUtc, r.DecisionNote, r.EmployeeId == caller);
        }).ToList();
    }

    public static string Local(DateTime utc, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone).ToString("HH:mm");

    /// <summary>«12.12 11:00–13:00» — how a leave is named in a push and an audit line.</summary>
    public static string Span(HourlyLeave leave, TimeZoneInfo timeZone) =>
        $"{leave.Date:dd.MM} {Local(leave.StartsAtUtc, timeZone)}–{Local(leave.EndsAtUtc, timeZone)}";

    /// <summary>
    /// A push, best-effort: a request or a decision is already committed when this runs, and a push that fails must
    /// not turn a saved leave into an error on the screen. Approvers are not woken in the night (22:00–06:30) — the
    /// request waits in their panel's queue, where it is anyway.
    /// </summary>
    public static async Task NotifyAsync(
        IPushNotifier? notifier, IReadOnlyCollection<Guid> to, string title, string body, string url,
        TimeZoneInfo timeZone, bool respectNight, DateTime nowUtc, ILogger log)
    {
        if (notifier is null || to.Count == 0)
            return;
        if (respectNight)
        {
            var now = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), timeZone));
            if (now >= StaffAlertKinds.QuietFrom || now < StaffAlertKinds.QuietUntil)
                return;
        }
        try
        {
            await notifier.NotifyEmployeesAsync(to, title, body, url, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Hourly leave push failed ({Title})", title);
        }
    }
}
