namespace AttendanceQR.Domain.Enums;

/// <summary>
/// Why an OFFLINE scan's time is in doubt (audit SEC-003). Stored per side of the record
/// (<c>CheckInOfflineFlags</c> / <c>CheckOutOfflineFlags</c>), as a bit set: one scan can carry several.
///
/// An offline scan is recorded at the time the PHONE gives, because the person had no line and their pay depends on
/// that record. The phone's clock is the person's to change: set the date back, switch on airplane mode, scan, put
/// the date right, and the queue syncs a «check-in» onto a day they were not at work. Nothing here refuses such a
/// scan — somebody who genuinely had no internet must never lose a day to a guess — it marks the record so an admin
/// looks at it before it is paid. See OfflineScanRules for how each one is decided.
///
/// Numbers are stored: never renumber, only add.
/// </summary>
[Flags]
public enum OfflineScanFlags
{
    None = 0,

    /// <summary>The scan reached the server a day or more after the time the phone gave it — it fills in a past day.</summary>
    LateSync = 1,

    /// <summary>When the phone SENT the scan, its clock disagreed with the server's by more than the tolerance — so the
    /// time it gave the scan cannot be taken at its word either.</summary>
    ClockSkew = 2,

    /// <summary>The scan's time is earlier than a server time the phone had ALREADY seen before the tap: the phone's clock
    /// was moved back between talking to the server and taking the scan.</summary>
    ClockBehindServer = 4,

    /// <summary>Another scan of the same person reached the server after this scan's time, well before this one did. A
    /// phone that was online then would have sent its queue then.</summary>
    OnlineSinceScan = 8,
}
