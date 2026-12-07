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
/// <item>ONE STRETCH IS AT MOST <see cref="MaxSpanHours"/> HOURS. The longest real night in the companies' history is
/// a 14-hour guard night (18:00–08:00, see <see cref="FlexibleScanRules.MaxSessionHours"/>); a 24-hour duty is
/// possible in principle and passes, to the minute. Nothing that is one person's one stretch of work is longer than a
/// day, so a longer one is a mistyped date and is refused rather than paid.</item>
/// <item>THE CHECK-IN BELONGS TO THE RECORD'S DAY: from noon of the day before
/// (<see cref="EarliestHoursBeforeDay"/>) until noon of the day after (<see cref="NightScanRules.MorningBefore"/>),
/// company time. Every scan is filed under the company day it happened on, or — the night-arrival rule — under the
/// night that started the evening before, which ends at the morning pivot; the day before is the rare arrival that
/// came in before midnight. A check-in moved further than that does not correct this day, it writes another day's
/// work onto it. Judged only when the check-in is being written: a stored one is never re-judged by an edit that
/// leaves it alone.</item>
/// <item>A night that crosses midnight is ONE stretch, filed under the day it began: in at 22:00 on the 5th, out at
/// 06:00 on the 6th is eight hours of the 5th. Nothing here splits it or asks it to end on the same date.</item>
/// <item>«Elastik qrafik» has no shift to measure against, so nothing here does: the same two limits are all it is
/// held to, and a long flexible session is as writable as a long fixed one.</item>
/// </list>
/// What needs the database — that the stretch does not lie over another of the same person's, and that a day's
/// stretches together are not more than a day — is decided beside the endpoints (Api/ManualTimeGuard), with these
/// limits.
/// </summary>
public static class ManualTimeRules
{
    /// <summary>The longest one stretch of work written by hand may be, inclusive: a whole day, never more.</summary>
    public const int MaxSpanHours = 24;

    public static readonly TimeSpan MaxSpan = TimeSpan.FromHours(MaxSpanHours);

    /// <summary>The most one day's stretches may add up to (each counted once where they overlap), inclusive.</summary>
    public const int MaxDayHours = 24;

    public static readonly TimeSpan MaxDay = TimeSpan.FromHours(MaxDayHours);

    /// <summary>How long before the record's own date a check-in may be: back to noon of the day before.</summary>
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
    /// The instants a check-in filed under <paramref name="date"/> may fall in: from noon of the day before (inclusive)
    /// until noon of the day after (exclusive), on the company's clock.
    /// </summary>
    public static (DateTime FromUtc, DateTime UntilUtc) CheckInWindowUtc(DateOnly date, TimeZoneInfo timeZone)
    {
        var from = date.ToDateTime(TimeOnly.MinValue).AddHours(-EarliestHoursBeforeDay);
        var until = date.AddDays(1).ToDateTime(new TimeOnly(NightScanRules.MorningBefore, 0));
        return (
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(from, DateTimeKind.Unspecified), timeZone),
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(until, DateTimeKind.Unspecified), timeZone));
    }

    /// <summary>Does a check-in at <paramref name="checkInUtc"/> belong to the day <paramref name="date"/>?</summary>
    public static bool CheckInBelongsTo(DateOnly date, DateTime checkInUtc, TimeZoneInfo timeZone)
    {
        var (from, until) = CheckInWindowUtc(date, timeZone);
        var at = AsUtc(checkInUtc);
        return at >= from && at < until;
    }

    /// <summary>
    /// The refusal for a day of <paramref name="date"/> written as <paramref name="checkInUtc"/>–<paramref name="checkOutUtc"/>,
    /// or null when it may be written. Either time may be null (an open day, or a row with no check-in).
    /// </summary>
    /// <param name="judgeCheckInDay">Whether the check-in is being written now, and so must belong to the day. False
    /// when only the check-out changes: a stored check-in is not re-judged by an edit that does not touch it.</param>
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
        if (judgeCheckInDay && checkIn is DateTime c && !CheckInBelongsTo(date, c, timeZone)) return CheckInOutsideDay;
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
