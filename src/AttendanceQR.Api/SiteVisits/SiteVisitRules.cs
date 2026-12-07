using System.Linq.Expressions;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Api.SiteVisits;

/// <summary>
/// The rules of a site visit («sahə ziyarəti») in one place: what is refused, what is recorded and flagged, which clock
/// is believed, and how a check that could not be done is retried. The controllers and the worker read them from here.
/// </summary>
public static class SiteVisitRules
{
    /// <summary>A position the phone says is worse than this is recorded and flagged, never refused.</summary>
    public const double AccuracyLimitMeters = 100;

    /// <summary>How far back a visit recorded offline may say it happened. Further, the server's clock is used and the
    /// visit says so — the selfie and the position still prove the place and the person, only the label is in doubt.</summary>
    public static readonly TimeSpan OfflineWindowBack = TimeSpan.FromHours(72);

    /// <summary>A phone clock this far ahead of the server is still believed (clocks drift).</summary>
    public static readonly TimeSpan ClockAheadAllowance = TimeSpan.FromMinutes(10);

    public const int NoteMax = 500;
    public const int ReviewNoteMin = 3;
    public const int PhotoMaxBytes = 2 * 1024 * 1024;

    /// <summary>A real selfie from the app is tens of kilobytes; anything this small is not a photo of anybody.</summary>
    public const int PhotoMinBytes = 1024;

    /// <summary>The request: a selfie of at most <see cref="PhotoMaxBytes"/> as base64 (a third larger) and a few fields —
    /// the scan's own limit, not the server's general ten megabytes.</summary>
    public const int RequestMaxBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Visits one person may send in <see cref="AttemptWindow"/>, counted before anything is paid for — the face
    /// service, storage, a row, an audit line. A field day's offline queue sent at once fits in it several times over; a
    /// loop on one account does not. Over it the answer is 429, which the phone's queue keeps and sends again later, so a
    /// real visit is only ever late, never lost. A visit the server already has is answered before this is counted.
    /// </summary>
    public const int MaxAttemptsPerWindow = 60;

    public static readonly TimeSpan AttemptWindow = TimeSpan.FromHours(1);

    /// <summary>Past this the phone's «accuracy» is not a reading but noise: kept as unknown (and so flagged), as the
    /// scan does.</summary>
    public const double AccuracyMaxMeters = 100_000;

    /// <summary>The phone's accuracy estimate as stored: a finite reading below <see cref="AccuracyMaxMeters"/>, else
    /// unknown.</summary>
    public static double? Accuracy(double? reported) =>
        reported is double a && double.IsFinite(a) && a is >= 0 and < AccuracyMaxMeters ? a : null;

    /// <summary>How long the visit may wait for the face check while the person stands there. Past it, the visit is
    /// recorded as waiting and checked in the background — never lost to a slow service.</summary>
    public static readonly TimeSpan FaceBudget = TimeSpan.FromSeconds(6);

    /// <summary>Background tries before a pending check is handed to a person (<see cref="SiteVisitFaceStatus.Unverifiable"/>).</summary>
    public const int MaxFaceAttempts = 8;

    // Refusals the app shows.
    public const string MockLocation = "MockLocation";
    public const string LocationInvalid = "LocationInvalid";
    public const string PhotoRequired = "PhotoRequired";
    public const string PhotoTooLarge = "PhotoTooLarge";
    public const string PhotoInvalid = "PhotoInvalid";
    public const string NoteTooLong = "NoteTooLong";
    public const string FaceMismatch = "FaceMismatch";
    public const string NoFace = "NoFace";
    public const string MultiFace = "MultiFace";
    public const string PhotoExempt = "PhotoExempt";
    public const string PhotoStoreFailed = "PhotoStoreFailed";
    public const string ClientVisitIdRequired = "ClientVisitIdRequired";
    public const string TooManyVisits = "TooManyVisits";

    /// <summary>
    /// When the visit happened. Online, the server's clock — the person is standing there now. Offline, the phone's
    /// clock if it is believable (within <see cref="OfflineWindowBack"/> behind and <see cref="ClockAheadAllowance"/>
    /// ahead), else the server's, flagged. The same «trust and flag» the offline scan uses.
    /// </summary>
    public static (DateTime VisitedAtUtc, bool Adjusted) VisitTime(bool offline, DateTime? reportedUtc, DateTime nowUtc)
    {
        if (!offline || reportedUtc is not DateTime reported)
            return (nowUtc, offline);
        reported = DateTime.SpecifyKind(reported, DateTimeKind.Utc);
        var believable = reported >= nowUtc - OfflineWindowBack && reported <= nowUtc + ClockAheadAllowance;
        return believable ? (reported > nowUtc ? nowUtc : reported, false) : (nowUtc, true);
    }

    /// <summary>Unknown accuracy is flagged as well: nobody can say the position is good.</summary>
    public static bool IsLowAccuracy(double? accuracy) =>
        accuracy is not double a || !double.IsFinite(a) || a < 0 || a > AccuracyLimitMeters;

    public static bool IsValidPosition(double latitude, double longitude) =>
        double.IsFinite(latitude) && double.IsFinite(longitude)
        && latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180
        // (0, 0) is in the Gulf of Guinea — it is what a broken GPS sends, not where anybody visited.
        && !(latitude == 0 && longitude == 0);

    /// <summary>A JPEG, PNG or WebP by its first bytes. Nothing else is stored.</summary>
    public static bool LooksLikeImage(byte[] bytes)
    {
        if (bytes.Length < 12) return false;
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true;                       // JPEG
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;   // PNG
        return bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
               && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P';              // WebP
    }

    /// <summary>Accepts a data URL ("data:image/jpeg;base64,…") or bare base64; empty when it is neither.</summary>
    public static byte[] DecodePhoto(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return [];
        var comma = input.IndexOf(',');
        var b64 = input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0 ? input[(comma + 1)..] : input;
        try
        {
            return Convert.FromBase64String(b64.Trim());
        }
        catch (FormatException)
        {
            return [];
        }
    }

    /// <summary>When a pending check is tried again: soon at first, then less often — a service that is down for a
    /// minute and one that is down for a day both end in an answer, without hammering it.</summary>
    public static DateTime NextAttempt(int attemptsSoFar, DateTime nowUtc) => nowUtc + attemptsSoFar switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(5),
        3 => TimeSpan.FromMinutes(15),
        4 => TimeSpan.FromHours(1),
        _ => TimeSpan.FromHours(4),
    };

    /// <summary>The face check could not confirm the person by itself and nobody has decided yet.</summary>
    public static readonly Expression<Func<SiteVisit, bool>> NeedsReview = v =>
        v.Review == SiteVisitReview.None
        && v.FaceStatus != SiteVisitFaceStatus.Verified
        && v.FaceStatus != SiteVisitFaceStatus.Pending;

    /// <summary>One word for the list and the map: what a reader should make of the visit.</summary>
    public static string StatusOf(SiteVisit v) => v.Review switch
    {
        SiteVisitReview.Approved => "Approved",
        SiteVisitReview.Rejected => "Rejected",
        _ => v.FaceStatus switch
        {
            SiteVisitFaceStatus.Verified => "Verified",
            SiteVisitFaceStatus.Pending => "Pending",
            _ => "NeedsReview",
        },
    };

    /// <summary>A selfie is shown only where there is a reason to look at one: a visit the face check did not confirm,
    /// or one a manager has decided on. A verified visit's photo is never sent to anybody.</summary>
    public static bool PhotoMayBeShown(SiteVisit v) =>
        v.FaceStatus != SiteVisitFaceStatus.Verified || v.Review != SiteVisitReview.None;
}
