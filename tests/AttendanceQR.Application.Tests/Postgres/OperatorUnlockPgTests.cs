using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.DailyReport;
using AttendanceQR.Api.OperatorUnlock;
using AttendanceQR.Api.Ops;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using static AttendanceQR.Application.Tests.OperatorUnlockTestKit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The break-glass code against a real PostgreSQL (B1.1 part 2): what the in-memory store cannot show. Requests that
/// arrive together get no more PIN checks than the code has attempts (R-05), two correct sign-ins open one session, the
/// issue limits hold when the command runs twice at once, the sign-in's own SQL enforces the limits (R-14), the
/// migration applies, and ops mode migrates nothing.
/// </summary>
public class OperatorUnlockPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000b1301");
    private const string Phone = "+994507771301";

    private sealed class Rig : IAsyncDisposable
    {
        public PgDatabase Database { get; private set; } = null!;
        public Guid OperatorId { get; } = Guid.NewGuid();
        public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
        public MemoryCacheLoginLockoutStore Lockout { get; } = new(new MemoryCache(new MemoryCacheOptions()));
        public CountingPinChecker Hasher { get; } = new();
        public AppOptions Options { get; private set; } = null!;
        public JwtService Jwt { get; } = new(Microsoft.Extensions.Options.Options.Create(new JwtOptions
        {
            Issuer = "b11", Audience = "b11", SigningKey = "b11-pg-test-signing-key-with-enough-bytes-0123456789",
        }));

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig { Database = await PgDatabase.CreateAsync() };
            rig.Options = new AppOptions { SuperAdminEmployeeIds = rig.OperatorId.ToString(), FullOperatorEmployeeIds = rig.OperatorId.ToString() };
            await using var db = rig.Db(TenantId);
            var branch = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "b11pg", DisplayName = "T", IsActive = true });
            db.Locations.Add(new Location
            {
                Id = branch, TenantId = TenantId, Name = "Mərkəz", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
            });
            db.Employees.Add(new Employee
            {
                Id = rig.OperatorId, TenantId = TenantId, FullName = "Operator Sahib", Role = EmployeeRole.Admin, LocationId = branch,
                PhoneNumber = PhoneNumbers.Normalize(Phone), IsActive = true, ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1),
                PasswordHash = "hashed:" + Pin, TokenVersion = 2,
            });
            await db.SaveChangesAsync();
            return rig;
        }

        public AppDbContext Db(Guid? tenantId = null)
        {
            var tenant = new TenantContext();
            if (tenantId is Guid t)
                tenant.Resolve(t);
            return Database.Context(tenant);
        }

        /// <summary>The account's day spent: locked for 24 hours.</summary>
        public void Lock()
        {
            for (var i = 0; i < MemoryCacheLoginLockoutStore.MaxFailuresPerDay; i++)
                Lockout.RecordAccountFailure(LoginLockout.AccountKey(OperatorId));
        }

        /// <summary>One request, as production serves it: a controller and a database connection of its own.</summary>
        public async Task<IActionResult> SignInAsync(string pin, string code)
        {
            await using var db = Db();
            return await new AuthController(db, new TenantContext(), Hasher, Jwt, Lockout, new NoPhotoStore(), new NoFaceMatch(),
                    new NoPushNotifier(), Cache, new ListLogger<AuthController>())
                { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }
                .OperatorLogin(new OperatorLoginRequest(Phone, pin, code), Options, new OperatorUnlockOptions { Enabled = true });
        }

        public async Task<(OperatorUnlockCode Row, string Code)> IssueAsync()
        {
            await using var db = Db();
            return await OperatorUnlockTestKit.IssueAsync(db, OperatorId, DateTime.UtcNow);
        }

        public async Task<OperatorUnlockCode> CodeAsync(Guid id)
        {
            await using var db = Db();
            return await db.OperatorUnlockCodes.AsNoTracking().SingleAsync(c => c.Id == id);
        }

        public async Task<int> AuditCountAsync(string action)
        {
            await using var db = Db();
            return await db.SuperAdminAuditLogs.CountAsync(a => a.Action == action);
        }

        public async ValueTask DisposeAsync()
        {
            Cache.Dispose();
            await Database.DisposeAsync();
        }
    }

    // ─── the schema ─────────────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task The_migration_applies_and_makes_the_global_table_the_model_expects()
    {
        await using var rig = await Rig.CreateAsync();
        await using var conn = new NpgsqlConnection(rig.Database.ConnectionString);
        await conn.OpenAsync();

        var columns = new Dictionary<string, (string Type, bool Nullable)>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT column_name, data_type, is_nullable FROM information_schema.columns WHERE table_name = 'OperatorUnlockCodes'", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                columns[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2) == "YES");

        Assert.Equal(new Dictionary<string, (string, bool)>
        {
            ["Id"] = ("uuid", false), ["EmployeeId"] = ("uuid", false), ["CodeHash"] = ("bytea", false),
            ["CreatedAtUtc"] = ("timestamp with time zone", false), ["ExpiresAtUtc"] = ("timestamp with time zone", false),
            ["UsedAtUtc"] = ("timestamp with time zone", true), ["RevokedAtUtc"] = ("timestamp with time zone", true),
            ["AttemptsLeft"] = ("integer", false), ["IssuedBy"] = ("character varying", false), ["Reason"] = ("character varying", false),
        }, columns);

        await using (var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM pg_indexes WHERE tablename = 'OperatorUnlockCodes' AND indexname = 'IX_OperatorUnlockCodes_EmployeeId'", conn))
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        await using (var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '20261208160000_OperatorUnlockCodes'", conn))
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        // Global: no tenant column, no foreign key.
        await using (var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.table_constraints WHERE table_name = 'OperatorUnlockCodes' AND constraint_type = 'FOREIGN KEY'", conn))
            Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }

    // ─── R-05: an attempt is taken before the PIN is looked at ──────────────────────────────────────

    [PgFact]
    public async Task Ten_sign_ins_at_once_with_one_code_run_exactly_three_PIN_checks()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Lock();
        var (row, code) = await rig.IssueAsync();
        rig.Hasher.DelayMs = 100;   // so the requests really are in flight together

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => rig.SignInAsync(WrongPin, code))));

        Assert.Equal(3, rig.Hasher.Checks);
        Assert.Equal(3, answers.Count(a => Error(a) == "InvalidCredentials"));
        Assert.Equal(7, answers.Count(a => Error(a) == "BypassCodeInvalid"));
        Assert.Equal(new[] { 0, 1, 2 }, answers.Where(a => Error(a) == "InvalidCredentials").Select(a => Remaining(a)!.Value).OrderBy(x => x));
        Assert.Equal(0, (await rig.CodeAsync(row.Id)).AttemptsLeft);
        Assert.Equal(3, await rig.AuditCountAsync(OperatorUnlockAudit.Failed));
    }

    [PgFact]
    public async Task Two_correct_sign_ins_at_once_open_exactly_one_session()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Lock();
        var (row, code) = await rig.IssueAsync();
        rig.Hasher.Rendezvous = 2;   // both take their attempt before either PIN check is done — waited for, not slept on

        var answers = await Task.WhenAll(Task.Run(() => rig.SignInAsync(Pin, code)), Task.Run(() => rig.SignInAsync(Pin, code)));

        Assert.Equal(2, rig.Hasher.Checks);                        // both were let as far as the PIN …
        Assert.Single(answers, a => Status(a) == 200);             // … and one of them in
        Assert.Single(answers, a => Error(a) == "BypassCodeInvalid");
        var stored = await rig.CodeAsync(row.Id);
        Assert.NotNull(stored.UsedAtUtc);
        Assert.Equal(1, stored.AttemptsLeft);
        Assert.Equal(1, await rig.AuditCountAsync(OperatorUnlockAudit.Used));
    }

    [PgFact]
    public async Task Ten_correct_sign_ins_at_once_still_open_one()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Lock();
        var (_, code) = await rig.IssueAsync();
        rig.Hasher.DelayMs = 100;

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => rig.SignInAsync(Pin, code))));

        Assert.Single(answers, a => Status(a) == 200);
        Assert.Equal(9, answers.Count(a => Error(a) == "BypassCodeInvalid"));
        Assert.True(rig.Hasher.Checks <= 3);
        Assert.Equal(1, await rig.AuditCountAsync(OperatorUnlockAudit.Used));
        // And still locked for everybody without a code.
        Assert.Equal(429, Status(await rig.SignInAsync(Pin, "")));
    }

    // ─── R-14: the sign-in's SQL enforces the limits itself ─────────────────────────────────────────

    private static OperatorUnlockCode Hand(Guid who, string code, DateTime at, Action<OperatorUnlockCode>? shape = null)
    {
        var row = new OperatorUnlockCode
        {
            EmployeeId = who, CodeHash = UnlockCode.Hash(code), CreatedAtUtc = at, ExpiresAtUtc = at.AddMinutes(30),
            AttemptsLeft = 3, IssuedBy = "hand", Reason = "hand-written row",
        };
        shape?.Invoke(row);
        return row;
    }

    [PgFact]
    public async Task The_sign_ins_SQL_takes_no_rows_word_for_its_limits()
    {
        await using var rig = await Rig.CreateAsync();
        var now = DateTime.UtcNow;
        async Task<bool> Opens(Guid who, string code, IEnumerable<Guid>? ids = null)
        {
            await using var db = rig.Db();
            return await OperatorUnlockCodes.ReserveAttemptAsync(db, (ids ?? [who]).ToList(), UnlockCode.Hash(code), now, CancellationToken.None) is not null;
        }
        async Task AddAsync(params OperatorUnlockCode[] rows)
        {
            await using var db = rig.Db();
            db.OperatorUnlockCodes.AddRange(rows);
            await db.SaveChangesAsync();
        }

        var good = Guid.NewGuid();
        await AddAsync(Hand(good, "AAAABBBBCCCC", now.AddMinutes(-5)));
        Assert.True(await Opens(good, "AAAABBBBCCCC"));
        Assert.False(await Opens(good, "AAAABBBBCCCD"));                               // not this code
        Assert.False(await Opens(Guid.NewGuid(), "AAAABBBBCCCC"));                     // not this account
        Assert.True(await Opens(good, "AAAABBBBCCCC", [Guid.NewGuid(), good]));        // one of the candidates: yes

        var many = Guid.NewGuid();
        await AddAsync(Hand(many, "DDDDEEEEFFFF", now.AddMinutes(-5), r => r.AttemptsLeft = 50));
        Assert.False(await Opens(many, "DDDDEEEEFFFF"));

        var longLived = Guid.NewGuid();
        await AddAsync(Hand(longLived, "GGGGHHHHJJJJ", now.AddMinutes(-45), r => r.ExpiresAtUtc = now.AddDays(30)));
        Assert.False(await Opens(longLived, "GGGGHHHHJJJJ"));

        var future = Guid.NewGuid();
        await AddAsync(Hand(future, "KKKKLLLLMMMM", now.AddMinutes(5)));
        Assert.False(await Opens(future, "KKKKLLLLMMMM"));

        var superseded = Guid.NewGuid();
        await AddAsync(Hand(superseded, "NNNNPPPPQQQQ", now.AddMinutes(-25)), Hand(superseded, "RRRRSSSSTTTT", now.AddMinutes(-12)));
        Assert.False(await Opens(superseded, "NNNNPPPPQQQQ"));
        Assert.True(await Opens(superseded, "RRRRSSSSTTTT"));

        var fourth = Guid.NewGuid();
        await AddAsync(Hand(fourth, "2222333344A5", now.AddHours(-20)), Hand(fourth, "2222333344A6", now.AddHours(-10)),
            Hand(fourth, "2222333344A7", now.AddHours(-2)), Hand(fourth, "2222333344A8", now.AddMinutes(-1)));
        Assert.False(await Opens(fourth, "2222333344A8"));

        var crowded = Guid.NewGuid();
        await AddAsync(Hand(crowded, "UUUUVVVVWWWW", now.AddMinutes(-8)), Hand(crowded, "XXXXYYYYZZZZ", now.AddMinutes(-2)));
        Assert.False(await Opens(crowded, "XXXXYYYYZZZZ"));

        var used = Guid.NewGuid();
        await AddAsync(Hand(used, "23452345ABAB", now.AddMinutes(-5), r => r.UsedAtUtc = now.AddMinutes(-1)));
        Assert.False(await Opens(used, "23452345ABAB"));

        var revoked = Guid.NewGuid();
        await AddAsync(Hand(revoked, "67896789CDCD", now.AddMinutes(-5), r => r.RevokedAtUtc = now.AddMinutes(-1)));
        Assert.False(await Opens(revoked, "67896789CDCD"));
    }

    [PgFact]
    public async Task Used_once_in_SQL_and_revoked_stays_revoked()
    {
        await using var rig = await Rig.CreateAsync();
        var (row, code) = await rig.IssueAsync();
        var now = DateTime.UtcNow;
        await using (var db = rig.Db())
            Assert.NotNull(await OperatorUnlockCodes.ReserveAttemptAsync(db, [rig.OperatorId], UnlockCode.Hash(code), now, CancellationToken.None));
        await using (var db = rig.Db())
            Assert.True(await OperatorUnlockCodes.ConsumeAsync(db, row.Id, now, new SuperAdminAuditLog { Action = "t", ActorName = "t" }, CancellationToken.None));
        await using (var db = rig.Db())
            Assert.False(await OperatorUnlockCodes.ConsumeAsync(db, row.Id, now, new SuperAdminAuditLog { Action = "t", ActorName = "t" }, CancellationToken.None));
        await using (var db = rig.Db())
            Assert.Null(await OperatorUnlockCodes.ReserveAttemptAsync(db, [rig.OperatorId], UnlockCode.Hash(code), now, CancellationToken.None));
        // A used code is not turned into a revoked one; the audit row is written all the same.
        await using (var db = rig.Db())
            Assert.False(await OperatorUnlockCodes.RevokeAsync(db, row.Id, now, new SuperAdminAuditLog { Action = "r", ActorName = "t" }, CancellationToken.None));
        Assert.Null((await rig.CodeAsync(row.Id)).RevokedAtUtc);
        Assert.Equal(1, await rig.AuditCountAsync("r"));
    }

    // ─── the issue limits under commands run together ───────────────────────────────────────────────

    [PgFact]
    public async Task The_issue_limits_hold_when_the_command_runs_ten_times_at_once()
    {
        await using var rig = await Rig.CreateAsync();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var sender = new OperatorUnlockOpsTests.FakeSender();

        async Task<int> CommandAsync()
        {
            var parsed = OpsArguments.TryParse(["ops", "operator-unlock", "--employee", rig.OperatorId.ToString(), "--by", "deploy", "--from", "local"],
                out var args, out _);
            Assert.True(parsed);
            return await new OpsRunner(new OpsEnvironment
            {
                CreateDb = tenant => rig.Database.Context(tenant),
                App = rig.Options,
                Unlock = new OperatorUnlockOptions { Enabled = true, TelegramBotToken = "1:t", TelegramChatId = "42" },
                Sender = sender,
                Input = new StringReader("Paralel əmr sınağı, ən azı on simvol"),
                Output = TextWriter.Null,
                Errors = TextWriter.Null,
                Clock = clock,
            }).RunAsync(args!, CancellationToken.None);
        }

        async Task<int[]> BurstAsync() => await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(CommandAsync)));

        var first = await BurstAsync();
        clock.Advance(TimeSpan.FromMinutes(11));
        var second = await BurstAsync();
        clock.Advance(TimeSpan.FromMinutes(11));
        var third = await BurstAsync();
        clock.Advance(TimeSpan.FromMinutes(11));
        var fourth = await BurstAsync();

        foreach (var burst in new[] { first, second, third })
        {
            Assert.Single(burst, e => e == OpsExit.Ok);
            Assert.Equal(9, burst.Count(e => e == OpsExit.Refused));
        }
        Assert.All(fourth, e => Assert.Equal(OpsExit.Refused, e));   // three a day
        Assert.Equal(3, sender.Sent.Count);
        await using var db = rig.Db();
        Assert.Equal(3, await db.OperatorUnlockCodes.CountAsync());
        Assert.Equal(1, await db.OperatorUnlockCodes.CountAsync(c => c.RevokedAtUtc == null));
        Assert.Equal(3, await db.SuperAdminAuditLogs.CountAsync(a => a.Action == OperatorUnlockAudit.Issued));
        Assert.Equal(37, await db.SuperAdminAuditLogs.CountAsync(a => a.Action == OperatorUnlockAudit.Refused));
    }

    [PgFact]
    public async Task On_postgres_an_undelivered_code_is_revoked_and_a_revocation_ends_the_sessions()
    {
        await using var rig = await Rig.CreateAsync();
        var sender = new OperatorUnlockOpsTests.FakeSender { Answer = new TelegramResult(false, "502: Bad Gateway") };
        var env = (string stdin) => new OpsEnvironment
        {
            CreateDb = tenant => rig.Database.Context(tenant), App = rig.Options,
            Unlock = new OperatorUnlockOptions { Enabled = true, TelegramBotToken = "1:t", TelegramChatId = "42" },
            Sender = sender, Input = new StringReader(stdin), Output = TextWriter.Null, Errors = TextWriter.Null,
        };
        OpsArguments.TryParse(["ops", "operator-unlock", "--employee", rig.OperatorId.ToString(), "--by", "deploy", "--from", "local"], out var unlock, out _);
        OpsArguments.TryParse(["ops", "operator-revoke-sessions", "--employee", rig.OperatorId.ToString(), "--by", "deploy", "--from", "local"], out var revoke, out _);

        Assert.Equal(OpsExit.NotSent, await new OpsRunner(env("Telegram sınağı üçün səbəb")).RunAsync(unlock!, CancellationToken.None));
        await using (var db = rig.Db())
        {
            Assert.NotNull((await db.OperatorUnlockCodes.SingleAsync()).RevokedAtUtc);
            Assert.Equal(1, await db.SuperAdminAuditLogs.CountAsync(a => a.Action == OperatorUnlockAudit.NotSent));
        }

        var row = Hand(rig.OperatorId, "ABCDABCDABCD", DateTime.UtcNow);   // a code nobody has used
        await using (var db = rig.Db())
        {
            db.OperatorUnlockCodes.Add(row);
            await db.SaveChangesAsync();
        }
        Assert.Equal(OpsExit.Ok, await new OpsRunner(env("Şübhəli giriş, sessiyaları bitir")).RunAsync(revoke!, CancellationToken.None));
        await using (var db = rig.Db(TenantId))
        {
            Assert.Equal(3, (await db.Employees.SingleAsync(e => e.Id == rig.OperatorId)).TokenVersion);
            Assert.NotNull((await db.OperatorUnlockCodes.SingleAsync(c => c.Id == row.Id)).RevokedAtUtc);
            Assert.Equal(1, await db.SuperAdminAuditLogs.CountAsync(a => a.Action == OperatorUnlockAudit.SessionsRevoked));
        }
    }

    // ─── retention ──────────────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Retention_deletes_codes_a_month_old_and_nothing_younger()
    {
        await using var rig = await Rig.CreateAsync();
        var now = DateTime.UtcNow;
        await using (var db = rig.Db())
        {
            db.OperatorUnlockCodes.AddRange(
                Hand(Guid.NewGuid(), "AAAABBBBCCCC", now.AddDays(-31)),
                Hand(Guid.NewGuid(), "DDDDEEEEFFFF", now.AddDays(-29)),
                Hand(Guid.NewGuid(), "GGGGHHHHJJJJ", now));
            await db.SaveChangesAsync();
        }

        await using (var db = rig.Db())
            Assert.Equal(1, await OperatorUnlockCodes.PruneAsync(db, now, CancellationToken.None));

        await using (var db = rig.Db())
            Assert.Equal(2, await db.OperatorUnlockCodes.CountAsync());
    }

    // ─── ops mode migrates nothing ──────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Ops_mode_against_an_empty_database_creates_nothing_in_it()
    {
        // The web app migrates at start; ops mode must not — a command run against the wrong database, or before a
        // release's migration, fails instead of changing the schema. The real process, against a database with no tables.
        var name = "qrlog_it_empty_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(PgDatabase.Server))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(PgDatabase.Server) { Database = name }.ConnectionString;
            var operatorId = Guid.NewGuid();
            var (exit, output, errors) = await OperatorUnlockOpsTests.RunProcessAsync(new Dictionary<string, string?>
            {
                ["ConnectionStrings__DefaultConnection"] = connection,
                ["App__SuperAdminEmployeeIds"] = operatorId.ToString(),
            }, "ops", "operator-show", "--employee", operatorId.ToString());

            Assert.Equal(OpsExit.Failed, exit);
            Assert.Contains("FAILED", errors);
            Assert.DoesNotContain("Now listening", output + errors);

            NpgsqlConnection.ClearAllPools();
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync();
            await using var tables = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'", conn);
            Assert.Equal(0L, await tables.ExecuteScalarAsync());
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(PgDatabase.Server);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
