using System.Security.Claims;
using System.Threading.Channels;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Every way a reference photo is set — the activation selfie, the first-login selfie, the first good check-in —
/// under one rule (SEC-020, see ReferencePhoto): a real image, exactly one face while face matching is on, and set
/// only while the account has none at the moment of writing. A copy that is not kept is deleted, and a reference an
/// admin clears goes from the bucket too.
///
/// The race itself — many writers truly at once — is proved on PostgreSQL (Postgres/ReferencePhotoOncePgTests). Here
/// the order is forced instead: another writer lands while this one is uploading.
///
/// And the onboarding of a new employee while AWS is down end to end: activation and first login still work, no
/// unchecked picture becomes the reference, and the reference arrives from the first good check-in once AWS is back.
/// </summary>
public class ReferencePhotoOnceTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000005f3");

    private static readonly byte[] JpegBytes = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
    private static readonly string Jpeg = "data:image/jpeg;base64," + Convert.ToBase64String(JpegBytes);
    private static readonly string NotAnImage = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

    // ─── stubs ──────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Storage as production now does it: a fresh object per reference upload. Records what was uploaded and
    /// deleted, and can let «another writer» land while an upload is in flight.</summary>
    private sealed class KeyedStore : IPhotoStorageService
    {
        private int _n;
        public List<string> ReferenceUploads { get; } = [];
        public List<string> Deleted { get; } = [];
        public Func<Task>? DuringReferenceUpload { get; set; }

        public async Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default)
        {
            if (DuringReferenceUpload is { } land)
            {
                DuringReferenceUpload = null;
                await land();
            }
            var key = $"reference/{e}/{Interlocked.Increment(ref _n)}.jpg";
            ReferenceUploads.Add(key);
            return key;
        }

        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
        {
            Deleted.AddRange(keys);
            return Task.FromResult(keys.Count);
        }

        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult($"checkins/{r}.jpg");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("avatars/a.jpg");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("fieldwork/f.jpg");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>Face matching that can be switched on, off, or «down» (AWS failing: -1 for every question).</summary>
    private sealed class SwitchFace : IFaceMatchService
    {
        public bool On { get; set; } = true;
        public bool Down { get; set; }
        public int Faces { get; set; } = 1;
        public int Detections { get; private set; }
        public bool Enabled => On;

        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, Down ? FaceMatchStatus.Error : FaceMatchStatus.Ok));

        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default)
        {
            Detections++;
            return Task.FromResult(!On || Down ? -1 : Faces);
        }
    }

    private sealed class StubHasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class StubJwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token:" + employee.Id;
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
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> ids, string title, string body, string? url, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class NoFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    /// <summary>The face-comparison queue, remembering which check-ins were sent to be compared.</summary>
    private sealed class CapturingFaceQueue : IFaceMatchQueue
    {
        public List<Guid> Records { get; } = [];
        public void Enqueue(Guid tenantId, Guid recordId) => Records.Add(recordId);
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    // ─── one company, one branch, one new employee ──────────────────────────────────────────────────

    private sealed class World : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"reference-once-{Guid.NewGuid()}";
        private readonly List<AppDbContext> _contexts = [];

        public Guid Branch { get; } = Guid.NewGuid();
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public Guid AdminId { get; } = Guid.NewGuid();
        public KeyedStore Store { get; } = new();
        public SwitchFace Face { get; } = new();
        public CapturingFaceQueue Compared { get; } = new();
        public string ActivationLink { get; }

        /// <param name="activated">false: a link-invited employee who has not activated yet (the token is in
        /// <see cref="ActivationLink"/>). true: an activated account on a temporary PIN (bulk import, admin reset).</param>
        public World(bool activated)
        {
            var (token, hash) = ActivationToken.Create(EmployeeId);
            ActivationLink = token;
            using var seed = Context();
            seed.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            seed.Locations.Add(new Location
            {
                Id = Branch, TenantId = TenantId, Name = "Filial", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            seed.Employees.Add(new Employee
            {
                Id = AdminId, TenantId = TenantId, FullName = "Admin", Role = EmployeeRole.Admin, LocationId = Branch,
                IsActive = true, ActivatedAtUtc = DateTime.UtcNow.AddMonths(-3), PasswordHash = "hashed:7391",
            });
            seed.Employees.Add(new Employee
            {
                Id = EmployeeId, TenantId = TenantId, FullName = "Yeni İşçi", Role = EmployeeRole.Employee, LocationId = Branch,
                IsActive = true,
                ActivatedAtUtc = activated ? DateTime.UtcNow.AddMinutes(-5) : null,
                PasswordHash = activated ? "hashed:5190" : string.Empty,   // required column; empty until activation
                MustChangePin = activated,
                InvitationTokenHash = activated ? null : hash,
                InvitationExpiresUtc = activated ? null : DateTime.UtcNow.AddDays(3),
            });
            seed.SaveChanges();
        }

        public DbContextOptions<AppDbContext> Options =>
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root).Options;

        public AppDbContext Context()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            var db = new AppDbContext(Options, tenant);
            _contexts.Add(db);
            return db;
        }

        private static ControllerContext As(Guid? who, EmployeeRole role = EmployeeRole.Employee) => new()
        {
            HttpContext = who is null
                ? new DefaultHttpContext()
                : new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", who.Value.ToString()), new Claim("role", role.ToString())], "test")),
                },
        };

        public AuthController Auth(Guid? signedIn = null)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            var db = new AppDbContext(Options, tenant);
            _contexts.Add(db);
            return new AuthController(db, tenant, new StubHasher(), new StubJwt(), new NoLockout(), Store, Face,
                new NoPush(), new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthController>.Instance)
            { ControllerContext = As(signedIn) };
        }

        public AttendanceController Attendance()
        {
            var db = Context();
            return new AttendanceController(
                db, new QrTokenService(Microsoft.Extensions.Options.Options.Create(new QrTokenOptions { Secret = "reference-once-tests-secret-key", TtlSeconds = 300 })),
                new AttendanceQueryService(db), Store, new NoFaceQueue(), new PhotoUploadQueue(), Face,
                new DeviceBindingOptions(), new AppOptions { TimeZone = "Asia/Baku" },
                new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance)
            { ControllerContext = As(EmployeeId) };
        }

        public AdminController Admin() => new(
            Context(), Microsoft.Extensions.Options.Options.Create(new InvitationOptions()), new PasswordHasher(),
            new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions())),
            new AppOptions { TimeZone = "Asia/Baku" }, Store, NullLogger<AdminController>.Instance)
        { ControllerContext = As(AdminId, EmployeeRole.Admin) };

        /// <summary>A check-in with its selfie queued, then run through the photo worker once.</summary>
        public async Task<Guid> CheckInAndProcessAsync(DateOnly day, byte[]? photo = null)
        {
            Guid recordId, pendingId;
            using (var db = Context())
            {
                var record = new AttendanceRecord
                {
                    TenantId = TenantId, EmployeeId = EmployeeId, LocationId = Branch, AttendanceDate = day,
                    CheckInAtUtc = day.ToDateTime(new TimeOnly(5, 0), DateTimeKind.Utc), Status = AttendanceStatus.OnTime,
                };
                var pending = new PendingPhotoUpload
                {
                    TenantId = TenantId, RecordId = record.Id, EmployeeId = EmployeeId, Bytes = photo ?? JpegBytes,
                    NextAttemptUtc = DateTime.UtcNow.AddSeconds(-1),
                };
                db.AttendanceRecords.Add(record);
                db.PendingPhotoUploads.Add(pending);
                db.SaveChanges();
                (recordId, pendingId) = (record.Id, pending.Id);
            }

            var options = Options;
            var services = new ServiceCollection();
            services.AddScoped<ITenantContext, TenantContext>();
            services.AddScoped(sp => new AppDbContext(options, sp.GetRequiredService<ITenantContext>()));
            services.AddSingleton<IPhotoStorageService>(Store);
            services.AddSingleton<IFaceMatchService>(Face);
            var worker = new PhotoUploadWorker(new PhotoUploadQueue(), Compared,
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<PhotoUploadWorker>.Instance);
            await worker.ProcessAsync(TenantId, pendingId, CancellationToken.None);
            return recordId;
        }

        public Employee Row()
        {
            using var db = Context();
            return db.Employees.AsNoTracking().Single(e => e.Id == EmployeeId);
        }

        /// <summary>Another writer setting the reference through a context of its own.</summary>
        public Func<Task> OtherWriterSets(string key) => async () =>
        {
            await using var other = Context();
            var row = await other.Employees.SingleAsync(e => e.Id == EmployeeId);
            row.ReferencePhotoKey = key;
            row.ReferencePhotoTakenAtUtc = DateTime.UtcNow;
            await other.SaveChangesAsync();
        };

        public void Dispose()
        {
            foreach (var c in _contexts) c.Dispose();
        }
    }

    private static Task<IActionResult> Activate(World w, string? selfie) =>
        w.Auth().Activate(new ActivateRequest(w.ActivationLink, "4826", "phone-1", "Telefon", selfie));

    private static string Error(IActionResult result)
    {
        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        return (string)obj.Value!.GetType().GetProperty("error")!.GetValue(obj.Value)!;
    }

    // ─── 2. the activation selfie follows the same rule ─────────────────────────────────────────────

    [Fact]
    public async Task An_activation_selfie_with_one_face_becomes_the_reference()
    {
        using var w = new World(activated: false);

        Assert.IsType<OkObjectResult>(await Activate(w, Jpeg));

        var row = w.Row();
        Assert.NotNull(row.ActivatedAtUtc);
        Assert.Equal(Assert.Single(w.Store.ReferenceUploads), row.ReferencePhotoKey);
        Assert.Equal(1, w.Face.Detections);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task An_activation_selfie_with_no_face_or_a_crowd_activates_but_is_not_kept(int faces)
    {
        using var w = new World(activated: false);
        w.Face.Faces = faces;

        Assert.IsType<OkObjectResult>(await Activate(w, Jpeg));

        var row = w.Row();
        Assert.NotNull(row.ActivatedAtUtc);          // the person is in — the selfie never blocks activation
        Assert.Null(row.ReferencePhotoKey);
        Assert.Empty(w.Store.ReferenceUploads);      // judged before anything is uploaded
    }

    [Fact]
    public async Task An_activation_selfie_that_is_not_a_picture_activates_but_is_not_kept()
    {
        using var w = new World(activated: false);
        w.Face.On = false;   // even with nothing to ask, the bytes must be a picture

        Assert.IsType<OkObjectResult>(await Activate(w, NotAnImage));

        Assert.NotNull(w.Row().ActivatedAtUtc);
        Assert.Null(w.Row().ReferencePhotoKey);
        Assert.Empty(w.Store.ReferenceUploads);
    }

    [Fact]
    public async Task With_face_matching_switched_off_an_activation_picture_is_kept_without_asking()
    {
        using var w = new World(activated: false);
        w.Face.On = false;

        Assert.IsType<OkObjectResult>(await Activate(w, Jpeg));

        Assert.NotNull(w.Row().ReferencePhotoKey);
        Assert.Equal(0, w.Face.Detections);
    }

    // ─── 1. one writer wins; the loser changes nothing and leaves nothing behind ─────────────────────

    [Fact]
    public async Task A_first_login_selfie_that_loses_to_another_writer_is_refused_and_its_copy_deleted()
    {
        using var w = new World(activated: true);
        w.Store.DuringReferenceUpload = w.OtherWriterSets("reference/other-writer.jpg");

        var result = await w.Attendance().SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg));

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal("ReferenceAlreadySet", Error(result));
        Assert.Equal("reference/other-writer.jpg", w.Row().ReferencePhotoKey);           // the winner is untouched
        Assert.Equal(w.Store.ReferenceUploads, w.Store.Deleted);                         // the loser's copy is gone
    }

    [Fact]
    public async Task A_check_in_seed_that_loses_to_the_first_login_selfie_does_not_replace_it()
    {
        using var w = new World(activated: true);
        w.Store.DuringReferenceUpload = w.OtherWriterSets("reference/first-login.jpg");

        var recordId = await w.CheckInAndProcessAsync(new DateOnly(2026, 12, 8));

        Assert.Equal("reference/first-login.jpg", w.Row().ReferencePhotoKey);
        Assert.Equal(w.Store.ReferenceUploads, w.Store.Deleted);
        // A reference exists after all, so this check-in is compared with it instead of standing as «no reference».
        using var db = w.Context();
        Assert.Equal(FaceMatchStatus.NotChecked, db.AttendanceRecords.AsNoTracking().Single(r => r.Id == recordId).FaceMatchStatus);
        Assert.Contains(recordId, w.Compared.Records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_in_photo_that_is_not_a_picture_never_becomes_the_reference(bool faceMatchingOn)
    {
        // With face matching switched off nothing else would stop it; as a reference it would turn every later
        // check-in into an error once matching is on. With it on, it is refused before a paid detection is spent.
        using var w = new World(activated: true);
        w.Face.On = faceMatchingOn;

        await w.CheckInAndProcessAsync(new DateOnly(2026, 12, 8), photo: [1, 2, 3, 4, 5, 6, 7, 8]);

        Assert.Null(w.Row().ReferencePhotoKey);
        Assert.Empty(w.Store.ReferenceUploads);
        Assert.Equal(0, w.Face.Detections);

        await w.CheckInAndProcessAsync(new DateOnly(2026, 12, 9));   // a real picture next time seeds it
        Assert.NotNull(w.Row().ReferencePhotoKey);
    }

    [Fact]
    public async Task Resetting_the_reference_deletes_the_cleared_picture_and_lets_a_new_one_be_set_once()
    {
        using var w = new World(activated: true);
        Assert.IsType<OkObjectResult>(await w.Attendance().SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg)));
        var first = w.Row().ReferencePhotoKey!;

        Assert.IsType<OkObjectResult>(await w.Admin().ResetReferencePhoto(w.EmployeeId, new ReferenceResetRequest("Səhv üz")));

        Assert.Null(w.Row().ReferencePhotoKey);
        Assert.Contains(first, w.Store.Deleted);         // no face nobody uses stays in the bucket
        Assert.IsType<OkObjectResult>(await w.Attendance().SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg)));
        Assert.NotEqual(first, w.Row().ReferencePhotoKey);
        Assert.IsType<ConflictObjectResult>(await w.Attendance().SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg)));
    }

    [Fact]
    public async Task Resetting_everyones_reference_deletes_every_cleared_picture()
    {
        using var w = new World(activated: true);
        Assert.IsType<OkObjectResult>(await w.Attendance().SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg)));
        var key = w.Row().ReferencePhotoKey!;

        Assert.IsType<OkObjectResult>(
            await w.Admin().ResetAllReferencePhotos(new ReferenceResetAllRequest("Quraşdırmada admin üzü", ExpectedCount: 1)));

        Assert.Null(w.Row().ReferencePhotoKey);
        Assert.Contains(key, w.Store.Deleted);
    }

    // ─── 4. a new employee while AWS is down, start to finish ───────────────────────────────────────

    [Fact]
    public async Task Invited_by_link_while_AWS_is_down_activation_works_and_the_reference_comes_from_the_first_good_check_in()
    {
        using var w = new World(activated: false);
        w.Face.Down = true;

        // Activation with a selfie: the person gets in; the selfie cannot be checked, so it is not kept.
        var activated = Assert.IsType<OkObjectResult>(await Activate(w, Jpeg));
        Assert.NotNull(activated.Value!.GetType().GetProperty("token")!.GetValue(activated.Value));
        Assert.Null(w.Row().ReferencePhotoKey);

        // A check-in while AWS is still down: recorded, but its selfie does not become the reference either.
        var first = await w.CheckInAndProcessAsync(new DateOnly(2026, 12, 8));
        Assert.Null(w.Row().ReferencePhotoKey);
        using (var db = w.Context())
            Assert.Equal("checkins/" + first + ".jpg", db.AttendanceRecords.AsNoTracking().Single(r => r.Id == first).CheckInPhotoKey);

        // AWS back: the next good check-in seeds it, once.
        w.Face.Down = false;
        await w.CheckInAndProcessAsync(new DateOnly(2026, 12, 9));
        var seeded = w.Row().ReferencePhotoKey;
        Assert.NotNull(seeded);

        // From then on it is fixed: the person cannot replace it themselves.
        Assert.IsType<ConflictObjectResult>(await w.Attendance().SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg)));
        await w.CheckInAndProcessAsync(new DateOnly(2026, 12, 10));
        Assert.Equal(seeded, w.Row().ReferencePhotoKey);
    }

    [Fact]
    public async Task On_a_temporary_PIN_while_AWS_is_down_first_login_works_and_the_selfie_waits_for_a_good_check_in()
    {
        using var w = new World(activated: true);
        w.Face.Down = true;

        // First login: the PIN is set and the client is told to take the reference selfie.
        var set = Assert.IsType<OkObjectResult>(await w.Auth(signedIn: w.EmployeeId).SetInitialPin(new SetInitialPinRequest("4826")));
        Assert.True((bool)set.Value!.GetType().GetProperty("needsReferencePhoto")!.GetValue(set.Value)!);
        Assert.False(w.Row().MustChangePin);

        // The selfie cannot be checked: 503, which the screen treats as «skip», and nothing is kept.
        var selfie = await w.Attendance().SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<ObjectResult>(selfie).StatusCode);
        Assert.Equal("FaceCheckUnavailable", Error(selfie));
        Assert.Null(w.Row().ReferencePhotoKey);
        Assert.Empty(w.Store.ReferenceUploads);

        // AWS back: the first good check-in seeds it.
        w.Face.Down = false;
        await w.CheckInAndProcessAsync(new DateOnly(2026, 12, 8));
        Assert.NotNull(w.Row().ReferencePhotoKey);
    }
}
