namespace AttendanceQR.Api;

/// <summary>
/// How much one person's scans may keep on this server (independent re-audit 10.12.2026, YENİ-1).
///
/// A kept scan (KeptScan) is a real scan the path could not decide, kept as it came for a person, and every new tap is a
/// row of its own (RQ-08) — so without a bound, the rows and selfies one person's scans may store grew without limit, and
/// the database is shared by every company on the server.
///
/// The bounds are per PERSON — counted under the person's scan lock (ScanUnitOfWork), so requests sent side by side are
/// counted one after another and cannot slip past together — and they touch nothing but kept scans: an arrival or an
/// exit the path records is never counted and never refused here, and nobody else's scans wait on this person's.
/// </summary>
public static class KeptScanBudget
{
    /// <summary>
    /// A kept scan's selfie is stored only up to this size, as it came. The app takes the selfie at 420×540 and sends it
    /// as JPEG at 75 % — 30–60 KB, never near this — in the current bundle and in the one production phones run
    /// (4960d50), so a real selfie is always kept unchanged, at the quality it was taken. Only a payload the app does not
    /// send is larger; it is not stored, and the answer says so. (The server does not re-encode images: the managed
    /// library for it is either a version with known vulnerabilities or one that needs a licence key to build, and a
    /// native decoder would open every uploaded file in native code.)
    /// </summary>
    public const int MaxPhotoBytes = 150 * 1024;

    /// <summary>
    /// Kept scans of one person still waiting for a decision that may hold a selfie — at most this many × <see
    /// cref="MaxPhotoBytes"/> of photos per person. Past it the scan is still kept with everything else it carried (its
    /// time, branch, position, accuracy, mock and offline marks); only its photo is not stored, and the answer and the
    /// audit line say so. A decision frees a place (the selfie leaves the row when it is decided).
    /// </summary>
    public const int MaxWaitingPhotos = 20;

    /// <summary>
    /// New kept scans of one person within <see cref="Window"/>. Past it nothing of the scan is written and the phone is
    /// told to send it again later (KeptScanLimitException) — the scan stays on the phone with its own time and selfie,
    /// and gets in once the oldest of these has left the window. Nobody taps thirty undecidable scans in fifty minutes.
    /// </summary>
    public const int MaxPerWindow = 30;

    /// <summary>
    /// The window <see cref="MaxPerWindow"/> counts in, by the time the server received each kept scan. Shorter than the
    /// hour after which a phone sets aside a queued scan the server keeps failing (offlineQueue SERVER_ERROR_PATIENCE_MS,
    /// with SERVER_ERROR_TRIES): the place a refused scan waits for is free at least ten minutes before the phone would
    /// give up on it — unless the person keeps making new kept scans all that time.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(50);

    /// <summary>Why a kept scan's photo was not stored — in the answer («photoNotKept») and the audit line.</summary>
    public const string PhotoLimit = "Limit";

    /// <inheritdoc cref="PhotoLimit"/>
    public const string PhotoTooLarge = "TooLarge";

    /// <inheritdoc cref="PhotoLimit"/>
    public const string PhotoUnreadable = "Unreadable";
}

/// <summary>
/// The person already has <see cref="KeptScanBudget.MaxPerWindow"/> kept scans within <see cref="KeptScanBudget.Window"/>:
/// nothing of this scan is written (the scan's transaction is rolled back), and the phone is answered so it keeps the scan
/// and sends it again — see AttendanceController.Scan. <see cref="RetryAfter"/>: until the oldest of them leaves the window.
/// </summary>
public sealed class KeptScanLimitException(TimeSpan retryAfter)
    : Exception("This person already has the most kept scans the window may hold.")
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}
