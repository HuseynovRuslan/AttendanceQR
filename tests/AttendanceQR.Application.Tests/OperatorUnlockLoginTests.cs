using System.IdentityModel.Tokens.Jwt;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.OperatorUnlock;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using static AttendanceQR.Application.Tests.OperatorUnlockTestKit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The operator console's sign-in with a break-glass code (B1.1 part 2; review R-03, R-04, R-05, R-08, R-16). What it must
/// do: let the owner of a locked operator account in, with their PIN, once — and change nothing for anybody else. The
/// lock, the strikes and the 24 hours of failures stay; every code that opens nothing is answered alike; switched off, it
/// is not there at all. Each request gets a controller and a database context of its own, as in the running app; the
/// lockout store and the cache are the app's singletons.
/// </summary>
public class OperatorUnlockLoginTests
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-0000000b1101");
    private static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-0000000b1102");

    internal sealed class World : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"b11-{Guid.NewGuid()}";
        private readonly List<AppDbContext> _contexts = [];

        public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 8, 6, 0, 0, TimeSpan.Zero));
        public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
        public MemoryCacheLoginLockoutStore Lockout { get; }
        public CountingPinChecker Hasher { get; } = new();
        public ListLogger<AuthController> Logs { get; } = new();
        public JwtService Jwt { get; } = new(Microsoft.Extensions.Options.Options.Create(new JwtOptions
        {
            Issuer = "b11", Audience = "b11", SigningKey = "b11-test-signing-key-with-enough-bytes-0123456789", OperatorExpiryMinutes = 720,
        }));

        public Guid OperatorId { get; } = Guid.NewGuid();
        public Guid SecondOperatorId { get; } = Guid.NewGuid();
        public Guid PersonId { get; } = Guid.NewGuid();
        public Guid BranchId { get; } = Guid.NewGuid();
        public const string OperatorPhone = "+994507771101";
        public const string SecondOperatorPhone = "+994507771102";
        public const string PersonPhone = "+994507771103";
        public const string OperatorEmail = "operator@b11.local";

        public World()
        {
            Lockout = new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions()), Clock);
            using var seed = Context();
            seed.Tenants.Add(new Tenant { Id = TenantA, Name = "A", Slug = "b11a", DisplayName = "A", IsActive = true });
            seed.Tenants.Add(new Tenant { Id = TenantB, Name = "B", Slug = "b11b", DisplayName = "B", IsActive = true });
            seed.Locations.Add(new Location
            {
                Id = BranchId, TenantId = TenantA, Name = "Filial", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
            });
            seed.Employees.Add(Person(OperatorId, TenantA, "Ruslan Əliyev", EmployeeRole.Admin, OperatorPhone, OperatorEmail));
            seed.Employees.Add(Person(SecondOperatorId, TenantA, "Qrup Rəhbəri", EmployeeRole.Admin, SecondOperatorPhone, "head@b11.local"));
            seed.Employees.Add(Person(PersonId, TenantA, "Adi İşçi", EmployeeRole.Employee, PersonPhone, "isci@b11.local"));
            seed.SaveChanges();
        }

        private Employee Person(Guid id, Guid tenant, string name, EmployeeRole role, string phone, string email) => new()
        {
            Id = id, TenantId = tenant, FullName = name, Role = role, LocationId = BranchId,
            PhoneNumber = PhoneNumbers.Normalize(phone), Email = email, IsActive = true,
            ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1), PasswordHash = "hashed:" + Pin,
        };

        public AppDbContext Context(Guid? tenantId = null)
        {
            var tenant = new TenantContext();
            tenant.Resolve(tenantId ?? TenantA);
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root).Options, tenant);
            lock (_contexts) _contexts.Add(db);
            return db;
        }

        public AppOptions Options { get; set; } = null!;

        public OperatorUnlockOptions Unlock { get; } = new() { Enabled = true };

        private AuthController Door()
        {
            // operator-login and app-login run tenant-less: nothing is resolved for them.
            var tenant = new TenantContext();
            return new AuthController(Context(), tenant, Hasher, Jwt, Lockout, new NoPhotoStore(), new NoFaceMatch(),
                new NoPushNotifier(), Cache, Logs) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        }

        public Task<IActionResult> OperatorLogin(string identifier, string pin, string? code = null, OperatorUnlockOptions? unlock = null) =>
            Door().OperatorLogin(new OperatorLoginRequest(identifier, pin, code), Options, unlock ?? Unlock, Clock);

        public Task<IActionResult> AppLogin(string identifier, string pin) => Door().AppLogin(new LoginRequest(identifier, pin));

        public Task<IActionResult> CompanyLogin(string identifier, string pin)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantA);
            return new AuthController(Context(), tenant, Hasher, Jwt, Lockout, new NoPhotoStore(), new NoFaceMatch(),
                    new NoPushNotifier(), Cache, Logs) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }
                .Login(new LoginRequest(identifier, pin));
        }

        /// <summary>Eight wrong PINs through the app: the account's own budget is spent, the console's identifier lock is not.</summary>
        public async Task LockThroughTheAppAsync(string phone)
        {
            for (var i = 0; i < 8; i++)
                await AppLogin(phone, WrongPin);
        }

        /// <summary>Eight wrong PINs at the console: the identifier's console lock and the account both.</summary>
        public async Task LockAtTheConsoleAsync(string identifier)
        {
            for (var i = 0; i < 8; i++)
                await OperatorLogin(identifier, WrongPin);
        }

        /// <summary>The account's day spent (30 failures in 24 hours): locked for a day, so a test can move the clock.</summary>
        public void LockForTheDay(Guid employeeId)
        {
            for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay; i++)
                Lockout.RecordAccountFailure(LoginLockout.AccountKey(employeeId));
        }

        public Task<(OperatorUnlockCode Row, string Code)> IssueAsync(Guid? employeeId = null) =>
            OperatorUnlockTestKit.IssueAsync(Context(), employeeId ?? OperatorId, Clock.UtcNow);

        public OperatorUnlockCode Code(Guid id) => Context().OperatorUnlockCodes.AsNoTracking().Single(c => c.Id == id);

        public List<SuperAdminAuditLog> Audit(string action) =>
            Context().SuperAdminAuditLogs.AsNoTracking().Where(a => a.Action == action).ToList();

        public void Dispose()
        {
            foreach (var c in _contexts) c.Dispose();
            Cache.Dispose();
        }
    }

    private static World NewWorld()
    {
        var w = new World();
        w.Options = new AppOptions
        {
            SuperAdminEmployeeIds = $"{w.OperatorId},{w.SecondOperatorId}",
            FullOperatorEmployeeIds = w.OperatorId.ToString(),
        };
        return w;
    }

    private static string BypassCodeInvalidBody => "{\"error\":\"BypassCodeInvalid\"}";

    // ─── the way back in ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_locked_operator_with_the_code_and_the_PIN_gets_the_console_and_the_lock_stays()
    {
        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        Assert.Equal(429, Status(await w.OperatorLogin(World.OperatorPhone, Pin)));     // locked, as today
        var (row, code) = await w.IssueAsync();

        var before = DateTime.UtcNow;
        var answer = await w.OperatorLogin(World.OperatorPhone, Pin, UnlockCode.Format(code).ToLowerInvariant());

        Assert.Equal(200, Status(answer));
        var token = new JwtSecurityTokenHandler().ReadJwtToken(Token(answer));
        Assert.Equal(OperatorSession.ClaimValue, token.Claims.Single(c => c.Type == OperatorSession.ClaimType).Value);
        Assert.Equal(w.OperatorId.ToString(), token.Claims.Single(c => c.Type == "sub").Value);
        Assert.InRange(token.ValidTo, before.AddHours(12).AddMinutes(-1), DateTime.UtcNow.AddHours(12).AddMinutes(1));

        Assert.NotNull(w.Code(row.Id).UsedAtUtc);
        Assert.Single(w.Audit(OperatorUnlockAudit.Used));
        Assert.Equal(w.OperatorId, w.Audit(OperatorUnlockAudit.Used)[0].ActorEmployeeId);

        // Nothing was cleared: without the code the account is as locked as it was, for everybody.
        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(w.OperatorId)));
        Assert.Equal(429, Status(await w.OperatorLogin(World.OperatorPhone, Pin)));
        Assert.Equal(429, Status(await w.AppLogin(World.OperatorPhone, Pin)));
        Assert.Equal(429, Status(await w.OperatorLogin(World.OperatorEmail, Pin)));
        // And the code is spent.
        Assert.Equal(BypassCodeInvalidBody, Wire(await w.OperatorLogin(World.OperatorPhone, Pin, code)).Body);
    }

    [Fact]
    public async Task It_also_lifts_the_consoles_own_lock_on_the_identifier()
    {
        using var w = NewWorld();
        await w.LockAtTheConsoleAsync(World.OperatorEmail);
        Assert.True(w.Lockout.IsLockedOut($"oplogin:{LoginIdentity.LockoutKey(Guid.Empty, World.OperatorEmail)}"));
        var (_, code) = await w.IssueAsync();

        Assert.Equal(200, Status(await w.OperatorLogin(World.OperatorEmail, Pin, code)));
        Assert.True(w.Lockout.IsLockedOut($"oplogin:{LoginIdentity.LockoutKey(Guid.Empty, World.OperatorEmail)}"));
        Assert.Equal(429, Status(await w.OperatorLogin(World.OperatorEmail, Pin)));
    }

    [Fact]
    public async Task A_wrong_PIN_takes_an_attempt_and_the_third_burns_the_code()
    {
        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        var (row, code) = await w.IssueAsync();
        var checksBefore = w.Hasher.Checks;

        var answers = new List<IActionResult>();
        for (var i = 0; i < 3; i++)
            answers.Add(await w.OperatorLogin(World.OperatorPhone, WrongPin, code));

        Assert.All(answers, a => Assert.Equal((401, "InvalidCredentials"), (Status(a), Error(a))));
        Assert.Equal(new int?[] { 2, 1, 0 }, answers.Select(Remaining).ToArray());
        Assert.Equal(0, w.Code(row.Id).AttemptsLeft);
        Assert.Equal(3, w.Audit(OperatorUnlockAudit.Failed).Count);
        Assert.Equal(3, w.Hasher.Checks - checksBefore);

        // Burnt: the right PIN no longer helps, and no fourth PIN check is made.
        Assert.Equal(BypassCodeInvalidBody, Wire(await w.OperatorLogin(World.OperatorPhone, Pin, code)).Body);
        Assert.Equal(3, w.Hasher.Checks - checksBefore);
        Assert.Null(w.Code(row.Id).UsedAtUtc);
        Assert.Empty(w.Audit(OperatorUnlockAudit.Used));
        // The wrong PINs were counted against the account like any other.
        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(w.OperatorId)));
    }

    // ─── one answer for every code that opens nothing (R-04) ────────────────────────────────────────

    [Fact]
    public async Task Every_code_that_opens_nothing_gets_the_same_bytes()
    {
        using var w = NewWorld();
        w.LockForTheDay(w.OperatorId);
        w.LockForTheDay(w.SecondOperatorId);
        w.LockForTheDay(w.PersonId);
        await w.LockAtTheConsoleAsync("+994509999999");   // a number nobody has: only the console's lock on what was typed
        var answers = new Dictionary<string, (int, string)>
        {
            ["a number nobody has"] = Wire(await w.OperatorLogin("+994509999999", Pin, "ABCD-EFGH-JKLM")),
            ["not an operator"] = Wire(await w.OperatorLogin(World.PersonPhone, Pin, "ABCD-EFGH-JKLM")),
        };

        // Someone else's: the second operator's code, typed with the first operator's number.
        var (_, others) = await w.IssueAsync(w.SecondOperatorId);
        answers["another account's code"] = Wire(await w.OperatorLogin(World.OperatorPhone, Pin, others));
        answers["an operator, with a code that is not theirs"] =
            Wire(await w.OperatorLogin(World.SecondOperatorPhone, WrongPin, "ABCD-EFGH-JKLM"));

        // Expired.
        var (_, expiring) = await w.IssueAsync();
        w.Clock.Advance(TimeSpan.FromMinutes(31));
        answers["expired"] = Wire(await w.OperatorLogin(World.OperatorPhone, Pin, expiring));

        // Revoked by a newer one.
        var (_, revoked) = await w.IssueAsync();
        w.Clock.Advance(TimeSpan.FromMinutes(11));
        var (_, current) = await w.IssueAsync();
        answers["revoked"] = Wire(await w.OperatorLogin(World.OperatorPhone, Pin, revoked));

        // Used.
        Assert.Equal(200, Status(await w.OperatorLogin(World.OperatorPhone, Pin, current)));
        answers["used"] = Wire(await w.OperatorLogin(World.OperatorPhone, Pin, current));

        answers["never issued"] = Wire(await w.OperatorLogin(World.OperatorPhone, Pin, "ABCD-EFGH-JKLM"));
        answers["malformed"] = Wire(await w.OperatorLogin(World.OperatorPhone, Pin, "not a code at all"));

        Assert.Equal(9, answers.Count);
        Assert.All(answers, a => Assert.Equal((401, BypassCodeInvalidBody), a.Value));
        Assert.Empty(w.Audit(OperatorUnlockAudit.Failed));        // a code that opens nothing touches no account
    }

    [Fact]
    public async Task A_wrong_code_costs_the_address_one_attempt_and_the_cap_still_holds()
    {
        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        await w.IssueAsync();

        for (var i = 1; i <= 20; i++)
        {
            Assert.Equal(401, Status(await w.OperatorLogin(World.OperatorPhone, Pin, "ABCD-EFGH-JKLM")));
            Assert.Equal(i, w.Cache.Get<int>("oplogin-ip:unknown"));
        }
        // The console's cap of 20 a quarter-hour applies to the code too: the 21st is not even looked at.
        var capped = await w.OperatorLogin(World.OperatorPhone, Pin, "ABCD-EFGH-JKLM");
        Assert.Equal((429, "TooManyAttempts"), (Status(capped), Error(capped)));
    }

    // ─── what the code does not do ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_account_that_is_not_locked_signs_in_the_ordinary_way_and_the_code_is_left_alone()
    {
        using var w = NewWorld();
        var (row, code) = await w.IssueAsync();

        // The right PIN: in, as always — the code untouched.
        Assert.Equal(200, Status(await w.OperatorLogin(World.OperatorPhone, Pin, code)));
        // A wrong PIN: the ordinary «wrong PIN, n left» — not an answer about the code.
        var wrong = await w.OperatorLogin(World.OperatorPhone, WrongPin, code);
        Assert.Equal((401, "InvalidCredentials"), (Status(wrong), Error(wrong)));
        // Nonsense in the field changes nothing either.
        Assert.Equal(200, Status(await w.OperatorLogin(World.OperatorPhone, Pin, "garbage")));

        var stored = w.Code(row.Id);
        Assert.Equal((3, (DateTime?)null), (stored.AttemptsLeft, stored.UsedAtUtc));
        Assert.Empty(w.Audit(OperatorUnlockAudit.Used));
        Assert.Empty(w.Audit(OperatorUnlockAudit.Failed));
    }

    [Fact]
    public async Task Switched_off_the_field_is_not_there()
    {
        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        var (row, code) = await w.IssueAsync();

        var off = await w.OperatorLogin(World.OperatorPhone, Pin, code, new OperatorUnlockOptions { Enabled = false });
        var absent = await w.Door2(World.OperatorPhone, Pin, code);

        Assert.Equal((429, "TooManyAttempts"), (Status(off), Error(off)));
        Assert.Equal((429, "TooManyAttempts"), (Status(absent), Error(absent)));
        Assert.Equal(3, w.Code(row.Id).AttemptsLeft);
        Assert.Empty(w.Audit(OperatorUnlockAudit.Used));
        Assert.Empty(w.Audit(OperatorUnlockAudit.Failed));
        Assert.Equal(0, w.Cache.TryGetValue("oplogin-ip:unknown", out int spent) ? spent : 0);
    }

    [Fact]
    public async Task The_app_and_the_company_doors_take_no_code()
    {
        // Their request has no such field at all — only the console's does.
        Assert.Null(typeof(LoginRequest).GetProperty(nameof(OperatorLoginRequest.BypassCode)));
        var fromJson = System.Text.Json.JsonSerializer.Deserialize<LoginRequest>(
            "{\"email\":\"x\",\"password\":\"1\",\"bypassCode\":\"ABCD-EFGH-JKLM\"}",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(new LoginRequest("x", "1"), fromJson);

        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        var (row, _) = await w.IssueAsync();
        Assert.Equal(429, Status(await w.AppLogin(World.OperatorPhone, Pin)));
        Assert.Equal(429, Status(await w.CompanyLogin(World.OperatorPhone, Pin)));
        Assert.Equal(3, w.Code(row.Id).AttemptsLeft);
    }

    [Fact]
    public async Task A_code_does_not_outlive_its_account_leaving_the_allowlist()
    {
        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        var (row, code) = await w.IssueAsync();
        w.Options = new AppOptions { SuperAdminEmployeeIds = w.SecondOperatorId.ToString() };

        var answer = await w.OperatorLogin(World.OperatorPhone, Pin, code);

        Assert.Equal((401, BypassCodeInvalidBody), Wire(answer));
        Assert.NotNull(w.Code(row.Id).RevokedAtUtc);
        Assert.Single(w.Audit(OperatorUnlockAudit.Failed));
        Assert.Empty(w.Audit(OperatorUnlockAudit.Used));
    }

    [Fact]
    public async Task Another_account_on_the_same_number_is_neither_tested_nor_opened()
    {
        using var w = NewWorld();
        // Somebody in another company has the operator's number too, with the same PIN.
        var twin = Guid.NewGuid();
        using (var db = w.Context(TenantB))
        {
            db.Employees.Add(new Employee
            {
                Id = twin, TenantId = TenantB, FullName = "Ekiz", Role = EmployeeRole.Employee, LocationId = w.BranchId,
                PhoneNumber = PhoneNumbers.Normalize(World.OperatorPhone), IsActive = true,
                ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1), PasswordHash = "hashed:" + Pin,
            });
            db.SaveChanges();
        }
        await w.LockAtTheConsoleAsync(World.OperatorPhone);
        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(twin)));
        var (_, code) = await w.IssueAsync();
        var checks = w.Hasher.Checks;

        var answer = await w.OperatorLogin(World.OperatorPhone, Pin, code);

        Assert.Equal(200, Status(answer));
        Assert.Equal(w.OperatorId.ToString(), new JwtSecurityTokenHandler().ReadJwtToken(Token(answer)).Subject);
        Assert.Equal(1, w.Hasher.Checks - checks);                                // the operator's PIN only
        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(twin)));       // the other account's lock is its own
    }

    // ─── R-16: the identifier's lane ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Somebody_holding_the_identifiers_lane_does_not_hold_the_code_up()
    {
        // The ordinary sign-in waits up to ten seconds for the identifier's lane and then answers «too many attempts»; a
        // stream of requests for the operator's number keeps that lane busy. The code's sign-in needs no lane: its PIN
        // checks are counted out in SQL, three per code, however many requests arrive.
        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        var (_, code) = await w.IssueAsync();

        using var held = await LoginLanes.EnterAsync(World.OperatorPhone, CancellationToken.None);
        Assert.NotNull(held);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var answer = await w.OperatorLogin(World.OperatorPhone, Pin, code);

        Assert.Equal(200, Status(answer));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"the code's sign-in waited {started.Elapsed} for a lane");
    }

    // ─── what is written, and what never is ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Each_event_writes_one_row_and_the_code_is_in_no_log_no_row_and_no_answer()
    {
        using var w = NewWorld();
        await w.LockThroughTheAppAsync(World.OperatorPhone);
        var (row, code) = await w.IssueAsync();

        var answers = new List<IActionResult>
        {
            await w.OperatorLogin(World.OperatorPhone, WrongPin, code),                       // failed
            await w.OperatorLogin(World.OperatorPhone, Pin, "ABCD-EFGH-JKLM"),                // not this code: no row
            await w.OperatorLogin(World.OperatorPhone, Pin, UnlockCode.Format(code)),         // used
            await w.OperatorLogin(World.OperatorPhone, Pin, code),                            // already used: no row
        };

        Assert.Single(w.Audit(OperatorUnlockAudit.Issued));
        Assert.Single(w.Audit(OperatorUnlockAudit.Failed));
        Assert.Single(w.Audit(OperatorUnlockAudit.Used));
        Assert.Equal(3, w.Context().SuperAdminAuditLogs.Count());

        var everything = string.Join("\n", w.Logs.Lines)
                         + string.Join("\n", w.Context().SuperAdminAuditLogs.AsNoTracking().ToList()
                             .Select(a => $"{a.ActorName}|{a.Action}|{a.Details}|{a.IpAddress}|{a.TargetTenantSlug}"))
                         + string.Join("\n", answers.Select(a => Wire(a).Body));
        var stored = w.Code(row.Id);
        everything += $"{stored.IssuedBy}|{stored.Reason}";
        Assert.NotEmpty(w.Logs.Lines);
        foreach (var spelling in Spellings(code))
            Assert.DoesNotContain(spelling, everything, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(UnlockCode.Hash(code), stored.CodeHash);
    }
}

internal static class OperatorUnlockWorldExtensions
{
    /// <summary>The sign-in as a deployment without the option registered at all would run it (no OperatorUnlock section).</summary>
    public static Task<IActionResult> Door2(this OperatorUnlockLoginTests.World w, string identifier, string pin, string code) =>
        new AuthController(w.Context(), new TenantContext(), w.Hasher, w.Jwt, w.Lockout, new NoPhotoStore(), new NoFaceMatch(),
                new NoPushNotifier(), w.Cache, w.Logs) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }
            .OperatorLogin(new OperatorLoginRequest(identifier, pin, code), w.Options);
}
