using System.Security.Claims;
using System.Threading.Channels;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// KNOWN ISSUE — a separate finding, NOT fixed here (DAT-001, the owner's item 4 of 08.12.2026). The finding, its
/// conditions and the proposed fix: docs/dat-001-skan-qeydi-silir.md.
///
/// These tests pin what the scan does TODAY, through the real Scan endpoint, so that the finding is shown rather than
/// told and nobody changes it unnoticed. They describe a defect, not a rule to keep: the fix this finding asks for will
/// turn them red on purpose, and they are then rewritten to what the fix decides.
///
/// The behaviour: a night worker's evening arrival — a shift that crosses midnight and starts at 12:00 or later, scanned
/// at or after its start — finds an OPEN record of the same date whose check-in is before noon, and DELETES it
/// (AttendanceController, «StrayMorningReplaced»; NightScanRules.IsEveningArrivalOverStrayDay). It was written for the
/// stray morning scan of somebody whose night was already closed, and it does not ask whether the morning was that: a
/// real morning arrival left open (a check-out forgotten, a phone that died) or a morning an admin wrote by hand is
/// deleted the same way, and the hours of that morning are gone from the tabel and the payroll with it.
/// </summary>
public class Dat001ScanDeletesEarlierRecordFindingTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000d4004");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private const double Lat = 40.4093;
    private const double Lng = 49.8671;

    /// <summary>Tuesday 6 October 2026.</summary>
    private static readonly DateOnly Day = new(2026, 10, 6);

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    /// <summary>A night worker: the branch's 20:00–08:00, every day a working day.</summary>
    private sealed class NightPost : IDisposable
    {
        public AppDbContext Db { get; }
        public Guid WorkerId { get; } = Guid.NewGuid();
        public Guid AdminId { get; } = Guid.NewGuid();
        public Guid LocationId { get; } = Guid.NewGuid();

        private readonly IQrTokenService _qr = new QrTokenService(Options.Create(new QrTokenOptions
        {
            Secret = "test-secret-key-for-the-dat-001-scan-finding", TtlSeconds = 300,
        }));

        public NightPost()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"dat001-scan-finding-{Guid.NewGuid()}")
                    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                    .Options,
                tenant);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = LocationId, TenantId = TenantId, Name = "Anbar", Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
                ShiftStart = new TimeOnly(20, 0), ShiftEnd = new TimeOnly(8, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            foreach (var (id, name, role) in new[] { (WorkerId, "Gecə Gözətçisi", EmployeeRole.Employee), (AdminId, "Admin", EmployeeRole.Admin) })
                Db.Employees.Add(new Employee
                {
                    Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@t.local", LocationId = LocationId,
                    Role = role, IsActive = true, PasswordHash = "x", MonthlySalary = 3000m,
                    ActivatedAtUtc = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
                });
            Db.SaveChanges();
        }

        /// <summary>The worker's phone at the poster at <paramref name="serverUtc"/>.</summary>
        public Task<IActionResult> ScanAt(DateTime serverUtc) =>
            new AttendanceController(Db, _qr, new AttendanceQueryService(Db), new StubPhoto(), new StubQueue(),
                new PhotoUploadQueue(), new StubFace(), new DeviceBindingOptions { AutoBind = true },
                new AppOptions { TimeZone = "Asia/Baku" }, new MemoryCache(new MemoryCacheOptions()),
                NullLogger<AttendanceController>.Instance, summaryRebuild: new NoRebuild(), clock: new FixedClock(serverUtc))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", WorkerId.ToString())], "test")),
                    },
                },
            }.Scan(new ScanRequest(_qr.Generate(LocationId, 1), "device-fp-1", Lat, Lng));

        public List<AttendanceRecord> Records() =>
            Db.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == WorkerId).OrderBy(r => r.CheckInAtUtc).ToList();

        public void Dispose() => Db.Dispose();
    }

    private static string? Action(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("action")?.GetValue(v) as string : null;

    [Fact]
    public async Task Known_issue_a_real_morning_arrival_left_open_is_deleted_by_the_evening_arrival_and_its_hours_are_lost()
    {
        using var post = new NightPost();
        // No night before. The worker comes in at 09:00 (a day shift covered, nobody put it on the plan), works until 17:00
        // and forgets to scan out — the open day «çıxışı unutdum» exists for.
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 9))));
        var morning = Assert.Single(post.Records());
        Assert.Equal((Day, Utc(Day, 9)), (morning.AttendanceDate, morning.CheckInAtUtc!.Value));

        // Back at 20:05 for the night.
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 20, 5))));

        // TODAY: the morning record is gone — nothing holds 09:00 any more, so 09:00–17:00 can be neither paid nor claimed
        // («çıxışı unutdum» needs the record) — and the day holds only the night's arrival.
        var left = Assert.Single(post.Records());
        Assert.Equal((Day, Utc(Day, 20, 5), (DateTime?)null), (left.AttendanceDate, left.CheckInAtUtc!.Value, left.CheckOutAtUtc));
        Assert.DoesNotContain(post.Db.AttendanceRecords.AsNoTracking(), r => r.Id == morning.Id);
        // And the line that says so names neither the record nor its times.
        var line = Assert.Single(post.Db.AuditLogs.AsNoTracking(), a => a.Reason == "StrayMorningReplaced");
        Assert.Equal(AuditEventType.CheckInSuccess, line.EventType);
    }

    [Fact]
    public async Task Known_issue_a_morning_an_admin_wrote_by_hand_is_deleted_by_the_evening_arrival()
    {
        using var post = new NightPost();
        // An admin wrote the morning by hand — «telefonu xarab idi, 09:00-da gəlib» — left open for its real end.
        var written = new AttendanceRecord
        {
            TenantId = TenantId, EmployeeId = post.WorkerId, LocationId = post.LocationId, AttendanceDate = Day,
            CheckInAtUtc = Utc(Day, 9), Status = AttendanceStatus.Incomplete, ManualByEmployeeId = post.AdminId,
        };
        post.Db.AttendanceRecords.Add(written);
        post.Db.SaveChanges();

        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 20, 5))));

        // TODAY: a scan deletes what a person wrote by hand, with nothing to say whose it was.
        var left = Assert.Single(post.Records());
        Assert.Equal(Utc(Day, 20, 5), left.CheckInAtUtc);
        Assert.Null(left.ManualByEmployeeId);
        Assert.DoesNotContain(post.Db.AttendanceRecords.AsNoTracking(), r => r.Id == written.Id);
    }

    [Fact]
    public async Task A_morning_that_was_closed_is_never_touched_the_loss_needs_an_open_one()
    {
        // The boundary of the finding: only an OPEN morning is deleted. A morning block scanned out before noon stays, and
        // the evening scan opens the night beside it (NightScanRules.MayOpenNightAfterMorningBlock) — nothing is lost.
        using var post = new NightPost();
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 7, 30))));
        Assert.Equal("CheckOut", Action(await post.ScanAt(Utc(Day, 11, 30))));

        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 20, 5))));

        var days = post.Records();
        Assert.Equal(2, days.Count);
        Assert.Equal((Utc(Day, 7, 30), (DateTime?)Utc(Day, 11, 30)), (days[0].CheckInAtUtc!.Value, days[0].CheckOutAtUtc));
        Assert.Equal((Utc(Day, 20, 5), (DateTime?)null), (days[1].CheckInAtUtc!.Value, days[1].CheckOutAtUtc));
        Assert.DoesNotContain(post.Db.AuditLogs.AsNoTracking(), a => a.Reason == "StrayMorningReplaced");
    }

    [Fact]
    public async Task What_a_fix_has_to_reckon_with_a_morning_closed_after_noon_turns_the_evening_arrival_away()
    {
        // Not the finding — the rule beside it that any fix must keep in mind (docs/dat-001-skan-qeydi-silir.md, «9.
        // Düzəlişin istiqaməti»): one arrival opens one day, and a second block opens only after a MORNING block closed
        // before noon.
        // Had the scan closed the open 09:00 morning instead of deleting it, the night arriving at 20:05 would be refused
        // here — «AlreadyCompleted» — and the night would have no check-in. Pinned as it is today; nothing here changes it.
        using var post = new NightPost();
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 9))));
        Assert.Equal("CheckOut", Action(await post.ScanAt(Utc(Day, 17))));

        var evening = await post.ScanAt(Utc(Day, 20, 5));

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(evening).StatusCode);
        Assert.Equal("AlreadyCompleted",
            ((ObjectResult)evening).Value!.GetType().GetProperty("error")!.GetValue(((ObjectResult)evening).Value) as string);
        var only = Assert.Single(post.Records());
        Assert.Equal((Utc(Day, 9), (DateTime?)Utc(Day, 17)), (only.CheckInAtUtc!.Value, only.CheckOutAtUtc));
    }

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class NoRebuild : ISummaryRebuildQueue
    {
        public void Request(Guid tenantId, DateOnly date) { }
        public IReadOnlyList<(Guid TenantId, DateOnly Date)> TakeSettled(TimeSpan settle, DateTime nowUtc) => [];
    }

    private sealed class StubPhoto : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("f");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }

    private sealed class StubQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class StubFace : IFaceMatchService
    {
        public bool Enabled => false;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(-1);
    }
}
