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
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Faza 1.1 review, N3: «PIN-i unutdum» with a selfie allows five face misses per account in 30 minutes. An AWS failure is
/// not a miss — and with the face-match circuit an outage answers Error at once, so charging Error would lock everybody
/// who tried during an outage out of the self-service reset for half an hour after AWS came back.
/// </summary>
public class PinRecoveryAwsErrorTests
{
    private const string Phone = "501234567";
    private const string Fingerprint = "device-1";
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-0000000000a7");

    private sealed class SwitchableFace : IFaceMatchService
    {
        public FaceMatchOutcome Next { get; set; } = new(0, 0, FaceMatchStatus.Error);
        public bool Enabled => true;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default) => Task.FromResult(Next);
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(1);
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _name = $"pin-aws-error-{Guid.NewGuid()}";
        private readonly Guid _employee = Guid.NewGuid();
        private readonly IMemoryCache _cache = new MemoryCache(new MemoryCacheOptions());
        private readonly List<AppDbContext> _contexts = [];
        public SwitchableFace Face { get; } = new();

        public Harness()
        {
            using var db = Context();
            db.Tenants.Add(new Tenant { Id = Tenant, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            db.Employees.Add(new Employee
            {
                Id = _employee, TenantId = Tenant, FullName = "Sınaq", PhoneNumber = Phone, Role = EmployeeRole.Employee,
                LocationId = Guid.NewGuid(), IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "hashed:1234",
                ReferencePhotoKey = "ref/x.jpg",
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

        public async Task<bool> VerifyAsync()
        {
            var tenant = new TenantContext();
            tenant.Resolve(Tenant);
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options, tenant);
            _contexts.Add(db);
            var auth = new AuthController(db, tenant, new Hasher(), new Jwt(), new NoLockout(), new Photos(), Face, new NoPush(),
                _cache, NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
            var ok = Assert.IsType<OkObjectResult>(await auth.ForgotPinVerify(
                new ForgotPinVerifyRequest(Phone, Fingerprint, Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }))));
            return (bool)ok.Value!.GetType().GetProperty("verified")!.GetValue(ok.Value)!;
        }

        public void Dispose()
        {
            foreach (var db in _contexts)
                db.Dispose();
        }
    }

    [Fact]
    public async Task Tries_during_an_aws_outage_do_not_use_up_the_persons_attempts()
    {
        using var h = new Harness();
        h.Face.Next = new FaceMatchOutcome(0, 0, FaceMatchStatus.Error);
        for (var i = 0; i < 8; i++)
            Assert.False(await h.VerifyAsync());

        h.Face.Next = new FaceMatchOutcome(99, 1, FaceMatchStatus.Ok);   // AWS is back
        Assert.True(await h.VerifyAsync());
    }

    [Fact]
    public async Task Real_misses_still_use_up_the_attempts()
    {
        // The control: five genuine mismatches close the self-service path for the window, as before.
        using var h = new Harness();
        h.Face.Next = new FaceMatchOutcome(40, 1, FaceMatchStatus.Mismatch);
        for (var i = 0; i < 5; i++)
            Assert.False(await h.VerifyAsync());

        h.Face.Next = new FaceMatchOutcome(99, 1, FaceMatchStatus.Ok);
        Assert.False(await h.VerifyAsync());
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

    private sealed class Photos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(new byte[] { 1, 2, 3 });
        public Task DeleteByPrefixOlderThanAsync(string p, DateTime o, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoPush : IPushNotifier
    {
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> employeeIds, string title, string body, string? url, CancellationToken ct = default)
            => Task.FromResult(0);
    }
}
