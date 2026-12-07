namespace AttendanceQR.Domain.Entities;

/// <summary>
/// An exit selfie («çıxış selfisi») accepted with a check-out and not yet through: first into storage, then past the face
/// check. The row IS the queue — written in the check-out's own transaction, so a deploy, a crash or a storage or AWS
/// outage between the scan and the verdict cannot lose the photo — and CheckOutPhotoWorker deletes it the moment the
/// verdict is written (or the retry budget is spent, loudly). Steady state: empty.
///
/// Its own table, not <see cref="PendingPhotoUpload"/>: that queue holds one row per record and stamps the CHECK-IN
/// photo, so a check-out photo there would either be refused by its unique index or overwrite the arrival's selfie.
/// </summary>
public class PendingCheckOutPhoto : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TenantId { get; set; }

    /// <summary>The attendance record whose check-out this selfie belongs to.</summary>
    public Guid RecordId { get; set; }

    public Guid EmployeeId { get; set; }

    /// <summary>The validated image (a JPEG of ~40–100 KB). Lives only until the verdict is written.</summary>
    public byte[] Bytes { get; set; } = [];

    /// <summary>Attempts of the current step — the upload, then (counted afresh) the face check.</summary>
    public int Attempts { get; set; }

    public DateTime NextAttemptUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>When the photo reached storage; null until then. Past it, the row waits only for the face check.</summary>
    public DateTime? UploadedAtUtc { get; set; }
}
