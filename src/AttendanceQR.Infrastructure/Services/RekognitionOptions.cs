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
    /// How long one call may take before it counts as failed (Faza 1.1). The SDK's own default is the HttpClient's 100 s,
    /// with up to four retries on top: an AWS that hangs used to hold a QR-less check-in for its whole 6 s budget and a
    /// worker slot for minutes. A healthy CompareFaces answers in well under a second.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 5;

    /// <summary>Retries of a failed call (the SDK's default is 4). One is enough for a blip; more only waits longer.</summary>
    public int MaxErrorRetry { get; set; } = 1;
}
