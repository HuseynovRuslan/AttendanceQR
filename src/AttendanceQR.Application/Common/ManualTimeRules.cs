namespace AttendanceQR.Application.Common;

/// <summary>
/// What a check-in and a check-out TYPED BY HAND may be — the one place it is decided (DAT-001).
///
/// A scan cannot produce an impossible day: the poster stamps «now», the night rules decide which day it belongs to,
/// and a session no scan would close any more is left open for a person to finish. A hand-written time had none of
/// that. The correction endpoints asked only «not in the future» and «out not before in», so an admin's edit form —
/// two free date-and-time boxes — could put a check-out four or five days after its check-in, and the day was paid
/// as 72 to 120 hours of work: on the board, in the tabel, in the reports and in payroll, which all read the same
/// worked minutes. The audit found such rows; nothing refused them.
///
/// The rules below are deliberately wide, because the cost of a false refusal is a real day nobody can write:
/// <list type="bullet">
/// <item>ONE STRETCH IS AT MOST <see cref="MaxSpanHours"/> HOURS. The longest stretch the product plans for is the
/// 24-hour duty («Sutka», 1 day on and 2 off — set as 08:00–07:59, see WorkCyclePicker), and a real one runs past 24
/// hours by the handover: in at 07:45, relieved at 08:10 the next morning is 24 h 25 min, lawful, and what the scan
/// writes. A relief who comes hours late makes it longer still. Four hours of margin over the 24-hour duty is the
/// limit; anything longer is not one person's one stretch of work but a mistyped date — the audit's 72 to 120 hours —
/// and is refused rather than paid. The number is the owner's to move; nothing else here depends on it.</item>
/// <item>THE CHECK-IN BELONGS TO THE RECORD'S DAY, company time: until noon of the day after
/// (<see cref="NightScanRules.MorningBefore"/>) — the night-arrival rule files an arrival after midnight under the night
/// that started the evening before — and from noon of the day before (<see cref="EarliestHoursBeforeDay"/>) for a
/// closed stretch, where an arrival before midnight for a shift of the next date may be filed under that date. A
/// stretch that STAYS OPEN is held to the dates a scan itself files a check-in under, from midnight of the record's
/// own date: it is closed later by a scan, and a scan's check-out judges no length, so the hand-written check-in is what
/// bounds that close — to 36 hours at most, not to <see cref="MaxSpanHours"/> (see <see cref="CheckInWindowUtc"/>; the
/// guard also holds an open stretch, up to now, clear of the person's other stretches, and a stretch typed beside a
/// record still open clear of what the day's scans can still close that record to). A check-in moved further than
/// that does not correct this day, it writes another day's work onto it. Judged only when the check-in is being
/// written: a stored one is never re-judged by an edit that leaves it alone.</item>
/// <item>A night that crosses midnight is ONE stretch, filed under the day it began: in at 22:00 on the 5th, out at
/// 06:00 on the 6th is eight hours of the 5th. Nothing here splits it or asks it to end on the same date.</item>
/// <item>«Elastik qrafik» has no shift to measure against, so nothing here does: the same two limits are all it is
/// held to, and a long flexible session is as writable as a long fixed one.</item>
/// </list>
/// What needs the database — that the stretch does not lie over another of the same person's, and that a day's
/// stretches together are not more than <see cref="MaxDayHours"/> hours — is decided beside the endpoints
/// (Api/ManualTimeGuard), with these limits.
/// </summary>
public static class ManualTimeRules
{
    /// <summary>
    /// The longest one stretch of work written by hand may be, inclusive: the 24-hour duty and four hours of handover
    /// and late relief — never the days a mistyped date makes.
    /// </summary>
    public const int MaxSpanHours = 28;

    public static readonly TimeSpan MaxSpan = TimeSpan.FromHours(MaxSpanHours);

    /// <summary>
    /// The most one day's stretches may add up to (each counted once where they overlap), inclusive. Never less than
    /// <see cref="MaxSpanHours"/>: a day that is one lawful 24-hour duty is one stretch of that day.
    /// </summary>
    public const int MaxDayHours = MaxSpanHours;

    public static readonly TimeSpan MaxDay = TimeSpan.FromHours(MaxDayHours);

    /// <summary>
    /// How much longer than its own shift a day the batch close writes may be: an arrival up to four hours early. The
    /// batch close writes the shift's end, a time nobody typed, so the margin <see cref="MaxSpanHours"/> keeps over the
    /// 24-hour duty for a typed handover is not its to use — a night worker's stray morning scan closed at the next
    /// morning's shift end is 25 hours of a 12-hour night, and is left for a person to close with the real time.
    /// </summary>
    public const int ShiftEndMarginHours = 4;

    public static readonly TimeSpan ShiftEndMargin = TimeSpan.FromHours(ShiftEndMarginHours);

    /// <summary>
    /// How long before the record's own date the check-in of a CLOSED stretch may be: back to noon of the day before.
    /// An open one may not be before its own date at all (see <see cref="CheckInWindowUtc"/>).
    /// </summary>
    public const int EarliestHoursBeforeDay = 12;

    // The refusals, as the screens switch on them. The first three are older than this class and keep their names.
    public const string CheckInInFuture = "CheckInInFuture";
    public const string CheckOutInFuture = "CheckOutInFuture";
    public const string CheckOutBeforeCheckIn = "CheckOutBeforeCheckIn";

    /// <summary>The check-out is more than <see cref="MaxSpanHours"/> hours after the check-in.</summary>
    public const string SpanTooLong = "SpanTooLong";

    /// <summary>The check-in is not on the record's day (see <see cref="CheckInWindowUtc"/>).</summary>
    public const string CheckInOutsideDay = "CheckInOutsideDay";

    /// <summary>The stretch lies over another stretch of the same person — two places at once.</summary>
    public const string OverlapsAnotherRecord = "OverlapsAnotherRecord";

    /// <summary>The day's stretches together would be more than <see cref="MaxDayHours"/> hours.</summary>
    public const string DayTooLong = "DayTooLong";

    /// <summary>
    /// The instant as UTC. A request body's «2026-12-05T08:00:00+04:00» arrives as a LOCAL DateTime and one without a
    /// zone as Unspecified; comparing either with a UTC instant compares wall clocks, not moments. Unspecified is read
    /// as UTC, which is what every screen sends (toISOString) and what the database column holds.
    /// </summary>
    public static DateTime AsUtc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
    };

    /// <inheritdoc cref="AsUtc(DateTime)"/>
    public static DateTime? AsUtc(DateTime? t) => t is DateTime v ? AsUtc(v) : null;

    /// <summary>
    /// The instants a check-in filed under <paramref name="date"/> may fall in, on the company's clock: until noon of the
    /// day after (exclusive); from noon of the day before (inclusive) for a stretch that is closed, from midnight of the
    /// date itself for one that <paramref name="staysOpen"/>.
    ///
    /// Why an open stretch is held tighter: nobody types its end. The scan closes it — the morning scan a night, the
    /// evening scan a day — and the scan's check-out has no length limit, so a night's check-in typed a day early (20:00
    /// of the 4th for the night of the 5th) would be paid as everything from there to the 08:00 scan on the 6th: 36
    /// hours. Midnight of the record's own date is the earliest any scan files a check-in under that date (the scan files
    /// under the date it happens on, or under the night before when it comes after midnight), so nothing a scan could
    /// have written is refused, and a check-in typed onto the day before is.
    ///
    /// What this does NOT bound to <see cref="MaxSpanHours"/>: on a shift that crosses midnight, the morning scan closes
    /// last night's open record until noon, whatever its length. A check-in typed early on the record's own date — 00:00
    /// for a 20:00 night — is inside this window, and that scan can still close it up to 36 hours later. Closing that
    /// needs a limit on the scan's own check-out (or a cut tied to each shift that would refuse a lawful open duty begun
    /// at 07:45), which changes how scans or lawful entries behave: left to the owner (see the DAT-001 pull request).
    /// </summary>
    public static (DateTime FromUtc, DateTime UntilUtc) CheckInWindowUtc(DateOnly date, TimeZoneInfo timeZone, bool staysOpen = false)
    {
        var from = staysOpen
            ? date.ToDateTime(TimeOnly.MinValue)
            : date.ToDateTime(TimeOnly.MinValue).AddHours(-EarliestHoursBeforeDay);
        var until = date.AddDays(1).ToDateTime(new TimeOnly(NightScanRules.MorningBefore, 0));
        return (
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(from, DateTimeKind.Unspecified), timeZone),
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(until, DateTimeKind.Unspecified), timeZone));
    }

    /// <summary>Does a check-in at <paramref name="checkInUtc"/> belong to the day <paramref name="date"/>?</summary>
    public static bool CheckInBelongsTo(DateOnly date, DateTime checkInUtc, TimeZoneInfo timeZone, bool staysOpen = false)
    {
        var (from, until) = CheckInWindowUtc(date, timeZone, staysOpen);
        var at = AsUtc(checkInUtc);
        return at >= from && at < until;
    }

    /// <summary>Midnight after <paramref name="date"/> on the company's clock, as UTC: where the day's own scans stop
    /// reading the records filed under that date.</summary>
    public static DateTime DayEndUtc(DateOnly date, TimeZoneInfo timeZone) => TimeZoneInfo.ConvertTimeToUtc(
        DateTime.SpecifyKind(date.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), timeZone);

    /// <summary>
    /// The latest moment anything but a person can still close an open record of <paramref name="date"/> checked in at
    /// <paramref name="checkInUtc"/>, as things stand at <paramref name="nowUtc"/>: how far a record left open — or
    /// opened again — can still be carried by something nobody types.
    /// <list type="bullet">
    /// <item>A scan files its check-out at its own clock — an offline one at its phone's, trusted a month back
    /// (AttendanceController.OfflineTrustWindowHours) — so what bounds it is the date it is filed under, not when it
    /// reaches the server. The day's scans read only their own date: until midnight. The morning scan of an overnight shift
    /// closes last night's record: until noon (<see cref="NightScanRules.MorningBefore"/>). «Elastik qrafik» closes a
    /// session of an earlier day only within <see cref="FlexibleScanRules.MaxSessionHours"/> hours of its check-in.</item>
    /// <item>A field visit's own check-out is stamped by the server's clock, not the phone's, and closes its day's record
    /// only within <see cref="MaxSpanHours"/> hours of the check-in (FieldVisitController.TryCloseOpenAttendanceAsync):
    /// until those have passed it may close it at any moment from now on, and after that never.</item>
    /// </list>
    /// So: <see cref="MaxSpanHours"/> after the check-in while that is still ahead; once it has passed, noon of the day
    /// after or <see cref="FlexibleScanRules.MaxSessionHours"/> after the check-in, whichever is later. Wider than a given
    /// day may need — the overnight morning scan runs only on a shift that crosses midnight, and only while nothing is filed
    /// under the new date — and not narrowed for it: the plan for a day can change after the question is asked, and what
    /// the width refuses has a way round, the real check-out typed instead.
    /// </summary>
    public static DateTime LastScanCloseUtc(DateOnly date, DateTime checkInUtc, DateTime nowUtc, TimeZoneInfo timeZone)
    {
        var checkIn = AsUtc(checkInUtc);
        var fieldVisitReach = checkIn + MaxSpan;
        if (fieldVisitReach >= AsUtc(nowUtc))
            return fieldVisitReach;
        var noonAfter = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(
            date.AddDays(1).ToDateTime(new TimeOnly(NightScanRules.MorningBefore, 0)), DateTimeKind.Unspecified), timeZone);
        var flexibleReach = checkIn + FlexibleScanRules.MaxSession;
        return flexibleReach > noonAfter ? flexibleReach : noonAfter;
    }

    /// <summary>
    /// Whether two instants fall in the same minute. The edit screens send both times cut to the minute, whichever of
    /// them was changed, so a sent time in the stored one's minute is the stored one — not a move.
    /// </summary>
    public static bool SameMinute(DateTime a, DateTime? b) =>
        b is DateTime other && AsUtc(a).Ticks / TimeSpan.TicksPerMinute == AsUtc(other).Ticks / TimeSpan.TicksPerMinute;

    /// <summary>
    /// The refusal for a day of <paramref name="date"/> written as <paramref name="checkInUtc"/>–<paramref name="checkOutUtc"/>,
    /// or null when it may be written. Either time may be null (an open day, or a row with no check-in).
    /// </summary>
    /// <param name="judgeCheckInDay">Whether the check-in is being written now, and so must belong to the day. False
    /// when only the check-out changes: a stored check-in is not re-judged by an edit that does not touch it. With no
    /// check-out the stretch stays open, and its check-in is held to the record's own date (<see cref="CheckInWindowUtc"/>).</param>
    /// <param name="zeroLengthAllowed">The admin edit has always taken a check-out equal to the check-in; the
    /// employee's own missed check-out has not. Kept as each was.</param>
    public static string? Check(
        DateOnly date, DateTime? checkInUtc, DateTime? checkOutUtc, DateTime nowUtc, TimeZoneInfo timeZone,
        bool judgeCheckInDay = true, bool zeroLengthAllowed = true)
    {
        var checkIn = AsUtc(checkInUtc);
        var checkOut = AsUtc(checkOutUtc);
        var now = AsUtc(nowUtc);

        if (checkIn is DateTime i && i > now) return CheckInInFuture;
        if (checkOut is DateTime o && o > now) return CheckOutInFuture;
        if (checkIn is DateTime a && checkOut is DateTime b && (zeroLengthAllowed ? b < a : b <= a)) return CheckOutBeforeCheckIn;
        if (judgeCheckInDay && checkIn is DateTime c && !CheckInBelongsTo(date, c, timeZone, staysOpen: checkOut is null))
            return CheckInOutsideDay;
        if (checkIn is DateTime s && checkOut is DateTime e && e - s > MaxSpan) return SpanTooLong;
        return null;
    }

    /// <summary>How long two stretches lie over one another; zero when they only touch or do not meet.</summary>
    public static TimeSpan Overlap(DateTime aStartUtc, DateTime aEndUtc, DateTime bStartUtc, DateTime bEndUtc)
    {
        var start = aStartUtc > bStartUtc ? aStartUtc : bStartUtc;
        var end = aEndUtc < bEndUtc ? aEndUtc : bEndUtc;
        return end > start ? end - start : TimeSpan.Zero;
    }
}
