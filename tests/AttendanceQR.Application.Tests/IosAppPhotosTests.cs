using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// A photo from the iPhone app is stored for the manager and does not go to the face service while its owner has not
/// agreed to that (owner's decision, 25.12.2026; what an agreement and a refusal change is in
/// <see cref="FaceConsentTests"/>). Nobody here has answered: not when it arrives, not from a queue, not from the sweep that finds «lost» comparisons ten minutes
/// later, not from a bulk re-check, and not a day later as somebody's reference photo.
///
/// Every test runs the same steps from the web as well: there the service IS asked, so a zero here means the rule held
/// and not that the test never got as far as the service. The service is a fake that counts; nothing reaches AWS.
/// </summary>
public class IosAppPhotosTests
{
    internal const string IPhone = "capacitor://localhost";
    internal const string Web = "https://app.qrlog.az";
    private const double Lat = 40.4093, Lng = 49.8671;
    internal static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-00000000105a");

    /// <summary>09:00 in Baku, 16.09.2026 — the anchor the exit selfie's tests use.</summary>
    private static readonly DateTime Anchor = new(2026, 9, 16, 5, 0, 0, DateTimeKind.Utc);

    internal static readonly byte[] SelfieBytes = [0xFF, 0xD8, 0xFF, .. Enumerable.Repeat((byte)0x5A, 4000), 0xFF, 0xD9];
    internal static readonly string Selfie = "data:image/jpeg;base64," + Convert.ToBase64String(SelfieBytes);

    // ---- the check-in ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_check_in_selfie_is_stored_and_never_shown_to_the_face_service(bool qrless, bool reference)
    {
        using var w = new World(qrless, reference);

        var answer = await w.ScanAsync(IPhone, Selfie);
        await w.UploadAsync();
        await w.MatchQueuedAsync();

        Assert.Equal("CheckIn", Field(answer, "action"));
        Assert.Equal(true, Field(answer, "photoStored"));
        Assert.Equal(qrless ? "Skipped" : null, Field(answer, "faceMatch"));
        Assert.Equal(0, w.Face.Asked);
        var day = w.Day();
        Assert.Equal(FaceMatchStatus.Skipped, day.FaceMatchStatus);
        Assert.Null(day.FaceMatchScore);
        Assert.Equal(SelfieBytes, await w.Photos.GetBytesAsync(day.CheckInPhotoKey!));   // there for the manager
        Assert.Equal(reference ? World.Reference : null, w.Person().ReferencePhotoKey);     // and nobody's reference
        Assert.Empty(w.Read(db => db.PendingPhotoUploads.ToList()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_same_check_in_from_the_web_is_compared_as_before(bool qrless, bool reference)
    {
        using var w = new World(qrless, reference);

        await w.ScanAsync(Web, Selfie);
        await w.UploadAsync();
        await w.MatchQueuedAsync();

        Assert.True(w.Face.Asked > 0);
        Assert.Equal(reference ? FaceMatchStatus.Ok : FaceMatchStatus.NoReference, w.Day().FaceMatchStatus);
        Assert.NotNull(w.Person().ReferencePhotoKey);
    }

    [Theory]
    [InlineData("capacitor://localhost", true)]
    [InlineData("CAPACITOR://LOCALHOST", true)]
    [InlineData("https://app.qrlog.az", false)]     // the web, and the Android app
    [InlineData("https://localhost", false)]
    [InlineData("https://capacitor.example", false)]
    [InlineData("null", false)]
    [InlineData(null, false)]
    public async Task Only_the_iphone_apps_own_origin_counts(string? origin, bool skipped)
    {
        using var w = new World(qrless: false, reference: true);
        await w.ScanAsync(origin, Selfie);
        Assert.Equal(skipped ? FaceMatchStatus.Skipped : FaceMatchStatus.NotChecked, w.Day().FaceMatchStatus);
    }

    [Theory]
    [InlineData(IPhone, 0)]
    [InlineData(Web, 1)]
    public async Task The_sweep_for_lost_comparisons_leaves_it_alone(string origin, int found)
    {
        using var w = new World(qrless: false, reference: true);
        await w.ScanAsync(origin, Selfie);
        await w.UploadAsync();
        Assert.Equal(found == 1, w.Matches.Reader.TryPeek(out _));     // the iPhone's is not even queued
        while (w.Matches.Reader.TryRead(out _)) { }                    // and the web's is lost, as a restart loses it

        var lost = await w.ReadAsync(db =>
            FaceMatchRecovery.LostAsync(db, DateTime.UtcNow.AddMinutes(11), FaceMatchRecovery.MaxPerSweep, CancellationToken.None));

        Assert.Equal(found, lost.Count);
    }

    [Fact]
    public async Task Queued_by_anything_at_all_it_still_does_not_pass()
    {
        using var w = new World(qrless: false, reference: true);
        await w.ScanAsync(IPhone, Selfie);
        await w.UploadAsync();

        w.Matches.Enqueue(Tenant, w.Day().Id);
        await w.MatchQueuedAsync();

        Assert.Equal(0, w.Face.Asked);
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().FaceMatchStatus);
    }

    [Theory]
    [InlineData(IPhone, 0)]
    [InlineData(Web, 1)]
    public async Task The_owners_bulk_recheck_does_not_queue_it(string origin, int queued)
    {
        using var w = new World(qrless: false, reference: true);
        await w.ScanAsync(origin, Selfie);
        await w.UploadAsync();
        while (w.Matches.Reader.TryRead(out _)) { }

        var answer = await w.Admin().RecheckFaces(Options.Create(new RekognitionOptions { BulkRecheckEnabled = true }));

        Assert.Equal(queued, Field(answer, "queued"));
        var inQueue = 0;
        while (w.Matches.Reader.TryRead(out _)) inQueue++;
        Assert.Equal(queued, inQueue);
    }

    [Theory]
    [InlineData(null)]                                    // the camera gave nothing
    [InlineData("data:image/jpeg;base64,@@@")]            // nothing that can be kept
    public async Task With_no_photo_the_arrival_stands_and_nothing_is_said_about_a_comparison(string? photo)
    {
        using var w = new World(qrless: true, reference: true);

        var answer = await w.ScanAsync(IPhone, photo);

        Assert.Equal("CheckIn", Field(answer, "action"));
        Assert.Equal(false, Field(answer, "photoStored"));
        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().FaceMatchStatus);
        Assert.Equal(0, w.Face.Asked);
    }

    [Fact]
    public async Task A_photo_lost_for_good_is_not_shown_as_one_that_was_kept_and_not_compared()
    {
        using var w = new World(qrless: false, reference: true);
        await w.ScanAsync(IPhone, Selfie);
        w.Change(db => db.PendingPhotoUploads.Single().Attempts = PhotoUploadWorker.MaxAttempts - 1);
        w.Photos.FailUploads = true;

        await w.UploadAsync();

        Assert.Null(w.Day().CheckInPhotoKey);
        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().FaceMatchStatus);
        Assert.NotNull(w.Day().CheckInAtUtc);
        Assert.Equal(0, w.Face.Asked);
    }

    [Fact]
    public async Task A_photo_the_database_refused_leaves_an_arrival_with_no_photo_and_nothing_said_of_one()
    {
        using var w = new World(qrless: true, reference: true) { RefusePhotos = true };

        var answer = await w.ScanAsync(IPhone, Selfie);

        Assert.Equal("CheckIn", Field(answer, "action"));
        Assert.Equal(false, Field(answer, "photoStored"));
        Assert.Equal("NotChecked", Field(answer, "faceMatch"));
        Assert.NotNull(w.Day().CheckInAtUtc);
        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().FaceMatchStatus);
        Assert.Equal(0, w.Face.Asked);
    }

    [Theory]
    [InlineData(IPhone, -1, 0)]
    [InlineData(Web, 1, 1)]
    public async Task Is_there_a_face_is_not_asked_of_it_either(string origin, int faces, int asked)
    {
        using var w = new World(qrless: false, reference: true);
        Assert.Equal(faces, Field(await w.Scanner(origin).PhotoCheck(new ReferencePhotoRequest(Selfie)), "faces"));
        Assert.Equal(asked, w.Face.Asked);
    }

    // ---- the check-out ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(IPhone, FaceMatchStatus.Skipped, 0)]
    [InlineData(Web, FaceMatchStatus.Ok, 1)]
    public async Task An_exit_selfie_is_stored_and_never_compared(string origin, FaceMatchStatus verdict, int asked)
    {
        using var w = new World(qrless: false, reference: true, exitCheck: true);
        await w.AtWorkAsync();

        var answer = await w.ScanAsync(origin, Selfie);
        await w.SweepExitsAsync();
        await w.SweepExitsAsync();

        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Equal(true, Field(answer, "exitPhotoStored"));
        Assert.Equal(asked, w.Face.Asked);
        var day = w.Day();
        Assert.Equal(verdict, day.CheckOutFaceMatchStatus);
        Assert.Null(day.CheckOutPhotoMissing);
        Assert.Equal(SelfieBytes, await w.Photos.GetBytesAsync(day.CheckOutPhotoKey!));
        Assert.Empty(w.Read(db => db.PendingCheckOutPhotos.ToList()));
    }

    [Fact]
    public async Task A_missing_exit_selfie_is_missing_with_its_reason_as_on_any_phone()
    {
        using var w = new World(qrless: false, reference: true, exitCheck: true);
        await w.AtWorkAsync();

        await w.ScanAsync(IPhone, null, "denied");

        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().CheckOutFaceMatchStatus);
        Assert.Equal(ExitPhotoMissing.Denied, w.Day().CheckOutPhotoMissing);
    }

    [Fact]
    public async Task An_exit_selfie_the_database_refused_reads_as_missing()
    {
        using var w = new World(qrless: false, reference: true, exitCheck: true);
        await w.AtWorkAsync();
        w.RefusePhotos = true;

        var answer = await w.ScanAsync(IPhone, Selfie);

        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Equal(false, Field(answer, "exitPhotoStored"));
        Assert.NotNull(w.Day().CheckOutAtUtc);
        Assert.Equal(ExitPhotoMissing.NotStored, w.Day().CheckOutPhotoMissing);
        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().CheckOutFaceMatchStatus);
    }

    [Fact]
    public async Task An_exit_selfie_that_never_reached_storage_reads_as_missing()
    {
        using var w = new World(qrless: false, reference: true, exitCheck: true);
        await w.AtWorkAsync();
        await w.ScanAsync(IPhone, Selfie);
        w.Change(db => db.PendingCheckOutPhotos.Single().Attempts = CheckOutPhotoCheck.MaxUploadAttempts - 1);
        w.Photos.FailUploads = true;

        await w.SweepExitsAsync();

        Assert.Equal(ExitPhotoMissing.UploadFailed, w.Day().CheckOutPhotoMissing);
        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().CheckOutFaceMatchStatus);
    }

    // ---- the reference photo and the PIN -----------------------------------------------------------------------------

    [Theory]
    [InlineData(IPhone, false)]
    [InlineData(Web, true)]
    public async Task No_reference_photo_is_taken_from_it(string origin, bool taken)
    {
        using var w = new World(qrless: false, reference: false);
        Assert.IsType<OkObjectResult>(await w.Scanner(origin).SetMyReferencePhoto(new ReferencePhotoRequest(Selfie)));
        Assert.Equal(taken, w.Person().ReferencePhotoKey is not null);
        Assert.Equal(taken, w.Photos.Keys.Count > 0);
    }

    [Theory]
    [InlineData(IPhone, false)]
    [InlineData(Web, true)]
    public async Task A_first_pin_set_in_it_does_not_ask_for_one(string origin, bool asks)
    {
        using var w = new World(qrless: false, reference: false);
        w.Change(db => db.Employees.Single().MustChangePin = true);

        var answer = await w.Auth(origin).SetInitialPin(new SetInitialPinRequest("8471"));

        Assert.Equal(asks, Field(answer, "needsReferencePhoto"));
        Assert.False(w.Person().MustChangePin);
    }

    [Theory]
    [InlineData(IPhone, false)]
    [InlineData(Web, true)]
    public async Task An_activation_selfie_does_not_become_one(string origin, bool taken)
    {
        using var w = new World(qrless: false, reference: false);
        var (token, hash) = ActivationToken.Create(w.PersonId);
        w.Change(db =>
        {
            var e = db.Employees.Single();
            (e.ActivatedAtUtc, e.InvitationTokenHash, e.InvitationExpiresUtc) = (null, hash, DateTime.UtcNow.AddDays(1));
        });

        Assert.IsType<OkObjectResult>(await w.Auth(origin).Activate(new ActivateRequest(token, "8471", "device-fp-1", null, Selfie)));

        Assert.NotNull(w.Person().ActivatedAtUtc);
        Assert.Equal(taken, w.Person().ReferencePhotoKey is not null);
    }

    [Theory]
    [InlineData(IPhone, false, 0)]
    [InlineData(Web, true, 1)]
    public async Task A_forgotten_pin_is_never_given_back_by_a_face_from_it(string origin, bool verified, int asked)
    {
        using var w = new World(qrless: false, reference: true);
        w.Change(db => db.DeviceBindings.Add(new DeviceBinding
        {
            TenantId = Tenant, EmployeeId = w.PersonId, DeviceFingerprint = "device-fp-1", IsActive = true,
        }));

        var answer = await w.Auth(origin).ForgotPinVerify(new ForgotPinVerifyRequest(World.Phone, "device-fp-1", Selfie));

        Assert.Equal(verified, Field(answer, "verified"));
        Assert.Equal(asked, w.Face.Asked);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    internal static object? Field(IActionResult result, string name) =>
        Assert.IsType<OkObjectResult>(result).Value!.GetType().GetProperty(name)?.GetValue(((OkObjectResult)result).Value);

    /// <summary>A face service that knows everybody, and counts every question it is asked — a comparison or a count.</summary>
    internal sealed class CountingFace : IFaceMatchService
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);
        public bool Enabled => true;

        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult(new FaceMatchOutcome(99, 1, FaceMatchStatus.Ok));
        }

        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult(1);
        }
    }

    /// <summary>One company, one employee, and the real path a photo takes: the scan, the upload worker, the match worker
    /// and the exit sweep, over one store.</summary>
    internal sealed class World : IDisposable
    {
        public const string Reference = "reference/known.jpg";
        public const string Phone = "501234567";

        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"ios-photos-{Guid.NewGuid()}";
        private readonly QrTokenService _qr =
            new(Options.Create(new QrTokenOptions { Secret = "test-secret-key-for-ios-photo-tests", TtlSeconds = 300 }));
        private readonly Guid _branch = Guid.NewGuid();
        private readonly List<AppDbContext> _open = [];
        private readonly bool _qrless;

        public Guid PersonId { get; } = Guid.NewGuid();
        public CountingFace Face { get; } = new();
        public SiteVisitTests.MemoryPhotos Photos { get; } = new();
        public FaceMatchQueue Matches { get; } = new();
        /// <summary>The database takes everything but a photo.</summary>
        public bool RefusePhotos { get; set; }

        public World(bool qrless, bool reference, bool exitCheck = false)
        {
            _qrless = qrless;
            Change(db =>
            {
                db.Tenants.Add(new Tenant
                {
                    Id = Tenant, Name = "T", Slug = "t", DisplayName = "T", IsActive = true,
                    EnabledFeatures = exitCheck ? TenantFeatures.ExitFaceCheck : null,
                });
                db.Locations.Add(new Location
                {
                    Id = _branch, TenantId = Tenant, Name = "Filial", Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
                    ShiftStart = new TimeOnly(0, 0), ShiftEnd = new TimeOnly(23, 59), LateThresholdMinutes = 15,
                    WorkDaysMask = 127, QrVersion = 1, IsActive = true, QrlessCheckIn = qrless,
                });
                db.Employees.Add(new Employee
                {
                    Id = PersonId, TenantId = Tenant, FullName = "Sınaq İşçi", LocationId = _branch, Role = EmployeeRole.Employee,
                    PhoneNumber = Phone, IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1),
                    ReferencePhotoKey = reference ? Photos.Put(Reference) : null,
                });
            });
        }

        private DbContextOptions<AppDbContext> Store =>
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root)
                .ConfigureWarnings(c => c.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;

        private AppDbContext Open()
        {
            var tenant = new TenantContext();
            tenant.Resolve(Tenant);
            return new AppDbContext(RefusePhotos
                ? new DbContextOptionsBuilder<AppDbContext>(Store).AddInterceptors(new NoPhotoSaves()).Options
                : Store, tenant);
        }

        private AppDbContext Kept()
        {
            var db = Open();
            _open.Add(db);
            return db;
        }

        public void Change(Action<AppDbContext> change)
        {
            using var db = Open();
            change(db);
            db.SaveChanges();
        }

        public T Read<T>(Func<AppDbContext, T> read)
        {
            using var db = Open();
            return read(db);
        }

        public async Task<T> ReadAsync<T>(Func<AppDbContext, Task<T>> read)
        {
            await using var db = Open();
            return await read(db);
        }

        /// <summary>The answer as it stands in the database, without the endpoint's own work (the reference stays).</summary>
        public void Consent(bool? agreed, int text = FaceConsent.CurrentText) => Change(db =>
        {
            var e = db.Employees.Single(p => p.Id == PersonId);
            (e.FaceConsentAgreed, e.FaceConsentTextVersion) = (agreed, agreed is null ? null : text);
        });

        /// <summary>The answer as the app gives it.</summary>
        public Task<IActionResult> AnswerAsync(string origin, bool? agree, int text = FaceConsent.CurrentText) =>
            Scanner(origin).AnswerFaceConsent(new FaceConsentRequest(agree, text));

        public List<AuditLog> Answers() =>
            Read(db => db.AuditLogs.AsNoTracking().Where(a => a.EventType == AuditEventType.FaceConsentAnswered).ToList());

        public void BindPhone() => Change(db => db.DeviceBindings.Add(new DeviceBinding
        {
            TenantId = Tenant, EmployeeId = PersonId, DeviceFingerprint = "device-fp-1", IsActive = true,
        }));

        /// <summary>Everything that happens to a check-in's photo after the scan.</summary>
        public async Task RunAllAsync()
        {
            await UploadAsync();
            await MatchQueuedAsync();
        }

        public AttendanceRecord Day() => Read(db => db.AttendanceRecords.AsNoTracking().Single());

        public Employee Person() => Read(db => db.Employees.AsNoTracking().Single(e => e.Id == PersonId));

        private ControllerContext From(string? origin, string role = "Employee", Guid? who = null)
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", (who ?? PersonId).ToString()), new Claim("role", role)], "test")),
            };
            if (origin is not null)
                http.Request.Headers.Origin = origin;
            return new ControllerContext { HttpContext = http };
        }

        public AttendanceController Scanner(string? origin)
        {
            var db = Kept();
            return new AttendanceController(
                db, _qr, new AttendanceQueryService(db), Photos, Matches, new PhotoUploadQueue(), Face,
                new DeviceBindingOptions { AutoBind = true }, new AppOptions { TimeZone = "Asia/Baku" },
                new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance, clock: new Morning())
            { ControllerContext = From(origin) };
        }

        public Task<IActionResult> ScanAsync(string? origin, string? photo, string? missing = null) =>
            Scanner(origin).Scan(new ScanRequest(
                _qrless ? null : _qr.Generate(_branch, 1), "device-fp-1", Lat, Lng, PhotoBase64: photo, PhotoMissingReason: missing));

        /// <summary>Checked in, without a photo, long enough ago to check out.</summary>
        public async Task AtWorkAsync()
        {
            Assert.Equal("CheckIn", Field(await ScanAsync(Web, null), "action"));
            Change(db => db.AttendanceRecords.Single().CheckInAtUtc = Anchor.AddHours(-8));
        }

        /// <summary>A day already worked and closed, 04:00–08:00: the next scan is kept for the manager to decide.</summary>
        public void WorkedAlready() => Change(db =>
        {
            var branch = db.Locations.Single();
            (branch.ShiftStart, branch.ShiftEnd) = (new TimeOnly(4, 0), new TimeOnly(8, 0));
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                TenantId = Tenant, EmployeeId = PersonId, LocationId = _branch, AttendanceDate = DateOnly.FromDateTime(Anchor),
                CheckInAtUtc = Anchor.AddHours(-5), CheckOutAtUtc = Anchor.AddHours(-1), Status = AttendanceStatus.OnTime,
            });
        });

        /// <summary>«Yeni blok»: the manager makes the kept scan a stretch of its own, from their own browser.</summary>
        public async Task<Guid> MakeItAStretchAsync()
        {
            var manager = Guid.NewGuid();
            Change(db => db.Employees.Add(new Employee
            {
                Id = manager, TenantId = Tenant, FullName = "Rəhbər", LocationId = _branch, Role = EmployeeRole.Admin,
                IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1),
            }));
            var desk = Admin();
            desk.ControllerContext = From(Web, "Admin", manager);
            Assert.IsType<OkObjectResult>(await desk.KeptScanDecision(Read(db => db.KeptScans.Single().Id),
                new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, Anchor.AddHours(1), "Əlavə iş, 10:00-dək")));
            return Read(db => db.KeptScans.Single().ResultRecordId!.Value);
        }

        public AuthController Auth(string origin)
        {
            var tenant = new TenantContext();
            tenant.Resolve(Tenant);
            return new AuthController(Kept(), tenant, new Hasher(), new Jwt(), new NoLockout(), Photos, Face, new NoPush(),
                new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthController>.Instance)
            { ControllerContext = From(origin) };
        }

        public AdminAttendanceController Admin() =>
            new(Kept(), new NoSummary(), Matches, Photos, NullLogger<AdminAttendanceController>.Instance,
                new AppOptions { TimeZone = "Asia/Baku" })
            { ControllerContext = From(Web, "Admin") };

        private ServiceProvider Services()
        {
            var services = new ServiceCollection();
            services.AddScoped<TenantContext>();
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
            services.AddScoped(sp => new AppDbContext(Store, sp.GetRequiredService<ITenantContext>()));
            services.AddSingleton<IFaceMatchService>(Face);
            services.AddSingleton<IPhotoStorageService>(Photos);
            return services.BuildServiceProvider();
        }

        /// <summary>The upload worker, over every photo that waits — as the host runs it.</summary>
        public async Task UploadAsync()
        {
            await using var services = Services();
            var worker = new PhotoUploadWorker(new PhotoUploadQueue(), Matches,
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<PhotoUploadWorker>.Instance);
            foreach (var id in Read(db => db.PendingPhotoUploads.Select(p => p.Id).ToList()))
                await worker.ProcessAsync(Tenant, id, CancellationToken.None);
        }

        /// <summary>The match worker, over everything queued. It reads its queue in order, so a record of the web's put in
        /// last and judged says that everything before it has been through.</summary>
        public async Task MatchQueuedAsync()
        {
            var last = new AttendanceRecord
            {
                TenantId = Tenant, EmployeeId = Guid.NewGuid(), LocationId = _branch, AttendanceDate = new DateOnly(2020, 1, 1),
                CheckInPhotoKey = Photos.Put("checkins/last.jpg"),
            };
            Change(db => db.AttendanceRecords.Add(last));
            Matches.Enqueue(Tenant, last.Id);

            await using var services = Services();
            using var worker = new FaceMatchWorker(Matches, services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<FaceMatchWorker>.Instance);
            await worker.StartAsync(CancellationToken.None);
            var until = DateTime.UtcNow.AddSeconds(20);
            while (Read(db => db.AttendanceRecords.Single(r => r.Id == last.Id).FaceMatchStatus) == FaceMatchStatus.NotChecked)
            {
                Assert.True(DateTime.UtcNow < until, "the match worker did not get through its queue");
                await Task.Delay(10);
            }
            await worker.StopAsync(CancellationToken.None);
            Change(db => db.AttendanceRecords.Remove(db.AttendanceRecords.Single(r => r.Id == last.Id)));
        }

        public async Task SweepExitsAsync()
        {
            await using var services = Services();
            await new CheckOutPhotoWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CheckOutPhotoWorker>.Instance)
                .SweepAsync(CancellationToken.None);
        }

        public void Dispose()
        {
            foreach (var db in _open)
                db.Dispose();
        }
    }

    private sealed class NoPhotoSaves : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var added = eventData.Context!.ChangeTracker.Entries().Where(e => e.State == EntityState.Added);
            if (added.Any(e => e.Entity is PendingPhotoUpload or PendingCheckOutPhoto))
                throw new DbUpdateException("simulated: the database refused the photo");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Morning : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Anchor, TimeSpan.Zero);
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class Jwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid impersonatedBy, bool readOnly = false) => "imp";
    }

    private sealed class NoLockout : ILoginLockoutStore
    {
        public int LockoutMinutes => 15;
        public bool IsLockedOut(string key) => false;
        public int RecordFailure(string key) => 1;
        public void RecordSuccess(string key) { }
    }

    private sealed class NoPush : IPushNotifier
    {
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> employeeIds, string title, string body, string? url = null, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }
}
