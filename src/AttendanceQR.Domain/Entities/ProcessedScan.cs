namespace AttendanceQR.Domain.Entities;

/// <summary>
/// Idempotency ledger for offline scans. Each queued scan carries a client-generated
/// <see cref="ClientScanId"/>; the first time the server processes it, a row lands here. A retry
/// (the app re-sending a queued scan, or a lost response being replayed) finds the row and is answered
/// "already recorded" instead of creating a second check-in/out. Tenant-scoped.
/// </summary>
public class ProcessedScan : ITenantScoped
{
    public ProcessedScan()
    {
        Id = Guid.NewGuid();
        ProcessedAtUtc = DateTime.UtcNow;
    }

    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // The client-generated id of the scan action (one per tap, reused across retries). Unique per
    // tenant — see the (TenantId, ClientScanId) unique index.
    public Guid ClientScanId { get; set; }

    public Guid EmployeeId { get; set; }

    public DateTime ProcessedAtUtc { get; set; }

    // What the first send of this scan did, so a retry is answered with THAT result instead of a bare «already
    // recorded» (Faza 1, 04.12.2026). Null on rows written before then: those are answered as they always were.

    /// <summary>«CheckIn» or «CheckOut».</summary>
    public string? RecordedAction { get; set; }

    /// <summary>The record the scan wrote or closed.</summary>
    public Guid? RecordId { get; set; }

    /// <summary>The time the scan was recorded at — the check-in or check-out time on the record.</summary>
    public DateTime? RecordedAtUtc { get; set; }

    /// <summary>
    /// A digest of what the scan asked for (the poster's code and the device), so the same id arriving with a DIFFERENT
    /// scan — a client bug, or somebody replaying an id they saw — is refused by name instead of being answered as
    /// recorded. Hex SHA-256.
    /// </summary>
    public string? RequestHash { get; set; }
}
