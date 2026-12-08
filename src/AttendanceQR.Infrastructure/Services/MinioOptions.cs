using System.Text.RegularExpressions;

namespace AttendanceQR.Infrastructure.Services;

/// <summary>
/// MinIO / S3-compatible object storage settings, bound from the "Storage:Minio" section.
/// Secrets (<see cref="AccessKey"/>/<see cref="SecretKey"/>) must come from environment variables or
/// user-secrets — never hard-coded in appsettings.json (which ships with empty placeholders).
///
/// Incomplete or malformed settings switch photo storage OFF (see <see cref="ConfigurationProblem"/> and
/// <see cref="PhotoStorageSetup"/>): no S3 client is built and nothing leaves the process. They never mean
/// "use the SDK's default endpoint".
/// </summary>
public sealed partial class MinioOptions
{
    public const string SectionName = "Storage:Minio";

    /// <summary>Host[:port] of the MinIO server, WITHOUT scheme (scheme is derived from <see cref="UseSsl"/>).</summary>
    public string Endpoint { get; set; } = string.Empty;

    public string AccessKey { get; set; } = string.Empty;

    public string SecretKey { get; set; } = string.Empty;

    public string BucketName { get; set; } = "attendance-photos";

    /// <summary>https when true, http when false. MinIO behind Coolify's proxy is typically https.</summary>
    public bool UseSsl { get; set; } = true;

    /// <summary>
    /// SigV4 signing region for the custom endpoint. Leave empty for MinIO (region is ignored).
    /// Set to <c>auto</c> for Cloudflare R2, or the bucket region for AWS S3 / Backblaze B2.
    /// </summary>
    public string Region { get; set; } = string.Empty;

    /// <summary>Lifetime of the presigned view URLs handed to the admin panel.</summary>
    public int PublicUrlExpirySeconds { get; set; } = 300;

    /// <summary>Daily check-in photos older than this are deleted by PhotoCleanupJob. Reference photos are never touched.</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>
    /// Why these settings cannot be used, or null when they can. Names the setting, never its value, so it
    /// is safe to log: a secret must not reach the log because it was pasted into the wrong variable.
    /// </summary>
    public string? ConfigurationProblem()
    {
        var endpoint = NormalizedEndpoint();
        if (endpoint.Length == 0)
            return "Storage:Minio:Endpoint is empty";
        if (endpoint.Contains("://", StringComparison.Ordinal))
            return "Storage:Minio:Endpoint must be host[:port] without a scheme (the scheme comes from UseSsl)";
        if (endpoint.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '?' or '#' or '@'))
            return "Storage:Minio:Endpoint must be host[:port] only — no path, query, credentials or spaces";
        if (!Uri.TryCreate($"https://{endpoint}", UriKind.Absolute, out var uri)
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || string.IsNullOrEmpty(uri.Host))
            return "Storage:Minio:Endpoint is not a valid host[:port]";

        if (string.IsNullOrWhiteSpace(AccessKey))
            return "Storage:Minio:AccessKey is empty";
        if (string.IsNullOrWhiteSpace(SecretKey))
            return "Storage:Minio:SecretKey is empty";
        if (BucketName is null || !BucketNamePattern().IsMatch(BucketName) || BucketName.Contains("..", StringComparison.Ordinal))
            return "Storage:Minio:BucketName is not a valid bucket name (3-63 lowercase letters, digits, '-' or '.')";

        return null;
    }

    /// <summary>
    /// <see cref="Endpoint"/> without surrounding spaces or a trailing slash — both were always harmless (the
    /// endpoint became a URL either way), so neither may switch a working store off.
    /// </summary>
    public string NormalizedEndpoint() => (Endpoint ?? string.Empty).Trim().TrimEnd('/');

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketNamePattern();
}
