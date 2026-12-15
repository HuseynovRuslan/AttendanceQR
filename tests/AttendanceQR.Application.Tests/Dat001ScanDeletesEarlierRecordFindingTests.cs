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
/// FIXED (integration, 08.12.2026 — the owner's item 1: «Axşam skanı əvvəlki davamiyyət qeydini və işçinin müraciətini
/// silməsin»). The finding: docs/dat-001-skan-qeydi-silir.md. These tests used to pin the defect as a KNOWN ISSUE; they
/// now pin the fix, through the real Scan endpoint.
///
/// The situation: a night worker's evening arrival — a shift that crosses midnight and starts at 12:00 or later, scanned
/// at or after its start — finds an OPEN record of the same date whose check-in is before noon
/// (NightScanRules.IsEveningArrivalOverStrayDay). It used to DELETE that morning («StrayMorningReplaced»): a real morning
/// left open, or a morning an admin wrote by hand, went with its hours, its selfie and its claims. Now the morning is
/// PARKED (AttendanceReview.MorningParked): closed at its own check-in so the night can open, set aside as a system void
/// so it counts for nothing until somebody decides (what the deletion did to the day, minus the deletion), and listed for
/// review with the evening's time. A person gives it its real end — under the same limits as any hand-typed time — or
/// decides it was the repeat scan the rule was written for.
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

    /// <summary>The admin's desk, as the admin sees it at <paramref name="serverUtc"/>.</summary>
    private static AdminAttendanceController Desk(NightPost post, DateTime serverUtc) =>
        new(post.Db, new NoSummary(), new StubQueue(), new StubPhoto(), NullLogger<AdminAttendanceController>.Instance,
            new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(serverUtc))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", post.AdminId.ToString()), new Claim("role", "Admin")], "test")),
                },
            },
        };

    private static string? Error(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("error")?.GetValue(v) as string : null;

    /// <summary>Morning 09:00 left open, night arrival 20:05 — the day the rule meets. Returns the morning's id.</summary>
    private static async Task<Guid> MorningLeftOpenThenNightAsync(NightPost post)
    {
        // No night before. The worker comes in at 09:00 (a day shift covered, nobody put it on the plan), works until 17:00
        // and forgets to scan out — the open day «çıxışı unutdum» exists for.
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 9))));
        var morning = Assert.Single(post.Records()).Id;
        // Back at 20:05 for the night: an arrival, as it always was.
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 20, 5))));
        return morning;
    }

    [Fact]
    public async Task A_real_morning_left_open_is_parked_not_deleted_and_waits_for_a_person()
    {
        using var post = new NightPost();
        var morningId = await MorningLeftOpenThenNightAsync(post);

        var days = post.Records();
        Assert.Equal(2, days.Count);
        // The morning is still there — its check-in, its id — closed at its own check-in (zero hours, so the night could
        // open), set aside as a SYSTEM void (nobody's name on it) and waiting for review with the evening's time.
        var morning = days.Single(r => r.Id == morningId);
        Assert.Equal((Utc(Day, 9), (DateTime?)Utc(Day, 9)), (morning.CheckInAtUtc!.Value, morning.CheckOutAtUtc));
        Assert.NotNull(morning.VoidedAtUtc);
        Assert.Null(morning.VoidedByEmployeeId);
        Assert.Equal(AttendanceReview.ParkedVoidReason, morning.VoidReason);
        Assert.Equal(AttendanceReview.MorningParked, morning.ReviewReason);
        Assert.Equal(Utc(Day, 20, 5), morning.ProposedCheckOutAtUtc);
        Assert.Null(morning.ReviewResolvedAtUtc);
        // The night opened at its real time.
        var night = days.Single(r => r.Id != morningId);
        Assert.Equal((Day, Utc(Day, 20, 5), (DateTime?)null), (night.AttendanceDate, night.CheckInAtUtc!.Value, night.CheckOutAtUtc));
        // The audit line names the record and both times; nothing was deleted, so nothing says «Replaced».
        var line = Assert.Single(post.Db.AuditLogs.AsNoTracking(), a => a.Reason != null && a.Reason.StartsWith("StrayMorningParked|"));
        Assert.Equal(AuditEventType.CheckInSuccess, line.EventType);
        Assert.Contains(morningId.ToString(), line.Reason);
        Assert.Contains("2026-10-06", line.Reason);
        Assert.DoesNotContain(post.Db.AuditLogs.AsNoTracking(), a => a.Reason == "StrayMorningReplaced");

        // And it is on the review list, for an admin.
        var listed = await Desk(post, Utc(Day.AddDays(1), 10)).ReviewList();
        var row = Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(((ObjectResult)listed).Value!).Cast<object>());
        Assert.Equal(morningId, row.GetType().GetProperty("recordId")!.GetValue(row));
        Assert.Equal(AttendanceReview.MorningParked, row.GetType().GetProperty("reason")!.GetValue(row));
    }

    [Fact]
    public async Task The_parked_morning_comes_back_with_its_real_end_under_the_hand_typed_limits()
    {
        using var post = new NightPost();
        var morningId = await MorningLeftOpenThenNightAsync(post);
        var desk = Desk(post, Utc(Day.AddDays(1), 10));

        // An end over the night's arrival is refused, exactly as typing it would be — nothing changes.
        var over = await desk.ResolveReview(morningId, new ReviewDecisionRequest("CheckOut", Utc(Day, 21), "Telefonu söndü"));
        Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(over));
        Assert.Equal(AttendanceReview.MorningParked, post.Records().Single(r => r.Id == morningId).ReviewReason);
        Assert.NotNull(post.Records().Single(r => r.Id == morningId).VoidedAtUtc);

        // The real end: the morning is back, counted, attributed to the admin, and decided.
        Assert.IsType<OkObjectResult>(await desk.ResolveReview(morningId,
            new ReviewDecisionRequest("CheckOut", Utc(Day, 17), "Telefonu söndü, 17:00-da çıxıb")));
        var morning = post.Records().Single(r => r.Id == morningId);
        Assert.Null(morning.VoidedAtUtc);
        Assert.Null(morning.VoidReason);
        Assert.Equal(Utc(Day, 17), morning.CheckOutAtUtc);
        Assert.Equal(post.AdminId, morning.ManualByEmployeeId);
        Assert.NotNull(morning.ReviewResolvedAtUtc);
        Assert.Equal(post.AdminId, morning.ReviewResolvedByEmployeeId);
        // Decided once: a second press is refused, and the list is empty.
        Assert.Equal("NotWaitingForReview", Error(await desk.ResolveReview(morningId,
            new ReviewDecisionRequest("Dismiss", null, "ikinci dəfə"))));
        Assert.Empty(Assert.IsAssignableFrom<System.Collections.IEnumerable>(((ObjectResult)await desk.ReviewList()).Value!).Cast<object>());
        // The night is untouched.
        Assert.Null(post.Records().Single(r => r.Id != morningId).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_parked_morning_that_was_a_repeat_scan_is_dismissed_and_stays_void()
    {
        using var post = new NightPost();
        var morningId = await MorningLeftOpenThenNightAsync(post);

        Assert.IsType<OkObjectResult>(await Desk(post, Utc(Day.AddDays(1), 10)).ResolveReview(morningId,
            new ReviewDecisionRequest("Dismiss", null, "Gecənin çıxışının təkrarı idi")));

        var morning = post.Records().Single(r => r.Id == morningId);
        Assert.NotNull(morning.VoidedAtUtc);                  // still counts for nothing
        Assert.Equal(Utc(Day, 9), morning.CheckOutAtUtc);     // and its times are as the scan left them
        Assert.NotNull(morning.ReviewResolvedAtUtc);
    }

    [Fact]
    public async Task A_morning_an_admin_wrote_by_hand_is_parked_and_keeps_its_author()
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

        // What a person wrote is never deleted by a scan: kept, with whose it was, and set aside for review.
        var kept = post.Records().Single(r => r.Id == written.Id);
        Assert.Equal(post.AdminId, kept.ManualByEmployeeId);
        Assert.Equal(AttendanceReview.MorningParked, kept.ReviewReason);
        Assert.Equal(Utc(Day, 20, 5), post.Records().Single(r => r.Id != written.Id).CheckInAtUtc);
    }

    [Fact]
    public async Task A_void_is_refused_on_an_open_record_and_on_todays_and_allowed_once_the_day_is_over()
    {
        // The owner's item 2 (08.12.2026): «Ləğv et» only for a CLOSED record of a PAST day, decided by the server.
        using var post = new NightPost();
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 20, 5))));
        var night = Assert.Single(post.Records()).Id;
        var request = new VoidFraudRequest("Saxta şəkil", NotifyEmployee: false);

        Assert.Equal(AdminAttendanceController.VoidOpenRecord,
            Error(await Desk(post, Utc(Day, 22)).VoidFraud(night, request, new NoPush())));
        Assert.Null(post.Records().Single().VoidedAtUtc);

        // Closed the next morning — the record's day is the 6th, «today» for the desk at 23:00 on the 6th.
        Assert.Equal("CheckOut", Action(await post.ScanAt(Utc(Day.AddDays(1), 8, 2))));
        var stillToday = Desk(post, Utc(Day, 23));
        // (A desk clock on the record's own day: still today's — refused.)
        Assert.Equal(AdminAttendanceController.VoidTodayRecord, Error(await stillToday.VoidFraud(night, request, new NoPush())));

        // A past day, closed: voided.
        Assert.IsType<OkObjectResult>(await Desk(post, Utc(Day.AddDays(1), 10)).VoidFraud(night, request, new NoPush()));
        Assert.NotNull(post.Records().Single().VoidedAtUtc);
    }

    [Fact]
    public async Task A_morning_that_was_closed_is_never_touched_the_loss_needs_an_open_one()
    {
        // The boundary of the finding: only an OPEN morning is deleted. A morning block scanned out before noon stays, and
        // the evening scan opens the night beside it (NightScanRules.MayOpenNightAfterMorningBlocks) — nothing is lost.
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
    public async Task A_morning_closed_after_noon_no_longer_turns_the_evening_arrival_away()
    {
        // The rule beside the finding that a fix had to reckon with (docs/dat-001-skan-qeydi-silir.md, «9. Düzəlişin
        // istiqaməti»): a second block used to open only after a MORNING block closed before noon, so the night arriving at
        // 20:05 after a 09:00–17:00 morning was refused («AlreadyCompleted») and, from the phone's queue, dropped in silence.
        // The owner's item of 08.12.2026 (round 2): the morning block may close at any hour — the night opens beside it.
        using var post = new NightPost();
        Assert.Equal("CheckIn", Action(await post.ScanAt(Utc(Day, 9))));
        Assert.Equal("CheckOut", Action(await post.ScanAt(Utc(Day, 17))));

        var evening = await post.ScanAt(Utc(Day, 20, 5));

        Assert.Equal("CheckIn", Action(evening));
        var days = post.Records();
        Assert.Equal(2, days.Count);
        Assert.Equal((Utc(Day, 9), (DateTime?)Utc(Day, 17)), (days[0].CheckInAtUtc!.Value, days[0].CheckOutAtUtc));
        Assert.Equal((Utc(Day, 20, 5), (DateTime?)null), (days[1].CheckInAtUtc!.Value, days[1].CheckOutAtUtc));
        Assert.Contains(post.Db.AuditLogs.AsNoTracking(), a => a.Reason == "NightOpenedAfterMorningBlock");
        Assert.Empty(post.Db.KeptScans.AsNoTracking());
    }

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoPush : IPushNotifier
    {
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> ids, string t, string b, string? u, CancellationToken ct = default)
            => Task.FromResult(0);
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
