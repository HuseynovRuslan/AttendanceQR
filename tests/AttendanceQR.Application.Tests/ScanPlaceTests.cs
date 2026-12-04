using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// How sure the phone was of where it stood, and whether the Android app caught a mock-location app — kept on the record
/// of the scan, for the admin (audit 03.12.2026, P1-3 and P1-6; the owner's answers of 04.12.2026: «qeyd et, admin
/// görsün» and «saxta GPS-i tut»).
///
/// Measurements, never reasons: the scan goes exactly as before whatever they say, and a value that is not a sane number
/// is dropped rather than refused — a check-in is never blocked by anything optional (CLAUDE.md).
/// </summary>
public class ScanPlaceTests
{
    /// <summary>09:00 in Baku, 16.09.2026.</summary>
    private static readonly DateTime Anchor = new(2026, 9, 16, 5, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task A_check_in_keeps_the_phones_margin_and_the_mock_location_mark()
    {
        using var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor);

        Assert.IsType<OkObjectResult>(await h.Controller.Scan(h.Scan() with { Accuracy = 712.4, MockLocation = true }));

        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.Equal(712, day.CheckInAccuracyMeters);
        Assert.True(day.CheckInMockLocation);
        Assert.Null(day.CheckOutAccuracyMeters);
        Assert.Null(day.CheckOutMockLocation);
    }

    [Fact]
    public async Task The_check_out_keeps_its_own_and_leaves_the_arrivals_alone()
    {
        using var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor);
        Assert.IsType<OkObjectResult>(await h.Controller.Scan(h.Scan() with { Accuracy = 12, MockLocation = false }));
        // Back-dated past the early-check-out window, so the next tap is a plain check-out.
        var arrived = await h.Db.AttendanceRecords.SingleAsync();
        arrived.CheckInAtUtc = Anchor.AddHours(-8);
        await h.Db.SaveChangesAsync();

        Assert.IsType<OkObjectResult>(await h.Controller.Scan(h.Scan() with { Accuracy = 350, MockLocation = true }));

        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Equal(12, day.CheckInAccuracyMeters);
        Assert.False(day.CheckInMockLocation);
        Assert.Equal(350, day.CheckOutAccuracyMeters);
        Assert.True(day.CheckOutMockLocation);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-5d)]
    [InlineData(1e9)]
    public async Task A_margin_that_is_not_a_measurement_is_dropped_and_the_scan_still_goes(double accuracy)
    {
        using var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor);

        Assert.IsType<OkObjectResult>(await h.Controller.Scan(h.Scan() with { Accuracy = accuracy }));

        Assert.Null((await h.Db.AttendanceRecords.SingleAsync()).CheckInAccuracyMeters);
    }

    [Fact]
    public async Task An_older_phone_says_neither_and_nothing_is_claimed_for_it()
    {
        using var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor);

        Assert.IsType<OkObjectResult>(await h.Controller.Scan(h.Scan()));

        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.Null(day.CheckInAccuracyMeters);
        Assert.Null(day.CheckInMockLocation);
    }
}
