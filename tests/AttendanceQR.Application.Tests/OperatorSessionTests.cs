using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using AttendanceQR.Api;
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
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// SEC-005 (audit 06.12.2026): the operator console — every company at once — opened for ANY token whose "sub" was on
/// the allowlist. The same person's ordinary sign-in (a company subdomain, the app) carried such a token, lived about a
/// hundred years and sat in the account switcher of every device they had used. Now only operator-login hands out the
/// console's session: marked as one, and hours long.
///
/// The tokens here are real (JwtService) and read back the way Program.cs reads them, so the claims the console judges
/// are the ones a browser would actually carry.
/// </summary>
public class OperatorSessionTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000a005");
    private static readonly Guid OperatorId = Guid.Parse("00000000-0000-0000-0000-00000000b005");
    private const string Phone = "+994501119900";
    private const string Pin = "4826";
    private const string SigningKey = "sec-005-test-signing-key-with-enough-bytes-0123456789";

    private static JwtOptions Options(int operatorMinutes = 720) => new()
    {
        Issuer = "qrlog-test", Audience = "qrlog-test", SigningKey = SigningKey, OperatorExpiryMinutes = operatorMinutes,
    };

    private static JwtService Jwt(int operatorMinutes = 720)
        => new(Microsoft.Extensions.Options.Options.Create(Options(operatorMinutes)));

    /// <summary>The token as the API reads it: signature, issuer, audience, lifetime; claim names kept as they are.</summary>
    private static ClaimsPrincipal Read(string token)
    {
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        return handler.ValidateToken(token, new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuer = "qrlog-test",
            ValidateAudience = true, ValidAudience = "qrlog-test",
            ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
            ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "sub", RoleClaimType = "role",
        }, out _);
    }

    private static Employee Operator() => new()
    {
        Id = OperatorId, TenantId = TenantId, FullName = "Operator", Role = EmployeeRole.Admin,
        PhoneNumber = PhoneNumbers.Normalize(Phone), IsActive = true, ActivatedAtUtc = DateTime.UtcNow.AddMonths(-2),
        PasswordHash = "hashed:" + Pin,
    };

    // ─── the token itself ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_operator_session_is_marked_and_lives_twelve_hours_by_default()
    {
        var before = DateTime.UtcNow;
        var token = new JwtSecurityTokenHandler().ReadJwtToken(Jwt().GenerateOperatorToken(Operator()));

        Assert.Equal(OperatorSession.ClaimValue, token.Claims.Single(c => c.Type == OperatorSession.ClaimType).Value);
        Assert.InRange(token.ValidTo, before.AddHours(12).AddMinutes(-1), DateTime.UtcNow.AddHours(12).AddMinutes(1));
        Assert.True(Read(Jwt().GenerateOperatorToken(Operator())).IsOperatorSession());
    }

    [Fact]
    public void The_length_follows_configuration_and_never_falls_to_zero()
    {
        var eightHours = new JwtSecurityTokenHandler().ReadJwtToken(Jwt(operatorMinutes: 480).GenerateOperatorToken(Operator()));
        Assert.InRange(eightHours.ValidTo, DateTime.UtcNow.AddHours(8).AddMinutes(-1), DateTime.UtcNow.AddHours(8).AddMinutes(1));

        // A zero or negative setting would hand out tokens that are dead on arrival — read as a wrong PIN.
        var floor = new JwtSecurityTokenHandler().ReadJwtToken(Jwt(operatorMinutes: 0).GenerateOperatorToken(Operator()));
        Assert.True(floor.ValidTo > DateTime.UtcNow);
    }

    [Fact]
    public void An_ordinary_token_and_a_support_session_carry_no_mark()
    {
        var ordinary = Read(Jwt().GenerateToken(Operator()));
        var support = Read(Jwt().GenerateImpersonationToken(Operator(), Guid.NewGuid()));

        Assert.False(ordinary.IsOperatorSession());
        Assert.False(support.IsOperatorSession());
        // Ordinary sign-ins keep their old length: this package changes only the console's session.
        var ordinaryExpiry = new JwtSecurityTokenHandler().ReadJwtToken(Jwt().GenerateToken(Operator())).ValidTo;
        Assert.True(ordinaryExpiry > DateTime.UtcNow.AddYears(50));
    }

    // ─── the console's gate ────────────────────────────────────────────────────────────────────────

    private sealed class Console : IDisposable
    {
        private readonly AppDbContext _db;
        public SuperAdminController Controller { get; }

        public Console(ClaimsPrincipal user, string allowlist)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"sec005-console-{Guid.NewGuid()}").Options, tenant);
            _db.Tenants.Add(new Tenant { Id = TenantId, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            _db.Employees.Add(Operator());
            _db.SaveChanges();
            Controller = new SuperAdminController(_db, tenant, new PasswordHasher(), Jwt(),
                new AppOptions { SuperAdminEmployeeIds = allowlist, FullOperatorEmployeeIds = allowlist })
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } },
            };
        }

        public void Dispose() => _db.Dispose();
    }

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => 200,
    };

    private static bool IsSuperAdminIn(IActionResult me)
    {
        var ok = Assert.IsType<OkObjectResult>(me);
        return (bool)ok.Value!.GetType().GetProperty("isSuperAdmin")!.GetValue(ok.Value)!;
    }

    [Fact]
    public async Task An_operators_ordinary_token_no_longer_opens_the_console()
    {
        // The audit's reproduction, turned round: the allowlisted operator signs in the ordinary way (the token the app
        // and a company subdomain hand out). That token used to read every company; now it is a stranger here.
        using var c = new Console(Read(Jwt().GenerateToken(Operator())), OperatorId.ToString());

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await c.Controller.Tenants()));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await c.Controller.TenantEmployees(TenantId)));
        Assert.False(IsSuperAdminIn(await c.Controller.Me()));
    }

    [Fact]
    public async Task The_session_from_operator_login_opens_it()
    {
        using var c = new Console(Read(Jwt().GenerateOperatorToken(Operator())), OperatorId.ToString());

        Assert.Equal(StatusCodes.Status200OK, StatusOf(await c.Controller.Tenants()));
        Assert.True(IsSuperAdminIn(await c.Controller.Me()));
    }

    [Fact]
    public async Task A_marked_session_still_needs_the_allowlist()
    {
        // The mark says how the session began, not who may use the console: off the allowlist, it opens nothing.
        using var c = new Console(Read(Jwt().GenerateOperatorToken(Operator())), Guid.NewGuid().ToString());

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await c.Controller.Tenants()));
        Assert.False(IsSuperAdminIn(await c.Controller.Me()));
    }

    [Fact]
    public async Task A_support_session_is_refused_even_if_it_were_marked()
    {
        // Cannot be minted (an impersonation token is built from the ordinary claims), but the gate does not rely on
        // that: «imp» is refused first, whatever else the token says.
        var claims = Read(Jwt().GenerateOperatorToken(Operator())).Claims.Append(new Claim("imp", Guid.NewGuid().ToString()));
        using var c = new Console(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), OperatorId.ToString());

        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await c.Controller.Tenants()));
    }

    // ─── which door hands out which token ──────────────────────────────────────────────────────────

    private sealed class KindJwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "ordinary:" + employee.Id;
        public string GenerateOperatorToken(Employee employee) => "operator:" + employee.Id;
        public string GenerateImpersonationToken(Employee employee, Guid impersonatedBy, bool readOnly = false) => "imp";
    }

    private sealed class StubHasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoFace : IFaceMatchService
    {
        public bool Enabled => false;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(-1);
    }

    private sealed class NoPush : IPushNotifier
    {
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> ids, string title, string body, string? url = null, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private static string TokenOf(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        return ok.Value!.GetType().GetProperty("token")!.GetValue(ok.Value)!.ToString()!;
    }

    [Fact]
    public async Task Only_operator_login_hands_out_the_console_session()
    {
        var name = $"sec005-doors-{Guid.NewGuid()}";
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, tenant);
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
        db.Employees.Add(Operator());
        db.SaveChanges();

        AuthController Door() => new(db, tenant, new StubHasher(), new KindJwt(),
            new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions())), new NoPhotos(), new NoFace(),
            new NoPush(), new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var options = new AppOptions { SuperAdminEmployeeIds = OperatorId.ToString() };

        Assert.Equal("operator:" + OperatorId, TokenOf(await Door().OperatorLogin(new OperatorLoginRequest(Phone, Pin), options)));
        Assert.Equal("ordinary:" + OperatorId, TokenOf(await Door().AppLogin(new LoginRequest(Phone, Pin))));
        Assert.Equal("ordinary:" + OperatorId, TokenOf(await Door().Login(new LoginRequest(Phone, Pin))));
    }

    // ─── a console request that names nobody ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("/api/super/tenants", false, 401, "SessionExpired")]      // an expired console session: back to sign-in
    [InlineData("/api/super/me", false, 401, "SessionExpired")]
    [InlineData("/api/admin/employees", false, 400, "TenantUnresolved")] // everything else: fail closed, as always
    [InlineData("/api/auth/operator-login", true, 0, null)]               // tenant-optional: let through
    [InlineData("/health", false, 0, null)]                               // not the API
    public void An_unattributable_request_is_answered_by_what_it_asked_for(string path, bool tenantOptional, int status, string? error)
    {
        var answer = UnattributedRequest.Answer(new PathString(path), tenantOptional);
        if (status == 0)
            Assert.Null(answer);
        else
            Assert.Equal((status, error), answer);
    }
}
