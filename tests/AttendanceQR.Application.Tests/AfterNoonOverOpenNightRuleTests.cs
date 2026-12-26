using AttendanceQR.Application.Common;
using Xunit;
using static AttendanceQR.Application.Common.NightScanRules;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// NightScanRules.ReadAfterNoonOverOpenNight (08.12.2026, the owner's item 3): a scan at or after noon, no record yet
/// today, while last night's stretch — of a shift that ran into today — is still open. Today's own shift claims its
/// scans; within the handover margin after last night's planned end it is that stretch's (late) end; anything else is
/// kept for a person. The rule itself, as a table.
/// </summary>
public class AfterNoonOverOpenNightRuleTests
{
    private static TimeOnly T(int h, int m = 0) => new(h, m);

    [Theory]
    // A 24-hour duty from 14:00 (14:00–13:59): its exit the next day at 14:05 is its own end — on a rest day...
    [InlineData(14, 5, 13, 59, false, 0, 0, AfterNoonOverOpenNight.LastNightsEnd)]
    // ...and up to four hours past the planned end, still the duty's end (a relief who came late).
    [InlineData(17, 59, 13, 59, false, 0, 0, AfterNoonOverOpenNight.LastNightsEnd)]
    // Past the handover margin: nobody's guess — kept for a person.
    [InlineData(18, 0, 13, 59, false, 0, 0, AfterNoonOverOpenNight.Review)]
    // The 08:00 duty (08:00–07:59) relieved after noon: past its margin (11:59) — kept, never a phantom arrival.
    [InlineData(12, 30, 7, 59, false, 0, 0, AfterNoonOverOpenNight.Review)]
    // A night worker (22:00–06:00) who forgot this morning's exit, back at 13:00: kept, not opened as a «day».
    [InlineData(13, 0, 6, 0, true, 22, 0, AfterNoonOverOpenNight.Review)]
    // ...and at 20:00 (two hours before tonight's start) today's own shift claims the scan: an arrival.
    [InlineData(20, 0, 6, 0, true, 22, 0, AfterNoonOverOpenNight.TodaysArrival)]
    [InlineData(19, 59, 6, 0, true, 22, 0, AfterNoonOverOpenNight.Review)]
    // A day shift today (08:00–17:00) after last night's open night: the afternoon scan is today's (late) arrival —
    // ambiguity resolves to the arrival, as everywhere in NightScanRules.
    [InlineData(13, 0, 8, 0, true, 8, 0, AfterNoonOverOpenNight.TodaysArrival)]
    // Today's shift outranks the handover margin: a back-to-back duty's arrival is never spent as yesterday's exit.
    [InlineData(14, 5, 13, 59, true, 14, 0, AfterNoonOverOpenNight.TodaysArrival)]
    public void Reads_the_scan_by_the_timetable(
        int h, int m, int endH, int endM, bool todayScheduled, int startH, int startM, AfterNoonOverOpenNight expected)
    {
        Assert.Equal(expected, ReadAfterNoonOverOpenNight(T(h, m), T(endH, endM), todayScheduled, T(startH, startM)));
    }

    [Fact]
    public void The_handover_margin_is_the_four_hours_the_hand_typed_limit_allows_over_a_day()
    {
        Assert.Equal(ManualTimeRules.MaxSpanHours - 24, HandoverHours);
    }

    [Fact]
    public void A_margin_running_past_midnight_does_not_wrap_into_the_afternoon()
    {
        // Last night's end at 22:00 (a 24-hour duty from 22:00): the margin runs to 02:00 tomorrow, and every afternoon
        // scan today is before the planned end — its own (early) end, never «past the margin» by a wrapped clock.
        Assert.Equal(AfterNoonOverOpenNight.LastNightsEnd, ReadAfterNoonOverOpenNight(T(15), T(21, 59), false, T(0)));
    }
}
