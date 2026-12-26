namespace AttendanceQR.Application.Common;

/// <summary>
/// What a scan can possibly MEAN when the person works nights.
///
/// Every other shift fits inside one calendar day, so the scan path can decide check-in from
/// check-out with one question: is there an open record for today? A night shift breaks that. One
/// working day spans two dates, and the consequence is not theoretical — it is the single most
/// expensive failure this product has had.
///
/// The shape of it: their night is closed by a morning scan. Any FURTHER morning scan has nothing
/// left to close, so it is read as an arrival and opens tomorrow. That stray sits there all day, and
/// when the person comes to work that evening their arrival is read as the stray's check-out —
/// «09:35 → 21:30», twelve hours they spent asleep at home — while the night they actually work is
/// never opened at all. The next morning's exit then finds nothing to close and opens another stray,
/// and it repeats. Measured across forty days: eleven night workers, roughly one such day every day
/// and a half.
///
/// Both rules below refuse to guess. Neither blocks a check-in: the first fires only once the
/// person's own check-out for that same morning is already recorded, and the second only rewrites a
/// check-in that could not have belonged to the shift now starting.
/// </summary>
public static class NightScanRules
{
    /// <summary>
    /// Before this hour a scan belongs to the night that is ending, not to a day that is starting.
    /// The scan path already pivots on noon for the same reason.
    /// </summary>
    public const int MorningBefore = 12;

    /// <summary>
    /// Is this morning scan a repeat of a check-out that already happened?
    ///
    /// True only when all three hold: the scan is in the morning, the shift they are on today crosses
    /// midnight, and their night was already closed EARLIER THE SAME MORNING. That last condition is
    /// what makes refusing it safe — somebody whose night was never recorded is not silenced by this,
    /// because there is no check-out of theirs to point at.
    /// </summary>
    /// <param name="nightClosedOnLocalDate">The local date their previous night's check-out was
    /// recorded on, or null when that night is still open or does not exist.</param>
    public static bool IsRepeatOfThisMorningsExit(
        TimeOnly nowLocal, DateOnly today, bool todayShiftIsOvernight, DateOnly? nightClosedOnLocalDate)
        => nowLocal.Hour < MorningBefore
           && todayShiftIsOvernight
           && nightClosedOnLocalDate == today;

    /// <summary>
    /// Is this scan the evening ARRIVAL of a night worker who has a stray day open from this morning?
    ///
    /// If so the scan must start the night, not close the stray. Narrow on purpose:
    ///   • the shift crosses midnight and starts in the afternoon or later — a night, not a long day;
    ///   • it has already started, so this is an arrival rather than someone hanging about;
    ///   • and the open record's check-in is from the MORNING, which no shift starting at 18:00 or
    ///     21:00 could have produced. An early arrival at 20:30 for a 21:00 start is not a morning
    ///     scan and never reaches here — it is an ordinary check-in, and its later scan an ordinary
    ///     check-out.
    /// </summary>
    public static bool IsEveningArrivalOverStrayDay(
        TimeOnly nowLocal, TimeOnly shiftStart, bool isOvernight, TimeOnly? openCheckInLocal)
        => isOvernight
           && shiftStart.Hour >= MorningBefore
           && nowLocal >= shiftStart
           && openCheckInLocal is TimeOnly opened
           && opened.Hour < MorningBefore;

    /// <summary>
    /// A scan between midnight and noon, with no record yet today, from somebody whose shift LAST NIGHT
    /// is still running — could it be that shift's arrival? The TIMETABLE half of the answer; the caller
    /// adds the half that needs the database (see AttendanceController, «last night is free»).
    ///
    /// The scan files by the company date, so an arrival at 00:03 for a 23:50 shift opened a record on
    /// the NEW day. Last night's shift stayed empty, turned Qayıb when its grace ran out at 00:05 and
    /// cost a day's pay, while the person was at work. The owner's rule (2026-11-14): an arrival belongs
    /// to the working day of the shift it is for. The timestamp itself never moves — only the day the
    /// record is filed under.
    ///
    /// WHICH shift is a question of the timetable, never of the late threshold. The threshold only says
    /// whether the arrival was late (00:03 on time, 00:06 late, for 23:50 + 15). The window in which a
    /// scan can still be last night's arrival is the FIRST HALF of that shift (owner's revision,
    /// 2026-11-16): 18:00–08:00 until 01:00, 22:00–06:00 until 02:00, 23:50–08:00 until 03:55.
    ///
    /// Why not the whole shift, as it first shipped: a guard on 18:00–08:00 who had not worked the night
    /// scanned at 07:46 and was filed as having ARRIVED for it — a night he was not there for became a
    /// worked day, and the day he did work (in at 07:46, out at 17:51) read as zero hours. A scan in the
    /// last hours of a night is not that night's arrival; in the sixty days before, fifteen such scans
    /// after an unrecorded night were mostly the start of a DAY's work — in around seven, out shortly
    /// before the evening shift. So the second half keeps the ordinary filing (today), exactly as before
    /// this rule existed, and the evening arrival that follows is protected by
    /// <see cref="IsEveningArrivalOverStrayDay"/> and <see cref="MayOpenNightAfterMorningBlocks"/>.
    ///
    /// All of these, or nothing changes:
    ///   • before noon — the pivot every night rule here already uses;
    ///   • last night was a scheduled working day for this person, of a shift that crosses midnight by
    ///     that day's own hours (the plan's, a rotation's, a named shift's — whatever resolved for it);
    ///   • the scan is in the first half of that shift (<see cref="FirstHalfEndsAfterMidnight"/>);
    ///   • today has NO morning shift. If today's own shift starts before noon, every morning scan is
    ///     today's, exactly as before: somebody who skipped a night and comes early for a 08:00 start
    ///     must never be filed under the night — that would leave the morning they work empty, and a
    ///     day they worked would be docked. Ambiguity resolves to the old behaviour, not to a guess.
    /// And then, from the database: last night has no record at all (one arrival opens one day; an
    /// existing record is the business of the overnight-close and repeat-exit rules), no leave, no
    /// holiday and no field visit — the same «was it a working day» the nightly summary decides by.
    /// </summary>
    public static bool MayBeArrivalForLastNightsShift(
        TimeOnly nowLocal,
        bool lastNightIsScheduled, TimeOnly lastNightStart, TimeOnly lastNightEnd,
        bool todayIsScheduled, TimeOnly todayStart)
        => nowLocal.Hour < MorningBefore
           && lastNightIsScheduled
           && lastNightEnd < lastNightStart
           && FirstHalfEndsAfterMidnight(lastNightStart, lastNightEnd) is TimeOnly firstHalfEnds
           && nowLocal < firstHalfEnds
           && !(todayIsScheduled && todayStart.Hour < MorningBefore);

    /// <summary>
    /// The time of day, on the morning after, at which a night shift's first half ends — the shift's
    /// midpoint. 18:00–08:00 → 01:00, 22:00–06:00 → 02:00, 23:50–08:00 → 03:55. Strictly before it a
    /// scan may still be that night's arrival; from it on, never.
    ///
    /// Null when there is no first half left after midnight — a shift that does not cross midnight, or
    /// one whose midpoint is at or before midnight (22:00–01:00): every after-midnight scan of it is in
    /// its second half.
    /// </summary>
    public static TimeOnly? FirstHalfEndsAfterMidnight(TimeOnly start, TimeOnly end)
    {
        if (end >= start) return null;
        var day = TimeSpan.FromDays(1);
        var length = end.ToTimeSpan() - start.ToTimeSpan() + day;
        var midpoint = start.ToTimeSpan() + length / 2;
        return midpoint > day ? TimeOnly.FromTimeSpan(midpoint - day) : null;
    }

    /// <summary>
    /// The evening ARRIVAL of a night worker whose day so far holds stretches OPENED in the morning
    /// and closed — may it open the night as one more stretch instead of being refused as
    /// «artıq tamamlamısınız»?
    ///
    /// A morning stretch on a night worker's own day comes from a scan in the second half of the night
    /// before, which now files under today (see <see cref="MayBeArrivalForLastNightsShift"/>): somebody
    /// genuinely arriving at 02:30 for an 18:00–08:00 shift is filed today, leaves at 08:00, and comes
    /// back at 17:55 for tonight. Refusing that arrival leaves tonight unrecorded, and the next morning's
    /// exit then finds nothing to close and opens a stray — the cascade the rules above exist to stop.
    /// The same holds for a «did it work?» tap confirmed as a check-out minutes after a morning scan.
    ///
    /// The morning stretch may have CLOSED at any hour (08.12.2026, the owner's item, round 2). Until then
    /// both of its ends had to be in the morning, and a stretch closed after noon — an exit scanned late,
    /// a day's cover worked 07:46 → 17:51 before the night — had tonight's arrival refused online and, from
    /// the phone's queue, dropped in silence as «already recorded». The stretch's start is what tells the
    /// two apart: a shift starting in the evening could not have opened it.
    ///
    /// Narrow on purpose, all of these or nothing changes:
    ///   • today's shift crosses midnight and starts at noon or later — a night, not a long day;
    ///   • it declares no second window — a split day has its own rule (<see cref="SplitShiftRules"/>);
    ///   • every stretch the day holds is closed and BEGAN in the morning (see the remarks);
    ///   • the clock is in the afternoon and no more than <see cref="SplitShiftRules.EarlyToleranceHours"/>
    ///     before the shift starts — an afternoon mis-tap must not open a night that the next morning's
    ///     exit then closes as a phantom twenty-hour shift.
    /// The caller adds the two conditions that need the instants rather than the clock: the scan comes
    /// AFTER the day's last exit — never a stretch laid over one already on the books — and outside its
    /// cool-off, so a «did it work?» tap after the exit is not an arrival.
    /// </summary>
    /// <remarks>
    /// A day may hold MORE than one such stretch — the second half of last night filed today (02:30–08:00) and a morning's
    /// work a person wrote in after it (09:00–12:00), say. Every stretch of the day began in the morning and is closed:
    /// none of them can be tonight's, so the evening arrival opens the night beside them, as beside one (independent
    /// review, 08.12.2026 round 2 — it used to need exactly one). A stretch that began in the afternoon may be tonight's own
    /// early arrival closed by a mis-tap — then nothing here opens, and the scan is kept for a person. The scan path and the
    /// screen's «may this day take another scan?» (AttendanceController.MayScanAgainAsync) both ask this one rule.
    /// </remarks>
    public static bool MayOpenNightAfterMorningBlocks(
        TimeOnly nowLocal, TimeOnly shiftStart, bool isOvernight, bool hasSecondWindow,
        IReadOnlyCollection<(TimeOnly? In, TimeOnly? Out)> blocksToday)
        => isOvernight
           && !hasSecondWindow
           && shiftStart.Hour >= MorningBefore
           && blocksToday.Count >= 1
           && blocksToday.All(b => b.In is TimeOnly began && began.Hour < MorningBefore && b.Out is not null)
           && nowLocal.Hour >= MorningBefore
           && nowLocal >= shiftStart.AddHours(-SplitShiftRules.EarlyToleranceHours);

    /// <summary>
    /// A morning scan after this morning's exit of last night's stretch (<see cref="IsRepeatOfThisMorningsExit"/>), from
    /// somebody whose OWN shift today starts in the morning — is it today's arrival rather than a repeat of the exit?
    ///
    /// The repeat rule was written for night workers, whose today is another night: a second morning tap can only repeat
    /// the exit. But last night may have been a cover, or the second window of a split day, and today an ordinary morning
    /// shift — and then the tap at 07:10 after a 07:00 exit is the person starting the day they are due to work. Refused
    /// as a repeat, it was answered «Bu gün tamamlanıb» at the poster and dropped from the phone's queue in silence.
    /// Today's own shift claims its scans from its early tolerance on, as it does after noon
    /// (<see cref="ReadAfterNoonOverOpenNight"/>): an arrival is never taken for an exit. (The caller still answers a tap
    /// inside the exit's cool-off as the double tap it is.)
    /// </summary>
    public static bool TodaysMorningShiftClaims(TimeOnly nowLocal, bool todayIsScheduled, TimeOnly todayStart)
        => nowLocal.Hour < MorningBefore
           && todayIsScheduled
           && todayStart.Hour < MorningBefore
           && nowLocal.ToTimeSpan() >= todayStart.ToTimeSpan() - TimeSpan.FromHours(SplitShiftRules.EarlyToleranceHours);

    /// <summary>
    /// How long after its planned end a shift that ran past midnight may still be closed by a scan as its own end: the
    /// handover margin of a 24-hour duty — the same four hours ManualTimeRules.MaxSpanHours allows over 24.
    /// </summary>
    public const int HandoverHours = 4;

    /// <summary>What a scan at or after noon is, when there is no record for today and LAST NIGHT's stretch — of a shift
    /// that runs into today — is still open. See <see cref="ReadAfterNoonOverOpenNight"/>.</summary>
    public enum AfterNoonOverOpenNight
    {
        /// <summary>Today's own shift claims it: an arrival, filed today, as it always was. Last night stays open.</summary>
        TodaysArrival,

        /// <summary>Within the handover margin after last night's planned end: that stretch's own, late, end.</summary>
        LastNightsEnd,

        /// <summary>Neither: kept beside last night's open stretch for a person to decide — no record opened, none closed.</summary>
        Review,
    }

    /// <summary>
    /// A scan at or after noon, no record yet today, and last night's stretch still open (its shift ran into today) — what
    /// is it? Before noon the overnight close owns this question; after noon the scan used to be read as an ARRIVAL,
    /// always. That broke the two cases the owner named on 08.12.2026:
    ///   • a 24-hour duty starting at noon or later (14:00–13:59): its exit at 14:05 opened a «new day» on the person's rest
    ///     day, and the duty stayed open at zero hours;
    ///   • a duty relieved late — the relief arrives after noon: the same, plus a phantom arrival the next morning's scan
    ///     could close, leaving that morning's real day without a record.
    /// And reading such a scan as last night's exit, always, would be the opposite mistake: a night worker who forgot this
    /// morning's exit and is back at 14:00 for something else would be paid the night until 14:00.
    ///
    /// So, in this order:
    ///   • today's own shift claims the scan from its early tolerance on (<see cref="SplitShiftRules.EarlyToleranceHours"/>
    ///     before its start) — an arrival is never taken for an exit; ambiguity resolves to the arrival, as everywhere here;
    ///   • within <see cref="HandoverHours"/> after last night's planned end, it is that stretch's end — closed by the
    ///     ordinary check-out, which still defers it if the stretch would run past the hand-typed limit;
    ///   • otherwise it is nobody's guess: the scan is kept beside the open night for a person to decide
    ///     (AttendanceReview.CheckOutDeferred) — recorded, never refused, nothing invented.
    /// </summary>
    public static AfterNoonOverOpenNight ReadAfterNoonOverOpenNight(
        TimeOnly nowLocal, TimeOnly lastNightEnd, bool todayIsScheduled, TimeOnly todayStart)
    {
        var now = nowLocal.ToTimeSpan();
        if (todayIsScheduled && now >= todayStart.ToTimeSpan() - TimeSpan.FromHours(SplitShiftRules.EarlyToleranceHours))
            return AfterNoonOverOpenNight.TodaysArrival;
        // Last night's end is a time on today; the margin may run past midnight, which no afternoon reaches — so no wrap.
        if (now <= lastNightEnd.ToTimeSpan() + TimeSpan.FromHours(HandoverHours))
            return AfterNoonOverOpenNight.LastNightsEnd;
        return AfterNoonOverOpenNight.Review;
    }
}
