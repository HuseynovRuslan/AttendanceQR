using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>A measurement, not a test: it runs only with QRLOG_BENCH=1 as well as QRLOG_TEST_PG, and asserts nothing about
/// speed — a number on one machine is not a rule for another.</summary>
public sealed class PgBenchFactAttribute : FactAttribute
{
    public PgBenchFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(PgDatabase.Server) || Environment.GetEnvironmentVariable("QRLOG_BENCH") != "1")
            Skip = "A measurement, not a test: set QRLOG_TEST_PG and QRLOG_BENCH=1";
    }
}

/// <summary>
/// The server's half of a scan, timed on a real PostgreSQL (Faza 1, 04.12.2026): how long the endpoint takes, and how many
/// SQL statements it sends, for a check-in with a selfie and a check-out — one person after another, and forty at once.
/// Kept so the before/after of a change to the scan path can be measured the same way again: run it on both commits
/// against the same server, QRLOG_BENCH_OUT names a file the results are appended to. What it does NOT measure is
/// everything around the endpoint — the phone, the network, Caddy, authentication — which is most of what a person waits.
/// </summary>
public class ScanLatencyBench(ITestOutputHelper output)
{
    private const int People = 40;
    private const int Days = 5;

    /// <summary>Monday 16.11.2026, 08:00 in Baku.</summary>
    private static readonly DateTime FirstMorning = new(2026, 11, 16, 4, 0, 0, DateTimeKind.Utc);

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => _count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed record Sample(double Ms, int Statements, string? Action);

    [PgBenchFact]
    public async Task Scan_endpoint_time_and_statements()
    {
        await using var rig = await CreateAsync();
        var people = new List<(Guid Id, string Fingerprint)>();
        await using (var db = rig.Db())
        {
            for (var i = 0; i < People; i++)
            {
                var id = Guid.NewGuid();
                var fingerprint = $"bench-fp-{i}";
                db.Employees.Add(new Employee
                {
                    Id = id, TenantId = TenantId, FullName = $"Ölçü İşçi {i}", Email = $"{id:N}@t.local",
                    LocationId = rig.LocationId, Role = EmployeeRole.Employee, IsActive = true,
                    ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
                });
                db.DeviceBindings.Add(new DeviceBinding
                {
                    TenantId = TenantId, EmployeeId = id, DeviceFingerprint = fingerprint,
                    BoundAtUtc = DateTime.UtcNow, LastSeenAtUtc = DateTime.UtcNow, IsActive = true,
                });
                people.Add((id, fingerprint));
            }
            await db.SaveChangesAsync();
        }
        // The app's selfie is ~30–60 KB; the endpoint stores the bytes, it does not look at them.
        var selfie = Convert.ToBase64String(RandomNumberGenerator.GetBytes(45_000));

        // Warm-up: a whole day for everybody at once, so JIT and a connection pool as full as a morning peak's are not in
        // the numbers. (On Windows a new PostgreSQL connection is a new process — tens of milliseconds each.)
        var warmup = FirstMorning.AddDays(-7);
        await Task.WhenAll(people.Select(p => ScanOnce(rig, p.Id, p.Fingerprint, warmup, selfie)));
        await Task.WhenAll(people.Select(p => ScanOnce(rig, p.Id, p.Fingerprint, warmup.AddHours(9.5), null)));

        var checkIns = new List<Sample>();
        var checkOuts = new List<Sample>();
        for (var day = 0; day < Days; day++)
        {
            var morning = FirstMorning.AddDays(day);
            foreach (var (id, fingerprint) in people)
                checkIns.Add(await ScanOnce(rig, id, fingerprint, morning, selfie));
            foreach (var (id, fingerprint) in people)
                checkOuts.Add(await ScanOnce(rig, id, fingerprint, morning.AddHours(9.5), null));
        }

        // Everybody at once: the next Monday, forty arrivals together, then forty exits together.
        var together = FirstMorning.AddDays(7);
        var wall = Stopwatch.StartNew();
        var burstIn = await Task.WhenAll(people.Select(p => ScanOnce(rig, p.Id, p.Fingerprint, together, selfie)));
        var burstInWall = wall.Elapsed.TotalMilliseconds;
        wall.Restart();
        var burstOut = await Task.WhenAll(people.Select(p => ScanOnce(rig, p.Id, p.Fingerprint, together.AddHours(9.5), null)));
        var burstOutWall = wall.Elapsed.TotalMilliseconds;

        // Per scan, from the server's own counters: transactions, and WAL writes to disk — each committed write waits for
        // one, the part of a write a statement count does not show. Last, because reading the counters empties the pool.
        var commitDay = FirstMorning.AddDays(14);
        const int CommitSample = 20;
        var c0 = await CountersAsync(rig);
        foreach (var (id, fingerprint) in people.Take(CommitSample))
            await ScanOnce(rig, id, fingerprint, commitDay, selfie);
        var c1 = await CountersAsync(rig);
        foreach (var (id, fingerprint) in people.Take(CommitSample))
            await ScanOnce(rig, id, fingerprint, commitDay.AddHours(9.5), null);
        var c2 = await CountersAsync(rig);

        var report = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture, $"commit={Environment.GetEnvironmentVariable("QRLOG_BENCH_LABEL") ?? "?"} people={People} days={Days}");
        report.AppendLine(Line("check-in + selfie, one at a time", checkIns));
        report.AppendLine(Line("check-out, one at a time", checkOuts));
        report.AppendLine(Line($"check-in + selfie, {People} at once (wall {burstInWall:F0} ms)", burstIn));
        report.AppendLine(Line($"check-out, {People} at once (wall {burstOutWall:F0} ms)", burstOut));
        report.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"  per scan — transactions: check-in + selfie {(c1.Commits - c0.Commits) / (double)CommitSample:F2}, check-out {(c2.Commits - c1.Commits) / (double)CommitSample:F2}; WAL writes to disk: check-in + selfie {(c1.WalWrites - c0.WalWrites) / (double)CommitSample:F2}, check-out {(c2.WalWrites - c1.WalWrites) / (double)CommitSample:F2}"));
        var text = report.ToString();
        output.WriteLine(text);
        if (Environment.GetEnvironmentVariable("QRLOG_BENCH_OUT") is { Length: > 0 } file)
            await File.AppendAllTextAsync(file, text + Environment.NewLine);

        // Only that the scans did what they were for — the numbers above are the point.
        Assert.All(checkIns.Concat(burstIn), s => Assert.Equal("CheckIn", s.Action));
        Assert.All(checkOuts.Concat(burstOut), s => Assert.Equal("CheckOut", s.Action));
    }

    /// <summary>
    /// The server's own counters so far: transactions committed in the bench's database (every statement outside a
    /// transaction is one, read-only or not, and so is the pool's reset of a reused connection), and the times the
    /// write-ahead log was written out to disk (cluster-wide; on a quiet test server, the bench's). Closing the pool first
    /// makes every backend report its counts as it exits; they are read from the maintenance database, so the reading is
    /// not in them.
    /// </summary>
    private static async Task<(long Commits, long WalWrites)> CountersAsync(PgScanRig rig)
    {
        NpgsqlConnection.ClearAllPools();
        await Task.Delay(500);
        var name = new NpgsqlConnectionStringBuilder(rig.Database.ConnectionString).Database;
        await using var admin = new NpgsqlConnection(PgDatabase.Server);
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT (SELECT xact_commit FROM pg_stat_database WHERE datname = @n), (SELECT wal_write FROM pg_stat_wal)", admin);
        cmd.Parameters.AddWithValue("n", name!);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>One for the whole run, as production's is a singleton: what it caches is not looked up again per scan.</summary>
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions());

    private static async Task<Sample> ScanOnce(PgScanRig rig, Guid employeeId, string fingerprint, DateTime nowUtc, string? selfie)
    {
        var counter = new CommandCounter();
        await using var db = rig.Db(counter);
        var controller = rig.Controller(db, nowUtc, employeeId, Cache);
        var request = rig.Scan(Guid.NewGuid(), fingerprint: fingerprint, photoBase64: selfie);
        var watch = Stopwatch.StartNew();
        var result = await controller.Scan(request);
        watch.Stop();
        return new Sample(watch.Elapsed.TotalMilliseconds, counter.Count, Action(result));
    }

    private static string Line(string what, IReadOnlyCollection<Sample> samples)
    {
        var ms = samples.Select(s => s.Ms).Order().ToArray();
        var statements = samples.Select(s => s.Statements).Order().ToArray();
        double At(double q) => ms[(int)Math.Clamp(Math.Ceiling(q * ms.Length) - 1, 0, ms.Length - 1)];
        return string.Create(CultureInfo.InvariantCulture,
            $"  {what}: n={ms.Length} p50={At(0.50):F1} ms p95={At(0.95):F1} ms max={ms[^1]:F1} ms mean={ms.Average():F1} ms; SQL statements p50={statements[statements.Length / 2]} (min {statements[0]}, max {statements[^1]})");
    }
}
