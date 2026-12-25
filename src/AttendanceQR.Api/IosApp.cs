namespace AttendanceQR.Api;

/// <summary>
/// Did the iPhone app (App Store) send this? Two rules on the server ask. A photo from it goes to the face service only
/// when its owner has agreed to that (<see cref="FaceConsent"/>; owner's decision, 25.12.2026). And a forgotten PIN is
/// never given back there by a face, whatever they agreed to: that goes to the manager (owner's decision, 23.12.2026).
///
/// Told by the page's origin. The app carries its pages with it and opens them from capacitor://localhost, and the
/// browser engine — not our code — puts that on every request the page makes. So nothing has to be remembered at each
/// place the app sends a photo from (a scan, its offline replay, a visit), and an app already installed is covered too.
/// It cannot be quietly missing either: the API answers the app only because CORS allows that very origin
/// (Cors:AllowedOrigins). The Android app opens https://app.qrlog.az and is not this.
///
/// It is a rule about privacy, not a lock: somebody who writes their own client can claim the origin and skip the
/// comparison, as they can already send no photo at all. That is why what it skips has a verdict of its own
/// (<see cref="Domain.Enums.FaceMatchStatus.Skipped"/>), which the manager sees beside the photo.
/// </summary>
public static class IosApp
{
    /// <summary>The scheme only: no web page and no Android app is ever served from it.</summary>
    private const string Scheme = "capacitor://";

    public static bool Sent(HttpRequest request) =>
        request.Headers.Origin.ToString().StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);
}
