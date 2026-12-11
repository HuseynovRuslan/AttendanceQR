using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Application.Reporting;

/// <summary>Computed attendance figures for one employee on one day.</summary>
public readonly record struct DayComputation(
    DailySummaryStatus Status,
    int WorkedMinutes,
    int LateMinutes,
    int OvertimeMinutes,
    // Minutes the check-out fell SHORT of the shift's end, mirror of OvertimeMinutes. Added
    // 2026-09-02 at the owner's ask: staying late was being counted, leaving early was not — an
    // asymmetry that rewarded one direction of the same clock. Hours-only, like overtime: neither
    // is auto-converted to money. Zero on non-working days (no expected end to fall short of).
    int EarlyLeaveMinutes = 0,
    // Minutes the check-in came BEFORE the shift's start. Its own figure, deliberately NOT folded
    // into OvertimeMinutes: arrival time is mostly bus logistics, and calling it overtime would
    // teach 55 people who already scan ten minutes early that earlier scans are rewarded — about
    // 240 phantom hours a month at one site alone. Owner's decision 2026-09-02: visible, separate.
    int EarlyArriveMinutes = 0,
    // Approved hourly leave («saatlıq icazə») on the day — see AttendanceCalculator.ApplyHourlyLeave. All three are 0 on a
    // day without one. WorkedMinutes is never reduced by a leave: it stays the time actually present.
    int LeaveMinutes = 0,
    int PaidLeaveMinutes = 0,
    int UnpaidLeaveMinutes = 0);

/// <summary>
/// The single place that turns a raw <see cref="AttendanceRecord"/> + a location's shift + the app
/// time zone into a status and the minute figures. Shared by the nightly <c>DailySummaryService</c>
/// (persisted) and the live "today" query (on the fly), so the timezone/late logic exists once.
/// </summary>
public static class AttendanceCalculator
{
    /// <summary>
    /// True when <paramref name="dayOfWeek"/> is a working day per the location's WorkDaysMask
    /// bitmask (bit index = System.DayOfWeek, so Sunday=0 ... Saturday=6).
    /// </summary>
    public static bool IsWorkingDayOfWeek(int workDaysMask, DayOfWeek dayOfWeek)
        => (workDaysMask & (1 << (int)dayOfWeek)) != 0;

    /// <summary>
    /// Whether <paramref name="date"/> is a scheduled working day for this employee, before holidays
    /// are considered.
    ///
    /// An employee on a rotation (<see cref="Employee.WorkCycleDays"/>) ignores the location's weekly
    /// mask entirely — a cycle whose length isn't 7 cannot be expressed as one, so mixing them would
    /// silently drop half the rotation's days. Everyone else falls through to the mask, which is what
    /// every employee did before rotations existed.
    ///
    /// The cycle is anchored to <see cref="Employee.WorkCycleAnchor"/>: that date is day 0 of the
    /// cycle, and the first <see cref="Employee.WorkCycleOnDays"/> days of each repeat are worked.
    /// An incompletely configured rotation (no anchor, or nonsense values an older row could hold)
    /// falls back to the mask rather than marking someone absent on every day of their life.
    /// </summary>
    /// <remarks>
    /// Takes the three cycle values loose rather than an <see cref="Employee"/> because most callers
    /// read employees through a narrow projection, not the whole entity.
    /// </remarks>
    public static bool IsScheduledWorkingDay(
        int? cycleDays, int cycleOnDays, DateOnly? cycleAnchor, int workDaysMask, DateOnly date)
    {
        if (cycleDays is null or < 2 || cycleAnchor is null)
            return IsWorkingDayOfWeek(workDaysMask, date.DayOfWeek);

        var onDays = Math.Clamp(cycleOnDays, 1, cycleDays.Value - 1);

        // DayNumber difference, floored into [0, cycle) so dates BEFORE the anchor land on the right
        // day of the cycle too — C#'s % keeps the sign of the dividend, which would put them outside.
        var offset = date.DayNumber - cycleAnchor.Value.DayNumber;
        var dayInCycle = ((offset % cycleDays.Value) + cycleDays.Value) % cycleDays.Value;

        return dayInCycle < onDays;
    }

    /// <inheritdoc cref="IsScheduledWorkingDay(int?, int, DateOnly?, int, DateOnly)"/>
    public static bool IsScheduledWorkingDay(Employee employee, int workDaysMask, DateOnly date)
        => IsScheduledWorkingDay(
            employee.WorkCycleDays, employee.WorkCycleOnDays, employee.WorkCycleAnchor, workDaysMask, date);

    /// <summary>
    /// How long after an account is created attendance is not yet judged.
    ///
    /// Bulk import stamps <c>ActivatedAtUtc = now</c> — there is no activation link, the temporary PIN
    /// IS the credential — so from the summary job's point of view two hundred people "started" the
    /// instant the spreadsheet was pasted. They had not: the phone still had to be handed over, the
    /// browser still had to be granted GPS and camera, the shift still had to be assigned. Every
    /// working day in that gap was written as Qayıb, and payroll deducts a day's pay per Qayıb.
    ///
    /// Measured 2026-09-02 at Bakı Abadlıq Xidməti: 876 absent-days across 207 people in the first
    /// SEVEN days — half of every scheduled day in the company. That is not attendance data. It is a
    /// picture of an onboarding in progress, and it was about to be run through a payroll.
    /// </summary>
    public const int OnboardingGraceDays = 14;

    /// <summary>
    /// Is this employee still being set up on this date — so the day must not be judged at all?
    ///
    /// Someone who has NEVER recorded any attendance is never judged. Not for fourteen days — never.
    /// The rule used to close that window and start writing Qayıb, and on 2026-09-08 the register
    /// showed what that produced: two hundred and twenty-seven active people had never scanned once,
    /// and the ten of them whose window had expired were carrying twenty-eight to forty-five absent
    /// days each. Payroll deducts a day's pay per Qayıb, so those were real deductions against people
    /// who, as far as this system can tell, were never handed a working way to scan. A person who has
    /// produced no evidence at all cannot be convicted by the absence of it.
    ///
    /// What replaces the window is a human: <see cref="Domain.Entities.AbsenceMark"/> — a manager who
    /// watched somebody not turn up says so, and their name goes on the day. That is the trade, and
    /// it is the right way round: absence now needs a witness rather than a silence.
    ///
    /// Once they HAVE started, the old logic stands: the first scan ends the excuse for that day and
    /// every day after it, and the days before it are forgiven only inside the window that follows
    /// activation. Beyond that window somebody who is demonstrably up and running is simply absent.
    ///
    /// Deliberately NOT "no attendance record on this date" — that is just absence. The question is
    /// whether they had started AT ALL yet.
    /// </summary>
    /// <param name="firstAttendanceDate">The employee's earliest attendance of any kind (office scan
    /// or field visit), or null when they have never recorded one.</param>
    public static bool IsStillOnboarding(
        DateOnly date, DateTime? activatedAtUtc, DateOnly? firstAttendanceDate, TimeZoneInfo timeZone,
        int graceDays = OnboardingGraceDays)
    {
        if (activatedAtUtc is not DateTime activated) return false;

        // Never started at all — nothing here can be read as "did not come".
        if (firstAttendanceDate is not DateOnly started) return true;

        // From the first scan onward they have a working phone: a missing day is a real absence.
        if (date >= started) return false;

        // The gap between activation and that first scan is an onboarding, but only for as long as
        // setting a phone up plausibly takes.
        var activatedLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(activated, timeZone));
        return date <= activatedLocal.AddDays(graceDays);
    }

    /// <summary>
    /// One continuous stretch of presence — an office scan pair, or one field visit.
    /// </summary>
    /// <param name="RosteredReturn">
    /// True when this stretch is a LATER block of a day the roster splits in two: the person finished,
    /// went home, and came back for a second rostered stretch.
    ///
    /// It exists to answer one question — is the gap BEFORE this stretch paid? For a field visit the
    /// answer is yes up to the travel cap, because a worker sent from one of the company's sites to
    /// another is working while they drive. For a rostered return the answer is no: the crew that
    /// washes an area until eleven and comes back at ten at night spent those eleven hours at home,
    /// and the cap — being a cap rather than a cut-off — was quietly crediting an hour of them.
    ///
    /// Told apart by WHAT THEY ARE rather than by how long the gap is, deliberately. A duration
    /// threshold looked simpler and was wrong: three-hour gaps between dispatched visits are an
    /// ordinary day for a field crew and are paid on purpose, so any threshold low enough to catch
    /// the eleven-hour one also took money from them.
    /// </param>
    public readonly record struct WorkSpan(DateTime StartUtc, DateTime EndUtc, bool RosteredReturn = false);

    /// <summary>
    /// How much of a gap BETWEEN two stretches of presence counts as paid travel.
    ///
    /// A worker who checks out of a park at 09:55 and scans in at the base at 10:40 was working for
    /// those 45 minutes — they were driving between two of the company's own sites. But the same gap
    /// shape covers someone who did a 20-minute visit at 09:34 and turned up at the office at 15:00,
    /// and paying five hours for that would be inventing time nobody witnessed.
    ///
    /// So the gap is paid up to this cap and no further: real travel inside Baku is 30–60 minutes, so
    /// an honest journey is paid in full, while anything longer contributes only the cap. Capping
    /// rather than dropping keeps it monotonic — there is no cliff where 59 minutes pays 59 and 61
    /// pays nothing, which would be the one rule guaranteed to feel arbitrary to the person losing it.
    ///
    /// Company-wide for now. If a tenant ever needs its own figure (out-of-town sites would want
    /// more), this is the single place it is read from.
    /// </summary>
    public const int TravelGapCapMinutes = 60;



    /// <summary>
    /// Total worked minutes across every stretch of presence in one day: overlapping stretches are
    /// counted once, and each gap between them is paid up to <see cref="TravelGapCapMinutes"/>.
    ///
    /// This exists because a day is no longer one scan pair. Someone can spend the morning at a site
    /// with no poster, drive to the office, and scan in there — and the reporting used to answer that
    /// with whichever half it happened to prefer: an office scan hid the field hours entirely, and a
    /// field-only day was measured first-arrival-to-last-departure, which silently paid the whole
    /// middle of a day that held two twenty-minute visits.
    /// </summary>
    public static int WorkedMinutesAcross(IEnumerable<WorkSpan> spans, int travelGapCapMinutes = TravelGapCapMinutes)
    {
        // Zero-length and inverted spans are dropped, not clamped: an inverted one means the data is
        // wrong (a hand-edited check-out before its check-in), and guessing what it meant is worse
        // than ignoring it.
        var ordered = spans.Where(s => s.EndUtc > s.StartUtc).OrderBy(s => s.StartUtc).ToList();
        if (ordered.Count == 0)
            return 0;

        var total = 0d;
        var currentStart = ordered[0].StartUtc;
        var currentEnd = ordered[0].EndUtc;

        foreach (var span in ordered.Skip(1))
        {
            if (span.StartUtc <= currentEnd)
            {
                // Overlapping or touching — one stretch. A field visit nested inside office hours
                // lands here, which is exactly why nothing is double-counted.
                if (span.EndUtc > currentEnd) currentEnd = span.EndUtc;
                continue;
            }

            total += (currentEnd - currentStart).TotalMinutes;
            // The gap. Paid as travel up to the cap between stretches of one working day — but not a
            // minute of it when the next stretch is a rostered return, because the person was at home.
            if (!span.RosteredReturn)
                total += Math.Min((span.StartUtc - currentEnd).TotalMinutes, travelGapCapMinutes);
            currentStart = span.StartUtc;
            currentEnd = span.EndUtc;
        }

        total += (currentEnd - currentStart).TotalMinutes;
        return (int)Math.Round(total);
    }

    /// <summary>
    /// The worked minutes for a day that may mix an office scan with field visits — the ONE place
    /// that decides WHICH stretches make up a day.
    ///
    /// It exists as a shared function rather than as two careful call sites because the live "today"
    /// board and the nightly job must agree to the minute: a figure that changes at midnight, when
    /// the nightly job overwrites what the board showed all day, is indistinguishable from the
    /// system losing someone's hours. Reviewing two implementations for agreement is a promise;
    /// having one is a guarantee.
    ///
    /// The extra stretches are of two kinds and are deliberately treated as one: field visits, and the
    /// FURTHER BLOCKS of a day worked in two stretches (07:00–11:00, home, 22:00–07:00 — see
    /// <c>SplitShiftRules</c>). Both are "presence that is not the first office pair", both are
    /// already closed rows with real times, and both must be added to the day rather than replace it.
    /// Giving them one path is the point: a second way of adding up a day is a second answer to
    /// «neçə saat işlədi», and the first thing that happens then is that two screens disagree.
    ///
    /// Returns null when the extra data changes nothing, so the caller keeps whatever
    /// <see cref="Compute"/> already decided:
    ///   • no completed extra stretches at all;
    ///   • an extras-only day with one still open (that day is Incomplete, and Incomplete is 0);
    ///   • an office day still open (nothing to merge into — an unclosed day is 0 either way).
    /// </summary>
    public static int? MergedWorkedMinutes(
        AttendanceRecord? officeRecord, IReadOnlyList<WorkSpan> extraSpans, bool anyExtraOpen)
    {
        if (extraSpans.Count == 0)
            return null;

        // No office scan → the day IS the extra stretches.
        if (officeRecord?.CheckInAtUtc is null)
            return anyExtraOpen ? null : WorkedMinutesAcross(extraSpans);

        // A mixed day, but only once the office half is actually closed.
        if (officeRecord.CheckInAtUtc is not DateTime officeIn || officeRecord.CheckOutAtUtc is not DateTime officeOut)
            return null;

        var spans = new List<WorkSpan>(extraSpans) { new(officeIn, officeOut) };
        return WorkedMinutesAcross(spans);
    }

    /// <summary>
    /// Resolves the status to report when an employee has no check-in for the date, in priority
    /// order: an approved LeaveRecord beats everything (even a non-working day — being on
    /// vacation over a weekend still reads as leave, not "day off"), then DayOff on a non-working
    /// day, then plain Absent. Shared by DailySummaryService and ReportQueryService so the two
    /// never resolve this differently.
    /// </summary>
    public static DailySummaryStatus ResolveNoRecordStatus(bool isWorkingDay, LeaveType? leaveType)
    {
        if (leaveType is not null)
            return leaveType switch
            {
                // A rest day is a day off, not planned leave — it shows as İstirahət and, unlike
                // Absent, never costs the employee pay.
                LeaveType.Rest => DailySummaryStatus.DayOff,
                LeaveType.Permission => DailySummaryStatus.Permission,
                // Vacation / Sick / Unpaid / BusinessTrip: all "approved, not an unexcused absence" —
                // OnLeave never deducts pay. BusinessTrip (Ezamiyyət) is the driver-on-a-trip case; it
                // reads OnLeave here and is told apart only in the tabel by its own "Ez" code.
                _ => DailySummaryStatus.OnLeave,
            };
        return isWorkingDay ? DailySummaryStatus.Absent : DailySummaryStatus.DayOff;
    }

    /// <param name="isWorkingDay">
    /// Whether this date is a working day for this location — the location's weekly WorkDaysMask
    /// AND no admin-declared NonWorkingDay for this date/location. Callers compute this (it needs a
    /// NonWorkingDay lookup this method doesn't have access to).
    /// </param>
    /// <param name="noRecordStatus">
    /// Status to report when nobody checked in — Absent on a working day, DayOff otherwise (or,
    /// once leave/permission exists, OnLeave/Permission — the caller decides).
    /// </param>
    /// <param name="shift">
    /// The hours and lateness threshold that apply to this employee, already resolved by
    /// <see cref="EffectiveShift.Resolve(Employee, Schedule?, Location)"/>. Taking it pre-resolved is
    /// deliberate: this method used to fall back to the location itself, which meant the rule for
    /// "whose hours count" existed here AND at the scan endpoint, and the two could drift.
    /// </param>
    public static DayComputation Compute(
        AttendanceRecord? record, EffectiveShift shift, TimeZoneInfo timeZone,
        bool isWorkingDay, DailySummaryStatus noRecordStatus)
    {
        // No record → the employee never showed up (or it wasn't a working day / they were on
        // leave — whichever the caller determined via noRecordStatus).
        if (record is null || record.CheckInAtUtc is null)
            return new DayComputation(noRecordStatus, 0, 0, 0);

        // Checked in but never out.
        if (record.CheckOutAtUtc is null)
            return new DayComputation(DailySummaryStatus.Incomplete, 0, 0, 0);

        // «Elastik qrafik»: the day is what was worked, and nothing else. There is no hour the person was due at, so
        // there is nothing to be late for, nothing to leave early from and nothing to work over. Said outright here
        // rather than left to the whole-day window the resolver hands out (which already yields these zeros), so the
        // rule is readable where the day is computed. Minutes are out − in, across midnight if the session crossed
        // it — the whole session belongs to the day it started on, like every night shift's.
        if (shift.IsFlexible)
            return new DayComputation(DailySummaryStatus.OnTime,
                (int)Math.Round((record.CheckOutAtUtc.Value - record.CheckInAtUtc.Value).TotalMinutes), 0, 0);

        // The hours THIS DAY was worked to, not the shift's ordinary ones: a crew whose weekend
        // starts an hour later would otherwise be judged an hour late every Saturday and Sunday.
        // Resolved from the record's own date, which is why it sits below the null checks — with no
        // record there is no day to ask about, and nothing here is read.
        var (shiftStart, shiftEnd) = shift.HoursOn(record.AttendanceDate);

        // Timezone: CheckInAtUtc is a UTC instant; ShiftStart/ShiftEnd are LOCAL wall-clock times.
        // Convert to local (Asia/Baku = UTC+4) before comparing, otherwise a 05:45Z check-in would
        // look like it beat a 09:00 shift when it is really 09:45 local (45 min late).
        var localCheckIn = TimeZoneInfo.ConvertTimeFromUtc(record.CheckInAtUtc.Value, timeZone);
        var localCheckOut = TimeZoneInfo.ConvertTimeFromUtc(record.CheckOutAtUtc.Value, timeZone);

        // An overnight shift (e.g. 22:00–06:00) is one whose end is EARLIER than its start — it
        // crosses midnight. Put every time-of-day on a single continuous timeline with a NOON PIVOT:
        // for overnight shifts, anything before noon is the *next* day, so 06:00 comes after 22:00.
        // Day shifts leave every value untouched, so their late/overtime is computed exactly as before.
        var overnight = shiftEnd < shiftStart;
        int OnTimeline(TimeOnly t)
        {
            var m = (int)t.ToTimeSpan().TotalMinutes;
            return overnight && m < 12 * 60 ? m + 24 * 60 : m;
        }

        var startMin = OnTimeline(shiftStart);
        var endMin = OnTimeline(shiftEnd);
        var checkInMin = OnTimeline(TimeOnly.FromDateTime(localCheckIn));
        var checkOutMin = OnTimeline(TimeOnly.FromDateTime(localCheckOut));

        var minutesAfterStart = checkInMin - startMin;

        var workedMinutes = (int)Math.Round((record.CheckOutAtUtc.Value - record.CheckInAtUtc.Value).TotalMinutes);

        // A non-working day has no concept of "late" — showing up at all is a bonus, not tardy.
        DailySummaryStatus status;
        var lateMinutes = 0;
        if (isWorkingDay && minutesAfterStart > shift.LateThresholdMinutes)
        {
            status = DailySummaryStatus.Late;
            lateMinutes = minutesAfterStart;
        }
        else
        {
            status = DailySummaryStatus.OnTime;
        }

        var overtime = checkOutMin - endMin;
        var overtimeMinutes = overtime > 0 ? overtime : 0;
        // The same subtraction read the other way. Only on a working day: a non-working day has no
        // expected end, so leaving "early" from a day nobody scheduled means nothing.
        var earlyLeaveMinutes = isWorkingDay && overtime < 0 ? -overtime : 0;
        // And the start-side mirror: minutes in the door before the shift began. Same working-day
        // guard — a non-working day has no expected start either.
        var earlyArriveMinutes = isWorkingDay && minutesAfterStart < 0 ? -minutesAfterStart : 0;

        return new DayComputation(status, workedMinutes, lateMinutes, overtimeMinutes, earlyLeaveMinutes, earlyArriveMinutes);
    }

    /// <summary>
    /// Every CLOSED stretch of presence on a day: the first office pair when it is closed, plus the extra stretches
    /// (field visits, further blocks) the span merge already collected. What an hourly leave is measured against —
    /// shared by both day-scoring paths so they cannot disagree.
    /// </summary>
    public static List<WorkSpan> PresenceOf(AttendanceRecord? officeRecord, IEnumerable<WorkSpan> extraSpans)
    {
        var spans = new List<WorkSpan>(extraSpans);
        if (officeRecord?.CheckInAtUtc is DateTime officeIn && officeRecord.CheckOutAtUtc is DateTime officeOut)
            spans.Add(new WorkSpan(officeIn, officeOut));
        return spans;
    }

    /// <summary>An approved hourly leave on a day, as absolute instants (see <see cref="HourlyLeave"/>).</summary>
    public readonly record struct HourlyLeaveSpan(DateTime StartUtc, DateTime EndUtc, bool IsPaid);

    /// <summary>
    /// Folds a day's APPROVED hourly leave into what <see cref="Compute"/> (and the span merge) already decided. The
    /// one place this is decided, called by the nightly job and the live board alike, after everything else — so the
    /// two can never disagree about a day with leave in it.
    ///
    /// Three figures, kept apart (the owner's rule):
    /// <list type="bullet">
    /// <item><b>Worked</b> — untouched. Time actually present stays exactly what the scans say; somebody who came
    /// back early from an approved leave keeps every minute they worked.</item>
    /// <item><b>Leave</b> — the leave granted (paid and unpaid together).</item>
    /// <item><b>Paid / unpaid leave</b> — the part of the leave NOT spent at work, so a minute worked inside a granted
    /// leave is never counted twice. What the day is paid for is worked + paid leave.</item>
    /// </list>
    ///
    /// Lateness and early leave move only where the leave covers an EDGE of the shift: a leave from the shift's start
    /// moves the hour the person was due at to the leave's end, a leave up to the shift's end moves the hour they were
    /// free to go to its start (contiguous leaves chain). A leave in the middle changes neither. Judged on the same
    /// noon-pivot timeline as <see cref="Compute"/>, so a night shift's small hours sit after its evening. Nothing moves
    /// on a flexible schedule (there is no hour to be late for), on a day that is not a working day, on a day with no
    /// office check-in, or on a day already Incomplete/Absent/on leave — those are not about the clock.
    /// </summary>
    public static DayComputation ApplyHourlyLeave(
        DayComputation day, AttendanceRecord? officeRecord, IReadOnlyList<WorkSpan> presence,
        EffectiveShift shift, TimeZoneInfo timeZone, bool isWorkingDay, DateOnly date,
        IReadOnlyList<HourlyLeaveSpan> leaves)
    {
        var granted = leaves.Where(l => l.EndUtc > l.StartUtc).ToList();
        if (granted.Count == 0)
            return day with { LeaveMinutes = 0, PaidLeaveMinutes = 0, UnpaidLeaveMinutes = 0 };

        var all = Union(granted.Select(l => (l.StartUtc, l.EndUtc)));
        var paid = Union(granted.Where(l => l.IsPaid).Select(l => (l.StartUtc, l.EndUtc)));
        // Where a paid and an unpaid leave overlap (the request rules do not allow it, but an old row might), the time
        // is paid — the employee's side of a doubt.
        var unpaid = Subtract(Union(granted.Where(l => !l.IsPaid).Select(l => (l.StartUtc, l.EndUtc))), paid);
        var present = Union(presence.Where(p => p.EndUtc > p.StartUtc).Select(p => (p.StartUtc, p.EndUtc)));

        var result = day with
        {
            LeaveMinutes = MinutesOf(all),
            PaidLeaveMinutes = MinutesOf(Subtract(paid, present)),
            UnpaidLeaveMinutes = MinutesOf(Subtract(unpaid, present)),
        };

        if (shift.IsFlexible || !isWorkingDay || officeRecord?.CheckInAtUtc is not DateTime checkInUtc)
            return result;
        if (day.Status is not (DailySummaryStatus.OnTime or DailySummaryStatus.Late))
            return result;

        var (shiftStart, shiftEnd) = shift.HoursOn(date);
        var overnight = shiftEnd < shiftStart;
        int OnTimeline(TimeOnly t)
        {
            var m = (int)t.ToTimeSpan().TotalMinutes;
            return overnight && m < 12 * 60 ? m + 24 * 60 : m;
        }
        var startMin = OnTimeline(shiftStart);
        var endMin = OnTimeline(shiftEnd);

        // The leave on the same timeline: minutes since the day's local midnight (a night shift's 02:00 is 1560).
        var midnight = date.ToDateTime(TimeOnly.MinValue);
        int Offset(DateTime utc) => (int)Math.Round(
            (TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), timeZone) - midnight).TotalMinutes);
        var spans = all.Select(i => (From: Offset(i.Start), To: Offset(i.End))).ToList();

        var dueFrom = startMin;
        for (var moved = true; moved;)
        {
            moved = false;
            foreach (var (from, to) in spans)
                if (from <= dueFrom && dueFrom < to) { dueFrom = to; moved = true; }
        }
        var freeFrom = endMin;
        for (var moved = true; moved;)
        {
            moved = false;
            foreach (var (from, to) in spans)
                if (from < freeFrom && freeFrom <= to) { freeFrom = from; moved = true; }
        }

        // The whole shift under leave (the request rules refuse that — a whole day is a day's leave): nothing to be
        // late for and nothing to leave early from.
        if (dueFrom >= freeFrom)
            return result with { Status = DailySummaryStatus.OnTime, LateMinutes = 0, EarlyLeaveMinutes = 0 };

        if (dueFrom != startMin)
        {
            var checkInMin = OnTimeline(TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(checkInUtc, timeZone)));
            var after = checkInMin - dueFrom;
            result = after > shift.LateThresholdMinutes
                ? result with { Status = DailySummaryStatus.Late, LateMinutes = after }
                : result with { Status = DailySummaryStatus.OnTime, LateMinutes = 0 };
        }

        if (freeFrom != endMin && officeRecord.CheckOutAtUtc is DateTime checkOutUtc)
        {
            var checkOutMin = OnTimeline(TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(checkOutUtc, timeZone)));
            result = result with { EarlyLeaveMinutes = checkOutMin < freeFrom ? freeFrom - checkOutMin : 0 };
        }

        return result;
    }

    /// <summary>
    /// When approved hourly leave covers the START of the day's shift, the local moment the person is due instead — the
    /// end of the covering leave (contiguous ones chain); null when no leave touches the start, or on a flexible
    /// schedule. What the board's «Gözlənilir» rule waits for, so somebody on leave until 11:00 is not called absent at
    /// 09:15.
    /// </summary>
    public static DateTime? HourlyLeaveMovedStart(
        EffectiveShift shift, DateOnly date, IReadOnlyList<HourlyLeaveSpan> leaves, TimeZoneInfo timeZone)
    {
        if (shift.IsFlexible || leaves.Count == 0)
            return null;
        var start = date.ToDateTime(shift.HoursOn(date).Start);
        var spans = leaves.Where(l => l.EndUtc > l.StartUtc)
            .Select(l => (From: TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(l.StartUtc, DateTimeKind.Utc), timeZone),
                          To: TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(l.EndUtc, DateTimeKind.Utc), timeZone)))
            .ToList();
        var due = start;
        for (var moved = true; moved;)
        {
            moved = false;
            foreach (var (from, to) in spans)
                if (from <= due && due < to) { due = to; moved = true; }
        }
        return due == start ? null : due;
    }

    /// <summary>
    /// When approved hourly leave covers the END of the day's shift, the local moment the person was free to go instead —
    /// the start of the covering leave (contiguous ones chain); null when no leave touches the end, or on a flexible
    /// schedule. The scan's «Tez çıxdınız» waits for it, as the day's early-leave minutes do.
    /// </summary>
    public static DateTime? HourlyLeaveMovedEnd(
        EffectiveShift shift, DateOnly date, IReadOnlyList<HourlyLeaveSpan> leaves, TimeZoneInfo timeZone)
    {
        if (shift.IsFlexible || leaves.Count == 0)
            return null;
        var (start, endTime) = shift.HoursOn(date);
        var end = (endTime < start ? date.AddDays(1) : date).ToDateTime(endTime);
        var spans = leaves.Where(l => l.EndUtc > l.StartUtc)
            .Select(l => (From: TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(l.StartUtc, DateTimeKind.Utc), timeZone),
                          To: TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(l.EndUtc, DateTimeKind.Utc), timeZone)))
            .ToList();
        var free = end;
        for (var moved = true; moved;)
        {
            moved = false;
            foreach (var (from, to) in spans)
                if (from < free && free <= to) { free = from; moved = true; }
        }
        return free == end ? null : free;
    }

    private static List<(DateTime Start, DateTime End)> Union(IEnumerable<(DateTime Start, DateTime End)> spans)
    {
        var merged = new List<(DateTime Start, DateTime End)>();
        foreach (var (start, end) in spans.Where(x => x.End > x.Start).OrderBy(x => x.Start))
        {
            if (merged.Count > 0 && start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, end > merged[^1].End ? end : merged[^1].End);
            else
                merged.Add((start, end));
        }
        return merged;
    }

    /// <summary><paramref name="a"/> minus <paramref name="b"/> — both already unions (sorted, disjoint).</summary>
    private static List<(DateTime Start, DateTime End)> Subtract(
        List<(DateTime Start, DateTime End)> a, List<(DateTime Start, DateTime End)> b)
    {
        var result = new List<(DateTime Start, DateTime End)>();
        foreach (var (start, end) in a)
        {
            var cursor = start;
            foreach (var (bs, be) in b)
            {
                if (be <= cursor || bs >= end) continue;
                if (bs > cursor) result.Add((cursor, bs));
                cursor = be > cursor ? be : cursor;
                if (cursor >= end) break;
            }
            if (cursor < end) result.Add((cursor, end));
        }
        return result;
    }

    private static int MinutesOf(IEnumerable<(DateTime Start, DateTime End)> spans) =>
        (int)Math.Round(spans.Sum(x => (x.End - x.Start).TotalMinutes));
}
