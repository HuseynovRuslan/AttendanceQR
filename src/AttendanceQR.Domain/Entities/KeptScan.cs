using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Domain.Entities;

/// <summary>
/// A real scan the server could not put on the person's attendance by itself — kept exactly as it came, for a person to
/// decide (the owner's rule of 08.12.2026, round 2: «real skan heç bir halda səssizcə itirilməsin; sistem avtomatik qərar
/// verə bilmirsə, orijinal skanı saxlasın və adminin yoxlamasına göndərsin»).
///
/// Before this, such a scan was answered with a refusal the phone files as «already recorded» (AlreadyCompleted,
/// ConfirmEarlyCheckOut offline) — archived on the phone with no report, its time left only in the audit log — or one it
/// reports (OutOfOrder, ConfirmLongSession offline), which put a code and a time on «Problemlər» but not the scan. Now the
/// scan itself is a row: when and where it was taken, which phone path brought it, the selfie it carried, and the stretch
/// it was judged against. Nothing on the person's attendance is opened, closed or moved by it; a person decides on
/// «Problemlər» (AdminAttendanceController — kept-scans), and that decision goes through the same guards a hand-typed
/// time does.
///
/// Every NEW tap the path cannot write is a row of its own — with its own time, position and selfie — even minutes after
/// another kept scan, and a tap inside the five-minute cool-off after an arrival too (TooSoonAfterArrival), though it is
/// never counted as the exit (independent audit 09.12.2026, RQ-01 and RQ-08). True duplicates are NOT kept: the same tap
/// sent again (its ClientScanId — the ledger answers it as recorded), a tap inside the cool-off of an event on the books
/// that is answered as its repeat (an exit's «AlreadyCompleted», «TooSoonAfterCheckOut»), and two requests racing for the
/// same arrival — the event they repeat is recorded.
/// </summary>
public class KeptScan : ITenantScoped
{
    public KeptScan()
    {
        Id = Guid.NewGuid();
    }

    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    /// <summary>The branch the scan was for — the poster's, or the person's own on a QR-less scan.</summary>
    public Guid LocationId { get; set; }

    /// <summary>The company day the scan's time falls on (Baku), as the scan path files a record.</summary>
    public DateOnly AttendanceDate { get; set; }

    /// <summary>When the scan was taken: the server's time for a live scan, the phone's for an offline one.</summary>
    public DateTime ScanAtUtc { get; set; }

    /// <summary>When the server received it.</summary>
    public DateTime ReceivedAtUtc { get; set; }

    /// <summary>Sent from the phone's queue rather than live.</summary>
    public bool Offline { get; set; }

    /// <summary>SEC-003: what is doubtful about an offline scan's phone time (OfflineScanRules) — None for a live one.</summary>
    public OfflineScanFlags OfflineFlags { get; set; }

    /// <summary>The phone's id of the tap (one per tap, reused across retries) — the ledger's key.</summary>
    public Guid? ClientScanId { get; set; }

    /// <summary>A scan at a branch with no poster (Location.QrlessCheckIn).</summary>
    public bool Qrless { get; set; }

    public double Latitude { get; set; }
    public double Longitude { get; set; }

    /// <summary>How sure the phone was of its position, in metres — null when it did not say.</summary>
    public int? AccuracyMeters { get; set; }

    /// <summary>Whether the Android app caught a mock-location app — null when it could not tell.</summary>
    public bool? MockLocation { get; set; }

    /// <summary>Why the scan path could not decide — one of <see cref="KeptScanReason"/>.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>The stretch the scan was judged against, when there was one — the day it found closed, the stretch it
    /// came before, the session it may have ended.</summary>
    public Guid? RelatedRecordId { get; set; }

    /// <summary>
    /// The selfie the scan carried, as sent (at most 2 MB, like a check-in's), until a person decides: a new stretch made
    /// from it (NewStretch) takes it to the photo queue as that stretch's check-in photo; any decision clears it here. A
    /// stretch whose arrival is moved to this scan's time keeps its own photo. Never kept longer than a check-in's selfie
    /// (90 days — DataRetentionJob clears it on a scan still waiting).
    /// </summary>
    public byte[]? Photo { get; set; }

    /// <summary>That selfie came without the person's agreement to compare it (the API's FaceConsent) — from the iPhone app,
    /// not answered yet, or refused. Goes with it to a stretch made from this scan: kept for the manager, not compared.</summary>
    public bool PhotoNotCompared { get; set; }

    /// <summary>When a person decided it. Only a person does: the scan path never settles a kept scan by itself.</summary>
    public DateTime? ResolvedAtUtc { get; set; }

    /// <summary>Who decided it.</summary>
    public Guid? ResolvedByEmployeeId { get; set; }

    /// <summary>What was decided — one of <see cref="KeptScanResolution"/>.</summary>
    public string? Resolution { get; set; }

    /// <summary>The stretch the decision wrote or changed, when it did.</summary>
    public Guid? ResultRecordId { get; set; }

    /// <summary>The person's reason for the decision (3–500 characters, as every correction).</summary>
    public string? ResolutionNote { get; set; }
}

/// <summary>Why a scan was kept (<see cref="KeptScan.Reason"/>). Stored as text; at most 32 characters.</summary>
public static class KeptScanReason
{
    /// <summary>Every stretch of the day was closed, the scan is outside the cool-off of each of them, and no rule may
    /// open another stretch for it (a night after a morning stretch, a split day's second window, a return from a field
    /// visit) — it may be a confused tap, or a person who came back to work.</summary>
    public const string AfterDayClosed = "AfterDayClosed";

    /// <summary>An offline scan whose time falls INSIDE the day already on the books — within a stretch, or between two of
    /// them — that no rule may write: opening a stretch there would lay it over one already recorded.</summary>
    public const string InsideDay = "InsideDay";

    /// <summary>A morning scan after this morning's exit of last night's stretch, outside its cool-off, with no morning
    /// shift of today's to claim it.</summary>
    public const string AfterNightClosed = "AfterNightClosed";

    /// <summary>An offline scan taken BEFORE the stretch on the books began — the earlier arrival, most often.</summary>
    public const string OutOfOrder = "OutOfOrder";

    /// <summary>An offline scan soon after an arrival, which nobody confirmed as leaving (EarlyCheckOutRules) — a «did it
    /// work?» retry, or a real early exit. It waits for a person even after a later scan closes that stretch: that scan
    /// may be the real end, or the person coming back.</summary>
    public const string EarlyExitUnconfirmed = "EarlyExitUnconfirmed";

    /// <summary>«Elastik qrafik»: an offline scan over a long session, with no «close or new?» answer to say which.</summary>
    public const string LongSessionUnanswered = "LongSessionUnanswered";

    /// <summary>«Elastik qrafik»: «new» answered over a session begun today — one day holds one open session.</summary>
    public const string ForgottenCheckOutToday = "ForgottenCheckOutToday";

    /// <summary>A further exit scan for a stretch whose deferred check-out already waits (AttendanceReview.CheckOutDeferred
    /// keeps the first time proposed) — kept so a later, real exit is not lost behind a retry.</summary>
    public const string DeferredAgain = "DeferredAgain";

    /// <summary>The FIRST exit scan of a stretch whose check-out was deferred (AttendanceReview.CheckOutDeferred): the
    /// review keeps its time, this row keeps what the scan carried — the selfie, the position, how sure the phone was of
    /// it and the mock-location mark — so the first candidate reaches the person deciding with the same evidence as a
    /// later one (independent audit 09.12.2026, AUD-22).</summary>
    public const string CheckOutDeferred = "CheckOutDeferred";

    /// <summary>A new scan (a tap of its own, not a resend of one already answered) inside the five-minute cool-off after
    /// an arrival: never counted as the exit by itself — the cool-off stands — but kept, in case it was a real one
    /// (independent audit 09.12.2026, RQ-01).</summary>
    public const string TooSoonAfterArrival = "TooSoonAfterArrival";

    /// <summary>An offline scan whose phone time is ahead of the server's by more than the clock tolerance — a time that
    /// cannot have happened yet. Never written by itself; kept for a person with the best estimate of when it was taken
    /// (independent audit 09.12.2026, AUD-13).</summary>
    public const string ClockAhead = "ClockAhead";

    public static bool IsKnown(string? reason) => reason is AfterDayClosed or InsideDay or AfterNightClosed or OutOfOrder
        or EarlyExitUnconfirmed or LongSessionUnanswered or ForgottenCheckOutToday or DeferredAgain
        or CheckOutDeferred or TooSoonAfterArrival or ClockAhead;
}

/// <summary>What a person decided about a kept scan (<see cref="KeptScan.Resolution"/>). At most 32 characters.</summary>
public static class KeptScanResolution
{
    /// <summary>It was nothing — a confused tap, a repeat. Nothing on the attendance changes.</summary>
    public const string Dismissed = "Dismissed";

    /// <summary>Its time became the related stretch's arrival (an offline arrival from before the one on the books).</summary>
    public const string CheckIn = "CheckIn";

    /// <summary>Its time became the related stretch's exit.</summary>
    public const string CheckOut = "CheckOut";

    /// <summary>A new stretch was written from it: arrival at its time, the exit typed by the person (or none yet).</summary>
    public const string NewStretch = "NewStretch";

    /// <summary>It was the arrival, and the related open stretch's recorded arrival was in fact its exit — the queued
    /// arrival the live exit overtook (independent audit 09.12.2026, AUD-14 and AUD-03).</summary>
    public const string CheckInAndOut = "CheckInAndOut";
}
