using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Api.SiteVisits;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The opt-in modules («Sahə ziyarəti», «Saatlıq icazə», «Çıxış selfisi») on a real PostgreSQL at the size of a large
/// customer: one company of 2 000 people at 50 branches, 400 of them in the field, three months of visits and hourly
/// leave, a month of attendance, and an exit-selfie queue backed up by an hour's storage outage.
///
/// For each screen and job the modules added, it times the call as the server makes it (a fresh context per call, as
/// per request) and puts the heaviest SQL statement it sent through EXPLAIN ANALYZE — the plan says whether an index
/// carries it, which no in-memory test can. And the scan itself, with the modules on and off in the same run.
///
/// A measurement, not a test (PgBenchFact): QRLOG_TEST_PG and QRLOG_BENCH=1. It asserts only that each call did what it
/// is for; the numbers are the point. QRLOG_BENCH_OUT names a file the report, plans included, is appended to.
/// </summary>
public class OptInModulesBench(ITestOutputHelper output)
{
    private const int Branches = 50;
    private const int People = 2000;
    private const int FieldStaff = 400;
    private const int VisitsPerFieldDay = 4;
    private const int HistoryDays = 90;
    private const int AttendanceDays = 30;
    private const int QueueBacklog = 300;
    private const int Runs = 25;

    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private static readonly AppOptions App = new() { TimeZone = "Asia/Baku" };

    /// <summary>Monday 07.12.2026, 15:00 in Baku — mid-afternoon, people at work, the board and the badges in use.</summary>
    private static readonly DateTime Now = new(2026, 12, 7, 11, 0, 0, DateTimeKind.Utc);

    private static readonly DateOnly Today = new(2026, 12, 7);

    private static readonly string AllModules =
        string.Join(',', TenantFeatures.SiteVisits, TenantFeatures.HourlyLeave, TenantFeatures.ExitFaceCheck);

    private sealed record World(
        PgScanRig Rig, Guid Admin, Guid BranchManager, Guid AreaManager, Guid FieldWorker, Guid OfficeWorker,
        List<Guid> BranchIds);

    [PgBenchFact]
    public async Task The_modules_screens_and_jobs_at_a_large_customers_size()
    {
        await using var rig = await CreateAsync();
        var seedWatch = Stopwatch.StartNew();
        var world = await SeedAsync(rig);
        var seeded = seedWatch.Elapsed;

        var report = new StringBuilder();
        var plans = new StringBuilder();
        report.AppendLine(CultureInfo.InvariantCulture,
            $"opt-in modules bench — label={Environment.GetEnvironmentVariable("QRLOG_BENCH_LABEL") ?? "?"}; PostgreSQL {await ServerVersionAsync(rig)}");
        report.AppendLine(CultureInfo.InvariantCulture,
            $"  seeded in {seeded.TotalSeconds:F0} s: {await CountsAsync(rig)}");

        var siteVisitsAdmin = () => VisitsDesk(rig, world.Admin, "Admin");
        var siteVisitsManager = () => VisitsDesk(rig, world.BranchManager, "Manager");
        var siteVisitsArea = () => VisitsDesk(rig, world.AreaManager, "Manager");

        // ---- «Sahə ziyarəti» --------------------------------------------------------------------------------------
        await Measure(report, plans, rig, "visits: admin, the list (7 days, all — capped at 1 000)",
            db => siteVisitsAdmin()(db).List(null, null, null, null, null, null), Ok);
        await Measure(report, plans, rig, "visits: admin, «needs a decision», 92 days",
            db => siteVisitsAdmin()(db).List(Today.AddDays(-91), Today, null, null, null, "review"), Ok);
        await Measure(report, plans, rig, "visits: admin, one person, 92 days",
            db => siteVisitsAdmin()(db).List(Today.AddDays(-91), Today, world.FieldWorker, null, null, null), Ok);
        await Measure(report, plans, rig, "visits: branch manager (1 branch), the list (7 days)",
            db => siteVisitsManager()(db).List(null, null, null, null, null, null), Ok);
        await Measure(report, plans, rig, "visits: area manager (10 branches), «needs a decision», 92 days",
            db => siteVisitsArea()(db).List(Today.AddDays(-91), Today, null, null, null, "review"), Ok);
        await Measure(report, plans, rig, "visits: the menu badge, admin",
            db => siteVisitsAdmin()(db).ReviewCount(), Ok);
        await Measure(report, plans, rig, "visits: the menu badge, branch manager",
            db => siteVisitsManager()(db).ReviewCount(), Ok);
        await Measure(report, plans, rig, "visits: the menu badge, area manager",
            db => siteVisitsArea()(db).ReviewCount(), Ok);
        await Measure(report, plans, rig, "visits: the employee's own (30 days)",
            db => As(new SiteVisitsController(db, NullLogger<SiteVisitsController>.Instance, clock: new Clock(Now)),
                world.FieldWorker, "Employee").Mine(30), Ok);
        await Measure(report, plans, rig, "visits: the background face check's due query (nothing due)",
            db => Wrap(new SiteVisitFaceCheck(db, null, null, 90, NullLogger.Instance).RunAsync(Now, 25, CancellationToken.None)),
            _ => true);

        // ---- «Saatlıq icazə» --------------------------------------------------------------------------------------
        await Measure(report, plans, rig, "leave: admin, the list (pending first, 500)",
            db => LeaveDesk(db, world.Admin, "Admin").List(null, null, null, null), Ok);
        await Measure(report, plans, rig, "leave: branch manager, the list",
            db => LeaveDesk(db, world.BranchManager, "Manager").List(null, null, null, null), Ok);
        await Measure(report, plans, rig, "leave: the menu badge, admin",
            db => LeaveDesk(db, world.Admin, "Admin").PendingCount(), Ok);
        await Measure(report, plans, rig, "leave: the menu badge, area manager",
            db => LeaveDesk(db, world.AreaManager, "Manager").PendingCount(), Ok);
        await Measure(report, plans, rig, "leave: the employee's own (default range)",
            db => As(new HourlyLeavesController(db, App, NullLogger<HourlyLeavesController>.Instance, clock: new Clock(Now)),
                world.OfficeWorker, "Employee").Mine(null, null), Ok);
        var askDay = Today.AddDays(1);
        var asked = 0;
        await Measure(report, plans, rig, "leave: an employee asks (rules, overlap check, write, managers told)",
            db =>
            {
                // A new quarter-hour each time, so every ask is a fresh request and none overlaps the one before.
                var start = new TimeOnly(10, 0).AddMinutes(15 * (Interlocked.Increment(ref asked) % 28));
                return As(new HourlyLeavesController(db, App, NullLogger<HourlyLeavesController>.Instance, clock: new Clock(Now)),
                        world.OfficeWorker, "Employee")
                    .Ask(new HourlyLeaveRequestBody(askDay, start.ToString("HH\\:mm", CultureInfo.InvariantCulture),
                        start.AddMinutes(15).ToString("HH\\:mm", CultureInfo.InvariantCulture), "Ölçü", Guid.NewGuid()));
            },
            r => r is ObjectResult { StatusCode: 200 or 201 } || Error(r) == "Overlaps", runs: 12, warmups: 0);

        // ---- the board and the night: hourly leave is read for every person, whatever the switch ------------------
        await Measure(report, plans, rig, $"board: today, admin ({People} people, hourly leave folded in)",
            db => Wrap(new ReportQueryService(db, App, new Clock(Now)).GetTodayAttendanceAsync(world.Admin, EmployeeRole.Admin)),
            _ => true, runs: 10);
        // Friday 04.12 — the last working day before the weekend the seed leaves empty.
        await Measure(report, plans, rig, $"night job: one day's summaries ({People} people)",
            db => Wrap(new DailySummaryService(db, App).GenerateForDateAsync(Today.AddDays(-3))),
            _ => true, runs: 5, warmups: 1);

        // ---- «Çıxış selfisi»: the queue after an hour's storage outage ---------------------------------------------
        await Measure(report, plans, rig, $"exit selfies: the sweep, 50 of {QueueBacklog} due (45 KB each)",
            db => Wrap(new CheckOutPhotoCheck(db, new SiteVisitTests.FakeFace(), new SiteVisitTests.MemoryPhotos(), true,
                NullLogger.Instance).RunAsync(Now, 50, CancellationToken.None)),
            _ => true, runs: 5, warmups: 0);

        // ---- the scan, with the modules on and off --------------------------------------------------------------
        await ScanOnAndOff(report, rig);

        var text = report.ToString();
        output.WriteLine(text);
        output.WriteLine(plans.ToString());
        if (Environment.GetEnvironmentVariable("QRLOG_BENCH_OUT") is { Length: > 0 } file)
            await File.AppendAllTextAsync(file, text + Environment.NewLine + plans + Environment.NewLine);
    }

    // ================================================================================================== measuring

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<(string Sql, NpgsqlParameter[] Parameters)> Commands { get; } = [];

        private void Keep(DbCommand command) =>
            Commands.Add((command.CommandText, command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray()));

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Keep(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Keep(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Keep(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static async Task<IActionResult> Wrap<T>(Task<T> work)
    {
        await work;
        return new OkResult();
    }

    private static bool Ok(IActionResult r) => r is OkObjectResult or OkResult;

    private static async Task Measure(
        StringBuilder report, StringBuilder plans, PgScanRig rig, string what,
        Func<AppDbContext, Task<IActionResult>> call, Func<IActionResult, bool> did, int runs = Runs, int warmups = 3)
    {
        for (var i = 0; i < warmups; i++)
        {
            await using var db = rig.Db();
            Assert.True(did(await call(db)), $"{what}: warm-up did not do what it is for");
        }

        var ms = new List<double>();
        var statements = 0;
        List<(string Sql, NpgsqlParameter[] Parameters)> sample = [];
        for (var i = 0; i < runs; i++)
        {
            var recorder = new Recorder();
            await using var db = rig.Db(recorder);
            var watch = Stopwatch.StartNew();
            var result = await call(db);
            watch.Stop();
            Assert.True(did(result), $"{what}: the call did not do what it is for ({result.GetType().Name} {Error(result)})");
            ms.Add(watch.Elapsed.TotalMilliseconds);
            statements = recorder.Commands.Count;
            if (i == 0) sample = recorder.Commands;
        }

        // The heaviest read the call sent, by the server's own execution time, with its plan.
        var heaviest = (Plan: (string?)null, Ms: 0.0, Sql: (string?)null);
        var seqScans = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (sql, parameters) in sample)
        {
            if (!sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) continue;
            var (plan, execMs) = await ExplainAsync(rig, sql, parameters);
            foreach (var line in plan.Split('\n'))
                if (line.Contains("Seq Scan on", StringComparison.Ordinal))
                    seqScans.Add(line.Trim()[(line.Trim().IndexOf("Seq Scan on", StringComparison.Ordinal) + 12)..].Split(' ')[0]);
            if (execMs >= heaviest.Ms) heaviest = (plan, execMs, sql);
        }

        ms.Sort();
        double At(double q) => ms[(int)Math.Clamp(Math.Ceiling(q * ms.Count) - 1, 0, ms.Count - 1)];
        report.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"  {what}: n={ms.Count} p50={At(0.50):F1} ms p95={At(0.95):F1} ms max={ms[^1]:F1} ms; SQL statements {statements}; heaviest read {heaviest.Ms:F2} ms on the server{(seqScans.Count > 0 ? $"; seq scans: {string.Join(", ", seqScans)}" : "")}"));
        if (heaviest.Plan is not null)
        {
            plans.AppendLine(CultureInfo.InvariantCulture, $"---- {what}");
            plans.AppendLine(heaviest.Sql);
            plans.AppendLine(heaviest.Plan);
        }
    }

    private static async Task<(string Plan, double ExecutionMs)> ExplainAsync(PgScanRig rig, string sql, NpgsqlParameter[] parameters)
    {
        await using var conn = new NpgsqlConnection(rig.Database.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + sql, conn);
        foreach (var p in parameters) cmd.Parameters.Add(p.Clone());
        var lines = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                lines.Add(reader.GetString(0));
        var exec = lines.LastOrDefault(l => l.StartsWith("Execution Time:", StringComparison.Ordinal));
        var execMs = exec is null ? 0 : double.Parse(exec.Split(':')[1].Replace("ms", "").Trim(), CultureInfo.InvariantCulture);
        return (string.Join('\n', lines), execMs);
    }

    // ================================================================================================== the scan

    /// <summary>The same forty people scanning in and out, day after day — alternate days with the company's modules on
    /// (and a selfie at the exit) and off, so drift over the run falls on both alike.</summary>
    private async Task ScanOnAndOff(StringBuilder report, PgScanRig rig)
    {
        var people = new List<(Guid Id, string Phone)>();
        await using (var db = rig.Db())
        {
            for (var i = 0; i < 40; i++)
            {
                var id = Guid.NewGuid();
                db.Employees.Add(new Employee
                {
                    Id = id, TenantId = TenantId, FullName = $"Skan İşçisi {i}", Email = $"{id:N}@t.local",
                    LocationId = rig.LocationId, Role = EmployeeRole.Employee, IsActive = true,
                    ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x", ReferencePhotoKey = $"reference/{id:N}.jpg",
                });
                db.DeviceBindings.Add(new DeviceBinding
                {
                    TenantId = TenantId, EmployeeId = id, DeviceFingerprint = $"scan-fp-{i}",
                    BoundAtUtc = DateTime.UtcNow, LastSeenAtUtc = DateTime.UtcNow, IsActive = true,
                });
                people.Add((id, $"scan-fp-{i}"));
            }
            await db.SaveChangesAsync();
        }
        var selfie = Convert.ToBase64String([0xFF, 0xD8, 0xFF, .. RandomNumberGenerator.GetBytes(45_000), 0xFF, 0xD9]);

        var samples = new Dictionary<(bool On, bool In), List<double>>
        {
            [(true, true)] = [], [(true, false)] = [], [(false, true)] = [], [(false, false)] = [],
        };
        // Monday 14.12.2026 and on, 08:00 in Baku; the first day of each kind is a warm-up and is not counted.
        var first = new DateTime(2026, 12, 14, 4, 0, 0, DateTimeKind.Utc);
        for (var day = 0; day < 10; day++)
        {
            var on = day % 2 == 0;
            await using (var db = rig.Db())
            {
                (await db.Tenants.SingleAsync(t => t.Id == TenantId)).EnabledFeatures = on ? AllModules : null;
                await db.SaveChangesAsync();
            }
            // A cache of its own per mode: the switch is read through it, as production's singleton would after a minute.
            var cache = new MemoryCache(new MemoryCacheOptions());
            var morning = first.AddDays(day);
            foreach (var (id, phone) in people)
            {
                var ms = await ScanAsync(rig, cache, id, phone, morning, selfie, "CheckIn");
                if (day >= 2) samples[(on, true)].Add(ms);
            }
            foreach (var (id, phone) in people)
            {
                var ms = await ScanAsync(rig, cache, id, phone, morning.AddHours(9.5), on ? selfie : null, "CheckOut");
                if (day >= 2) samples[(on, false)].Add(ms);
            }
        }

        string Line(string what, List<double> ms)
        {
            ms.Sort();
            double At(double q) => ms[(int)Math.Clamp(Math.Ceiling(q * ms.Count) - 1, 0, ms.Count - 1)];
            return string.Create(CultureInfo.InvariantCulture,
                $"  {what}: n={ms.Count} p50={At(0.50):F1} ms p95={At(0.95):F1} ms max={ms[^1]:F1} ms");
        }
        report.AppendLine(Line("scan: check-in + selfie, modules OFF", samples[(false, true)]));
        report.AppendLine(Line("scan: check-in + selfie, modules ON", samples[(true, true)]));
        report.AppendLine(Line("scan: check-out, modules OFF (no exit selfie)", samples[(false, false)]));
        report.AppendLine(Line("scan: check-out, modules ON (exit selfie queued in the same transaction)", samples[(true, false)]));
    }

    private static async Task<double> ScanAsync(
        PgScanRig rig, IMemoryCache cache, Guid id, string phone, DateTime at, string? selfie, string expected)
    {
        await using var db = rig.Db();
        var controller = rig.Controller(db, at, id, cache);
        var watch = Stopwatch.StartNew();
        var result = await controller.Scan(rig.Scan(Guid.NewGuid(), fingerprint: phone, photoBase64: selfie));
        watch.Stop();
        Assert.Equal(expected, Action(result));
        return watch.Elapsed.TotalMilliseconds;
    }

    // ================================================================================================== the company

    private static async Task<World> SeedAsync(PgScanRig rig)
    {
        var random = new Random(20261207);
        var branches = new List<Guid> { rig.LocationId };
        await using (var db = rig.Db())
        {
            (await db.Tenants.SingleAsync(t => t.Id == TenantId)).EnabledFeatures = AllModules;
            for (var b = 1; b < Branches; b++)
            {
                var id = Guid.NewGuid();
                branches.Add(id);
                db.Locations.Add(new Location
                {
                    Id = id, TenantId = TenantId, Name = $"Filial {b}", Latitude = Lat + b * 0.01, Longitude = Lng,
                    RadiusMeters = 150, ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                    LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
                });
            }
            await db.SaveChangesAsync();
        }

        // 10 admins, a manager per branch, 10 area managers over 10 branches each, the rest staff; the first FieldStaff
        // of the staff are in the field.
        var people = new List<(Guid Id, EmployeeRole Role, Guid Branch)>();
        for (var i = 0; i < People; i++)
        {
            var role = i < 10 ? EmployeeRole.Admin : i < 10 + Branches + 10 ? EmployeeRole.Manager : EmployeeRole.Employee;
            people.Add((Guid.NewGuid(), role, branches[i % Branches]));
        }
        var staff = people.Where(p => p.Role == EmployeeRole.Employee).ToList();
        var field = staff.Take(FieldStaff).ToList();
        var managers = people.Where(p => p.Role == EmployeeRole.Manager).ToList();
        await using (var db = rig.Db())
        {
            foreach (var (id, role, branch) in people)
                db.Employees.Add(new Employee
                {
                    Id = id, TenantId = TenantId, FullName = $"İşçi {id.ToString()[..8]}", Email = $"{id:N}@t.local",
                    LocationId = branch, Role = role, IsActive = true, ActivatedAtUtc = Now.AddYears(-1), PasswordHash = "x",
                    ReferencePhotoKey = $"reference/{id:N}.jpg",
                });
            for (var m = 0; m < managers.Count; m++)
            {
                // The first Branches managers run their own branch; the last ten an area of ten branches each.
                var area = m < Branches ? [branches[m]] : branches.Skip((m - Branches) % 5 * 10).Take(10).ToList();
                foreach (var branch in area)
                    db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantId, EmployeeId = managers[m].Id, LocationId = branch });
            }
            await db.SaveChangesAsync();
        }

        // Three months of visits: four a working day for each field worker, most verified, the rest the mix the face
        // check really ends in — some decided, some waiting for a decision.
        var visits = new List<SiteVisit>();
        for (var d = HistoryDays; d >= 0; d--)
        {
            var day = Today.AddDays(-d);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            foreach (var (id, _, branch) in field)
                for (var v = 0; v < VisitsPerFieldDay; v++)
                {
                    var at = Utc(day, 9 + v * 2, random.Next(0, 60));
                    if (at > Now) continue;
                    var roll = random.Next(100);
                    var face = roll < 85 ? SiteVisitFaceStatus.Verified
                        : roll < 88 ? SiteVisitFaceStatus.Mismatch
                        : roll < 90 ? SiteVisitFaceStatus.NoFace
                        : roll < 93 ? SiteVisitFaceStatus.NoReference
                        : roll < 95 ? SiteVisitFaceStatus.Unverifiable
                        : roll < 97 && d == 0 ? SiteVisitFaceStatus.Pending
                        : SiteVisitFaceStatus.Verified;
                    // A week's flagged visits still wait for a manager; older ones were decided.
                    var review = face is SiteVisitFaceStatus.Verified or SiteVisitFaceStatus.Pending || d < 7
                        ? SiteVisitReview.None
                        : random.Next(10) < 8 ? SiteVisitReview.Approved : SiteVisitReview.Rejected;
                    visits.Add(new SiteVisit
                    {
                        TenantId = TenantId, EmployeeId = id, LocationId = branch, VisitedAtUtc = at,
                        ClientReportedAtUtc = at, ReceivedAtUtc = at.AddSeconds(3), Latitude = Lat + random.NextDouble() / 10,
                        Longitude = Lng + random.NextDouble() / 10, AccuracyMeters = 5 + random.Next(40),
                        PhotoKey = $"checkins/{id:N}/{Guid.NewGuid():N}.jpg", FaceStatus = face,
                        FaceScore = face == SiteVisitFaceStatus.Verified ? 90 + random.Next(10) : face == SiteVisitFaceStatus.Mismatch ? random.Next(60) : null,
                        FaceCheckedAtUtc = face == SiteVisitFaceStatus.Pending ? null : at.AddSeconds(4),
                        NextFaceCheckAtUtc = face == SiteVisitFaceStatus.Pending ? Now.AddMinutes(10) : null,
                        Review = review, ClientVisitId = Guid.NewGuid(),
                        ReviewedAtUtc = review == SiteVisitReview.None ? null : at.AddHours(20),
                    });
                }
        }
        await InsertAsync(rig, visits);

        // Hourly leave: about one and a half a month a person, mostly approved, a few dozen waiting.
        var leaves = new List<HourlyLeave>();
        foreach (var (id, role, _) in people.Where(p => p.Role != EmployeeRole.Admin))
            for (var k = 0; k < 4 + random.Next(2); k++)
            {
                var day = Today.AddDays(-random.Next(0, HistoryDays));
                if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(-2);
                var startHour = 10 + random.Next(6);
                var minutes = 30 * (1 + random.Next(4));
                var status = day >= Today.AddDays(-2) && random.Next(4) == 0 ? HourlyLeaveStatus.Pending
                    : random.Next(20) switch { 0 => HourlyLeaveStatus.Rejected, 1 => HourlyLeaveStatus.Cancelled, _ => HourlyLeaveStatus.Approved };
                var starts = Utc(day, startHour, 0);
                leaves.Add(new HourlyLeave
                {
                    TenantId = TenantId, EmployeeId = id, Date = day, StartsAtUtc = starts, EndsAtUtc = starts.AddMinutes(minutes),
                    Minutes = minutes, IsPaid = random.Next(5) > 0, Reason = "Şəxsi iş", Status = status, RequestedByEmployeeId = id,
                    CreatedAtUtc = starts.AddDays(-1), ClientRequestId = Guid.NewGuid(),
                    DecidedAtUtc = status is HourlyLeaveStatus.Approved or HourlyLeaveStatus.Rejected ? starts.AddHours(-20) : null,
                });
            }
        // Overlapping requests of one person on one day would never pass the rules; keep one per person and day.
        await InsertAsync(rig, leaves.GroupBy(l => (l.EmployeeId, l.Date)).Select(g => g.First()).ToList());

        // A month of closed days for everybody, and today's arrivals (still open: it is mid-afternoon).
        var records = new List<AttendanceRecord>();
        for (var d = AttendanceDays; d >= 0; d--)
        {
            var day = Today.AddDays(-d);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            foreach (var (id, _, branch) in people)
            {
                if (random.Next(20) == 0) continue;   // a day off, a sick day
                var inAt = Utc(day, 8, 30 + random.Next(40));
                records.Add(new AttendanceRecord
                {
                    TenantId = TenantId, EmployeeId = id, LocationId = branch, AttendanceDate = day,
                    CheckInAtUtc = inAt, CheckOutAtUtc = d == 0 ? null : inAt.AddHours(9).AddMinutes(random.Next(30)),
                    Status = AttendanceStatus.OnTime, CheckInPhotoKey = $"checkins/{id:N}/{Guid.NewGuid():N}.jpg",
                });
            }
        }
        await InsertAsync(rig, records);

        // The exit-selfie queue after an hour with storage down: an evening's check-outs (Friday's), all due again now.
        var closed = records.Where(r => r.AttendanceDate == Today.AddDays(-3) && r.CheckOutAtUtc != null).Take(QueueBacklog).ToList();
        var bytes = (byte[])[0xFF, 0xD8, 0xFF, .. RandomNumberGenerator.GetBytes(45_000), 0xFF, 0xD9];
        await InsertAsync(rig, closed.Select(r => new PendingCheckOutPhoto
        {
            TenantId = TenantId, RecordId = r.Id, EmployeeId = r.EmployeeId, Bytes = bytes, Attempts = 3,
            NextAttemptUtc = Now.AddMinutes(-random.Next(1, 30)), CreatedAtUtc = r.CheckOutAtUtc!.Value,
        }).ToList());

        await using (var conn = new NpgsqlConnection(rig.Database.ConnectionString))
        {
            await conn.OpenAsync();
            await using var analyze = new NpgsqlCommand("VACUUM ANALYZE", conn) { CommandTimeout = 600 };
            await analyze.ExecuteNonQueryAsync();
        }

        var admin = people.First(p => p.Role == EmployeeRole.Admin).Id;
        var branchManager = managers[0].Id;
        var areaManager = managers[^1].Id;
        var office = staff.Skip(FieldStaff).First().Id;
        return new World(rig, admin, branchManager, areaManager, field[0].Id, office, branches);
    }

    private static async Task InsertAsync<T>(PgScanRig rig, List<T> rows) where T : class
    {
        foreach (var chunk in rows.Chunk(5000))
        {
            await using var db = rig.Db();
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            db.Set<T>().AddRange(chunk);
            await db.SaveChangesAsync();
        }
    }

    private static DateTime Utc(DateOnly day, int hour, int minute) =>
        TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(hour, Math.Min(minute, 59))), Baku);

    private static async Task<string> ServerVersionAsync(PgScanRig rig)
    {
        await using var conn = new NpgsqlConnection(rig.Database.ConnectionString);
        await conn.OpenAsync();
        return conn.PostgreSqlVersion.ToString();
    }

    private static async Task<string> CountsAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        var people = await db.Employees.CountAsync();
        var branches = await db.Locations.CountAsync();
        var visits = await db.SiteVisits.CountAsync();
        var waiting = await db.SiteVisits.Where(SiteVisitRules.NeedsReview).CountAsync();
        var leaves = await db.HourlyLeaves.CountAsync();
        var pending = await db.HourlyLeaves.CountAsync(h => h.Status == HourlyLeaveStatus.Pending);
        var days = await db.AttendanceRecords.CountAsync();
        var queued = await db.PendingCheckOutPhotos.CountAsync();
        return string.Create(CultureInfo.InvariantCulture,
            $"{people} people, {branches} branches, {visits} visits ({waiting} waiting for a decision), " +
            $"{leaves} hourly leaves ({pending} pending), {days} attendance days, {queued} exit selfies queued");
    }

    // ================================================================================================== callers

    private static Func<AppDbContext, AdminSiteVisitsController> VisitsDesk(PgScanRig rig, Guid who, string role) =>
        db => As(new AdminSiteVisitsController(db, App, clock: new Clock(Now)), who, role);

    private static AdminHourlyLeavesController LeaveDesk(AppDbContext db, Guid who, string role) =>
        As(new AdminHourlyLeavesController(db, new DailySummaryService(db, App), App,
            NullLogger<AdminHourlyLeavesController>.Instance, clock: new Clock(Now)), who, role);

    private static T As<T>(T controller, Guid who, string role) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role)], "test")),
            },
        };
        return controller;
    }

    private sealed class Clock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }
}
