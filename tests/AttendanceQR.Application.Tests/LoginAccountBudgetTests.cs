using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The sign-in doors with the real lockout store behind them (audit 06.12.2026):
/// <list type="bullet">
/// <item>SEC-006 — one budget per ACCOUNT, spent by every door (company subdomain, app, operator console) and by both of
/// its identifiers; each used to have budgets of its own. And every PIN reset clears it, or a fresh PIN would meet
/// «too many attempts».</item>
/// <item>SEC-024 — a success no longer pays back somebody else's failure to the per-IP cap, the cap counts every failure
/// even when they arrive together, and a burst of guesses cannot run more PIN checks than the lock allows.</item>
/// </list>
/// Each request gets a controller and a database context of its own, as in the running app; the lockout store and the
/// cache are the app's singletons.
/// </summary>
public class LoginAccountBudgetTests
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-00000000a006");
    private static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-00000000b006");
    private const string Pin = "5273";
    private const string Wrong = "0000";

    // Internal, not private: LoginDayKeptOnSuccessTests drives the same doors.
    internal sealed class World : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"sec006-{Guid.NewGuid()}";
        private readonly List<AppDbContext> _contexts = [];

        public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
        public MemoryCacheLoginLockoutStore Lockout { get; }
        public CountingHasher Hasher { get; } = new();

        public Guid PersonId { get; } = Guid.NewGuid();      // an employee with a phone AND an e-mail
        public Guid OperatorId { get; } = Guid.NewGuid();    // a platform operator, admin in tenant A
        public Guid AdminId { get; } = Guid.NewGuid();
        public Guid ManagerId { get; } = Guid.NewGuid();
        public Guid BranchId { get; } = Guid.NewGuid();
        public const string Phone = "+994507770011";
        public const string Email = "isci@a.local";
        public const string OperatorPhone = "+994507770099";

        public World(TimeProvider? clock = null)
        {
            Lockout = new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions()), clock);
            using var seed = Context();
            seed.Tenants.Add(new Tenant { Id = TenantA, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            seed.Tenants.Add(new Tenant { Id = TenantB, Name = "B", Slug = "b", DisplayName = "B", IsActive = true });
            seed.Locations.Add(new Location
            {
                Id = BranchId, TenantId = TenantA, Name = "Filial", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
            });
            seed.Employees.Add(Person(PersonId, EmployeeRole.Employee, Phone, Email));
            seed.Employees.Add(Person(OperatorId, EmployeeRole.Admin, OperatorPhone, "op@a.local"));
            seed.Employees.Add(Person(AdminId, EmployeeRole.Admin, "+994507770022", "admin@a.local"));
            seed.Employees.Add(Person(ManagerId, EmployeeRole.Manager, "+994507770033", "menecer@a.local"));
            seed.SaveChanges();
        }

        private Employee Person(Guid id, EmployeeRole role, string phone, string email) => new()
        {
            Id = id, TenantId = TenantA, FullName = role.ToString(), Role = role, LocationId = BranchId,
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

        /// <summary>Another account, in <paramref name="tenantId"/>, answering to <paramref name="phone"/>.</summary>
        public Guid AddPerson(Guid tenantId, string phone, string pin, string? email = null,
            EmployeeRole role = EmployeeRole.Employee, bool mustChangePin = false)
        {
            var id = Guid.NewGuid();
            using var db = Context(tenantId);
            db.Employees.Add(new Employee
            {
                Id = id, TenantId = tenantId, FullName = "Elave", Role = role, LocationId = BranchId,
                PhoneNumber = PhoneNumbers.Normalize(phone), Email = email, IsActive = true, MustChangePin = mustChangePin,
                ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1), PasswordHash = "hashed:" + pin,
            });
            db.SaveChanges();
            return id;
        }

        private void Change(Guid id, Action<Employee> change)
        {
            using var db = Context();
            var row = db.Employees.IgnoreQueryFilters().Single(e => e.Id == id);
            change(row);
            db.SaveChanges();
        }

        public void SetPin(Guid id, string pin) => Change(id, e => e.PasswordHash = "hashed:" + pin);
        public void SwitchOff(Guid id) => Change(id, e => e.IsActive = false);

        public void SetContactEmail(string email)
        {
            using var db = Context();
            db.Tenants.Single(t => t.Id == TenantA).ContactEmail = email;
            db.SaveChanges();
        }

        /// <summary>The company door of <paramref name="tenantId"/>.</summary>
        public Task<IActionResult> LoginAt(Guid tenantId, string identifier, string pin)
        {
            var tenant = new TenantContext();
            tenant.Resolve(tenantId);
            return new AuthController(Context(tenantId), tenant, Hasher, new StubJwt(), Lockout, new NoPhotos(), new NoFace(),
                new NoPush(), Cache, NullLogger<AuthController>.Instance) { ControllerContext = As(null) }
                .Login(new LoginRequest(identifier, pin));
        }

        /// <summary>A signed-in session of <paramref name="who"/> (tenant A), for the PIN-change sheet.</summary>
        public AuthController SignedInAs(Guid who)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantA);
            return new AuthController(Context(), tenant, Hasher, new StubJwt(), Lockout, new NoPhotos(), new NoFace(),
                new NoPush(), Cache, NullLogger<AuthController>.Instance) { ControllerContext = As(who, nameof(EmployeeRole.Employee)) };
        }

        public AppOptions Options => new() { SuperAdminEmployeeIds = OperatorId.ToString(), FullOperatorEmployeeIds = OperatorId.ToString() };

        private static ControllerContext As(Guid? who, string? role = null, bool operatorSession = false)
        {
            if (who is null)
                return new ControllerContext { HttpContext = new DefaultHttpContext() };
            var claims = new List<Claim> { new("sub", who.Value.ToString()), new("role", role ?? nameof(EmployeeRole.Admin)) };
            if (operatorSession) claims.Add(new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue));
            return new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) },
            };
        }

        /// <summary>One sign-in request, as the app serves it: its own controller and context.</summary>
        public AuthController Door()
        {
            var db = Context();
            var tenant = new TenantContext();
            tenant.Resolve(TenantA);
            return new AuthController(db, tenant, Hasher, new StubJwt(), Lockout, new NoPhotos(), new NoFace(), new NoPush(),
                Cache, NullLogger<AuthController>.Instance) { ControllerContext = As(null) };
        }

        public Task<IActionResult> AppLogin(string identifier, string pin) => Door().AppLogin(new LoginRequest(identifier, pin));
        public Task<IActionResult> Login(string identifier, string pin) => Door().Login(new LoginRequest(identifier, pin));
        public Task<IActionResult> OperatorLogin(string identifier, string pin) =>
            Door().OperatorLogin(new OperatorLoginRequest(identifier, pin), Options);

        public AdminController Admin() => new(Context(), Microsoft.Extensions.Options.Options.Create(new InvitationOptions()),
            Hasher, Lockout, Options, new NoPhotos(), NullLogger<AdminController>.Instance)
        { ControllerContext = As(AdminId) };

        public ManagerController Manager() => new(Context(), Hasher, new NoSummary(), Options, approvals: null, lockout: Lockout)
        { ControllerContext = As(ManagerId, nameof(EmployeeRole.Manager)) };

        public SuperAdminController Console()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantA);
            return new SuperAdminController(Context(), tenant, Hasher, new StubJwt(), Options, lockout: Lockout)
            { ControllerContext = As(OperatorId, operatorSession: true) };
        }

        public void Dispose()
        {
            foreach (var c in _contexts) c.Dispose();
            Cache.Dispose();
        }
    }

    /// <summary>The stub hasher, counting the PIN checks made against the seeded accounts' hash (never the decoy);
    /// optionally slow, so a burst of requests really does overlap.</summary>
    public sealed class CountingHasher : IPasswordHasher
    {
        private int _checks;
        public int Checks => _checks;
        public int DelayMs { get; set; }
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password)
        {
            if (hash == "hashed:" + Pin)
                Interlocked.Increment(ref _checks);
            if (DelayMs > 0) Thread.Sleep(DelayMs);
            return hash == "hashed:" + password;
        }
    }

    private sealed class StubJwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token:" + employee.Id;
        public string GenerateImpersonationToken(Employee employee, Guid impersonatedBy, bool readOnly = false) => "imp";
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

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private static int StatusOf(IActionResult r) => r is ObjectResult o ? o.StatusCode ?? 200 : 200;

    private static string TempPinOf(IActionResult r)
    {
        var ok = Assert.IsType<OkObjectResult>(r);
        return (string)ok.Value!.GetType().GetProperty("tempPin")!.GetValue(ok.Value)!;
    }

    // ─── SEC-006: one budget for the account ────────────────────────────────────────────────────────

    [Fact]
    public async Task Phone_and_email_through_every_door_spend_one_budget()
    {
        using var w = new World();
        // Eight wrong PINs spread over two identifiers and two doors: no single door-and-identifier key gets more than
        // three, so before this every one of them stayed open.
        for (var i = 0; i < 3; i++) Assert.Equal(401, StatusOf(await w.AppLogin(World.Phone, Wrong)));
        for (var i = 0; i < 3; i++) Assert.Equal(401, StatusOf(await w.Login(World.Email, Wrong)));
        Assert.Equal(401, StatusOf(await w.Login(World.Phone, Wrong)));
        Assert.Equal(429, StatusOf(await w.Login(World.Phone, Wrong)));      // the eighth locks the account

        // Locked on every door and identifier — the right PIN included, through a key that has seen no failure.
        Assert.Equal(429, StatusOf(await w.AppLogin(World.Email, Pin)));
        Assert.Equal(429, StatusOf(await w.Login(World.Email, Pin)));
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 7, 5, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task A_patient_script_through_the_doors_meets_the_accounts_day()
    {
        // The audit's reproduction end to end: seven wrong PINs, a pause past the 15-minute window, seven more — through
        // the app and the company door in turn, the phone on one and the e-mail on the other. No door ever saw eight in a
        // window, so it used to run for ever; the account's day stops it at the 30th PIN check.
        var clock = new ManualClock();
        using var w = new World(clock);
        for (var window = 0; window < 12; window++)
        {
            for (var i = 0; i < 7; i++)
                _ = window % 2 == 0 ? await w.AppLogin(World.Phone, Wrong) : await w.Login(World.Email, Wrong);
            clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        }

        Assert.Equal(MemoryCacheLoginLockoutStore.MaxFailuresPerDay, w.Hasher.Checks);   // 30 PINs checked, not 84
        Assert.Equal(429, StatusOf(await w.AppLogin(World.Phone, Pin)));                  // the right one waits too
    }

    [Fact]
    public async Task The_operator_console_shares_the_operators_budget()
    {
        // The console's door used to add a budget of its own on top of the app's and the company's.
        using var w = new World();
        for (var i = 0; i < 4; i++) Assert.Equal(401, StatusOf(await w.OperatorLogin(World.OperatorPhone, Wrong)));
        for (var i = 0; i < 3; i++) Assert.Equal(401, StatusOf(await w.AppLogin(World.OperatorPhone, Wrong)));
        Assert.Equal(429, StatusOf(await w.AppLogin(World.OperatorPhone, Wrong)));

        Assert.Equal(429, StatusOf(await w.OperatorLogin(World.OperatorPhone, Pin)));
    }

    [Fact]
    public async Task A_correct_sign_in_still_works_and_clears_the_account()
    {
        using var w = new World();
        for (var i = 0; i < 7; i++) await w.AppLogin(World.Phone, Wrong);
        Assert.Equal(200, StatusOf(await w.Login(World.Email, Pin)));      // 7 of 8 spent, the right PIN still opens

        // And the account's 15-minute count starts afresh: seven more wrong ones, through a key of their own, do not lock
        // it — without the clear, 7 + 7 would be well past the account's 8. (The 24-hour day keeps all fourteen: a
        // sign-in never clears it — LoginDayKeptOnSuccessTests.)
        for (var i = 0; i < 7; i++) Assert.Equal(401, StatusOf(await w.AppLogin(World.Email, Wrong)));
    }

    private static async Task LockAsync(World w)
    {
        for (var i = 0; i < 8; i++) await w.AppLogin(World.Phone, Wrong);
        Assert.Equal(429, StatusOf(await w.Login(World.Phone, Pin)));
    }

    [Fact]
    public async Task An_admins_reset_opens_the_account_at_once()
    {
        using var w = new World();
        await LockAsync(w);

        var pin = TempPinOf(await w.Admin().ResetPin(w.PersonId));

        Assert.Equal(200, StatusOf(await w.AppLogin(World.Phone, pin)));
    }

    [Fact]
    public async Task A_managers_reset_opens_it_too()
    {
        using var w = new World();
        await LockAsync(w);

        var pin = TempPinOf(await w.Manager().ResetPin(w.PersonId));

        Assert.Equal(200, StatusOf(await w.Login(World.Email, pin)));
    }

    [Fact]
    public async Task An_operators_reset_opens_it_too()
    {
        using var w = new World();
        await LockAsync(w);

        var pin = TempPinOf(await w.Console().ResetUserPin(w.PersonId));

        Assert.Equal(200, StatusOf(await w.AppLogin(World.Phone, pin)));
    }

    [Fact]
    public void Forget_clears_every_key_a_door_can_lock_on()
    {
        var store = new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions()));
        var person = new Employee { Id = Guid.NewGuid(), TenantId = TenantA, Email = "a@b.c", PhoneNumber = "501234567" };
        string[] keys =
        [
            LoginLockout.AccountKey(person.Id),
            LoginIdentity.LockoutKey(TenantA, "a@b.c"), LoginIdentity.LockoutKey(TenantA, "501234567"),
            $"applogin:{LoginIdentity.LockoutKey(Guid.Empty, "a@b.c")}", $"applogin:{LoginIdentity.LockoutKey(Guid.Empty, "501234567")}",
            $"oplogin:{LoginIdentity.LockoutKey(Guid.Empty, "a@b.c")}", $"oplogin:{LoginIdentity.LockoutKey(Guid.Empty, "501234567")}",
        ];
        foreach (var key in keys)
            for (var i = 0; i < 8; i++) store.RecordFailure(key);
        Assert.All(keys, k => Assert.True(store.IsLockedOut(k)));

        LoginLockout.Forget(store, person);

        Assert.All(keys, k => Assert.False(store.IsLockedOut(k)));
    }

    // ─── SEC-024: the per-IP cap ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_working_account_no_longer_holds_the_app_cap_at_zero()
    {
        // Guess at somebody else's number, sign in to your own, repeat. Each success used to pay one failure back, so the
        // 250-a-quarter-hour cap never came. Now the 251st guess meets it.
        using var w = new World();
        for (var i = 0; i < 250; i++)
        {
            Assert.Equal(401, StatusOf(await w.AppLogin($"+99455{i:D7}", Wrong)));
            if (i < 249)
                Assert.Equal(200, StatusOf(await w.AppLogin(World.Phone, Pin)));
        }
        Assert.Equal(429, StatusOf(await w.AppLogin("+994550009999", Wrong)));
        Assert.Equal(429, StatusOf(await w.AppLogin(World.Phone, Pin)));     // the address is spent, for everyone on it
    }

    [Fact]
    public async Task Nor_the_company_doors_cap()
    {
        using var w = new World();
        for (var i = 0; i < 250; i++)
        {
            Assert.Equal(401, StatusOf(await w.Login($"+99455{i:D7}", Wrong)));
            if (i < 249)
                Assert.Equal(200, StatusOf(await w.Login(World.Phone, Pin)));
        }
        Assert.Equal(429, StatusOf(await w.Login("+994550009999", Wrong)));
    }

    [Fact]
    public async Task Ones_own_typos_are_still_given_back()
    {
        // The self-healing a shared NAT needs: a person who mistyped and then got it right leaves no trace on the cap.
        using var w = new World();
        for (var i = 0; i < 3; i++) await w.AppLogin(World.Phone, Wrong);
        await w.AppLogin($"+99455{1:D7}", Wrong);                             // somebody else's failure stays
        Assert.Equal(4, w.Cache.Get<int>("applogin-ip:unknown"));

        Assert.Equal(200, StatusOf(await w.AppLogin(World.Phone, Pin)));

        Assert.Equal(1, w.Cache.Get<int>("applogin-ip:unknown"));
    }

    [Fact]
    public void Failures_arriving_together_are_all_counted_and_the_cap_is_never_overrun()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var taken = 0;
        Parallel.For(0, 2000, i =>
        {
            if (LoginIpBudget.TryReserve(cache, "login-ip:203.0.113.7", $"who-{i % 13}", 250, TimeSpan.FromMinutes(15)))
                Interlocked.Increment(ref taken);
        });
        Assert.Equal(250, taken);
        Assert.Equal(250, cache.Get<int>("login-ip:203.0.113.7"));
        Assert.True(LoginIpBudget.IsSpent(cache, "login-ip:203.0.113.7", 250));
    }

    [Fact]
    public async Task A_burst_at_many_numbers_from_one_address_stops_at_the_cap()
    {
        // Three hundred guesses at three hundred numbers, all at once. Checked first and counted last, every one of them
        // passed the check; now each takes its place before its PIN is checked, and the 251st finds none.
        using var w = new World();
        w.Hasher.DelayMs = 5;
        var results = await Task.WhenAll(Enumerable.Range(0, 300)
            .Select(i => Task.Run(() => w.AppLogin($"+99470{i:D7}", Wrong))));

        Assert.Equal(250, results.Count(r => StatusOf(r) == 401));
        Assert.Equal(50, results.Count(r => StatusOf(r) == 429));
    }

    [Fact]
    public async Task An_identifier_no_account_can_have_is_refused_and_leaves_nothing_behind()
    {
        // The body can be megabytes, and every failure keeps what was typed in memory for a while.
        using var w = new World();
        Assert.Equal(401, StatusOf(await w.AppLogin(new string('9', 5000), Wrong)));
        Assert.Equal(401, StatusOf(await w.Login(new string('a', 5000) + "@x.az", Wrong)));
        Assert.Equal(401, StatusOf(await w.OperatorLogin(new string('9', 5000), Wrong)));
        Assert.Equal(0, w.Cache.Count);
    }

    // ─── the review of 07.12.2026: what the account budget alone did not close ─────────────────────

    [Fact]
    public async Task A_second_account_on_the_same_number_is_no_pin_oracle()
    {
        // Somebody with a company of their own makes an account there on a colleague's number elsewhere, then sets its PIN
        // to each guess in turn. A guess that is not the colleague's PIN signed them in; the right one made two accounts
        // match and was refused — an answer about the colleague's PIN that charged the colleague nothing. Now each of those
        // sign-ins is a failed guess at the colleague's account, and once that is locked it is not tested at all.
        using var w = new World();
        var victim = w.PersonId;
        var decoyAccount = w.AddPerson(TenantB, World.Phone, "1111");

        var answers = new List<int>();
        foreach (var guess in new[] { "1001", "1002", "1003", "1004", "1005", "1006", "1007", "1008", Pin })
        {
            w.SetPin(decoyAccount, guess);                         // as the decoy account's own PIN change would
            answers.Add(StatusOf(await w.AppLogin(World.Phone, guess)));
        }

        Assert.All(answers, a => Assert.Equal(200, a));            // the right guess reads exactly like the wrong ones
        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(victim)));
    }

    [Fact]
    public async Task A_switched_off_decoy_is_no_pin_oracle_either()
    {
        // The same trick with both accounts switched off: a guess that is not the victim's PIN read «switched off» (the
        // decoy's own PIN) and charged the victim nothing. Now that answer is a failed guess at the victim too.
        using var w = new World();
        w.SwitchOff(w.PersonId);
        var decoyAccount = w.AddPerson(TenantB, World.Phone, "1111");
        w.SwitchOff(decoyAccount);

        foreach (var guess in new[] { "1001", "1002", "1003", "1004", "1005", "1006", "1007", "1008" })
        {
            w.SetPin(decoyAccount, guess);
            Assert.Equal(403, StatusOf(await w.AppLogin(World.Phone, guess)));
        }

        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(w.PersonId)));
    }

    [Fact]
    public async Task Current_pin_guesses_sent_together_run_no_more_checks_than_the_lock_allows()
    {
        using var w = new World();
        w.Hasher.DelayMs = 15;
        var sheet = () => w.SignedInAs(w.PersonId).ChangePassword(new ChangePasswordRequest(Wrong, "4826"));

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(sheet)));

        Assert.Equal(8, w.Hasher.Checks);
        Assert.Equal(7, results.Count(r => StatusOf(r) == 400));          // «wrong current PIN», attempts left
        Assert.Equal(23, results.Count(r => StatusOf(r) == 429));         // the 8th, which locked, and 22 never checked
    }

    [Fact]
    public async Task A_locked_account_does_not_shut_the_door_for_another_on_the_same_number()
    {
        using var w = new World();
        var other = w.AddPerson(TenantB, World.Phone, "1111", email: "baska@b.local");
        for (var i = 0; i < 8; i++) await w.LoginAt(TenantB, "baska@b.local", Wrong);   // the other account, at its company
        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(other)));

        Assert.Equal(200, StatusOf(await w.AppLogin(World.Phone, Pin)));                  // the person here still gets in
    }

    [Fact]
    public async Task A_switched_off_account_is_guessed_on_the_same_budget()
    {
        // Its right PIN is answered «switched off», and reactivating it keeps the PIN: guessing it used to cost only what
        // the four door keys allowed, with no day at all.
        using var w = new World();
        w.SwitchOff(w.PersonId);
        for (var i = 0; i < 4; i++) await w.AppLogin(World.Phone, Wrong);
        for (var i = 0; i < 4; i++) await w.Login(World.Email, Wrong);

        Assert.Equal(429, StatusOf(await w.AppLogin(World.Email, Pin)));  // not 403: a locked account is not tested
    }

    [Fact]
    public async Task The_current_pin_question_spends_the_account_budget()
    {
        // Whoever holds a session — a token left in a shared phone's account switcher — could ask «is this the current
        // PIN?» hundreds of times a day on the PIN-change sheet's own key, then sign in anywhere with the answer.
        using var w = new World();
        var sheet = w.SignedInAs(w.PersonId);
        for (var i = 0; i < 7; i++)
            Assert.Equal(400, StatusOf(await sheet.ChangePassword(new ChangePasswordRequest(Wrong, "4826"))));
        Assert.Equal(429, StatusOf(await sheet.ChangePassword(new ChangePasswordRequest(Wrong, "4826"))));

        Assert.Equal(429, StatusOf(await w.AppLogin(World.Phone, Pin)));  // the account is locked on every door
    }

    [Fact]
    public async Task Sending_an_invitation_again_opens_a_locked_account()
    {
        using var w = new World();
        var holder = w.AddPerson(TenantA, "+994507770055", "9999", email: "rehber@a.local", role: EmployeeRole.Admin,
            mustChangePin: true);
        w.SetContactEmail("rehber@a.local");
        for (var i = 0; i < 8; i++) await w.AppLogin("rehber@a.local", Wrong);
        Assert.True(w.Lockout.IsLockedOut(LoginLockout.AccountKey(holder)));

        var pin = TempPinOf(await w.Console().SendInvite(TenantA));

        Assert.Equal(200, StatusOf(await w.AppLogin("rehber@a.local", pin)));
    }

    [Fact]
    public async Task A_burst_of_guesses_runs_no_more_pin_checks_than_the_lock_allows()
    {
        // Fifty wrong PINs sent at once. Without one attempt at a time per identifier, all fifty passed «is it locked?»
        // before any had been counted: fifty PIN checks against a lock of eight.
        using var w = new World();
        w.Hasher.DelayMs = 15;

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => w.AppLogin(World.Phone, Wrong))));

        Assert.Equal(8, w.Hasher.Checks);
        Assert.Equal(7, results.Count(r => StatusOf(r) == 401));
        Assert.Equal(43, results.Count(r => StatusOf(r) == 429));
    }
}
