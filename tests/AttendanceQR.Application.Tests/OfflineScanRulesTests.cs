using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Enums;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// SEC-003 — the boundaries of <see cref="OfflineScanRules"/>, without a database. Each rule marks a scan for the admin
/// and never refuses one, so the cost of a boundary in the wrong place is a false alarm on an honest crew (too tight)
/// or a backdated day that nobody is shown (too loose). Both edges of each are pinned.
/// </summary>
public class OfflineScanRulesTests
{
    private static readonly DateTime Received = new(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    private static OfflineScanFlags Assess(
        DateTime scan, DateTime? sent = null, DateTime? seen = null, DateTime? other = null) =>
        OfflineScanRules.Assess(scan, Received, sent, seen, other);

    [Fact]
    public void An_ordinary_offline_scan_synced_soon_is_not_doubted()
    {
        Assert.Equal(OfflineScanFlags.None,
            Assess(Received.AddHours(-2), sent: Received.AddSeconds(3), seen: Received.AddHours(-20)));
    }

    [Fact]
    public void An_older_app_that_sends_nothing_new_is_judged_on_what_the_server_measures_alone()
    {
        Assert.Equal(OfflineScanFlags.None, Assess(Received.AddHours(-2)));
        Assert.Equal(OfflineScanFlags.LateSync, Assess(Received.AddDays(-3)));
    }

    [Theory]
    [InlineData(23 * 60 + 59, false)]  // a night's outage and the next morning's sync — honest and common
    [InlineData(24 * 60, true)]
    [InlineData(3 * 24 * 60, true)]
    public void Late_sync_starts_at_a_full_day(int minutesLate, bool flagged)
    {
        var flags = Assess(Received.AddMinutes(-minutesLate));
        Assert.Equal(flagged, flags.HasFlag(OfflineScanFlags.LateSync));
    }

    [Theory]
    [InlineData(-10, false)]
    [InlineData(10, false)]
    [InlineData(-11, true)]   // the phone still lives in the past it was set to
    [InlineData(11, true)]
    public void Clock_skew_is_the_phone_disagreeing_with_the_server_by_more_than_ten_minutes_as_it_sends(
        int minutes, bool flagged)
    {
        var flags = Assess(Received.AddHours(-1), sent: Received.AddMinutes(minutes));
        Assert.Equal(flagged, flags.HasFlag(OfflineScanFlags.ClockSkew));
    }

    [Theory]
    [InlineData(-10, false)]  // a phone a few minutes slow taps just «before» the server time it had seen
    [InlineData(-11, true)]   // earlier than a moment the phone had already lived through: the clock went back
    [InlineData(30, false)]
    public void Clock_behind_server_is_a_scan_timed_before_a_server_time_the_phone_had_already_seen(
        int scanMinusSeen, bool flagged)
    {
        var seen = Received.AddHours(-3);
        var flags = Assess(seen.AddMinutes(scanMinusSeen), sent: Received, seen: seen);
        Assert.Equal(flagged, flags.HasFlag(OfflineScanFlags.ClockBehindServer));
    }

    [Fact]
    public void A_server_time_the_server_never_sent_is_ignored_not_held_against_the_scan()
    {
        // «Seen» after this very arrival is impossible for a real phone — a broken or crafted value. No information.
        var flags = Assess(Received.AddHours(-1), sent: Received, seen: Received.AddDays(2));
        Assert.False(flags.HasFlag(OfflineScanFlags.ClockBehindServer));
    }

    [Fact]
    public void A_crafted_ancient_server_time_does_not_throw()
    {
        // «0001-01-01T00:05Z» minus the tolerance would underflow DateTime: a 500 on the scan, from a check that only marks.
        var flags = Assess(Received.AddHours(-1), sent: DateTime.MinValue, seen: DateTime.MinValue.AddMinutes(5));
        Assert.False(flags.HasFlag(OfflineScanFlags.ClockBehindServer));
        Assert.True(flags.HasFlag(OfflineScanFlags.ClockSkew));
    }

    [Fact]
    public void Another_scan_received_between_this_scan_and_its_arrival_means_the_phone_was_online_meanwhile()
    {
        var scan = Received.AddHours(-8);
        Assert.Equal(OfflineScanFlags.OnlineSinceScan, Assess(scan, sent: Received, other: Received.AddHours(-5)));
    }

    [Theory]
    [InlineData(-29)]   // the same drain: a queue sends its taps seconds-to-minutes apart
    [InlineData(-1)]
    public void A_scan_received_within_the_drain_grace_is_not_evidence(int minutesBeforeArrival)
    {
        var flags = Assess(Received.AddHours(-8), sent: Received, other: Received.AddMinutes(minutesBeforeArrival));
        Assert.False(flags.HasFlag(OfflineScanFlags.OnlineSinceScan));
    }

    [Fact]
    public void A_scan_received_right_after_the_tap_is_not_evidence_either()
    {
        var scan = Received.AddHours(-8);
        Assert.False(Assess(scan, other: scan.AddMinutes(5)).HasFlag(OfflineScanFlags.OnlineSinceScan));
    }

    [Fact]
    public void The_evidence_window_is_empty_for_a_scan_synced_within_the_grace()
    {
        var (from, to) = OfflineScanRules.OnlineEvidenceWindow(Received.AddMinutes(-20), Received);
        Assert.True(from >= to);
    }

    [Fact]
    public void The_classic_backdate_reads_as_two_reasons_and_the_line_says_both_times_in_baku()
    {
        // Date set back two days, a tap, the date put right, the queue syncs.
        var scan = new DateTime(2026, 12, 5, 4, 55, 0, DateTimeKind.Utc);   // 08:55 Baku
        var flags = Assess(scan, sent: Received.AddSeconds(2), seen: Received.AddMinutes(-30));
        Assert.Equal(OfflineScanFlags.LateSync | OfflineScanFlags.ClockBehindServer, flags);

        var line = OfflineScanRules.Describe(false, new DateOnly(2026, 12, 5), scan, Received, flags, Baku);
        Assert.StartsWith("Giriş · gün 05.12.2026 · telefon 05.12 08:55 · server 07.12 10:00 · ", line);
        Assert.Contains(OfflineScanRules.Label(OfflineScanFlags.LateSync), line);
        Assert.Contains(OfflineScanRules.Label(OfflineScanFlags.ClockBehindServer), line);
    }

    [Fact]
    public void Names_are_the_enum_names_in_a_fixed_order()
    {
        Assert.Equal(["ClockBehindServer", "LateSync"],
            OfflineScanRules.Names(OfflineScanFlags.LateSync | OfflineScanFlags.ClockBehindServer));
        Assert.Empty(OfflineScanRules.Names(OfflineScanFlags.None));
    }

    [Fact]
    public void Every_flag_has_an_azerbaijani_label()
    {
        foreach (var flag in Enum.GetValues<OfflineScanFlags>().Where(f => f != OfflineScanFlags.None))
            Assert.NotEqual(flag.ToString(), OfflineScanRules.Label(flag));
    }

    [Fact]
    public void The_stored_values_never_move()
    {
        // Persisted as int. Renumbering would silently change what every stored record says.
        Assert.Equal(1, (int)OfflineScanFlags.LateSync);
        Assert.Equal(2, (int)OfflineScanFlags.ClockSkew);
        Assert.Equal(4, (int)OfflineScanFlags.ClockBehindServer);
        Assert.Equal(8, (int)OfflineScanFlags.OnlineSinceScan);
        Assert.Equal(46, (int)AuditEventType.OfflineScanSuspicious);
    }
}
