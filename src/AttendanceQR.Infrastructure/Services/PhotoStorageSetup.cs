using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Infrastructure.Services;

/// <summary>
/// Whether photo storage is usable in this process, decided once from <see cref="MinioOptions"/> at startup.
/// <see cref="Reason"/> names the faulty setting (never its value) when it is not.
/// </summary>
public sealed class PhotoStorageStatus
{
    /// <summary>The marker the startup and reminder log lines carry — ops/watchdog.sh counts it.</summary>
    public const string DisabledMarker = "PHOTO STORAGE DISABLED";

    private PhotoStorageStatus(bool enabled, string? reason)
    {
        Enabled = enabled;
        Reason = reason;
    }

    public bool Enabled { get; }
    public string? Reason { get; }

    public static PhotoStorageStatus From(MinioOptions options) =>
        options.ConfigurationProblem() is { } problem
            ? new PhotoStorageStatus(false, problem)
            : new PhotoStorageStatus(true, null);
}

/// <summary>Thrown by every read and write of a photo store that is switched off. The message never holds a secret.</summary>
public sealed class PhotoStorageUnavailableException(string reason)
    : InvalidOperationException($"Photo storage is disabled: {reason}")
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The photo store used when its settings are missing or malformed. It has no client and opens no connection:
/// uploads and reads fail at once with <see cref="PhotoStorageUnavailableException"/>, which every caller
/// already treats like any storage outage — the check-in is recorded, the photo is not, and no face verdict
/// comes out of it. Deletes report nothing deleted: nothing was stored by it.
/// </summary>
public sealed class DisabledPhotoStorageService(PhotoStorageStatus status) : IPhotoStorageService
{
    private PhotoStorageUnavailableException Unavailable() => new(status.Reason ?? "not configured");

    public Task<string> UploadCheckInPhotoAsync(Guid employeeId, Guid recordId, byte[] webpBytes, CancellationToken ct = default) =>
        Task.FromException<string>(Unavailable());

    public Task<string> UploadReferencePhotoAsync(Guid employeeId, byte[] webpBytes, CancellationToken ct = default) =>
        Task.FromException<string>(Unavailable());

    public Task<string> UploadAvatarAsync(Guid employeeId, byte[] jpegBytes, CancellationToken ct = default) =>
        Task.FromException<string>(Unavailable());

    public Task<string> UploadFieldWorkPhotoAsync(Guid tenantId, Guid visitId, byte[] jpegBytes, CancellationToken ct = default) =>
        Task.FromException<string>(Unavailable());

    public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) =>
        Task.FromException<string>(Unavailable());

    public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) =>
        Task.FromException<byte[]>(Unavailable());

    public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
        Task.FromResult(0);
}

public static class PhotoStorageSetup
{
    /// <summary>
    /// Registers photo storage. With complete, well-formed settings: an S3 client bound to exactly the configured
    /// endpoint, and <see cref="MinioPhotoStorageService"/>. Otherwise: <see cref="DisabledPhotoStorageService"/>
    /// and NO client — resolving <see cref="IAmazonS3"/> then throws, so nothing can reach a default endpoint by
    /// accident. (An empty endpoint used to leave the client on the SDK's default endpoint.)
    /// </summary>
    public static IServiceCollection AddPhotoStorage(this IServiceCollection services)
    {
        services.AddSingleton(sp => PhotoStorageStatus.From(sp.GetRequiredService<IOptions<MinioOptions>>().Value));
        services.AddSingleton<IAmazonS3>(sp =>
        {
            var status = sp.GetRequiredService<PhotoStorageStatus>();
            if (!status.Enabled)
                throw new PhotoStorageUnavailableException(status.Reason!);
            return CreateClient(sp.GetRequiredService<IOptions<MinioOptions>>().Value);
        });
        services.AddScoped<IPhotoStorageService>(sp =>
        {
            var status = sp.GetRequiredService<PhotoStorageStatus>();
            return status.Enabled
                ? ActivatorUtilities.CreateInstance<MinioPhotoStorageService>(sp)
                : new DisabledPhotoStorageService(status);
        });
        return services;
    }

    /// <summary>
    /// The S3 client for a configured store. Refuses settings <see cref="MinioOptions.ConfigurationProblem"/>
    /// rejects. The endpoint is always explicit (ServiceURL) and the credentials always the configured pair — no
    /// region endpoint, no credential chain, nothing the SDK could fill in from elsewhere.
    /// </summary>
    public static AmazonS3Client CreateClient(MinioOptions opts)
    {
        if (opts.ConfigurationProblem() is { } problem)
            throw new PhotoStorageUnavailableException(problem);

        var config = new AmazonS3Config
        {
            ServiceURL = $"{(opts.UseSsl ? "https" : "http")}://{opts.NormalizedEndpoint()}",
            // Path-style addressing is required for MinIO.
            ForcePathStyle = true,
            // AWS SDK v4 adds a streaming CRC "trailer" checksum by default, which S3-compatible stores
            // (Cloudflare R2, MinIO, B2) reject ("STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER not
            // implemented"). Only compute/validate checksums when the operation actually requires them.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            // The SDK default is 100s x several retries — an R2 slowdown at shift start would hold every
            // upload lane for minutes. 10s x 2 attempts bounds the worst case at ~20s; a photo that can't
            // make it in that time waits for the upload worker's next retry, never the scan.
            Timeout = TimeSpan.FromSeconds(10),
            MaxErrorRetry = 1,
        };
        // SigV4 signing region for the custom endpoint. R2 requires "auto"; MinIO ignores it.
        if (!string.IsNullOrWhiteSpace(opts.Region))
            config.AuthenticationRegion = opts.Region;

        return new AmazonS3Client(new BasicAWSCredentials(opts.AccessKey, opts.SecretKey), config);
    }
}
