using System.Globalization;
using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Application.Common;

/// <summary>
/// Which offline scans are in doubt, and why (audit SEC-003, «oflayn rejimdə telefonun vaxtına həddindən artıq
/// etibar»).
///
/// An offline scan is written at the time the phone gives it (AttendanceController.Scan) — inside a thirty-day window,
/// because a crew with no signal must not lose the day they worked (owner, 2026-09-18). That window is also the hole:
/// the phone's clock is the person's to change. Date set back, airplane mode, a tap at the poster, the date put right,
/// and the queue syncs an arrival onto a day the person was not at work.
///
/// Nothing here refuses a scan. Refusing on a guess would cost the people this queue exists for — the ones who really
/// had no internet — their day's pay, and every signal below has an honest explanation too. A scan these rules doubt
/// is RECORDED as before and marked (<see cref="OfflineScanFlags"/>); the record keeps the phone's time and the time the
/// server received it side by side; the admin sees it on «Problemlər», on the board, in the tabel and in the exports,
/// and either voids it or marks it checked.
///
/// The client can lie about everything it sends, so the rules that read the phone's own statements
/// (<see cref="OfflineScanFlags.ClockSkew"/>, <see cref="OfflineScanFlags.ClockBehindServer"/>) catch the ordinary
/// way of doing this — the real app on a phone whose date was changed — and the two the server measures itself
/// (<see cref="OfflineScanFlags.LateSync"/>, <see cref="OfflineScanFlags.OnlineSinceScan"/>) cannot be talked out of.
/// A pure class on purpose, so every boundary is tested without a database.
/// </summary>
public static class OfflineScanRules
{
    /// <summary>
    /// A scan that reaches the server this long after its own time fills in a day that is already over.
    ///
    /// A day, not less: a crew at a site with no signal checks out at 18:00 and the phone syncs at home that evening or at
    /// the next morning's scan — twelve to fifteen hours, honest and common. A day and more is a weekend with the phone
    /// off, or a date that was moved: both worth a look before they are paid.
    /// </summary>
    public static readonly TimeSpan LateSyncAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// How far the phone's clock may disagree with the server's before it is not believed. The same ten minutes the
    /// scan handler already allows a phone that runs fast (a scan «from the future»).
    /// </summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long before this scan's arrival another scan's arrival is not yet evidence of anything. A queue drains in
    /// one pass — the person's taps reach the server seconds apart — and a pass that stopped on a busy server is tried
    /// again within minutes. Half an hour covers both.
    /// </summary>
    public static readonly TimeSpan DrainGrace = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The window in which another scan of the same person reaching the server says the phone was online after this
    /// scan's time: from the scan's time (plus the clock tolerance) to this arrival (minus the drain's grace). Empty —
    /// <c>From &gt;= To</c> — for a scan synced within the grace of its own time.
    /// </summary>
    public static (DateTime From, DateTime To) OnlineEvidenceWindow(DateTime scanAtUtc, DateTime receivedAtUtc) =>
        (scanAtUtc + ClockTolerance, receivedAtUtc - DrainGrace);

    /// <summary>
    /// What is doubtful about one offline scan. <see cref="OfflineScanFlags.None"/> for an ordinary one.
    /// </summary>
    /// <param name="scanAtUtc">The scan's time as the phone gave it — the time the record is written at.</param>
    /// <param name="receivedAtUtc">When this server received it (its own clock).</param>
    /// <param name="phoneSentAtUtc">The phone's clock at the moment it SENT the scan. Null from an app that does not say.</param>
    /// <param name="lastServerTimeUtc">The latest server time the phone had seen BEFORE the tap (the Date of an answer it
    /// got). Null from an app that does not say, or a phone that never reached the server.</param>
    /// <param name="otherScanReceivedAtUtc">The earliest arrival inside <see cref="OnlineEvidenceWindow"/> of another scan of
    /// this person that was made ONLINE (timed when it arrived); null when there was none.</param>
    public static OfflineScanFlags Assess(
        DateTime scanAtUtc, DateTime receivedAtUtc,
        DateTime? phoneSentAtUtc, DateTime? lastServerTimeUtc, DateTime? otherScanReceivedAtUtc)
    {
        var flags = OfflineScanFlags.None;

        if (receivedAtUtc - scanAtUtc >= LateSyncAfter)
            flags |= OfflineScanFlags.LateSync;

        if (phoneSentAtUtc is DateTime sent && (sent - receivedAtUtc).Duration() > ClockTolerance)
            flags |= OfflineScanFlags.ClockSkew;

        // The tap cannot have happened before a moment the phone had already lived through. A phone that runs a few
        // minutes slow puts its tap a little before the server time it saw just before — the tolerance absorbs that.
        // A «seen» server time later than this arrival is one this server never sent: not evidence of anything, ignored.
        // Written as scan + tolerance < seen, never seen − tolerance: a crafted «0001-01-01» must not underflow into a 500.
        if (lastServerTimeUtc is DateTime seen && seen <= receivedAtUtc + ClockTolerance
            && scanAtUtc + ClockTolerance < seen)
            flags |= OfflineScanFlags.ClockBehindServer;

        var (from, to) = OnlineEvidenceWindow(scanAtUtc, receivedAtUtc);
        if (otherScanReceivedAtUtc is DateTime other && other > from && other < to)
            flags |= OfflineScanFlags.OnlineSinceScan;

        return flags;
    }

    /// <summary>Each flag set, in a fixed order — for JSON (as names) and for text.</summary>
    public static IReadOnlyList<OfflineScanFlags> Each(OfflineScanFlags flags) =>
        All.Where(f => (flags & f) != 0).ToList();

    /// <summary>The names of the flags set («LateSync», …) — what the API sends; the screens label them.</summary>
    public static IReadOnlyList<string> Names(OfflineScanFlags flags) =>
        Each(flags).Select(f => f.ToString()).ToList();

    /// <summary>One flag in the words the admin reads — on the audit line, in the Excel legend.</summary>
    public static string Label(OfflineScanFlags flag) => flag switch
    {
        OfflineScanFlags.LateSync => "skan vaxtından 24 saatdan gec serverə çatıb",
        OfflineScanFlags.ClockSkew => "göndəriləndə telefonun saatı serverin saatından fərqli idi",
        OfflineScanFlags.ClockBehindServer => "skanın vaxtı telefonun əvvəlcədən gördüyü server vaxtından geridir — telefonun saatı geri çəkilib",
        OfflineScanFlags.OnlineSinceScan => "skandan sonra işçinin başqa skanı onlayn qəbul edilib, bu isə gec gəlib",
        _ => flag.ToString(),
    };

    /// <summary>
    /// The audit line's detail for a doubtful scan, in Baku time: which side, the day, the phone's time, the server's,
    /// and why — «Giriş · gün 03.12.2026 · telefon 03.12 08:55 · server 07.12 10:02 · …». Everything the Problems row
    /// needs to be acted on without opening anything else.
    /// </summary>
    public static string Describe(
        bool checkOut, DateOnly attendanceDate, DateTime scanAtUtc, DateTime receivedAtUtc, OfflineScanFlags flags,
        TimeZoneInfo zone)
    {
        var phone = TimeZoneInfo.ConvertTimeFromUtc(scanAtUtc, zone);
        var server = TimeZoneInfo.ConvertTimeFromUtc(receivedAtUtc, zone);
        var why = string.Join("; ", Each(flags).Select(Label));
        return string.Create(CultureInfo.InvariantCulture,
            $"{(checkOut ? "Çıxış" : "Giriş")} · gün {attendanceDate:dd.MM.yyyy} · telefon {phone:dd.MM HH:mm} · server {server:dd.MM HH:mm} · {why}");
    }

    private static readonly OfflineScanFlags[] All =
    [
        OfflineScanFlags.ClockBehindServer, OfflineScanFlags.ClockSkew, OfflineScanFlags.OnlineSinceScan,
        OfflineScanFlags.LateSync,
    ];
}
