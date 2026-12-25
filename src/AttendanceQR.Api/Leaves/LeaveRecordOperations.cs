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
/// A change to a person's leave holds that person's lock (<see cref="LeaveRecordLocks"/>) from before it reads their
/// leave until it commits, so two requests about the same person are decided one after the other — the clash rule
/// against what is really there, a removal against a leave that is really still there. The leave, its audit row and the
/// days' rebuild notes are one transaction; the rebuild itself runs after the commit. Once the locks are held the desk
/// is asked again whom it may act on (<see cref="ILeaveSubjects.StillAllowedAsync"/>): its gate answered before the
/// request waited, and a person moved out of its reach in that wait is not changed with the reach it had before.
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
    /// the API (a request wrong in two ways is refused for the first): the dates, then the type, then whether anybody
    /// is named, then <see cref="ILeaveSubjects.PrecheckAsync"/>, then the note, then each person in turn. Each leave is
    /// filed as <paramref name="actor"/>'s (<see cref="LeaveRecord.CreatedByEmployeeId"/>) and audited as theirs.
    /// </summary>
    public async Task<LeaveCreateResult> CreateAsync(
        LeaveRecordRequest request, ILeaveSubjects desk, LeaveActor actor, CancellationToken ct)
    {
        if (request.ToDate < request.FromDate)
            return LeaveCreateResult.Refused(LeaveCreateError.DateRangeInvalid);
        if (request.ToDate.DayNumber - request.FromDate.DayNumber + 1 > MaxRangeDays)
            return LeaveCreateResult.Refused(LeaveCreateError.DateRangeTooLong);
        // One of the types the enum names (G3). The API's enum converter takes any number, bare or in quotes — 6, 99, -1
        // — and such a leave was filed, stored and counted as leave, while every screen expects one of the names.
        if (!Enum.IsDefined(request.Type))
            return LeaveCreateResult.Refused(LeaveCreateError.LeaveTypeInvalid);
        var subjects = request.Subjects;
        if (subjects.Count == 0)
            return LeaveCreateResult.Refused(LeaveCreateError.EmployeeNotFound);
        if (!await desk.PrecheckAsync(subjects, ct))
            return LeaveCreateResult.Refused(LeaveCreateError.EmployeeNotFound);

        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        // The column holds 500 (LeaveRecords.Note). Checked here because the same note goes onto every row of the batch:
        // one pasted doctor's note over the limit used to fail the whole crew's save with a 500 and no reason.
        if (note is { Length: > LeaveNote.MaxLength })
            return LeaveCreateResult.Refused(LeaveCreateError.NoteTooLong);

        // Whom the desk lets this request file for, each person in turn — asked before anything is locked: the desk's
        // gate reads, and with the permission model in shadow writes, on its own, and none of that belongs in the short
        // transaction below (nor may a failure in it abort that transaction).
        var people = new List<(Guid Id, string? FullName)>(subjects.Count);
        foreach (var employeeId in subjects)
            people.Add((employeeId, await desk.ResolveAsync(employeeId, ct)));
        var filable = people.Where(p => p.FullName is not null).Select(p => p.Id).ToList();

        var created = new List<LeaveFiled>();
        var skipped = new List<LeaveSkip>();
        if (filable.Count == 0)
        {
            skipped.AddRange(people.Select(p => new LeaveSkip(p.Id, "", desk.NotFiled)));
            return new LeaveCreateResult(null, created, skipped);
        }

        // From here to the commit nobody else changes these people's leave: what the read below finds is what is there,
        // and stays so until this request's leave is written beside it (G1).
        await using var held = await LeaveRecordLocks.HoldAsync(db, filable, ct);

        // And whom the desk may still file for, now that the wait is over: somebody moved out of its reach while this
        // request waited is skipped as the gate would skip them now.
        var allowed = await desk.StillAllowedAsync(filable, ct);

        // Everything these people already have that touches the range, in one read rather than one per person — a crew
        // of forty would otherwise be forty round trips for a rest day.
        var existing = await db.LeaveRecords
            .Where(l => filable.Contains(l.EmployeeId)
                        && l.FromDate <= request.ToDate && l.ToDate >= request.FromDate)
            .ToListAsync(ct);

        var batch = Guid.NewGuid();
        foreach (var (employeeId, fullName) in people)
        {
            if (fullName is null || !allowed.Contains(employeeId))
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

        // Nobody filed: the transaction ends with nothing written when `held` is disposed.
        if (created.Count == 0)
            return new LeaveCreateResult(null, created, skipped);

        // One recompute for the whole batch — the range is the same for everybody in it. The past days are noted in the
        // same save as the leave, so an abandoned request cannot leave them reading Qayıb (PlanRebuilds). FinishAsync
        // runs on its own token: the change is committed by then, and closing the tab must not leave it half-rebuilt.
        await SaveCommitAndRebuildAsync(held, PastDays(request.FromDate, request.ToDate), ct);
        return new LeaveCreateResult(null, created, skipped);
    }

    /// <summary>
    /// Removes a leave <paramref name="desk"/> has already found and authorised, audited as <paramref name="actor"/>'s,
    /// and rebuilds the past days it covered. Nothing is written when, once its person's lock is held, the leave is no
    /// longer there (<see cref="LeaveRemoval.Gone"/>: another removal of it committed first, G2) or the desk may no
    /// longer act on its person (<see cref="LeaveRemoval.NotAllowed"/>).
    /// </summary>
    public async Task<LeaveRemoval> RemoveAsync(LeaveRecord leave, ILeaveSubjects desk, LeaveActor actor, CancellationToken ct)
    {
        await using var held = await LeaveRecordLocks.HoldAsync(db, [leave.EmployeeId], ct);
        // Read again under the lock. Every removal through here takes this lock, so one that found the leave while
        // another removal of it was under way now finds it gone, and is answered as any leave that is not there. A leave
        // that goes some other way between this read and the save — a person deleted for good takes theirs with them
        // (G7) — still fails the save with a concurrency error: that is not this race, and it is not passed off as a 404.
        if (!await db.LeaveRecords.AnyAsync(l => l.Id == leave.Id, ct))
            return LeaveRemoval.Gone;
        // And whether the desk may still remove it, as CreateAsync asks: its gate answered before this request waited.
        if (!(await desk.StillAllowedAsync([leave.EmployeeId], ct)).Contains(leave.EmployeeId))
            return LeaveRemoval.NotAllowed;

        var stale = PastDays(leave.FromDate, leave.ToDate);
        LeaveRecordAudit.Removed(db, actor, leave);
        db.LeaveRecords.Remove(leave);
        await SaveCommitAndRebuildAsync(held, stale, ct);
        return LeaveRemoval.Removed;
    }

    /// <summary>The change with its notes in one save (the 23505 retry included), the commit, then the rebuild —
    /// outside the transaction, so no other request for these people waits on it.</summary>
    private async Task SaveCommitAndRebuildAsync(LeaveRecordLocks held, List<DateOnly> stale, CancellationToken ct)
    {
        await PlanRebuilds.SaveWithNotesAsync(db, stale, ct);
        await held.CommitAsync();
        await PlanRebuilds.FinishAsync(db, summaries, stale, logger);
    }

    private List<DateOnly> PastDays(DateOnly from, DateOnly to) =>
        PlanRebuilds.PastDays(from, to, ScheduleRevisions.Today(zone));
}
