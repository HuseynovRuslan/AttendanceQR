namespace AttendanceQR.Infrastructure.Services;

/// <summary>
/// AWS Rekognition settings for the face-audit feature, bound from the "Rekognition" section.
/// Secrets come from environment variables. When AccessKey/SecretKey are empty the whole feature is
/// a graceful no-op (records stay <c>NotChecked</c>) — so it can be deployed "off" and enabled later.
/// </summary>
public sealed class RekognitionOptions
{
    public const string SectionName = "Rekognition";

    public string AccessKey { get; set; } = string.Empty;

    public string SecretKey { get; set; } = string.Empty;

    /// <summary>AWS region where Rekognition runs (e.g. us-east-1).</summary>
    public string Region { get; set; } = "us-east-1";

    /// <summary>Similarity (0–100) at/above which a single-face check-in counts as a match.</summary>
    public int SimilarityThreshold { get; set; } = 85;

    /// <summary>
    /// How long one ATTEMPT may take before it counts as failed (Faza 1.1); with <see cref="MaxErrorRetry"/> one call can
    /// take up to twice this. The SDK's own default is the HttpClient's 100 s, with up to four retries on top: an AWS that
    /// hangs used to hold a worker slot for minutes. A healthy CompareFaces answers in well under a second. A caller that
    /// gives up after this long (the QR-less scan's 6 s budget) is counted as AWS failing, so the circuit still opens.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 5;

    /// <summary>Retries of a failed call (the SDK's default is 4). One is enough for a blip; more only waits longer.</summary>
    public int MaxErrorRetry { get; set; } = 1;

    /// <summary>
    /// Whether a company admin's «Hamısını yenidən yoxla» (POST /api/admin/attendance/recheck-faces) may queue the
    /// company's whole photo history (Faza 1.1). Off: the owner decides when a bulk re-check runs (05.12.2026 — «Mənim
    /// təsdiqim olmadan kütləvi yoxlamaya başlama»). One press queued every record with a photo — thousands of paid
    /// calls, two photo downloads each — in the same one-at-a-time queue as the live check-ins, whose face verdicts
    /// then waited hours behind it. To turn it on, name Rekognition__BulkRecheckEnabled in compose's backend
    /// environment block AND in .env (compose passes only the variables it names).
    /// </summary>
    public bool BulkRecheckEnabled { get; set; }
}
