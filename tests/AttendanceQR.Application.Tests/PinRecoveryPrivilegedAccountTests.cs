using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Self-service PIN recovery (forgot-pin/verify) resets ordinary employees only (full audit 06.12.2026,
/// SEC-001 and SEC-004; these are the audit's reproductions turned round to assert the fixed behaviour).
///
/// The path proves identity with two factors — a bound device's fingerprint and a selfie that matches the
/// reference photo — and both used to be readable by somebody with power over the account: the device list
/// printed every fingerprint to an admin, and to a manager for their branch; the reference photo is on the
/// attendance screen. So a branch manager could take over a company admin who clocks in at their branch,
/// and a company admin could take over a platform operator, whose console governs every company. It was
/// dormant only because face matching has been down since 28.11.2026: the first working AWS key would
/// have opened it.
///
/// The face matcher here is faked to answer the way Rekognition answers for the same person (Ok, 99–100),
/// which is the condition under which the path was exploitable.
/// </summary>
public class PinRecoveryPrivilegedAccountTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000005e1");
    private static readonly Guid Branch = Guid.Parse("00000000-0000-0000-0000-0000000005b1");
    private static readonly byte[] ReferenceBytes = { 0xFF, 0xD8, 0xFF, 0xE1, 0x0A, 0x0B, 0x0C };
    private static readonly string LiveSelfie = Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02 });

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

    /// <summary>Rekognition as it answers for the same person — and a count of how often it was asked.</summary>
    private sealed class SamePersonFace : IFaceMatchService
    {
        public int Compares { get; private set; }
        public bool Enabled => true;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
        {
            Compares++;
            return Task.FromResult(new FaceMatchOutcome(100, 1, FaceMatchStatus.Ok));
        }
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(1);
    }

    private sealed class ReferenceStore : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("https://r2/" + key);
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(ReferenceBytes.ToArray());
        public Task DeleteByPrefixOlderThanAsync(string p, DateTime o, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoPush : IPushNotifier
    {
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> ids, string title, string body, string? url, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    /// <summary>One company with an operator row, an admin, a manager and two workers at one branch — every
    /// account with a reference photo and an active bound phone, which is what anyone who signs in with a
    /// selfie has.</summary>
    private sealed class World : IDisposable
    {
        private readonly string _db = $"pin-recovery-privileged-{Guid.NewGuid()}";
        private readonly List<AppDbContext> _contexts = [];

        public Guid OperatorId { get; } = Guid.NewGuid();
        public Guid AdminId { get; } = Guid.NewGuid();
        public Guid ManagerId { get; } = Guid.NewGuid();
        public Guid WorkerId { get; } = Guid.NewGuid();
        public Guid HelperId { get; } = Guid.NewGuid();   // a plain Employee holding an access role

        public SamePersonFace Face { get; } = new();
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public AppOptions Options { get; }

        public World()
        {
            Options = new AppOptions { SuperAdminEmployeeIds = OperatorId.ToString() };
            using var seed = Context();
            seed.Tenants.Add(new Tenant { Id = TenantId, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            seed.ManagedLocations.Add(new ManagedLocation { EmployeeId = ManagerId, LocationId = Branch, TenantId = TenantId });
            Add(seed, OperatorId, EmployeeRole.Admin);
            Add(seed, AdminId, EmployeeRole.Admin);
            Add(seed, ManagerId, EmployeeRole.Manager);
            Add(seed, WorkerId, EmployeeRole.Employee);
            Add(seed, HelperId, EmployeeRole.Employee);
            seed.RoleAssignments.Add(new RoleAssignment
            {
                TenantId = TenantId, EmployeeId = HelperId, AccessRoleId = Guid.NewGuid(), Scope = AccessScopeType.Company,
            });
            seed.SaveChanges();
        }

        public static string Phone(Guid id) => "55" + Math.Abs(id.GetHashCode() % 10_000_000).ToString("D7");
        public static string Fingerprint(Guid id) => "device-" + id.ToString("N");

        private static void Add(AppDbContext db, Guid id, EmployeeRole role)
        {
            db.Employees.Add(new Employee
            {
                Id = id, TenantId = TenantId, FullName = role + " " + id.ToString("N")[..4], Role = role,
                LocationId = Branch, PhoneNumber = Phone(id), IsActive = true, ActivatedAtUtc = DateTime.UtcNow,
                PasswordHash = "hashed:4826", ReferencePhotoKey = $"ref/{id}.jpg",
            });
            db.DeviceBindings.Add(new DeviceBinding
            {
                TenantId = TenantId, EmployeeId = id, DeviceFingerprint = Fingerprint(id), DeviceLabel = "Telefon", IsActive = true,
            });
        }

        public AppDbContext Context()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_db).Options, tenant);
            _contexts.Add(db);
            return db;
        }

        /// <summary>The controller as a company subdomain reaches it (tenant resolved by the host) — or, with
        /// <paramref name="appShell"/>, as the single-URL app reaches it: no tenant until the account names one.</summary>
        public AuthController Auth(bool appShell = false)
        {
            var tenant = new TenantContext();
            if (!appShell)
                tenant.Resolve(TenantId);
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_db).Options, tenant);
            _contexts.Add(db);
            return new AuthController(db, tenant, new StubHasher(), new StubJwt(), new NoLockout(), new ReferenceStore(),
                Face, new NoPush(), Cache, NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
        }

        public AdminDeviceBindingController DevicesAs(Guid who, EmployeeRole role) => new(Context())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
                },
            },
        };

        public async Task<(bool Verified, string? Pin)> VerifyAsync(Guid target, string? photo = null, bool appShell = false)
        {
            var result = await Auth(appShell).ForgotPinVerify(
                new ForgotPinVerifyRequest(Phone(target), Fingerprint(target), photo ?? LiveSelfie), Options);
            var ok = Assert.IsType<OkObjectResult>(result);
            var verified = (bool)ok.Value!.GetType().GetProperty("verified")!.GetValue(ok.Value)!;
            var pin = ok.Value.GetType().GetProperty("pin")?.GetValue(ok.Value) as string;
            return (verified, pin);
        }

        public Employee Row(Guid id)
        {
            using var db = Context();
            return db.Employees.AsNoTracking().Single(e => e.Id == id);
        }

        public bool SelfServiceResetLogged(Guid id)
        {
            using var db = Context();
            return db.AuditLogs.AsNoTracking().Any(a => a.EmployeeId == id && a.EventType == AuditEventType.PinResetSelfService);
        }

        public void Dispose()
        {
            foreach (var c in _contexts) c.Dispose();
        }
    }

    private static void AssertUntouched(World w, Guid id)
    {
        var row = w.Row(id);
        Assert.Equal("hashed:4826", row.PasswordHash);   // the credential did not move
        Assert.False(row.MustChangePin);
        Assert.False(w.SelfServiceResetLogged(id));
    }

    // --- SEC-001: the platform operator ----------------------------------------------------------------

    [Fact]
    public async Task An_operator_is_never_reset_by_a_selfie_even_with_both_factors_right()
    {
        using var w = new World();

        var (verified, pin) = await w.VerifyAsync(w.OperatorId);

        Assert.False(verified);
        Assert.Null(pin);
        AssertUntouched(w, w.OperatorId);
        Assert.Equal(0, w.Face.Compares);   // refused before any face comparison is paid for
    }

    [Fact]
    public async Task An_operator_whose_row_is_a_plain_employee_is_refused_too()
    {
        // The allowlist decides on its own — not the row's role, which says nothing about the console.
        using var w = new World();
        using (var db = w.Context())
        {
            var row = db.Employees.Single(e => e.Id == w.OperatorId);
            row.Role = EmployeeRole.Employee;
            db.SaveChanges();
        }

        var (verified, _) = await w.VerifyAsync(w.OperatorId);

        Assert.False(verified);
        AssertUntouched(w, w.OperatorId);
    }

    [Fact]
    public async Task After_a_refused_attempt_the_operator_still_signs_in_with_their_own_PIN()
    {
        // The whole SEC-001 chain ended at operator-login with the minted PIN. Now nothing is minted, and
        // the operator's own PIN still opens the console exactly as before.
        using var w = new World();
        await w.VerifyAsync(w.OperatorId);

        var login = await w.Auth().OperatorLogin(new OperatorLoginRequest(World.Phone(w.OperatorId), "4826"), w.Options);

        Assert.IsType<OkObjectResult>(login);
    }

    // --- SEC-004: admins and managers, and the factors on the panel --------------------------------------

    [Fact]
    public async Task A_company_admin_is_never_reset_by_a_selfie()
    {
        using var w = new World();

        var (verified, pin) = await w.VerifyAsync(w.AdminId);

        Assert.False(verified);
        Assert.Null(pin);
        AssertUntouched(w, w.AdminId);
    }

    [Fact]
    public async Task A_manager_is_never_reset_by_a_selfie()
    {
        using var w = new World();

        var (verified, _) = await w.VerifyAsync(w.ManagerId);

        Assert.False(verified);
        AssertUntouched(w, w.ManagerId);
    }

    [Fact]
    public async Task An_employee_holding_an_access_role_is_never_reset_by_a_selfie()
    {
        // A company on the permission model can give an ordinary account power over others without
        // changing its Role. A live assignment is enough to send them to a person.
        using var w = new World();

        var (verified, _) = await w.VerifyAsync(w.HelperId);

        Assert.False(verified);
        AssertUntouched(w, w.HelperId);
    }

    [Fact]
    public async Task A_revoked_access_role_no_longer_counts()
    {
        using var w = new World();
        using (var db = w.Context())
        {
            db.RoleAssignments.Single(a => a.EmployeeId == w.HelperId).RevokedAtUtc = DateTime.UtcNow;
            db.SaveChanges();
        }

        var (verified, pin) = await w.VerifyAsync(w.HelperId);

        Assert.True(verified);
        Assert.False(string.IsNullOrEmpty(pin));
    }

    [Fact]
    public async Task A_manager_finds_no_admin_device_id_on_the_panel_and_the_admin_stays_theirs()
    {
        // The audit's SEC-004 chain, step by step. The manager still SEES the admin's phone in the list
        // (that admin clocks in at their branch) — but not its id; and even with the id, the selfie path
        // would refuse an admin.
        using var w = new World();

        var rows = ((System.Collections.IEnumerable)Assert.IsType<OkObjectResult>(
            await w.DevicesAs(w.ManagerId, EmployeeRole.Manager).List()).Value!).Cast<object>().ToList();
        var adminRow = Assert.Single(rows, r => (Guid)r.GetType().GetProperty("employeeId")!.GetValue(r)! == w.AdminId);
        Assert.Null(adminRow.GetType().GetProperty("deviceFingerprint"));

        var (verified, _) = await w.VerifyAsync(w.AdminId);

        Assert.False(verified);
        AssertUntouched(w, w.AdminId);
    }

    [Fact]
    public async Task The_device_change_queue_shows_tags_not_device_ids()
    {
        // The new device becomes a binding the moment the request is approved, and the current one already
        // is one, so the queue must not print either.
        using var w = new World();
        using (var db = w.Context())
        {
            db.DeviceChangeRequests.Add(new DeviceChangeRequest
            {
                TenantId = TenantId, EmployeeId = w.WorkerId, NewDeviceFingerprint = "new-phone-uuid",
                Status = DeviceChangeStatus.Pending, RequestedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        var pending = Assert.Single(await new DeviceChangeService(w.Context(), new DeviceBindingOptions()).GetPendingAsync());

        Assert.Equal(DeviceTag.For("new-phone-uuid"), pending.NewDeviceTag);
        Assert.Equal(DeviceTag.For(World.Fingerprint(w.WorkerId)), pending.CurrentDeviceTag);
        Assert.Equal(8, pending.NewDeviceTag!.Length);
        Assert.NotEqual(pending.CurrentDeviceTag, pending.NewDeviceTag);   // still tells two phones apart
        Assert.DoesNotContain("new-phone-uuid", pending.ToString());
        Assert.DoesNotContain(World.Fingerprint(w.WorkerId), pending.ToString());
    }

    // --- what must keep working ------------------------------------------------------------------------

    [Fact]
    public async Task An_ordinary_employee_with_both_factors_still_gets_a_new_PIN()
    {
        // The path exists for them, and nothing about it changed: same answer, same reset.
        using var w = new World();

        var (verified, pin) = await w.VerifyAsync(w.WorkerId);

        Assert.True(verified);
        Assert.False(string.IsNullOrEmpty(pin));
        var row = w.Row(w.WorkerId);
        Assert.Equal("hashed:" + pin, row.PasswordHash);
        Assert.True(row.MustChangePin);
        Assert.True(w.SelfServiceResetLogged(w.WorkerId));
    }

    [Fact]
    public async Task The_stored_reference_sent_back_as_the_selfie_is_refused()
    {
        // The one picture certain to score 100, and anybody who may look at the reference can download it.
        using var w = new World();

        var (verified, _) = await w.VerifyAsync(w.WorkerId, Convert.ToBase64String(ReferenceBytes));

        Assert.False(verified);
        AssertUntouched(w, w.WorkerId);
        Assert.Equal(0, w.Face.Compares);
    }

    [Fact]
    public async Task A_replayed_reference_counts_against_the_accounts_face_attempts()
    {
        // Five near-misses close self-service for the account for a while; a replay is one of them, so it
        // cannot be retried for free while fishing.
        using var w = new World();
        for (var i = 0; i < 5; i++)
            await w.VerifyAsync(w.WorkerId, Convert.ToBase64String(ReferenceBytes));

        var (verified, _) = await w.VerifyAsync(w.WorkerId);   // now a genuine selfie

        Assert.False(verified);
        AssertUntouched(w, w.WorkerId);
    }

    [Fact]
    public async Task From_the_app_with_no_company_in_the_address_the_same_rule_holds()
    {
        // app.qrlog.az has no subdomain: the account is found across every company and its tenant is taken
        // from the row. The role rule must hold on that path too — and the ordinary employee must still pass.
        using var w = new World();

        Assert.False((await w.VerifyAsync(w.OperatorId, appShell: true)).Verified);
        Assert.False((await w.VerifyAsync(w.AdminId, appShell: true)).Verified);
        Assert.False((await w.VerifyAsync(w.ManagerId, appShell: true)).Verified);
        Assert.False((await w.VerifyAsync(w.HelperId, appShell: true)).Verified);
        AssertUntouched(w, w.AdminId);

        var (verified, pin) = await w.VerifyAsync(w.WorkerId, appShell: true);
        Assert.True(verified);
        Assert.False(string.IsNullOrEmpty(pin));
    }

    [Fact]
    public async Task Without_the_bound_phone_a_privileged_account_is_answered_like_anybody_else()
    {
        // The role is looked at only after the device matched, so a caller without the phone cannot tell
        // an admin's number from a worker's by how the answer comes back. Neither reaches the face matcher.
        using var w = new World();

        var admin = await w.Auth().ForgotPinVerify(
            new ForgotPinVerifyRequest(World.Phone(w.AdminId), "not-their-phone", LiveSelfie), w.Options);
        var worker = await w.Auth().ForgotPinVerify(
            new ForgotPinVerifyRequest(World.Phone(w.WorkerId), "not-their-phone", LiveSelfie), w.Options);

        Assert.Equal(
            Assert.IsType<OkObjectResult>(worker).Value!.ToString(),
            Assert.IsType<OkObjectResult>(admin).Value!.ToString());
        Assert.Equal(0, w.Face.Compares);
    }

    [Fact]
    public async Task Every_refusal_reads_exactly_like_a_wrong_face()
    {
        // Nothing in the answer may tell a caller which kind of account a number belongs to.
        using var w = new World();

        var admin = Assert.IsType<OkObjectResult>(await w.Auth().ForgotPinVerify(
            new ForgotPinVerifyRequest(World.Phone(w.AdminId), World.Fingerprint(w.AdminId), LiveSelfie), w.Options));
        var stranger = Assert.IsType<OkObjectResult>(await w.Auth().ForgotPinVerify(
            new ForgotPinVerifyRequest("559990000", "no-such-device", LiveSelfie), w.Options));

        Assert.Equal(stranger.Value!.ToString(), admin.Value!.ToString());
        Assert.Equal("{ verified = False }", admin.Value!.ToString());
    }
}
