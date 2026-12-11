using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api;

/// <summary>
/// The half of DAT-001 that needs the database: a stretch written by hand must not lie over another stretch of the
/// same person, and a day's stretches together must not come to more than <see cref="ManualTimeRules.MaxDayHours"/>
/// hours (<see cref="ManualTimeRules"/> holds the limits and the rest of the reasoning).
///
/// Why both, on top of «one stretch is at most <see cref="ManualTimeRules.MaxSpanHours"/> hours»: a day is not one row. A split shift is two, a flexible day any
/// number, and every one of them is added into the day's worked minutes. Three sessions of one flexible day each
/// edited to a lawful 24 hours, side by side, are 72 hours of that day; and a night whose check-out is moved into the
/// following day's own shift pays those hours twice, once on each date. Neither is one long row, so the per-row limit
/// alone never sees them.
///
/// Never stricter than the change: what is judged is whether THIS write makes the overlap or the day longer than it
/// already was. A day that is already wrong in the database (written before this rule) can always be corrected towards
/// right — shortening one of two overlapping rows is allowed even while they still overlap — and only a write that
/// adds to the problem is refused. Voided rows are not presence and are left out, as every computation leaves them out;
/// cancelled field visits likewise.
/// </summary>
public static class ManualTimeGuard
{
    /// <summary>
    /// The answer (409) to a hand-written change that waited more than eight seconds for another write of the same person
    /// — a scan or another correction — to commit (<see cref="LockPersonAsync"/>). Nothing was written; sent again a moment
    /// later it is judged on the day as it then is.
    /// </summary>
    public const string PersonBusy = "PersonBusy";

    /// <summary>
    /// One write of a person's days at a time: the transaction-scoped lock every scan of theirs already takes
    /// (<see cref="ScanUnitOfWork"/> — the same key, so a scan and a hand-written change of the same person wait for each
    /// other too), taken BEFORE the person's days are read for <see cref="CheckAsync"/> and held until the change and its
    /// audit line are committed by <see cref="ScanUnitOfWork.CommitAsync"/>.
    ///
    /// Why (DAT-001, the owner's question of 08.12.2026): the guard judges a write against the day as it reads it, and
    /// without the lock two writes judged at the same moment each read the day without the other. Two admins — or one
    /// double-click — writing the same night, a manager's new day beside an admin's edit of the one before, a correction
    /// typed while the person's own scan was being saved: each passed alone, both were saved, and the day held two
    /// stretches over one another, paid twice. Under the lock the second write waits for the first to commit (a write
    /// takes tens of milliseconds) and is judged on the day with the first in it. Different people never wait for each
    /// other. A scan waits at most for one hand-written change, never for its rebuild: the callers commit before the
    /// day's summary is rebuilt.
    ///
    /// PostgreSQL only, like the scan's: on the in-memory test store it is a no-op, and the race it closes is tested
    /// against a real PostgreSQL (Postgres/ManualTimePgTests). Throws <see cref="ScanBusyException"/> after eight seconds
    /// of waiting; <see cref="PersonBusyRefusalAttribute"/> answers that with <see cref="PersonBusy"/>.
    /// </summary>
    public static Task<ScanUnitOfWork> LockPersonAsync(AppDbContext db, Guid employeeId, CancellationToken ct) =>
        ScanUnitOfWork.BeginAsync(db, employeeId, ct);

    /// <summary>
    /// <see cref="LockPersonAsync"/>, or null where it gave up waiting — for the batch close, which has already committed
    /// the people before this one and so must leave this one alone and say so, not answer the whole batch with
    /// <see cref="PersonBusy"/> («nothing changed») as a single change does. Nothing of this person's has been read or
    /// changed when it answers null: the wait is the first thing, and its transaction is already rolled back.
    /// </summary>
    public static async Task<ScanUnitOfWork?> TryLockPersonAsync(AppDbContext db, Guid employeeId, CancellationToken ct)
    {
        try
        {
            return await LockPersonAsync(db, employeeId, ct);
        }
        catch (ScanBusyException)
        {
            return null;
        }
    }

    /// <summary>
    /// The refusal for writing <paramref name="newIn"/>–<paramref name="newOut"/> onto <paramref name="employeeId"/>'s
    /// day <paramref name="date"/>, or null. <paramref name="recordId"/> is the row being changed (null for a new one),
    /// <paramref name="oldIn"/>/<paramref name="oldOut"/> what it held before.
    ///
    /// A stretch left OPEN (no <paramref name="newOut"/>) is not let through unjudged: nobody types its end, a scan
    /// closes it later and the scan judges no length, so what it claims is judged now — from its check-in until this
    /// moment, which it says the person has been at work — against the person's other stretches. It is not added into
    /// the day: an open stretch has no minutes until it is closed, and a close typed by hand comes back here.
    /// </summary>
    /// <param name="timeZone">The company's clock: where the dates of the person's other rows begin and end.</param>
    /// <param name="openUntilUtc">The latest a stretch left open can still be closed by a scan, where the caller knows it
    /// (a reopened record, AdminAttendanceController.ReopenRefusalAsync): its claim is judged up to there when that comes
    /// before now. Null: until now.</param>
    /// <param name="nowUtc">The caller's clock, where it has one of its own (a test pins it). Null: the system's.</param>
    public static async Task<string?> CheckAsync(
        AppDbContext db, Guid employeeId, DateOnly date, Guid? recordId,
        DateTime? oldIn, DateTime? oldOut, DateTime? newIn, DateTime? newOut, TimeZoneInfo timeZone,
        CancellationToken ct = default, DateTime? openUntilUtc = null, DateTime? nowUtc = null)
    {
        if (ManualTimeRules.AsUtc(newIn) is not DateTime @in)
            return null;
        var realNow = ManualTimeRules.AsUtc(nowUtc) ?? DateTime.UtcNow;
        var now = realNow;
        // A claim no scan can carry past a moment is not judged past it.
        if (ManualTimeRules.AsUtc(openUntilUtc) is DateTime cap && cap < now)
            now = cap;
        static DateTime Until(DateTime start, DateTime now) => now > start ? now : start;
        var closedAt = ManualTimeRules.AsUtc(newOut);
        var open = closedAt is null;
        var @out = closedAt ?? Until(@in, now);
        // What the row already claimed, judged the way the new one is: an open row that stays open, until now. An open
        // row being CLOSED claimed nothing before — the close is exactly what is being judged.
        (DateTime In, DateTime Out)? before = ManualTimeRules.AsUtc(oldIn) is not DateTime bi ? null
            : ManualTimeRules.AsUtc(oldOut) is DateTime bo ? (bi, bo)
            : open ? (bi, Until(bi, now))
            : null;

        // Every row that could touch the new stretch: a check-in may sit from noon of the day before to noon of the day
        // after its date and a stretch lasts at most MaxSpanHours (28), so a stretch reaches at most 16:00 two days after
        // its date — and nothing filed more than three days away can meet it.
        var from = date.AddDays(-3);
        var to = date.AddDays(3);
        var rows = await db.AttendanceRecords.AsNoTracking()
            .Where(r => r.EmployeeId == employeeId && r.AttendanceDate >= from && r.AttendanceDate <= to
                        && r.VoidedAtUtc == null && r.CheckInAtUtc != null
                        && (recordId == null || r.Id != recordId))
            .Select(r => new { r.AttendanceDate, r.CheckInAtUtc, r.CheckOutAtUtc })
            .ToListAsync(ct);

        // Two places at once. A closed row: the time the two share. An open row: its check-in falling inside the new
        // stretch — the person scanned in somewhere while this says they were already at work — and what the next scan
        // can still make of it. The day's own scans close it at their own clock — an offline one at its phone's — at any
        // moment until its date's midnight, for everybody whatever the shift, over whatever lies between: so it claims
        // from its check-in until then, or until now if that comes first. A stretch typed there is paid twice once that
        // scan comes: the morning left open, the evening's block typed beside it, the 23:45 scan closing the morning over
        // the block (DAT-001's third review). The open row's own close is typed first instead. A date the offline reach
        // has passed is closed by no scan any more, and its open row claims only its check-in.
        var offlineFrom = realNow.AddHours(-AttendanceController.OfflineTrustWindowHours);
        DateTime? ClaimedUntil(DateOnly otherDate, DateTime otherIn)
        {
            var midnight = ManualTimeRules.DayEndUtc(otherDate, timeZone);
            if (midnight <= offlineFrom)
                return null;
            var until = midnight < realNow ? midnight : realNow;
            return until > otherIn ? until : null;
        }
        static TimeSpan Shared(DateTime s, DateTime e, DateTime otherIn, DateTime? otherOut, DateTime? claimedUntil)
        {
            if (otherOut is DateTime oo)
                return ManualTimeRules.Overlap(s, e, otherIn, oo);
            var atCheckIn = otherIn > s && otherIn < e ? TimeSpan.FromMinutes(1) : TimeSpan.Zero;
            var claimed = claimedUntil is DateTime until ? ManualTimeRules.Overlap(s, e, otherIn, until) : TimeSpan.Zero;
            return claimed > atCheckIn ? claimed : atCheckIn;
        }

        var overlapAfter = TimeSpan.Zero;
        var overlapBefore = TimeSpan.Zero;
        foreach (var r in rows)
        {
            var otherIn = ManualTimeRules.AsUtc(r.CheckInAtUtc!.Value);
            var otherOut = ManualTimeRules.AsUtc(r.CheckOutAtUtc);
            var claimedUntil = otherOut is null ? ClaimedUntil(r.AttendanceDate, otherIn) : null;
            overlapAfter += Shared(@in, @out, otherIn, otherOut, claimedUntil);
            if (before is { } b)
                overlapBefore += Shared(b.In, b.Out, otherIn, otherOut, claimedUntil);
        }
        if (overlapAfter > overlapBefore)
            return ManualTimeRules.OverlapsAnotherRecord;
        if (open)
            return null;

        // The day as a whole: its other closed rows and its field visits — the stretches the summary adds the day up
        // from — with this one, each minute counted once (no travel between them: that is the summary's to add).
        var sameDay = rows
            .Where(r => r.AttendanceDate == date && r.CheckOutAtUtc != null)
            .Select(r => new AttendanceCalculator.WorkSpan(
                ManualTimeRules.AsUtc(r.CheckInAtUtc!.Value), ManualTimeRules.AsUtc(r.CheckOutAtUtc!.Value)))
            .ToList();
        // A visit longer than any stretch can be is already impossible — closed at «now» days after it began, before
        // force-checkout refused that — and its times cannot be corrected from the attendance screens, only the visit
        // discarded. Counted, it would refuse every correction of the day's own attendance that adds a minute to the
        // day, however right; left out, the day is judged on what can be its work. The report lists such visits
        // (ops/sql/dat-001-implausible-attendance.sql, F).
        var visits = await db.FieldVisits.AsNoTracking()
            .Where(v => v.EmployeeId == employeeId && v.VisitDate == date && v.Status != FieldVisitStatus.Cancelled
                        && v.CheckInAtUtc != null && v.CheckOutAtUtc != null)
            .Select(v => new { v.CheckInAtUtc, v.CheckOutAtUtc })
            .ToListAsync(ct);
        sameDay.AddRange(visits
            .Select(v => new AttendanceCalculator.WorkSpan(
                ManualTimeRules.AsUtc(v.CheckInAtUtc!.Value), ManualTimeRules.AsUtc(v.CheckOutAtUtc!.Value)))
            .Where(v => v.EndUtc - v.StartUtc <= ManualTimeRules.MaxSpan));

        var dayAfter = AttendanceCalculator.WorkedMinutesAcross(
            sameDay.Append(new AttendanceCalculator.WorkSpan(@in, @out)), travelGapCapMinutes: 0);
        if (dayAfter <= ManualTimeRules.MaxDayHours * 60)
            return null;
        var dayBefore = AttendanceCalculator.WorkedMinutesAcross(
            before is { } was ? sameDay.Append(new AttendanceCalculator.WorkSpan(was.In, was.Out)) : sameDay,
            travelGapCapMinutes: 0);
        return dayAfter > dayBefore ? ManualTimeRules.DayTooLong : null;
    }

    /// <summary>
    /// <see cref="ManualTimeRules.Check"/> and then <see cref="CheckAsync"/>: everything a hand-written day of one
    /// person must pass, in one call, for the endpoints that write one.
    /// </summary>
    public static async Task<string?> RefusalAsync(
        AppDbContext db, Guid employeeId, DateOnly date, Guid? recordId,
        DateTime? oldIn, DateTime? oldOut, DateTime? newIn, DateTime? newOut, TimeZoneInfo timeZone,
        bool judgeCheckInDay, bool zeroLengthAllowed = true, CancellationToken ct = default, DateTime? nowUtc = null)
    {
        var now = ManualTimeRules.AsUtc(nowUtc) ?? DateTime.UtcNow;
        return ManualTimeRules.Check(date, newIn, newOut, now, timeZone, judgeCheckInDay, zeroLengthAllowed)
               ?? await CheckAsync(db, employeeId, date, recordId, oldIn, oldOut, newIn, newOut, timeZone, ct, nowUtc: now);
    }
}

/// <summary>
/// <see cref="ManualTimeGuard.PersonBusy"/> (409) for a hand-written change that gave up waiting for the person's lock
/// (<see cref="ManualTimeGuard.LockPersonAsync"/>) — or, holding it, for a row another transaction held past the same eight
/// seconds — instead of a bare 500. Nothing was committed: the change's transaction is rolled back as the exception leaves
/// the action. Only these two waits: any other failure stays what it was.
///
/// The one action that commits as it goes is the batch close (one day at a time). It does not wait its way into this
/// answer for a busy person: that day is left open and counted as «busy» (<see cref="ManualTimeGuard.TryLockPersonAsync"/>).
/// Only a row held past eight seconds in the middle of a day's close still ends it here, the days before it closed — so
/// its screen reads the list again on this answer rather than saying that nothing changed.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class PersonBusyRefusalAttribute : Microsoft.AspNetCore.Mvc.Filters.ExceptionFilterAttribute
{
    public override void OnException(Microsoft.AspNetCore.Mvc.Filters.ExceptionContext context)
    {
        if (context.Exception is not ScanBusyException && !DbWaits.IsLockTimeout(context.Exception))
            return;
        context.Result = new Microsoft.AspNetCore.Mvc.ConflictObjectResult(new { error = ManualTimeGuard.PersonBusy });
        context.ExceptionHandled = true;
    }
}
