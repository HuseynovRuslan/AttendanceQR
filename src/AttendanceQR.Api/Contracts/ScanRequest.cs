using System.ComponentModel.DataAnnotations;

namespace AttendanceQR.Api.Contracts;

/// <summary>
/// Check-in/out scan payload. The employee identity now comes from the authenticated JWT
/// (the "sub" claim), not from the body.
/// </summary>
/// <param name="Latitude">
/// Where the phone says it is. Range-checked because the geofence compares <c>distance > radius</c>,
/// and a non-finite coordinate makes that comparison FALSE rather than true: JSON "1e400" parses to
/// double.PositiveInfinity, Haversine turns that into NaN, and every comparison against NaN is false
/// — so an unchecked coordinate is accepted from anywhere on earth. The bounds reject NaN too (it
/// compares false against both ends).
///
/// Two things about how these are written, both learned the hard way:
///   • NO [property:] prefix. On a positional record MVC validates the CONSTRUCTOR PARAMETER, and it
///     throws outright ("validation metadata must be associated with the constructor parameter")
///     if it finds the metadata on the property instead — every scan 500s. Note this is the opposite
///     of Validator.TryValidateObject, which reads properties; a test using that passes either way,
///     so it cannot tell you which one MVC wants.
///   • Bounds are doubles (-90d, not -90). Integer literals select RangeAttribute's int overload,
///     which validates via Convert.ToInt32 and throws OverflowException on infinity — a 500 again.
/// </param>
/// <param name="PhotoBase64">
/// Optional check-in selfie for photo audit — a JPEG data URL (or bare base64) captured by the client. Optional by
/// design: if the camera is unavailable it is omitted and the scan proceeds without a photo. Sent with a check-out too
/// where the company has the exit face check on (TenantFeatures.ExitFaceCheck); anywhere else a check-out's photo is
/// dropped unread, as it always was.
/// </param>
/// <param name="PhotoMissingReason">
/// The exit face check only: why the phone sent no selfie with this check-out — what became of its camera
/// (ExitPhotoMissing: "denied", "timeout", …). Recorded with the check-out and shown to management; it never refuses
/// anything. A word the server does not know is not trusted as a reason (ExitPhotoMissing.FromClient). No validation
/// attribute, for the reason given above.
/// </param>
/// <param name="ClientScanId">
/// Client-generated id for this scan action (one per tap, reused across retries). Present on every
/// scan so a lost response or a re-sent offline queue item is de-duplicated by the server instead of
/// creating a second record. Null on older clients — then there is simply no idempotency.
/// </param>
/// <param name="ClientTimestampUtc">
/// The phone's own clock at the moment of the scan. Only used when <paramref name="Offline"/> is true
/// (an online scan is always stamped with server time). Trusted only within a sane window; outside it
/// the server falls back to its own time (see the Scan handler).
/// </param>
/// <param name="Offline">
/// True when this scan was captured with no connection and is now being synced. Switches the record's
/// time to the phone's clock and marks it WasOffline for the admin to audit.
/// </param>
/// <param name="QrToken">
/// The poster's signed token — or NOTHING, at a branch that has no poster. Nullable so that an empty
/// or missing value binds instead of tripping the implicit [Required] MVC adds to a non-nullable
/// string, which would 400 the QR-less check-in before the handler ever saw it. Whether an empty
/// token is acceptable is the SERVER's call (Location.QrlessCheckIn), never the phone's: at a branch
/// with a poster it is still refused as malformed.
/// </param>
/// <param name="ConfirmEarlyCheckOut">
/// The employee answered «bəli, çıxıram» to the phone's question — needed for a check-out within two
/// hours of arriving, which is otherwise read as a «did it work?» retry. See EarlyCheckOutRules.
/// </param>
/// <param name="LongSession">
/// «Elastik qrafik» only — the employee's answer to «finishing the session you started at …?», asked when it has run
/// longer than FlexibleScanRules.ConfirmAfterHours: "close" (yes, I am leaving now) or "new" (no — I forgot to sign out,
/// I am arriving). Null until asked. No validation attribute on purpose: see the record-validation note above.
/// </param>
/// <param name="Accuracy">
/// The phone's own ± metres for that position. Recorded with the record and shown to the admin past 100 m («kobud GPS»);
/// it never decides the scan (audit 03.12.2026, P1-3). Null from older phones. Range-checked for the same reason as the
/// coordinates — and a value outside it is dropped (see Scan), never a 400: a scan is not refused over a measurement.
/// </param>
/// <param name="MockLocation">
/// The Android app found that a mock-location app supplied the position (audit P1-6). Null when nothing could say: a
/// browser, an app built before 04.12.2026, a phone without the location permission. Advisory, like the face check.
/// </param>
/// <param name="ClientSentAtUtc">
/// SEC-003. The phone's clock at the moment it SENT this (queued) scan. A phone whose clock still disagrees with the
/// server's when it syncs gave the scan a time that cannot be believed either (OfflineScanFlags.ClockSkew). Only read
/// for an offline scan; null from an app built before it existed. Advisory: it marks, it never refuses.
/// </param>
/// <param name="LastServerTimeUtc">
/// SEC-003. The latest server time the phone had seen (the Date of an answer from this server) BEFORE the tap. A scan
/// timed earlier than that was taken on a clock that had been moved back (OfflineScanFlags.ClockBehindServer). Only
/// read for an offline scan; null from an older app or a phone that had never reached the server. Advisory.
/// </param>
public record ScanRequest(
    string? QrToken,
    string DeviceFingerprint,
    [Range(-90d, 90d)] double Latitude,
    [Range(-180d, 180d)] double Longitude,
    string? PhotoBase64 = null,
    Guid? ClientScanId = null,
    DateTime? ClientTimestampUtc = null,
    bool Offline = false,
    bool ConfirmEarlyCheckOut = false,
    string? LongSession = null,
    double? Accuracy = null,
    bool? MockLocation = null,
    DateTime? ClientSentAtUtc = null,
    DateTime? LastServerTimeUtc = null,
    string? PhotoMissingReason = null);
