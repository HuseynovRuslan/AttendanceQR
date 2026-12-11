using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Amazon.S3;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Photo storage is fail-closed. Incomplete or malformed Storage:Minio settings used to build an S3 client that fell back
/// to the SDK's public default endpoint; now they switch storage off — no client, no connection — while the check-in is
/// still recorded and no successful face verdict comes out of a photo that was not stored.
///
/// Every test that touches storage runs inside <see cref="OutboundHttp"/>, which records each HTTP request the process
/// sends on the test's own async flow (System.Net.Http's diagnostic events, so the SDK's own HttpClient included). A
/// configured store is pointed at <see cref="MockS3"/>, a local listener on 127.0.0.1 — no real photo, no real bucket,
/// nothing outside this machine.
/// </summary>
public class PhotoStorageFailClosedTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000057f0");
    private const double Lat = 40.4093;
    private const double Lng = 49.8671;

    // Synthetic bytes standing in for a selfie — never a real photo.
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0xFF, 0xD9];

    private const string AccessKey = "test-access-key-not-real";
    private const string SecretKey = "test-secret-key-not-real";

    private static MinioOptions Configured(string endpoint, string bucket = "qrlog-test-photos") => new()
    {
        Endpoint = endpoint, AccessKey = AccessKey, SecretKey = SecretKey, BucketName = bucket, UseSsl = false, Region = "auto",
    };

    // ─── the settings ───────────────────────────────────────────────────────────────────────────────

    public static TheoryData<string, string, string, string, string> Faulty => new()
    {
        // incomplete
        { "", AccessKey, SecretKey, "attendance-photos", "Endpoint is empty" },
        { "   ", AccessKey, SecretKey, "attendance-photos", "Endpoint is empty" },
        { "acct.r2.example.test", "", SecretKey, "attendance-photos", "AccessKey is empty" },
        { "acct.r2.example.test", AccessKey, " ", "attendance-photos", "SecretKey is empty" },
        { "acct.r2.example.test", AccessKey, SecretKey, "", "BucketName" },
        // invalid endpoint
        { "https://acct.r2.example.test", AccessKey, SecretKey, "attendance-photos", "without a scheme" },
        { "acct.r2.example.test/example-photos", AccessKey, SecretKey, "attendance-photos", "host[:port] only" },
        { "key:secret@acct.r2.example.test", AccessKey, SecretKey, "attendance-photos", "host[:port] only" },
        { "acct r2.example.test", AccessKey, SecretKey, "attendance-photos", "host[:port] only" },
        { "acct.r2.example.test:99999", AccessKey, SecretKey, "attendance-photos", "not a valid host[:port]" },
        { "acct.r2.example.test:port", AccessKey, SecretKey, "attendance-photos", "not a valid host[:port]" },
        // invalid bucket
        { "acct.r2.example.test", AccessKey, SecretKey, "Attendance_Photos", "BucketName" },
        { "acct.r2.example.test", AccessKey, SecretKey, "ab", "BucketName" },
    };

    [Theory]
    [MemberData(nameof(Faulty))]
    public void Incomplete_or_invalid_settings_are_named_without_their_values(
        string endpoint, string accessKey, string secretKey, string bucket, string expected)
    {
        var options = new MinioOptions { Endpoint = endpoint, AccessKey = accessKey, SecretKey = secretKey, BucketName = bucket };

        var problem = options.ConfigurationProblem();

        Assert.NotNull(problem);
        Assert.Contains(expected, problem);
        Assert.DoesNotContain(AccessKey, problem);
        Assert.DoesNotContain(SecretKey, problem);
    }

    [Theory]
    [InlineData("0123456789abcdef.r2.cloudflarestorage.com", "example-photos")]
    [InlineData("127.0.0.1:9000", "attendance-photos")]
    [InlineData("minio:9000", "attendance-photos")]
    [InlineData("[::1]:9000", "attendance-photos")]
    [InlineData(" 0123456789abcdef.r2.cloudflarestorage.com/ ", "example-photos")] // harmless before, harmless now
    public void Complete_settings_are_accepted(string endpoint, string bucket) =>
        Assert.Null(Configured(endpoint, bucket).ConfigurationProblem());

    [Fact]
    public void A_trailing_slash_does_not_reach_the_client_url()
    {
        using var client = PhotoStorageSetup.CreateClient(Configured("127.0.0.1:9000/"));
        Assert.Equal("/", new Uri(client.Config.ServiceURL).AbsolutePath);
        Assert.Equal(9000, new Uri(client.Config.ServiceURL).Port);
    }

    // ─── the registration ───────────────────────────────────────────────────────────────────────────

    private static ServiceProvider Services(MinioOptions options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(options));
        services.AddPhotoStorage();
        return services.BuildServiceProvider();
    }

    [Theory]
    [MemberData(nameof(Faulty))]
    public void Faulty_settings_register_a_switched_off_store_and_no_S3_client_at_all(
        string endpoint, string accessKey, string secretKey, string bucket, string expected)
    {
        using var sp = Services(new MinioOptions { Endpoint = endpoint, AccessKey = accessKey, SecretKey = secretKey, BucketName = bucket });

        var status = sp.GetRequiredService<PhotoStorageStatus>();
        Assert.False(status.Enabled);
        Assert.Contains(expected, status.Reason);
        Assert.IsType<DisabledPhotoStorageService>(sp.CreateScope().ServiceProvider.GetRequiredService<IPhotoStorageService>());
        // Nothing may build a client that could fall back to a default endpoint.
        Assert.Throws<PhotoStorageUnavailableException>(() => sp.GetRequiredService<IAmazonS3>());
        Assert.Throws<PhotoStorageUnavailableException>(() => PhotoStorageSetup.CreateClient(
            new MinioOptions { Endpoint = endpoint, AccessKey = accessKey, SecretKey = secretKey, BucketName = bucket }));
    }

    [Fact]
    public void Complete_settings_build_a_client_bound_to_exactly_the_configured_endpoint()
    {
        using var sp = Services(Configured("127.0.0.1:9000"));

        Assert.True(sp.GetRequiredService<PhotoStorageStatus>().Enabled);
        Assert.IsType<MinioPhotoStorageService>(sp.CreateScope().ServiceProvider.GetRequiredService<IPhotoStorageService>());
        var client = Assert.IsType<AmazonS3Client>(sp.GetRequiredService<IAmazonS3>());
        Assert.Null(client.Config.RegionEndpoint);
        Assert.Equal("127.0.0.1", new Uri(client.Config.ServiceURL).Host);
        Assert.Equal(9000, new Uri(client.Config.ServiceURL).Port);
    }

    // ─── a switched-off store sends nothing anywhere ────────────────────────────────────────────────

    [Fact]
    public async Task A_switched_off_store_refuses_every_read_and_write_without_sending_a_single_request()
    {
        var sent = OutboundHttp.Record();
        using var sp = Services(new MinioOptions()); // the defaults: what an empty environment gives
        var store = sp.CreateScope().ServiceProvider.GetRequiredService<IPhotoStorageService>();

        await Assert.ThrowsAsync<PhotoStorageUnavailableException>(() => store.UploadCheckInPhotoAsync(Guid.NewGuid(), Guid.NewGuid(), FakeJpeg));
        await Assert.ThrowsAsync<PhotoStorageUnavailableException>(() => store.UploadReferencePhotoAsync(Guid.NewGuid(), FakeJpeg));
        await Assert.ThrowsAsync<PhotoStorageUnavailableException>(() => store.UploadAvatarAsync(Guid.NewGuid(), FakeJpeg));
        await Assert.ThrowsAsync<PhotoStorageUnavailableException>(() => store.UploadFieldWorkPhotoAsync(TenantId, Guid.NewGuid(), FakeJpeg));
        await Assert.ThrowsAsync<PhotoStorageUnavailableException>(() => store.GetBytesAsync("reference/x.jpg"));
        await Assert.ThrowsAsync<PhotoStorageUnavailableException>(() => store.GetPresignedUrlAsync("checkins/x.jpg"));
        Assert.Equal(0, await store.DeleteObjectsAsync(["checkins/x.jpg"]));
        await store.DeleteByPrefixOlderThanAsync(MinioPhotoStorageService.CheckInPrefix, DateTime.UtcNow);

        Assert.Empty(sent.Requests);
    }

    // ─── the check-in survives every kind of storage failure ────────────────────────────────────────

    public enum Failure { Unconfigured, InvalidEndpoint, WrongCredentials, Unreachable }

    /// <summary>A store that fails the given way, and the local mock it may talk to (none for a switched-off store).</summary>
    private static async Task<(IPhotoStorageService Store, MockS3? Mock)> FailingStore(Failure failure)
    {
        switch (failure)
        {
            case Failure.Unconfigured:
                return (Scoped(Services(new MinioOptions())), null);
            case Failure.InvalidEndpoint:
                return (Scoped(Services(Configured("https://acct.r2.example.test"))), null);
            case Failure.WrongCredentials:
                var mock = new MockS3 { Answer = _ => MockS3.Forbidden };
                return (Scoped(Services(Configured($"127.0.0.1:{mock.Port}"))), mock);
            default:
                var closedPort = await MockS3.ClosedPortAsync();
                return (Scoped(Services(Configured($"127.0.0.1:{closedPort}"))), null);
        }

        static IPhotoStorageService Scoped(ServiceProvider sp) => sp.CreateScope().ServiceProvider.GetRequiredService<IPhotoStorageService>();
    }

    [Theory]
    [InlineData(Failure.Unconfigured)]
    [InlineData(Failure.InvalidEndpoint)]
    [InlineData(Failure.WrongCredentials)]
    [InlineData(Failure.Unreachable)]
    public async Task A_photo_that_cannot_be_stored_leaves_the_check_in_recorded_and_waiting_for_a_retry(Failure failure)
    {
        var sent = OutboundHttp.Record();
        using var s = new Store(qrless: false, withReference: false);
        var (recordId, pendingId) = QueuedCheckIn(s, FaceMatchStatus.NotChecked);
        var (store, mock) = await FailingStore(failure);
        await using var _ = mock;

        await Worker(s, store).ProcessAsync(TenantId, pendingId, CancellationToken.None);

        await using var db = s.Context();
        var record = db.AttendanceRecords.AsNoTracking().Single(r => r.Id == recordId);
        Assert.Equal(new DateTime(2026, 10, 5, 5, 0, 0, DateTimeKind.Utc), record.CheckInAtUtc); // the check-in is untouched
        Assert.Null(record.CheckInPhotoKey);                                                      // and claims no photo
        var pending = db.PendingPhotoUploads.AsNoTracking().Single(p => p.Id == pendingId);      // the photo waits for a retry
        Assert.Equal(1, pending.Attempts);
        Assert.True(pending.NextAttemptUtc > DateTime.UtcNow);
        AssertOnlyLoopback(sent, failure, mock);
    }

    [Fact]
    public async Task A_photo_lost_for_good_takes_its_successful_face_verdict_with_it_but_never_the_check_in()
    {
        using var s = new Store(qrless: true, withReference: true);
        var (recordId, pendingId) = QueuedCheckIn(s, FaceMatchStatus.Ok, score: 97, attempts: PhotoUploadWorker.MaxAttempts - 1);
        var (store, _) = await FailingStore(Failure.Unconfigured);

        await Worker(s, store).ProcessAsync(TenantId, pendingId, CancellationToken.None);

        await using var db = s.Context();
        var record = db.AttendanceRecords.AsNoTracking().Single(r => r.Id == recordId);
        Assert.Equal(FaceMatchStatus.Error, record.FaceMatchStatus);
        Assert.Null(record.FaceMatchScore);
        Assert.Null(record.CheckInPhotoKey);
        Assert.Equal(new DateTime(2026, 10, 5, 5, 0, 0, DateTimeKind.Utc), record.CheckInAtUtc);
        Assert.Empty(db.PendingPhotoUploads.AsNoTracking());
    }

    [Fact]
    public async Task A_photo_lost_for_good_keeps_a_flag_it_raised()
    {
        using var s = new Store(qrless: true, withReference: true);
        var (recordId, pendingId) = QueuedCheckIn(s, FaceMatchStatus.Mismatch, score: 31, attempts: PhotoUploadWorker.MaxAttempts - 1);
        var (store, _) = await FailingStore(Failure.Unconfigured);

        await Worker(s, store).ProcessAsync(TenantId, pendingId, CancellationToken.None);

        await using var db = s.Context();
        Assert.Equal(FaceMatchStatus.Mismatch, db.AttendanceRecords.AsNoTracking().Single(r => r.Id == recordId).FaceMatchStatus);
    }

    [Theory]
    [InlineData(Failure.Unconfigured)]
    [InlineData(Failure.InvalidEndpoint)]
    [InlineData(Failure.WrongCredentials)]
    [InlineData(Failure.Unreachable)]
    public async Task A_qrless_check_in_whose_reference_cannot_be_read_is_recorded_without_a_successful_face_verdict(Failure failure)
    {
        var sent = OutboundHttp.Record();
        using var s = new Store(qrless: true, withReference: true);
        var (store, mock) = await FailingStore(failure);
        await using var _ = mock;
        var face = new AlwaysMatchingFace();

        var result = await Scanner(s, store, face).Scan(new ScanRequest(null, "device-fp-1", Lat, Lng, PhotoBase64: Selfie));

        var ok = Assert.IsType<OkObjectResult>(result);                                  // the check-in is recorded
        var record = s.Db.AttendanceRecords.AsNoTracking().Single();
        Assert.NotNull(record.CheckInAtUtc);
        Assert.Equal(0, face.Compares);                                                      // nothing was compared
        // Stored: no verdict — left to the upload worker, which cannot store the photo either, so never «confirmed».
        Assert.Equal(FaceMatchStatus.NotChecked, record.FaceMatchStatus);
        // Shown on the phone: «could not check». An unreachable store may also outlast the request's face budget,
        // and then the screen shows no verdict at all — either way, not a confirmation.
        var shown = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value)).RootElement.GetProperty("faceMatch").GetString();
        if (failure == Failure.Unreachable)
            Assert.Contains(shown, new[] { "Error", null });
        else
            Assert.Equal("Error", shown);
        AssertOnlyLoopback(sent, failure, mock);
    }

    // ─── a configured store talks to exactly its endpoint ───────────────────────────────────────────

    [Theory]
    [InlineData("auto")] // Cloudflare R2
    [InlineData("")]     // MinIO: no region — and still no region lookup anywhere else
    public async Task A_configured_store_sends_signed_requests_to_its_own_endpoint_and_nowhere_else(string region)
    {
        var sent = OutboundHttp.Record();
        await using var mock = new MockS3 { Answer = r => r.Method == "GET" ? (200, "image/jpeg", FakeJpeg) : MockS3.Stored };
        var options = Configured($"127.0.0.1:{mock.Port}");
        options.Region = region;
        using var sp = Services(options);
        var store = sp.CreateScope().ServiceProvider.GetRequiredService<IPhotoStorageService>();

        var key = await store.UploadCheckInPhotoAsync(Guid.NewGuid(), Guid.NewGuid(), FakeJpeg);
        var bytes = await store.GetBytesAsync(key);
        var url = await store.GetPresignedUrlAsync(key);

        Assert.Equal(FakeJpeg, bytes);
        Assert.Equal("127.0.0.1", new Uri(url).Host);                     // a view link points at the store, too
        var put = Assert.Single(mock.Requests, r => r.Method == "PUT");
        Assert.StartsWith("/qrlog-test-photos/checkins/", put.Target);
        Assert.Equal($"127.0.0.1:{mock.Port}", put.Host);
        Assert.True(put.Signed, "the upload carries the configured key's signature");
        Assert.Equal(FakeJpeg.Length, put.BodyLength);
        // The recorder saw the SDK's own traffic (so it is not blind) — and all of it went to the mock.
        Assert.Equal(2, sent.Requests.Count);
        Assert.All(sent.Requests, u => Assert.Equal($"127.0.0.1:{mock.Port}", $"{u.Host}:{u.Port}"));
    }

    // ─── the log and the watchdog ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_switched_off_store_is_reported_as_an_error_with_the_watchdog_marker_and_the_reason()
    {
        var logger = new ListLogger<PhotoStorageStatusReporter>();
        var reporter = new PhotoStorageStatusReporter(PhotoStorageStatus.From(new MinioOptions()), logger);

        await RunUntilItHasSpokenAsync(reporter, logger);

        var line = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains(PhotoStorageStatus.DisabledMarker, line.Message);
        Assert.Contains("Storage:Minio:Endpoint is empty", line.Message);
        Assert.True(PhotoStorageStatusReporter.RemindEvery < TimeSpan.FromMinutes(15), "the watchdog reads a 15-minute window");
    }

    [Fact]
    public async Task A_configured_store_raises_no_alarm()
    {
        var logger = new ListLogger<PhotoStorageStatusReporter>();
        var reporter = new PhotoStorageStatusReporter(PhotoStorageStatus.From(Configured("127.0.0.1:9000")), logger);

        await RunUntilItHasSpokenAsync(reporter, logger);

        Assert.Contains(logger.Lines, l => l.Level == LogLevel.Information && l.Message == "Photo storage: configured");
        Assert.DoesNotContain(logger.Lines, l => l.Level >= LogLevel.Warning || l.Message.Contains(PhotoStorageStatus.DisabledMarker));
    }

    /// <summary>
    /// Since .NET 10 a BackgroundService's ExecuteAsync starts on the thread pool, not inside StartAsync — so stopping it
    /// straight after starting can cancel it before it ran at all. Wait for its first line, then stop it.
    /// </summary>
    private static async Task RunUntilItHasSpokenAsync(PhotoStorageStatusReporter reporter, ListLogger<PhotoStorageStatusReporter> logger)
    {
        await reporter.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (logger.Lines.IsEmpty && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await reporter.StopAsync(CancellationToken.None);
    }

    // ─── helpers ────────────────────────────────────────────────────────────────────────────────────

    private static void AssertOnlyLoopback(OutboundHttp sent, Failure failure, MockS3? mock)
    {
        switch (failure)
        {
            case Failure.Unconfigured or Failure.InvalidEndpoint:
                Assert.Empty(sent.Requests);                                  // switched off: not one request
                break;
            default:
                Assert.NotEmpty(sent.Requests);                               // it tried — the local endpoint only
                Assert.All(sent.Requests, u => Assert.Equal("127.0.0.1", u.Host));
                break;
        }
        if (failure == Failure.WrongCredentials)
            Assert.All(mock!.Requests, r => Assert.True(r.Signed));
    }

    private sealed class Store : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"failclosed-{Guid.NewGuid()}";
        public Guid Branch { get; } = Guid.NewGuid();
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public AppDbContext Db { get; }

        public Store(bool qrless, bool withReference)
        {
            Db = Context();
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = Branch, TenantId = TenantId, Name = "Filial", Latitude = Lat, Longitude = Lng,
                RadiusMeters = 150, ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true, QrlessCheckIn = qrless,
            });
            Db.Employees.Add(new Employee
            {
                Id = EmployeeId, TenantId = TenantId, FullName = "Sınaq İşçi", LocationId = Branch, Role = EmployeeRole.Employee,
                IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1),
                ReferencePhotoKey = withReference ? $"reference/{EmployeeId}.jpg" : null,
            });
            Db.SaveChanges();
        }

        public AppDbContext Context()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            return new AppDbContext(Options, tenant);
        }

        public DbContextOptions<AppDbContext> Options => new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root).Options;

        public void Dispose() => Db.Dispose();
    }

    private static (Guid RecordId, Guid PendingId) QueuedCheckIn(Store s, FaceMatchStatus verdict, int? score = null, int attempts = 0)
    {
        using var db = s.Context();
        var record = new AttendanceRecord
        {
            TenantId = TenantId, EmployeeId = s.EmployeeId, LocationId = s.Branch, AttendanceDate = new DateOnly(2026, 10, 5),
            CheckInAtUtc = new DateTime(2026, 10, 5, 5, 0, 0, DateTimeKind.Utc), Status = AttendanceStatus.OnTime,
            FaceMatchStatus = verdict, FaceMatchScore = score,
        };
        var pending = new PendingPhotoUpload
        {
            TenantId = TenantId, RecordId = record.Id, EmployeeId = s.EmployeeId, Bytes = FakeJpeg,
            NextAttemptUtc = DateTime.UtcNow.AddSeconds(-1), Attempts = attempts,
        };
        db.AttendanceRecords.Add(record);
        db.PendingPhotoUploads.Add(pending);
        db.SaveChanges();
        return (record.Id, pending.Id);
    }

    private static PhotoUploadWorker Worker(Store s, IPhotoStorageService storage)
    {
        var options = s.Options;
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped(sp => new AppDbContext(options, sp.GetRequiredService<ITenantContext>()));
        services.AddSingleton(storage);
        return new PhotoUploadWorker(new PhotoUploadQueue(), new NoFaceQueue(),
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<PhotoUploadWorker>.Instance);
    }

    private static readonly string Selfie = "data:image/jpeg;base64," + Convert.ToBase64String(FakeJpeg);

    private static AttendanceController Scanner(Store s, IPhotoStorageService storage, IFaceMatchService face) =>
        new(s.Db, new QrTokenService(Options.Create(new QrTokenOptions { Secret = "test-secret-fail-closed", TtlSeconds = 300 })),
            new AttendanceQueryService(s.Db), storage, new NoFaceQueue(), new PhotoUploadQueue(), face,
            new DeviceBindingOptions { AutoBind = true }, new AppOptions { TimeZone = "Asia/Baku" },
            new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", s.EmployeeId.ToString())], "test")),
                },
            },
        };

    /// <summary>A face service that would confirm anybody — so a confirmation can only be absent because nothing was compared.</summary>
    private sealed class AlwaysMatchingFace : IFaceMatchService
    {
        public int Compares { get; private set; }
        public bool Enabled => true;

        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
        {
            Compares++;
            return Task.FromResult(new FaceMatchOutcome(99, 1, FaceMatchStatus.Ok));
        }

        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(1);
    }

    private sealed class NoFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue((logLevel, formatter(state, exception)));
    }

    /// <summary>
    /// Every HTTP request this process sends on the calling test's async flow, from System.Net.Http's own diagnostic
    /// events — they fire inside HttpClient's handler chain, so the AWS SDK's private HttpClient is seen like any other.
    /// Scoped by an AsyncLocal, so tests running in parallel do not see each other's traffic.
    /// </summary>
    private sealed class OutboundHttp
    {
        private static readonly AsyncLocal<OutboundHttp?> Current = new();
        private static int _installed;
        private readonly ConcurrentDictionary<HttpRequestMessage, Uri> _seen = new(ReferenceEqualityComparer.Instance);

        public IReadOnlyCollection<Uri> Requests => _seen.Values.ToList();

        public static OutboundHttp Record()
        {
            if (Interlocked.Exchange(ref _installed, 1) == 0)
                DiagnosticListener.AllListeners.Subscribe(new ListenerObserver());
            var recorder = new OutboundHttp();
            Current.Value = recorder;
            return recorder;
        }

        private sealed class ListenerObserver : IObserver<DiagnosticListener>
        {
            public void OnNext(DiagnosticListener listener)
            {
                if (listener.Name == "HttpHandlerDiagnosticListener")
                    listener.Subscribe(new EventObserver(), (Func<string, object?, object?, bool>)((_, _, _) => true));
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }
        }

        private sealed class EventObserver : IObserver<KeyValuePair<string, object?>>
        {
            public void OnNext(KeyValuePair<string, object?> e)
            {
                if (e.Key is not ("System.Net.Http.HttpRequestOut.Start" or "System.Net.Http.Request"))
                    return;
                if (e.Value?.GetType().GetProperty("Request")?.GetValue(e.Value) is HttpRequestMessage { RequestUri: { } uri } request)
                    Current.Value?._seen.TryAdd(request, uri);
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }
        }
    }

    /// <summary>
    /// A local stand-in for an S3-compatible store: plain HTTP/1.1 on 127.0.0.1, one request per connection, answering
    /// whatever <see cref="Answer"/> says and remembering what it was asked.
    /// </summary>
    private sealed class MockS3 : IAsyncDisposable
    {
        public static readonly (int, string, byte[]) Stored = (200, "application/xml", []);
        public static readonly (int, string, byte[]) Forbidden = (403, "application/xml", Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>InvalidAccessKeyId</Code>"
            + "<Message>The access key ID you provided does not exist in our records.</Message></Error>"));

        public sealed record Seen(string Method, string Target, string Host, bool Signed, int BodyLength);

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;

        public MockS3()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAsync();
        }

        public int Port { get; }
        public Func<Seen, (int Status, string ContentType, byte[] Body)> Answer { get; init; } = _ => Stored;
        public ConcurrentQueue<Seen> Requests { get; } = new();

        /// <summary>A port nothing listens on: bound once to be sure it was free, then released.</summary>
        public static Task<int> ClosedPortAsync()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return Task.FromResult(port);
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            var head = await ReadHeadAsync(stream);
            if (head is null)
                return;
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            var headers = lines.Skip(1).Where(l => l.Contains(':'))
                .Select(l => (Name: l[..l.IndexOf(':')].Trim(), Value: l[(l.IndexOf(':') + 1)..].Trim()))
                .GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);

            if (headers.TryGetValue("Expect", out var expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"));
            var length = headers.TryGetValue("Content-Length", out var cl) ? int.Parse(cl) : 0;
            var body = new byte[length];
            await stream.ReadExactlyAsync(body);

            var seen = new Seen(parts[0], parts[1], headers.GetValueOrDefault("Host") ?? "",
                headers.GetValueOrDefault("Authorization")?.StartsWith("AWS4-HMAC-SHA256", StringComparison.Ordinal) == true, length);
            Requests.Enqueue(seen);

            var (status, contentType, answer) = Answer(seen);
            var reason = status switch { 200 => "OK", 403 => "Forbidden", _ => "Error" };
            // The SDK checks a GET's body against its ETag (the MD5 of the object), so the mock tells the truth.
            var etag = Convert.ToHexStringLower(MD5.HashData(answer.Length > 0 ? answer : body));
            var response = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {answer.Length}\r\n"
                + $"ETag: \"{etag}\"\r\nx-amz-request-id: mock\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            await stream.WriteAsync(answer);
            await stream.FlushAsync();
        }

        private static async Task<string?> ReadHeadAsync(NetworkStream stream)
        {
            var buffer = new List<byte>();
            var one = new byte[1];
            while (buffer.Count < 64 * 1024)
            {
                if (await stream.ReadAsync(one) == 0)
                    return null;
                buffer.Add(one[0]);
                if (buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n' && buffer[^2] == '\r' && buffer[^1] == '\n')
                    return Encoding.ASCII.GetString(buffer.ToArray(), 0, buffer.Count - 4);
            }
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _accepting; } catch { /* stopping */ }
            _stop.Dispose();
        }
    }
}
