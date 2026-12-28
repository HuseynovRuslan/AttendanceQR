using System.Security.Cryptography;
using System.Text;
using AttendanceQR.Api;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// A test that needs a real PostgreSQL, and is SKIPPED — never faked — when there is none. The in-memory store cannot
/// answer the questions these tests ask: what a transaction rolls back, what an index refuses under two requests at
/// once, what a lock makes wait. QRLOG_TEST_PG names the server (a connection string to its maintenance database);
/// locally a throwaway PostgreSQL 16, in CI the job's postgres service.
///
/// CI sets QRLOG_REQUIRE_PG=1 (Faza 1 review, F6): there a missing QRLOG_TEST_PG is a broken job, not a reason to skip,
/// so these tests run and fail instead of turning the job green with the scan's transaction tests quietly not run.
/// </summary>
public sealed class PgFactAttribute : FactAttribute
{
    public PgFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(PgDatabase.Server) && !PgDatabase.Required)
            Skip = "Needs a real PostgreSQL: set QRLOG_TEST_PG, e.g. Host=127.0.0.1;Port=55432;Username=postgres";
    }
}

/// <summary>A <see cref="PgFactAttribute"/> with cases: skipped, and required, exactly as it is.</summary>
public sealed class PgTheoryAttribute : TheoryAttribute
{
    public PgTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(PgDatabase.Server) && !PgDatabase.Required)
            Skip = "Needs a real PostgreSQL: set QRLOG_TEST_PG, e.g. Host=127.0.0.1;Port=55432;Username=postgres";
    }
}

/// <summary>
/// One database per test, cloned from a template that has every migration applied — so what is tested is the schema
/// production runs, its unique and filtered indexes included, and not a model the in-memory store makes up. Faza 1
/// (04.12.2026): the check-in's commit, its idempotency ledger and its locking are about exactly those.
/// </summary>
public sealed class PgDatabase : IAsyncDisposable
{
    public static string? Server => Environment.GetEnvironmentVariable("QRLOG_TEST_PG");

    /// <summary>QRLOG_REQUIRE_PG=1: a real PostgreSQL must be there (CI) — see <see cref="PgFactAttribute"/>.</summary>
    public static bool Required => Environment.GetEnvironmentVariable("QRLOG_REQUIRE_PG") == "1";

    private static readonly SemaphoreSlim TemplateGate = new(1, 1);
    private static string? _template;

    private readonly string _name;

    public string ConnectionString { get; }

    private PgDatabase(string name)
    {
        _name = name;
        ConnectionString = new NpgsqlConnectionStringBuilder(Server) { Database = name }.ConnectionString;
    }

    public static async Task<PgDatabase> CreateAsync()
    {
        if (string.IsNullOrWhiteSpace(Server))
            throw new InvalidOperationException("QRLOG_REQUIRE_PG=1 but QRLOG_TEST_PG is not set: this job must give the tests a real PostgreSQL.");
        var template = await TemplateAsync();
        var name = "qrlog_it_" + Guid.NewGuid().ToString("N");
        await AdminAsync($"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\"");
        return new PgDatabase(name);
    }

    /// <summary>A context on this database set up as the API's own are — ScanConnectionGuard registered, as in Program.cs
    /// — and with <paramref name="interceptors"/> after it.</summary>
    public AppDbContext Context(TenantContext tenant, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString)
            .AddInterceptors(AsTheApiDoes(interceptors))
            .Options, tenant);

    /// <summary>The API's own interceptor (Program.cs) first, then the test's.</summary>
    public static IInterceptor[] AsTheApiDoes(IInterceptor[] interceptors) => [ScanConnectionGuard.Instance, .. interceptors];

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await AdminAsync($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)");
    }

    /// <summary>
    /// The migrated template, built once per schema: it is named after the migrations it holds — every one of them, so a
    /// second run reuses it, and it is built under a temporary name and renamed only when complete, so an interrupted run
    /// never leaves a half-migrated template behind for the next one.
    ///
    /// Every one, not the newest: two branches that each add migrations on the same days interleave their ids, so a
    /// merge can bring in a migration OLDER than the newest one. A template named after the newest alone was reused
    /// without it, and every test that touched the merged columns failed on a schema production would never have.
    /// </summary>
    private static async Task<string> TemplateAsync()
    {
        await TemplateGate.WaitAsync();
        try
        {
            if (_template is not null)
                return _template;

            string migrations;
            await using (var probe = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Server).Options, new TenantContext()))
                migrations = string.Join("\n", probe.Database.GetMigrations());
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(migrations)))[..16].ToLowerInvariant();
            var name = "qrlog_it_tpl_" + hash;

            if (!await AdminExistsAsync(name))
            {
                var building = name + "_tmp";
                await AdminAsync($"DROP DATABASE IF EXISTS \"{building}\" WITH (FORCE)");
                await AdminAsync($"CREATE DATABASE \"{building}\"");
                var cs = new NpgsqlConnectionStringBuilder(Server) { Database = building }.ConnectionString;
                await using (var db = new AppDbContext(
                    new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options, new TenantContext()))
                    await db.Database.MigrateAsync();
                NpgsqlConnection.ClearAllPools();
                await AdminAsync($"ALTER DATABASE \"{building}\" RENAME TO \"{name}\"");
            }

            _template = name;
            return name;
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    private static async Task AdminAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Server);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<bool> AdminExistsAsync(string database)
    {
        await using var conn = new NpgsqlConnection(Server);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @n", conn);
        cmd.Parameters.AddWithValue("n", database);
        return await cmd.ExecuteScalarAsync() is not null;
    }
}
