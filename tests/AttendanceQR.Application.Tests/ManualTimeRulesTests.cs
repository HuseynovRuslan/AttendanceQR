using AttendanceQR.Application.Common;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// DAT-001, the rule on its own (<see cref="ManualTimeRules"/>): what a check-in and a check-out typed by hand may be,
/// at its edges, on the company's clock. The endpoints that apply it are pinned in Dat001AdminEditUnboundedSpanReproTests.
///
/// Wide on purpose: a night across midnight, a night-arrival after midnight, a 14-hour guard night, a 16-hour flexible
/// session and a 24-hour duty with its handover must all pass — a false refusal is a real day nobody can write. What is
/// refused is the audit's shape: days of work written onto one date.
/// </summary>
public class ManualTimeRulesTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private static readonly DateOnly Day = new(2026, 11, 10);

    /// <summary>Long after every instant below, so «in the future» never decides a case that is not about it.</summary>
    private static readonly DateTime Now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Wall-clock time in Baku (UTC+4, no daylight saving) as the UTC instant the database holds.</summary>
    private static DateTime Local(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(hour, minute)), DateTimeKind.Unspecified), Baku);

    private static string? Check(DateTime? checkIn, DateTime? checkOut, bool judgeCheckInDay = true, bool zeroLengthAllowed = true) =>
        ManualTimeRules.Check(Day, checkIn, checkOut, Now, Baku, judgeCheckInDay, zeroLengthAllowed);

    [Fact]
    public void An_ordinary_day_passes() => Assert.Null(Check(Local(Day, 9), Local(Day, 18)));

    [Fact]
    public void A_night_across_midnight_is_one_stretch_of_the_day_it_began()
        => Assert.Null(Check(Local(Day, 22), Local(Day.AddDays(1), 6)));

    [Fact]
    public void A_night_arrival_after_midnight_filed_under_the_night_passes()
        => Assert.Null(Check(Local(Day.AddDays(1), 0, 40), Local(Day.AddDays(1), 8)));

    [Fact]
    public void A_guard_night_and_a_long_flexible_session_pass()
    {
        Assert.Null(Check(Local(Day, 18), Local(Day.AddDays(1), 8)));   // 14 h
        Assert.Null(Check(Local(Day, 7), Local(Day, 23, 30)));          // 16 h 30
    }

    [Fact]
    public void A_24_hour_duty_with_its_handover_passes_and_the_limit_is_28_hours_to_the_minute()
    {
        // «Sutka»: in at 07:45, relieved at 08:10 the next morning — 24 h 25 min, what the scan itself writes.
        Assert.Null(Check(Local(Day, 7, 45), Local(Day.AddDays(1), 8, 10)));
        // A relief four hours late.
        Assert.Null(Check(Local(Day, 8), Local(Day.AddDays(1), 12)));
        Assert.Equal(ManualTimeRules.SpanTooLong, Check(Local(Day, 8), Local(Day.AddDays(1), 12, 1)));
        Assert.Equal(28, ManualTimeRules.MaxSpanHours);
        Assert.True(ManualTimeRules.MaxDayHours >= ManualTimeRules.MaxSpanHours);
    }

    [Theory]
    [InlineData(72)]
    [InlineData(120)]
    public void The_audits_72_and_120_hour_days_are_refused(int hours)
        => Assert.Equal(ManualTimeRules.SpanTooLong, Check(Local(Day, 9), Local(Day, 9).AddHours(hours)));

    [Fact]
    public void A_closed_stretchs_check_in_lies_between_noon_the_day_before_and_noon_the_day_after()
    {
        Assert.Equal(ManualTimeRules.CheckInOutsideDay, Check(Local(Day.AddDays(-1), 11, 59), Local(Day.AddDays(-1), 20)));
        // An arrival before midnight for a shift of this date.
        Assert.Null(Check(Local(Day.AddDays(-1), 12), Local(Day.AddDays(-1), 20)));
        Assert.Null(Check(Local(Day.AddDays(-1), 23, 50), Local(Day, 8)));
        Assert.Null(Check(Local(Day.AddDays(1), 11, 59), Local(Day.AddDays(1), 12, 30)));
        Assert.Equal(ManualTimeRules.CheckInOutsideDay, Check(Local(Day.AddDays(1), 12), Local(Day.AddDays(1), 13)));
        // A plausible nine hours — of another date. Its pay would be counted on both.
        Assert.Equal(ManualTimeRules.CheckInOutsideDay, Check(Local(Day.AddDays(-5), 9), Local(Day.AddDays(-5), 18)));
    }

    [Fact]
    public void An_open_stretchs_check_in_is_held_to_its_own_date_where_a_scan_would_file_it()
    {
        // The review's case: a night's open check-in typed a day early. Nobody types its end — the morning scan closes
        // it, at whatever length — so it is refused here, where it is typed.
        Assert.Equal(ManualTimeRules.CheckInOutsideDay, Check(Local(Day.AddDays(-1), 20), null));
        Assert.Equal(ManualTimeRules.CheckInOutsideDay, Check(Local(Day.AddDays(-1), 23, 59), null));
        Assert.Null(Check(Local(Day, 0), null));
        Assert.Null(Check(Local(Day, 20), null));
        // The night-arrival rule: after midnight, filed under the night that began the evening before.
        Assert.Null(Check(Local(Day.AddDays(1), 0, 40), null));
        Assert.Equal(ManualTimeRules.CheckInOutsideDay, Check(Local(Day.AddDays(1), 12), null));
        // A stored open check-in is not re-judged by an edit that leaves it alone.
        Assert.Null(Check(Local(Day.AddDays(-1), 20), null, judgeCheckInDay: false));
    }

    [Fact]
    public void The_window_is_on_the_companys_clock()
    {
        var (from, until) = ManualTimeRules.CheckInWindowUtc(Day, Baku);
        Assert.Equal(new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc), from);    // 12:00 on the 9th, Baku
        Assert.Equal(new DateTime(2026, 11, 11, 8, 0, 0, DateTimeKind.Utc), until);  // 12:00 on the 11th, Baku

        var (openFrom, openUntil) = ManualTimeRules.CheckInWindowUtc(Day, Baku, staysOpen: true);
        Assert.Equal(new DateTime(2026, 11, 9, 20, 0, 0, DateTimeKind.Utc), openFrom); // 00:00 on the 10th, Baku
        Assert.Equal(until, openUntil);
    }

    [Fact]
    public void A_time_in_the_stored_ones_minute_is_the_stored_one()
    {
        var stored = Local(Day, 9, 3).AddSeconds(27);
        Assert.True(ManualTimeRules.SameMinute(Local(Day, 9, 3), stored));
        Assert.True(ManualTimeRules.SameMinute(Local(Day, 9, 3).AddSeconds(59), stored));
        Assert.False(ManualTimeRules.SameMinute(Local(Day, 9, 4), stored));
        Assert.False(ManualTimeRules.SameMinute(Local(Day, 9, 2).AddSeconds(59), stored));
        Assert.False(ManualTimeRules.SameMinute(Local(Day, 9, 3), null));
        // The same moment in another zone's clothes.
        Assert.True(ManualTimeRules.SameMinute(new DateTimeOffset(stored).ToOffset(TimeSpan.FromHours(4)).LocalDateTime, stored));
    }

    [Fact]
    public void A_stored_check_in_is_not_judged_by_an_edit_that_leaves_it_alone()
    {
        // A row from before the rule whose check-in is a day off: closing it with a sane check-out is allowed …
        Assert.Null(Check(Local(Day.AddDays(-1), 8), Local(Day.AddDays(-1), 17), judgeCheckInDay: false));
        // … but its length is judged all the same.
        Assert.Equal(ManualTimeRules.SpanTooLong, Check(Local(Day.AddDays(-3), 8), Local(Day, 17), judgeCheckInDay: false));
    }

    [Fact]
    public void The_older_refusals_keep_their_names_and_come_first()
    {
        Assert.Equal(ManualTimeRules.CheckInInFuture, Check(Now.AddMinutes(1), null));
        Assert.Equal(ManualTimeRules.CheckOutInFuture, Check(Local(Day, 9), Now.AddMinutes(1)));
        Assert.Equal(ManualTimeRules.CheckOutBeforeCheckIn, Check(Local(Day, 9), Local(Day, 8, 59)));
        // Equal times: the admin's edit has always taken them, the employee's own claim never has.
        Assert.Null(Check(Local(Day, 9), Local(Day, 9)));
        Assert.Equal(ManualTimeRules.CheckOutBeforeCheckIn, Check(Local(Day, 9), Local(Day, 9), zeroLengthAllowed: false));
    }

    [Fact]
    public void The_refusal_codes_are_the_ones_the_screens_switch_on()
    {
        // frontend/src/components/CorrectionReason.tsx (CORRECTION_ERROR) and FieldVisitsAdminPage.tsx read these strings.
        Assert.Equal("CheckInInFuture", ManualTimeRules.CheckInInFuture);
        Assert.Equal("CheckOutInFuture", ManualTimeRules.CheckOutInFuture);
        Assert.Equal("CheckOutBeforeCheckIn", ManualTimeRules.CheckOutBeforeCheckIn);
        Assert.Equal("SpanTooLong", ManualTimeRules.SpanTooLong);
        Assert.Equal("CheckInOutsideDay", ManualTimeRules.CheckInOutsideDay);
        Assert.Equal("OverlapsAnotherRecord", ManualTimeRules.OverlapsAnotherRecord);
        Assert.Equal("DayTooLong", ManualTimeRules.DayTooLong);
    }

    [Fact]
    public void A_time_sent_with_an_offset_is_read_as_the_instant_it_names()
    {
        // «2026-11-10T09:00:00+04:00» reaches a controller as a Local DateTime, one without a zone as Unspecified.
        var nineInBaku = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.FromHours(4));
        var asUtc = ManualTimeRules.AsUtc(nineInBaku.LocalDateTime);
        Assert.Equal(nineInBaku.UtcDateTime, asUtc);
        Assert.Equal(DateTimeKind.Utc, asUtc.Kind);

        var bare = new DateTime(2026, 11, 10, 5, 0, 0, DateTimeKind.Unspecified);
        Assert.Equal(DateTimeKind.Utc, ManualTimeRules.AsUtc(bare).Kind);
        Assert.Equal(bare.Ticks, ManualTimeRules.AsUtc(bare).Ticks);
        Assert.Null(ManualTimeRules.AsUtc((DateTime?)null));

        // And judged so: 09:00+04:00 to 18:00+04:00 is nine hours of the 10th, whatever zone the server is in.
        Assert.Null(ManualTimeRules.Check(Day, nineInBaku.LocalDateTime, nineInBaku.AddHours(9).LocalDateTime, Now, Baku));
    }

    [Fact]
    public void A_scan_reaches_a_record_until_midnight_noon_or_sixteen_hours_and_a_field_visit_while_28_hours_last()
    {
        var nineOnTheTenth = Local(Day, 9);
        // While 28 hours from the check-in are still ahead, a field visit's check-out — the server's clock — may close it
        // at any moment from now on: the reach is those 28 hours, never before now.
        Assert.Equal(nineOnTheTenth.AddHours(28), ManualTimeRules.LastScanCloseUtc(Day, nineOnTheTenth, nineOnTheTenth.AddHours(5), Baku));
        Assert.Equal(nineOnTheTenth.AddHours(28), ManualTimeRules.LastScanCloseUtc(Day, nineOnTheTenth, nineOnTheTenth.AddHours(28), Baku));
        // Once they have passed, only a scan, filed by its own clock: noon of the next day (a night's morning scan) —
        Assert.Equal(Local(Day.AddDays(1), 12), ManualTimeRules.LastScanCloseUtc(Day, nineOnTheTenth, Now, Baku));
        Assert.Equal(Local(Day.AddDays(1), 12),
            ManualTimeRules.LastScanCloseUtc(Day, nineOnTheTenth, nineOnTheTenth.AddHours(28).AddTicks(1), Baku));
        Assert.Equal(Local(Day.AddDays(1), 12), ManualTimeRules.LastScanCloseUtc(Day, Local(Day, 20), Now, Baku));
        // — or sixteen hours on (a flexible session of an earlier day), when that is later: an arrival after midnight,
        // filed under the night before.
        Assert.Equal(Local(Day.AddDays(1), 2, 30).AddHours(16), ManualTimeRules.LastScanCloseUtc(Day, Local(Day.AddDays(1), 2, 30), Now, Baku));
        Assert.Equal(FlexibleScanRules.MaxSession, TimeSpan.FromHours(16));
        // On the company's clock: the 11th's noon in Baku is 08:00 UTC.
        Assert.Equal(new DateTime(2026, 11, 11, 8, 0, 0, DateTimeKind.Utc), ManualTimeRules.LastScanCloseUtc(Day, nineOnTheTenth, Now, Baku));
        Assert.Equal(new DateTime(2026, 11, 10, 20, 0, 0, DateTimeKind.Utc), ManualTimeRules.DayEndUtc(Day, Baku)); // 00:00 on the 11th
    }

    [Fact]
    public void Overlap_is_the_time_two_stretches_share_and_touching_is_none()
    {
        Assert.Equal(TimeSpan.Zero, ManualTimeRules.Overlap(Local(Day, 9), Local(Day, 12), Local(Day, 12), Local(Day, 18)));
        Assert.Equal(TimeSpan.Zero, ManualTimeRules.Overlap(Local(Day, 9), Local(Day, 12), Local(Day, 13), Local(Day, 18)));
        Assert.Equal(TimeSpan.FromHours(3), ManualTimeRules.Overlap(Local(Day, 9), Local(Day, 18), Local(Day, 9), Local(Day, 12)));
        Assert.Equal(TimeSpan.FromHours(2), ManualTimeRules.Overlap(Local(Day, 9), Local(Day, 14), Local(Day, 12), Local(Day, 18)));
    }
}
