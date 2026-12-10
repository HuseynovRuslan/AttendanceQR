using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Domain.Entities;

public class AttendanceRecord : ITenantScoped
{
    public AttendanceRecord()
    {
        Id = Guid.NewGuid();
    }

    public Guid Id { get; set; }

    // Multi-tenancy: which company (Tenant) this row belongs to.
    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public Guid LocationId { get; set; }

    // Per-day uniqueness key — see (EmployeeId, AttendanceDate) unique index.
    public DateOnly AttendanceDate { get; set; }

    public DateTime? CheckInAtUtc { get; set; }

    public DateTime? CheckOutAtUtc { get; set; }

    public AttendanceStatus Status { get; set; }

    // Offline check-in: this record was captured while the phone had no connection and synced later.
    // The check-in/out time is the PHONE's clock (trusted only within a sane window — see the Scan
    // handler); SubmittedAtUtc is when the server actually received it. The gap lets an admin audit an
    // offline record. False + null for every normal online scan.
    public bool WasOffline { get; set; }

    public DateTime? SubmittedAtUtc { get; set; }

    // Set once the "you forgot to check out" push went out for this day, so the reminder job never
    // nags the same person twice for the same record. Null = not reminded (yet, or not needed).
    public DateTime? CheckoutReminderSentAtUtc { get; set; }

    // Optional reason the employee gives when they arrive late / leave early (preset chip or free text).
    // Skippable at the scan, so usually null. Surfaced to the admin on the attendance board.
    public string? LateArrivalReason { get; set; }

    public string? EarlyDepartureReason { get; set; }

    // Photo audit: object key (in MinIO, not the DB) of the selfie captured at check-in, plus when
    // it was taken. Null when the client sent no photo (camera denied / capture failed) — check-in
    // is never blocked on the photo. See MinioPhotoStorageService for the key layout.
    public string? CheckInPhotoKey { get; set; }

    public DateTime? CheckInPhotoTakenAtUtc { get; set; }

    /// <summary>
    /// The scan happened and is not to be counted — an admin looked at the selfie and judged it fake.
    ///
    /// VOIDED, NOT DELETED, and the difference is the whole point. Deleting takes the photograph with
    /// it (see AdminAttendanceController.Delete), and the photograph IS the evidence: a disciplinary
    /// action whose proof has been erased is one nobody can stand behind a week later, least of all
    /// if the employee disputes it. The row stays, the selfie stays, and the day computes as Qayıb
    /// because everything that reads a day skips a voided record.
    ///
    /// Reversible for the same reason. An admin can be wrong about a face, and un-voiding restores
    /// the day exactly — which nothing could do after a delete.
    /// </summary>
    public DateTime? VoidedAtUtc { get; set; }

    /// <summary>Who voided it. Never the employee — this is an admin action, and the audit line is
    /// the only thing that says whose judgement it was.</summary>
    public Guid? VoidedByEmployeeId { get; set; }

    /// <summary>Why, in the admin's words or the default reason. Shown to nobody automatically; it
    /// exists for the conversation that follows.</summary>
    public string? VoidReason { get; set; }

    // Face audit (AWS Rekognition): similarity of the check-in selfie vs the employee's reference
    // (0–100, null if not compared) and the resulting advisory status. Never affects the check-in
    // itself — only surfaces suspicious records for a manager to review.
    public int? FaceMatchScore { get; set; }

    public FaceMatchStatus FaceMatchStatus { get; set; } = FaceMatchStatus.NotChecked;

    // Where the employee actually stood at check-in — the position their scan sent, which passed the
    // geofence. Kept so the dashboard map can plot people where they really are, not just their site's
    // centre. Null for records made before this was captured, and for an admin-created record (no scan).
    public double? CheckInLatitude { get; set; }

    public double? CheckInLongitude { get; set; }

    // How sure the phone said it was of that position, in metres (its own ±), at check-in and at check-out. A coarse
    // fix inside the fence is taken at once (owner's decision, 03.12.2026), so a ±700 m one can put somebody 600 m away
    // on the branch; the server cannot tell without this. Recorded and shown as «kobud GPS», never refused (audit
    // 03.12.2026, P1-3; owner's answer 04.12.2026). Null on older records, older phones' scans and admin-made ones.
    public int? CheckInAccuracyMeters { get; set; }

    public int? CheckOutAccuracyMeters { get; set; }

    // The Android app found the position came from a mock-location app (audit P1-6; owner's answer 04.12.2026: «saxta
    // GPS-i tut»). True only when the app said so; null when nobody could say — a browser, an older app.
    public bool? CheckInMockLocation { get; set; }

    public bool? CheckOutMockLocation { get; set; }

    // Set when an admin/manager created or changed this record BY HAND — an open-record close, a time
    // correction, an undo-checkout — to the employee id of whoever did it. Null for a normal scan.
    // Surfaced so a manually-entered giriş-çıxış is attributable ("Əl ilə — filankəs") instead of
    // being indistinguishable from a real scan the employee's own pay depends on.
    public Guid? ManualByEmployeeId { get; set; }

    // Set when this day was closed automatically by the employee's own FIELD VISIT check-out, to that
    // visit's id. A worker who spends the day at a site and goes straight home never passes the poster
    // again, so their poster check-in stayed open and the day scored zero hours until an admin noticed
    // it on /admin/open-records and closed it by hand.
    //
    // Deliberately NOT ManualByEmployeeId: nobody touched this by hand. The departure time came from
    // the worker's own check-out, with its GPS and its selfie — better evidence than a typed-in time,
    // and it must not be labelled "Əl ilə — filankəs" as though an admin had invented it. But it is
    // not a poster scan either, and a pay-critical time whose origin cannot be told apart from a real
    // scan is exactly what ManualByEmployeeId exists to prevent. Hence its own column.
    public Guid? ClosedByFieldVisitId { get; set; }

    // «Çıxış selfisi» — the opt-in exit face check (TenantFeatures.ExitFaceCheck): the check-out's own selfie, its own
    // object in storage and its own verdict, kept apart from the check-in's. It never becomes the reference photo.
    //
    // CheckOutFaceMatchStatus says whether the check applied to this check-out at all: null when the company had the
    // module off at that moment, for somebody exempt from photos, for a check-out made by hand — and on every record
    // older than the module — so those days read exactly as they always did. Where it applied it starts NotChecked and
    // CheckOutPhotoWorker decides it, out of band: nothing here ever holds up or refuses the check-out.

    /// <summary>Where the exit selfie is in storage — under checkins/, so the retention job prunes it with the rest.</summary>
    public string? CheckOutPhotoKey { get; set; }

    /// <summary>When the exit selfie reached storage (the object's age, which retention counts from).</summary>
    public DateTime? CheckOutPhotoTakenAtUtc { get; set; }

    public FaceMatchStatus? CheckOutFaceMatchStatus { get; set; }

    public int? CheckOutFaceMatchScore { get; set; }

    /// <summary>
    /// Why a check-out the check applied to has no selfie — one of <see cref="ExitPhotoMissing"/>'s codes, shown to
    /// management with the day. A missing selfie is a reason, never a verdict: the status stays NotChecked, and it is
    /// never read as the face having matched. Null whenever there is a selfie (or the check did not apply).
    /// </summary>
    public string? CheckOutPhotoMissing { get; set; }
}

/// <summary>
/// Why an exit selfie is missing (<see cref="AttendanceRecord.CheckOutPhotoMissing"/>). The phone says the first eight —
/// what became of its camera — and the server the rest. Anything else the phone sends is not trusted as a reason and
/// reads as <see cref="NotSent"/>.
/// </summary>
public static class ExitPhotoMissing
{
    /// <summary>The screen was closed before the photo was taken.</summary>
    public const string Left = "left";
    public const string Unsupported = "unsupported";
    public const string Busy = "busy";
    public const string Denied = "denied";
    public const string NotFound = "notfound";
    public const string NoFrame = "noframe";
    public const string Timeout = "timeout";
    public const string Error = "error";

    /// <summary>Neither a photo nor a reason came — an app from before the module, or one that did not know it was on.</summary>
    public const string NotSent = "notsent";

    /// <summary>What came was not a picture of a sane size.</summary>
    public const string Invalid = "invalid";

    /// <summary>Accepted, but the server could not keep it for upload (its queue full, or the write refused).</summary>
    public const string NotStored = "notstored";

    /// <summary>Kept, but storage never took it within the retry budget.</summary>
    public const string UploadFailed = "uploadfailed";

    private static readonly HashSet<string> FromPhone = [Left, Unsupported, Busy, Denied, NotFound, NoFrame, Timeout, Error];

    /// <summary>The phone's reason when it is one of its own, else <see cref="NotSent"/>.</summary>
    public static string FromClient(string? reason)
    {
        var code = reason?.Trim().ToLowerInvariant();
        return code is not null && FromPhone.Contains(code) ? code : NotSent;
    }
}
