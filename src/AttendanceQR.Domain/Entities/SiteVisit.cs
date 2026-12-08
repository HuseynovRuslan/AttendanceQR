using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Domain.Entities;

/// <summary>
/// «Sahə ziyarəti» — one moment, proved: where the person was (GPS), that it was them (a selfie checked against their
/// reference photo), and when. Switched per company (TenantFeatures.SiteVisits). Anybody in the company may record one;
/// no visit point has to be set up first.
///
/// Its own table, apart from <see cref="FieldVisit"/> (which is attendance: it opens and closes a working day) and from
/// <see cref="AttendanceRecord"/>. A site visit changes no check-in, no check-out and no day's figures — it is a proof
/// of presence a manager reads, nothing the day arithmetic counts.
///
/// Three times are kept apart, because a visit recorded without signal reaches the server later: when it happened
/// (<see cref="VisitedAtUtc"/>, the phone's clock when that is believable), when the server received it
/// (<see cref="ReceivedAtUtc"/>) and when the face was checked (<see cref="FaceCheckedAtUtc"/>).
///
/// The branch and structure are copied in when the visit is recorded, so moving the person later does not move their
/// past visits from one manager's list to another's.
/// </summary>
public class SiteVisit : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    /// <summary>The person's branch when the visit was recorded.</summary>
    public Guid? LocationId { get; set; }

    /// <summary>That branch's structure when the visit was recorded.</summary>
    public Guid? StructureId { get; set; }

    /// <summary>When the visit happened: the phone's clock for a visit recorded offline (inside a believable window),
    /// the server's clock otherwise.</summary>
    public DateTime VisitedAtUtc { get; set; }

    /// <summary>What the phone's clock said, as sent — kept even when it was not believed.</summary>
    public DateTime ClientReportedAtUtc { get; set; }

    /// <summary>When the server received it.</summary>
    public DateTime ReceivedAtUtc { get; set; }

    /// <summary>Recorded without a connection and sent later.</summary>
    public bool WasOffline { get; set; }

    /// <summary>The phone's clock was outside the believable window, so <see cref="VisitedAtUtc"/> is the server's.</summary>
    public bool ClockAdjusted { get; set; }

    /// <summary>
    /// Recorded offline and reached the server more than a day after the phone says it was made (or with no time from
    /// the phone at all) — SiteVisitRules.LateSyncAfter. The selfie and the position still prove the person and the
    /// place; the moment rests on the phone's clock alone, which a day is long enough to set back. So a manager looks at
    /// it even when the face matched (owner's decision, 08.12.2026). Decided once, when the server receives the visit.
    /// </summary>
    public bool SyncedLate { get; set; }

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    /// <summary>The phone's own estimate of its error, in metres. Null when it gave none.</summary>
    public double? AccuracyMeters { get; set; }

    /// <summary>Accuracy worse than the limit (or unknown): recorded, and flagged for whoever reads it.</summary>
    public bool LowAccuracy { get; set; }

    /// <summary>False when the Android app checked and no mock-location app supplied the position; null when nobody
    /// could tell (a browser). A position from a mock-location app is refused, never stored.</summary>
    public bool? MockLocation { get; set; }

    /// <summary>An optional word from the person — what they came for.</summary>
    public string? Note { get; set; }

    /// <summary>The selfie in object storage. Kept for the selfie retention period (Storage:Minio:RetentionDays).</summary>
    public string? PhotoKey { get; set; }

    public SiteVisitFaceStatus FaceStatus { get; set; }

    /// <summary>Similarity to the reference, 0–100, when a comparison was made.</summary>
    public int? FaceScore { get; set; }

    public DateTime? FaceCheckedAtUtc { get; set; }

    /// <summary>How many times the worker has tried a pending check.</summary>
    public int FaceCheckAttempts { get; set; }

    /// <summary>When the worker may try a pending check again.</summary>
    public DateTime? NextFaceCheckAtUtc { get; set; }

    public SiteVisitReview Review { get; set; }

    public Guid? ReviewedByEmployeeId { get; set; }

    public DateTime? ReviewedAtUtc { get; set; }

    public string? ReviewNote { get; set; }

    /// <summary>The phone's id for this visit: a retry over a bad connection, or the offline queue sending it again,
    /// is the same visit.</summary>
    public Guid ClientVisitId { get; set; }

    /// <summary>Nobody has decided yet, the face check has answered, and its answer does not settle the visit by itself:
    /// the face was not confirmed — or it was, but the visit reached the server too late to trust its time.</summary>
    public bool NeedsReview => Review == SiteVisitReview.None
        && FaceStatus != SiteVisitFaceStatus.Pending
        && (FaceStatus != SiteVisitFaceStatus.Verified || SyncedLate);
}
