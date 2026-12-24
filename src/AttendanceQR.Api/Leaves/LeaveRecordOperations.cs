using AttendanceQR.Api.Contracts;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Leaves;

/// <summary>
/// Filing and removing day leaves (<see cref="LeaveRecord"/>), for the admin desk (AdminLeaveController) and the manager
/// desk (ManagerController) alike — the checks, the clash rule, the batch, and the save with its rebuild of the past
/// days. What stays with each desk is who it may file for (<see cref="ILeaveSubjects"/>), finding and authorising a leave
/// before it is removed, and which status a result earns.
///
/// Every leave written or removed here gets its audit row (<see cref="LeaveRecordAudit"/>) in the same save — one per
/// leave, none for a person skipped or a request refused.
///
/// Knows nothing of HTTP: it takes the request's body, who is acting (<see cref="LeaveActor"/>, plain values) and the
/// request's token. A desk builds one per
/// request from what it already holds, so neither desk's constructor nor the container changed when this was taken out
/// of them.
/// </summary>
public sealed class LeaveRecordOperations(
    AppDbContext db, IDailySummaryService summaries, TimeZoneInfo zone, ILogger? logger)
{
    // A year comfortably covers any real vacation/sick/permission range; beyond that it's almost certainly a typo, and
    // recomputing DailySummary for every employee on every date in the range is O(days), so an unbounded range is a
    // real cost, not just a data-quality issue.
    public const int MaxRangeDays = 366;

    /// <summary>
    /// Files one leave per person named, over the same days and of the same type. The order of the checks is part of
    /// the API (a request wrong in two ways is refused for the first): the dates, then whether anybody is named, then
    /// <see cref="ILeaveSubjects.PrecheckAsync"/>, then the note, then each person in turn. Each leave is filed as
    /// <paramref name="actor"/>'s (<see cref="LeaveRecord.CreatedByEmployeeId"/>) and audited as theirs.
    /// </summary>
    public async Task<LeaveCreateResult> CreateAsync(
        LeaveRecordRequest request, ILeaveSubjects desk, LeaveActor actor, CancellationToken ct)
    {
        if (request.ToDate < request.FromDate)
            return LeaveCreateResult.Refused(LeaveCreateError.DateRangeInvalid);
        if (request.ToDate.DayNumber - request.FromDate.DayNumber + 1 > MaxRangeDays)
            return LeaveCreateResult.Refused(LeaveCreateError.DateRangeTooLong);
        var subjects = request.Subjects;
        if (subjects.Count == 0)
            return LeaveCreateResult.Refused(LeaveCreateError.EmployeeNotFound);
        if (!await desk.PrecheckAsync(subjects, ct))
            return LeaveCreateResult.Refused(LeaveCreateError.EmployeeNotFound);

        // Everything these people already have that touches the range, in one read rather than one per person — a crew
        // of forty would otherwise be forty round trips for a rest day.
        var existing = await db.LeaveRecords
            .Where(l => subjects.Contains(l.EmployeeId)
                        && l.FromDate <= request.ToDate && l.ToDate >= request.FromDate)
            .ToListAsync(ct);

        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        // The column holds 500 (LeaveRecords.Note). Checked here because the same note goes onto every row of the batch:
        // one pasted doctor's note over the limit used to fail the whole crew's save with a 500 and no reason.
        if (note is { Length: > LeaveNote.MaxLength })
            return LeaveCreateResult.Refused(LeaveCreateError.NoteTooLong);

        var created = new List<LeaveFiled>();
        var skipped = new List<LeaveSkip>();
        var batch = Guid.NewGuid();
        foreach (var employeeId in subjects)
        {
            var fullName = await desk.ResolveAsync(employeeId, ct);
            if (fullName is null)
            {
                skipped.Add(new LeaveSkip(employeeId, "", desk.NotFiled));
                continue;
            }

            // Already off over these days. Skipped rather than failing the whole batch: one person in a crew who is
            // already on holiday must not stop the other thirty-nine being marked.
            var clash = existing.FirstOrDefault(l =>
                l.EmployeeId == employeeId && LeaveOverlapRule.Overlaps(l, request.FromDate, request.ToDate));
            if (clash is not null)
            {
                skipped.Add(new LeaveSkip(employeeId, fullName, LeaveSkipReason.Overlaps, clash));
                continue;
            }

            var leave = new LeaveRecord
            {
                EmployeeId = employeeId,
                FromDate = request.FromDate,
                ToDate = request.ToDate,
                Type = request.Type,
                Note = note,
                CreatedByEmployeeId = actor.By,
            };
            db.LeaveRecords.Add(leave);
            // Beside the leave, so the one save writes both or neither (see LeaveRecordAudit).
            LeaveRecordAudit.Filed(db, actor, leave, batch);
            created.Add(new LeaveFiled(leave.Id, employeeId, fullName));
        }

        if (created.Count == 0)
            return new LeaveCreateResult(null, created, skipped);

        // One recompute for the whole batch — the range is the same for everybody in it. The past days are noted in the
        // same save as the leave, so an abandoned request cannot leave them reading Qayıb (PlanRebuilds). FinishAsync
        // runs on its own token: the change is committed by then, and closing the tab must not leave it half-rebuilt.
        await SaveAndRebuildAsync(PastDays(request.FromDate, request.ToDate), ct);
        return new LeaveCreateResult(null, created, skipped);
    }

    /// <summary>Removes a leave the desk has already found and authorised, audited as <paramref name="actor"/>'s, and
    /// rebuilds the past days it covered.</summary>
    public Task RemoveAsync(LeaveRecord leave, LeaveActor actor, CancellationToken ct)
    {
        var stale = PastDays(leave.FromDate, leave.ToDate);
        LeaveRecordAudit.Removed(db, actor, leave);
        db.LeaveRecords.Remove(leave);
        return SaveAndRebuildAsync(stale, ct);
    }

    private async Task SaveAndRebuildAsync(List<DateOnly> stale, CancellationToken ct)
    {
        await PlanRebuilds.SaveWithNotesAsync(db, stale, ct);
        await PlanRebuilds.FinishAsync(db, summaries, stale, logger);
    }

    private List<DateOnly> PastDays(DateOnly from, DateOnly to) =>
        PlanRebuilds.PastDays(from, to, ScheduleRevisions.Today(zone));
}
