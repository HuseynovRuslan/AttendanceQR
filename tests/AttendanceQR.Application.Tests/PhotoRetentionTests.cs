using System.Reflection;
using Amazon.S3;
using Amazon.S3.Model;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Common;
using AttendanceQR.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The retention promise («şəkillər 90 gün saxlanılır, sonra silinir», a setting) for the two photographs the opt-in
/// modules add — the exit selfie and the site-visit selfie — rests on three facts. Each is pinned here against the REAL
/// storage service and the REAL job, with only the S3 client faked:
///  1. both are filed under the prefix the nightly job prunes — they are uploaded through
///     <see cref="MinioPhotoStorageService.UploadCheckInPhotoAsync"/>, which writes under <c>checkins/</c>;
///  2. the prune removes exactly the objects past the cutoff under that prefix — across pages, and nothing newer,
///     and never the reference selfies;
///  3. the cutoff is the configured <see cref="MinioOptions.RetentionDays"/>, not a constant.
/// The workers' and controllers' choice of upload method is held by their own tests (ExitFaceCheckTests, SiteVisitTests),
/// whose fake files any other upload under a different prefix.
/// </summary>
public class PhotoRetentionTests
{
    [Fact]
    public async Task A_selfie_uploaded_the_way_the_exit_and_the_visit_are_lands_under_the_pruned_prefix()
    {
        var (s3, storage) = Storage();

        var key = await storage.UploadCheckInPhotoAsync(Guid.NewGuid(), Guid.NewGuid(), [0xFF, 0xD8, 0xFF, 0xD9]);

        Assert.StartsWith(MinioPhotoStorageService.CheckInPrefix, key);
        Assert.Equal(new[] { key }, s3.Put);
    }

    [Fact]
    public async Task The_prune_takes_what_is_past_the_cutoff_under_the_prefix_across_pages_and_nothing_else()
    {
        var (s3, storage) = Storage();
        var cutoff = new DateTime(2026, 9, 8, 0, 0, 0, DateTimeKind.Utc);
        // Seven objects under checkins/ — more than one page at a page size of two — mixed old and new, plus old
        // references and an old avatar, which no retention ever touches.
        string[] old = ["checkins/2026/06/01/a/exit.jpg", "checkins/2026/07/15/b/visit.jpg", "checkins/2026/09/07/c/in.jpg",
            "checkins/2026/08/01/d/x.jpg"];
        string[] fresh = ["checkins/2026/09/08/e/now.jpg", "checkins/2026/11/30/f/visit.jpg", "checkins/2026/12/06/g/exit.jpg"];
        foreach (var k in old) s3.Add(k, cutoff.AddDays(-1 - Array.IndexOf(old, k)));
        foreach (var k in fresh) s3.Add(k, cutoff.AddSeconds(Array.IndexOf(fresh, k)));
        s3.Add("reference/someone.jpg", cutoff.AddYears(-2));
        s3.Add("avatars/someone.jpg", cutoff.AddYears(-2));

        await storage.DeleteByPrefixOlderThanAsync(MinioPhotoStorageService.CheckInPrefix, cutoff);

        Assert.Equal(old.OrderBy(k => k, StringComparer.Ordinal), s3.Deleted.OrderBy(k => k, StringComparer.Ordinal));
        Assert.All(fresh, k => Assert.True(s3.Has(k), k));
        Assert.True(s3.Has("reference/someone.jpg"));
        Assert.True(s3.Has("avatars/someone.jpg"));
        Assert.True(s3.Lists > 1, "the listing was paged, and every page was read");
    }

    [Theory]
    [InlineData(90)]
    [InlineData(30)]
    [InlineData(365)]
    public async Task The_nightly_job_prunes_checkins_at_the_configured_retention(int days)
    {
        var recorder = new RecordingStorage();
        var services = new ServiceCollection();
        services.AddSingleton<IPhotoStorageService>(recorder);
        await using var provider = services.BuildServiceProvider();
        var job = new PhotoCleanupJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new MinioOptions { Endpoint = "storage.invalid", RetentionDays = days }),
            new AppOptions(),
            NullLogger<PhotoCleanupJob>.Instance);

        // The job's one pass, as its 01:00 timer runs it (the timer itself is not what is under test).
        var runOnce = typeof(PhotoCleanupJob).GetMethod("RunOnceAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(runOnce);
        var before = DateTime.UtcNow;
        await (Task)runOnce.Invoke(job, [CancellationToken.None])!;
        var after = DateTime.UtcNow;

        var (prefix, cutoff) = Assert.Single(recorder.Prunes);
        Assert.Equal(MinioPhotoStorageService.CheckInPrefix, prefix);
        Assert.InRange(cutoff, before.AddDays(-days), after.AddDays(-days));
    }

    private static (FakeS3 s3, MinioPhotoStorageService storage) Storage()
    {
        var proxy = DispatchProxy.Create<IAmazonS3, FakeS3>();
        var s3 = (FakeS3)(object)proxy;
        var storage = new MinioPhotoStorageService(
            proxy, Options.Create(new MinioOptions { BucketName = "attendance-photos" }), NullLogger<MinioPhotoStorageService>.Instance);
        return (s3, storage);
    }

    /// <summary>
    /// An S3 bucket in memory, answering only what the storage service asks of one. Pages are continued by KEY (what a
    /// real continuation token stands for), so objects deleted between pages shift nothing.
    /// </summary>
    public class FakeS3 : DispatchProxy
    {
        private readonly SortedDictionary<string, DateTime> _objects = new(StringComparer.Ordinal);
        public List<string> Put { get; } = [];
        public List<string> Deleted { get; } = [];
        public int Lists { get; private set; }
        private const int PageSize = 2;

        public void Add(string key, DateTime lastModifiedUtc) => _objects[key] = lastModifiedUtc;
        public bool Has(string key) => _objects.ContainsKey(key);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IAmazonS3.PutObjectAsync):
                {
                    var request = (PutObjectRequest)args![0]!;
                    Put.Add(request.Key);
                    _objects[request.Key] = DateTime.UtcNow;
                    return Task.FromResult(new PutObjectResponse());
                }
                case nameof(IAmazonS3.ListObjectsV2Async):
                {
                    Lists++;
                    var request = (ListObjectsV2Request)args![0]!;
                    var after = request.ContinuationToken;
                    var matching = _objects
                        .Where(o => o.Key.StartsWith(request.Prefix ?? "", StringComparison.Ordinal))
                        .Where(o => after is null || string.CompareOrdinal(o.Key, after) > 0)
                        .ToList();
                    var page = matching.Take(PageSize).ToList();
                    var more = matching.Count > PageSize;
                    return Task.FromResult(new ListObjectsV2Response
                    {
                        S3Objects = page.Select(o => new S3Object { Key = o.Key, LastModified = o.Value }).ToList(),
                        IsTruncated = more,
                        NextContinuationToken = more ? page[^1].Key : null,
                    });
                }
                case nameof(IAmazonS3.DeleteObjectsAsync):
                {
                    var request = (DeleteObjectsRequest)args![0]!;
                    foreach (var o in request.Objects)
                    {
                        Deleted.Add(o.Key);
                        _objects.Remove(o.Key);
                    }
                    return Task.FromResult(new DeleteObjectsResponse());
                }
                default:
                    throw new NotSupportedException($"FakeS3: {targetMethod.Name} is not something the storage service calls here");
            }
        }
    }

    /// <summary>Records the job's prune request; every other storage call is a test failure.</summary>
    private sealed class RecordingStorage : IPhotoStorageService
    {
        public List<(string Prefix, DateTime Cutoff)> Prunes { get; } = [];

        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default)
        {
            Prunes.Add((prefix, olderThanUtc));
            return Task.CompletedTask;
        }

        public Task<string> UploadCheckInPhotoAsync(Guid employeeId, Guid recordId, byte[] webpBytes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> UploadReferencePhotoAsync(Guid employeeId, byte[] webpBytes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> UploadAvatarAsync(Guid employeeId, byte[] jpegBytes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> UploadFieldWorkPhotoAsync(Guid tenantId, Guid visitId, byte[] jpegBytes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
