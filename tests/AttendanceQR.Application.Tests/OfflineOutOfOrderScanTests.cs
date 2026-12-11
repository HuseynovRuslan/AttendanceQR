using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// An offline scan that reaches the server after a LATER one, on a fixed shift, driven through the real scan endpoint.
///
/// Found in the audit of 03.12.2026 (P0-2). A tap at 07:55 with no signal sits in the phone's queue; at 08:10 the
/// person taps again with a signal and is recorded — late. When the queue drains, the 07:55 scan is weighed as a
/// check-out of the 08:10 arrival: «07:55 − 08:10 is less than five minutes», so «TooSoonToCheckOut», which the phone
/// files as «already recorded». The earlier arrival, and its selfie, were dropped and nobody was told.
///
/// The rule now: an offline scan earlier than the arrival on the books is refused by name, «OutOfOrder» — as a flexible
/// schedule already did — and the audit row carries both times for the admin. Online scans and real double taps are
/// answered exactly as before.
/// </summary>
public class OfflineOutOfOrderScanTests
{
    /// <summary>08:10 in Baku, 16.09.2026 — the moment the second, online tap was recorded.</summary>
    private static readonly DateTime Anchor = new(2026, 9, 16, 4, 10, 0, DateTimeKind.Utc);

    private static string? Error(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("error")?.GetValue(v) as string : null;

    private static async Task<SplitShiftScanTests.Harness> CheckedInAtAnchorAsync()
    {
        var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor);
        Assert.Null(Error(await h.Controller.Scan(h.Scan())));
        return h;
    }

    private static ScanRequest Replay(SplitShiftScanTests.Harness h, DateTime takenUtc) =>
        h.Scan() with { Offline = true, ClientScanId = Guid.NewGuid(), ClientTimestampUtc = takenUtc };

    [Fact]
    public async Task A_queued_scan_older_than_the_recorded_arrival_is_refused_by_name_and_both_times_are_kept()
    {
        using var h = await CheckedInAtAnchorAsync();

        var replay = await h.Controller.Scan(Replay(h, Anchor.AddMinutes(-15)));

        Assert.Equal("OutOfOrder", Error(replay));
        // Nothing was written over: the day still begins at the recorded 08:10, and is still open.
        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.Equal(Anchor, day.CheckInAtUtc);
        Assert.Null(day.CheckOutAtUtc);
        // Since 08.12.2026 (round 2) the scan itself is KEPT beside the day it came before — the admin makes it the arrival
        // with one decision — and the audit line carries both times, in Baku.
        var kept = await h.Db.KeptScans.SingleAsync();
        Assert.Equal((KeptScanReason.OutOfOrder, Anchor.AddMinutes(-15), day.Id, true),
            (kept.Reason, kept.ScanAtUtc, kept.RelatedRecordId, kept.Offline));
        Assert.Null(kept.ResolvedAtUtc);
        var row = await h.Db.AuditLogs.SingleAsync(a => a.Reason!.StartsWith("Kept|OutOfOrder|"));
        Assert.Equal(AuditEventType.ScanKeptForReview, row.EventType);
        Assert.Equal("Kept|OutOfOrder|skan 16.09 07:55, qeyddəki giriş 08:10", row.Reason);
        Assert.True(Kept(replay));
    }

    private static bool Kept(IActionResult r) =>
        r is ObjectResult { Value: { } v } && v.GetType().GetProperty("kept")?.GetValue(v) is true;

    [Fact]
    public async Task A_queued_double_tap_after_the_arrival_is_still_the_double_tap()
    {
        using var h = await CheckedInAtAnchorAsync();

        Assert.Equal("TooSoonToCheckOut", Error(await h.Controller.Scan(Replay(h, Anchor.AddMinutes(2)))));
    }

    [Fact]
    public async Task An_online_scan_is_never_out_of_order()
    {
        // The arrival on the books came from a phone whose clock ran three minutes fast; a live tap now is before it by
        // the server's clock. Only a replayed scan carries a time of its own, so this stays the double tap.
        using var h = await CheckedInAtAnchorAsync();
        var day = await h.Db.AttendanceRecords.SingleAsync();
        day.CheckInAtUtc = Anchor.AddMinutes(3);
        await h.Db.SaveChangesAsync();

        Assert.Equal("TooSoonToCheckOut", Error(await h.Controller.Scan(h.Scan())));
    }

    [Fact]
    public async Task A_finished_day_refuses_a_scan_from_before_it_began_by_name_and_a_later_one_as_before()
    {
        // 19:00 in Baku: the day ran 08:10–17:10, and the queue drains only now.
        using var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor.AddHours(11));
        Assert.Null(Error(await h.Controller.Scan(h.Scan())));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        (day.CheckInAtUtc, day.CheckOutAtUtc) = (Anchor, Anchor.AddHours(9));
        await h.Db.SaveChangesAsync();

        Assert.Equal("OutOfOrder", Error(await h.Controller.Scan(Replay(h, Anchor.AddMinutes(-15)))));
        // Inside the finished day it is a repeat of what is already there.
        Assert.Equal("AlreadyCompleted", Error(await h.Controller.Scan(Replay(h, Anchor.AddHours(4)))));
    }

    [Fact]
    public async Task A_night_opened_after_midnight_refuses_a_scan_from_before_it()
    {
        // A 22:00–06:00 night: the arrival was recorded at 00:30 and filed under last night. A queued scan from 00:10
        // arrives at 06:10 — earlier than the night it would close.
        var serverNow = new DateTime(2026, 9, 16, 2, 10, 0, DateTimeKind.Utc);   // 06:10 in Baku
        using var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: serverNow);
        var night = new Schedule
        {
            Id = Guid.NewGuid(), TenantId = h.Db.Employees.Single().TenantId, Name = "Gecə",
            ShiftStart = new TimeOnly(22, 0), ShiftEnd = new TimeOnly(6, 0), WorkDaysMask = 127, LateThresholdMinutes = 15,
            CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        h.Db.Schedules.Add(night);
        h.Db.Employees.Single().ScheduleId = night.Id;
        var openedAt = new DateTime(2026, 9, 15, 20, 30, 0, DateTimeKind.Utc);   // 00:30 on the 16th in Baku
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            TenantId = night.TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId,
            AttendanceDate = new DateOnly(2026, 9, 15), CheckInAtUtc = openedAt, Status = AttendanceStatus.OnTime,
        });
        await h.Db.SaveChangesAsync();

        var replay = await h.Controller.Scan(Replay(h, openedAt.AddMinutes(-20)));

        Assert.Equal("OutOfOrder", Error(replay));
        Assert.Null((await h.Db.AttendanceRecords.SingleAsync()).CheckOutAtUtc);
    }
}
