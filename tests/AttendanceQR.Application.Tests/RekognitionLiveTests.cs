using Amazon;
using Amazon.Rekognition;
using Amazon.Runtime;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>Runs only against a real AWS account, on purpose and by hand: QRLOG_AWS_KEYS_CSV names the access-key CSV the AWS
/// console hands out (read here, never printed), QRLOG_AWS_TEST_IMAGES a folder with faceA.jpg, faceA-selfie.jpg (the same
/// face, smaller and cropped like the app's selfie), faceB.jpg (somebody else), pair.jpg (both) and noface.png. Synthetic
/// faces of people who do not exist — never an employee's photo. QRLOG_AWS_REGION picks the region (us-east-1).
/// Each run makes about 11 paid calls (~$0.01). Skipped everywhere else, CI included.</summary>
public sealed class AwsFactAttribute : FactAttribute
{
    public AwsFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QRLOG_AWS_KEYS_CSV"))
            || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QRLOG_AWS_TEST_IMAGES")))
            Skip = "Live AWS Rekognition test: set QRLOG_AWS_KEYS_CSV and QRLOG_AWS_TEST_IMAGES to run it.";
    }
}

/// <summary>
/// Faza 1.1, P0: face matching moved to a new AWS account. These check, against the real service and through QRLog's own
/// code, that the two calls production makes give the verdicts production records, and that «PIN-i unutdum» with a selfie
/// — dead since 28.11, when the old account's key stopped being accepted — resets for the right face and only for it.
/// </summary>
public class RekognitionLiveTests
{
    private static string Images => Environment.GetEnvironmentVariable("QRLOG_AWS_TEST_IMAGES")!;
    private static byte[] Image(string name) => File.ReadAllBytes(Path.Combine(Images, name));

    private static RekognitionFaceMatchService LiveService()
    {
        var cells = File.ReadAllLines(Environment.GetEnvironmentVariable("QRLOG_AWS_KEYS_CSV")!)
            .Where(l => l.Trim().Length > 0).Last().Split(',');
        var options = new RekognitionOptions
        {
            AccessKey = cells[0].Trim(),
            SecretKey = cells[1].Trim(),
            Region = Environment.GetEnvironmentVariable("QRLOG_AWS_REGION") is { Length: > 0 } r ? r : "us-east-1",
        };
        // The client exactly as Program.cs builds it.
        var client = new AmazonRekognitionClient(new BasicAWSCredentials(options.AccessKey, options.SecretKey), new AmazonRekognitionConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region),
            Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
            MaxErrorRetry = options.MaxErrorRetry,
        });
        return new RekognitionFaceMatchService(client, Options.Create(options), NullLogger<RekognitionFaceMatchService>.Instance, new FaceMatchCircuit());
    }

    [AwsFact]
    public async Task The_two_calls_production_makes_give_the_verdicts_it_records()
    {
        var face = LiveService();

        Assert.Equal(1, await face.DetectFaceCountAsync(Image("faceA.jpg")));
        Assert.Equal(0, await face.DetectFaceCountAsync(Image("noface.png")));

        var same = await face.CompareAsync(Image("faceA.jpg"), Image("faceA-selfie.jpg"));
        Assert.Equal(FaceMatchStatus.Ok, same.Status);
        Assert.True(same.Score >= 95, $"same face scored {same.Score}");

        Assert.Equal(FaceMatchStatus.Mismatch, (await face.CompareAsync(Image("faceA.jpg"), Image("faceB.jpg"))).Status);
        Assert.Equal(FaceMatchStatus.MultiFace, (await face.CompareAsync(Image("faceA.jpg"), Image("pair.jpg"))).Status);
        Assert.Equal(FaceMatchStatus.NoFace, (await face.CompareAsync(Image("faceA.jpg"), Image("noface.png"))).Status);
    }

    [AwsFact]
    public async Task Pin_recovery_by_selfie_resets_for_the_same_face_and_refuses_another()
    {
        using (var right = new PinHarness(LiveService()))
        {
            var ok = Assert.IsType<OkObjectResult>(await right.Controller().ForgotPinVerify(
                new ForgotPinVerifyRequest(PinHarness.Phone, PinHarness.Fingerprint, Convert.ToBase64String(Image("faceA-selfie.jpg")))));
            Assert.Equal(true, ok.Value!.GetType().GetProperty("verified")!.GetValue(ok.Value));
            Assert.NotEqual("hashed:1234", right.PasswordHash());
        }
        using (var wrong = new PinHarness(LiveService()))
        {
            var refused = Assert.IsType<OkObjectResult>(await wrong.Controller().ForgotPinVerify(
                new ForgotPinVerifyRequest(PinHarness.Phone, PinHarness.Fingerprint, Convert.ToBase64String(Image("faceB.jpg")))));
            Assert.Equal(false, refused.Value!.GetType().GetProperty("verified")!.GetValue(refused.Value));
            Assert.Equal("hashed:1234", wrong.PasswordHash());
        }
    }

    /// <summary>One company, one activated employee with a bound phone and a reference photo (face A), on a company
    /// subdomain — the ordinary «PIN-i unutdum» path, with the real face service.</summary>
    private sealed class PinHarness : IDisposable
    {
        public const string Phone = "501234567";
        public const string Fingerprint = "live-device";
        private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-0000000000a5");
        private readonly string _name = $"live-pin-{Guid.NewGuid()}";
        private readonly Guid _employee = Guid.NewGuid();
        private readonly IFaceMatchService _face;
        private readonly List<AppDbContext> _contexts = [];

        public PinHarness(IFaceMatchService face)
        {
            _face = face;
            using var db = Context();
            db.Tenants.Add(new Tenant { Id = Tenant, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            db.Employees.Add(new Employee
            {
                Id = _employee, TenantId = Tenant, FullName = "Sınaq İşçi", PhoneNumber = Phone, Role = EmployeeRole.Employee,
                LocationId = Guid.NewGuid(), IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "hashed:1234",
                ReferencePhotoKey = "ref/face-a.jpg",
            });
            db.DeviceBindings.Add(new DeviceBinding { EmployeeId = _employee, TenantId = Tenant, DeviceFingerprint = Fingerprint, IsActive = true });
            db.SaveChanges();
        }

        private AppDbContext Context()
        {
            var tenant = new TenantContext();
            tenant.Resolve(Tenant);
            return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options, tenant);
        }

        public AuthController Controller()
        {
            var tenant = new TenantContext();
            tenant.Resolve(Tenant);
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options, tenant);
            _contexts.Add(db);
            return new AuthController(db, tenant, new Hasher(), new Jwt(), new NoLockout(), new ReferenceIsFaceA(), _face,
                new NoPush(), new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
        }

        public string? PasswordHash()
        {
            using var db = Context();
            return db.Employees.AsNoTracking().Single(e => e.Id == _employee).PasswordHash;
        }

        public void Dispose()
        {
            foreach (var db in _contexts)
                db.Dispose();
        }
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

    private sealed class ReferenceIsFaceA : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Image("faceA.jpg"));
        public Task DeleteByPrefixOlderThanAsync(string p, DateTime o, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoPush : IPushNotifier
    {
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> employeeIds, string title, string body, string? url, CancellationToken ct = default)
            => Task.FromResult(0);
    }
}
