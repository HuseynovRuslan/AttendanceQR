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
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Faza 1.1, finding N2: a night worker's MORNING exit was asked for the arrival selfie. The scan screen read
/// <c>/me/today</c>, which only ever held today's row, found none, and took the morning scan for a first arrival — while
/// the server, rightly, closed last night's shift with that very scan (48 such check-outs on 05.12.2026, 00:00–09:00).
///
/// /me/today now hands back last night's open stretch, marked <c>CarriedOver</c>, exactly when a scan right now would
/// close it (or, for «Elastik» 12–16 h, ask about it). Every case below asks /me/today AND makes the real scan at the
/// same pinned moment, so the screen's promise and the poster's verdict are checked against each other, not against a
/// copy of the rule.
/// </summary>
public class MyTodayCarriedOverTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000c0c0");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private const double Lat = 40.4093;
    private const double Lng = 49.8671;

    /// <summary>Monday 5 October 2026 — «last night». D1 is the morning after.</summary>
    private static readonly DateOnly D0 = new(2026, 10, 5);
    private static readonly DateOnly D1 = new(2026, 10, 6);

    private static DateTime Utc(DateOnly date, int hour, int minute) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class Harness : IDisposable
    {
        public AppDbContext Db { get; }
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public Guid LocationId { get; } = Guid.NewGuid();
        private readonly IQrTokenService _qr = new QrTokenService(Options.Create(new QrTokenOptions
        {
            Secret = "test-secret-key-for-carried-over-tests", TtlSeconds = 300,
        }));

        /// <param name="flexible">The person is on «Elastik qrafik» (a flexible schedule); otherwise on the
        /// branch's own hours, start–end.</param>
        public Harness(TimeOnly start, TimeOnly end, bool flexible = false)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"carried-over-{Guid.NewGuid()}")
                    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                    .Options,
                tenant);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = LocationId, TenantId = TenantId, Name = "Anbar", Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
                ShiftStart = start, ShiftEnd = end, LateThresholdMinutes = 15, WorkDaysMask = 127,
                QrVersion = 1, IsActive = true,
            });
            Guid? scheduleId = null;
            if (flexible)
            {
                scheduleId = Guid.NewGuid();
                Db.Schedules.Add(new Schedule
                {
                    Id = scheduleId.Value, TenantId = TenantId, LocationId = LocationId, Name = "Elastik qrafik",
                    ShiftStart = new TimeOnly(0, 0), ShiftEnd = new TimeOnly(23, 59), IsFlexible = true,
                    LateThresholdMinutes = 0, WorkDaysMask = 127,
                });
            }
            Db.Employees.Add(new Employee
            {
                Id = EmployeeId, TenantId = TenantId, FullName = "Gece Isci", Email = "gece@t.local",
                LocationId = LocationId, ScheduleId = scheduleId, Role = EmployeeRole.Employee, IsActive = true,
                PasswordHash = "x", ActivatedAtUtc = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
            });
            Db.SaveChanges();
        }

        public AttendanceController At(DateTime serverUtc) =>
            new(Db, _qr, new AttendanceQueryService(Db), new StubPhoto(), new StubQueue(), new PhotoUploadQueue(),
                new StubFace(), new DeviceBindingOptions { AutoBind = true }, new AppOptions { TimeZone = "Asia/Baku" },
                new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance,
                clock: new FixedClock(serverUtc))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", EmployeeId.ToString())], "test")),
                    },
                },
            };

        public ScanRequest Poster() => new(_qr.Generate(LocationId, 1), "device-fp-1", Lat, Lng);

        public Guid Seed(DateOnly date, DateTime inUtc, DateTime? outUtc = null, bool voided = false)
        {
            var id = Guid.NewGuid();
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = id, TenantId = TenantId, EmployeeId = EmployeeId, LocationId = LocationId,
                AttendanceDate = date, CheckInAtUtc = inUtc, CheckOutAtUtc = outUtc, Status = AttendanceStatus.OnTime,
                VoidedAtUtc = voided ? inUtc.AddHours(1) : null,
            });
            Db.SaveChanges();
            return id;
        }

        public Task<List<AttendanceRecord>> RecordsAsync() =>
            Db.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == EmployeeId).OrderBy(r => r.CheckInAtUtc).ToListAsync();

        public void Dispose() => Db.Dispose();
    }

    private static AttendanceRecordDto? Today(IActionResult r) => (r as OkObjectResult)?.Value as AttendanceRecordDto;

    private static string? Action(IActionResult r) =>
        (r as ObjectResult)?.Value?.GetType().GetProperty("action")?.GetValue(((ObjectResult)r).Value) as string;

    private static string? Error(IActionResult r) =>
        (r as ObjectResult)?.Value?.GetType().GetProperty("error")?.GetValue(((ObjectResult)r).Value) as string;

    // ─── a fixed night shift ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_night_workers_morning_screen_shows_last_night_open_and_the_scan_closes_exactly_that()
    {
        using var h = new Harness(new TimeOnly(22, 0), new TimeOnly(6, 0));
        var night = h.Seed(D0, Utc(D0, 22, 5));
        var now = Utc(D1, 6, 10);

        var today = Today(await h.At(now).MyToday());

        Assert.NotNull(today);
        Assert.True(today!.CarriedOver);
        Assert.Equal(night, today.RecordId);
        Assert.Equal(D0, today.AttendanceDate);
        Assert.Null(today.CheckOutAtUtc);

        // The poster at the same moment does what the screen said: it closes last night, and opens nothing.
        var scan = await h.At(now).Scan(h.Poster());
        Assert.Equal("CheckOut", Action(scan));
        var records = await h.RecordsAsync();
        Assert.Single(records);
        Assert.Equal(now, records[0].CheckOutAtUtc);
    }

    [Fact]
    public async Task After_noon_last_nights_open_row_is_no_longer_carried_and_the_scan_waits_for_a_person()
    {
        using var h = new Harness(new TimeOnly(22, 0), new TimeOnly(6, 0));
        h.Seed(D0, Utc(D0, 22, 5));
        var now = Utc(D1, 13, 0);

        Assert.Null(Today(await h.At(now).MyToday()));

        // 13:00: seven hours past last night's planned end, nine before tonight's start — not last night's exit by the
        // handover margin, not tonight's arrival. It used to OPEN today at 13:00, and tonight's 22:00 arrival then closed
        // that phantom (13:00–22:00) and the night was never opened. Now (08.12.2026, the owner's item 3) it is kept beside
        // last night's open stretch for a person to decide: recorded, nothing opened, nothing closed.
        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(now).Scan(h.Poster())));
        var night = Assert.Single(await h.RecordsAsync());
        Assert.Null(night.CheckOutAtUtc);
        Assert.Equal(AttendanceReview.CheckOutDeferred, night.ReviewReason);
        Assert.Equal(now, night.ProposedCheckOutAtUtc);

        // 22:00: tonight's own arrival — today's shift claims it, and tonight opens as it should.
        Assert.Equal("CheckIn", Action(await h.At(Utc(D1, 22, 0)).Scan(h.Poster())));
        var both = await h.RecordsAsync();
        Assert.Equal(2, both.Count);
        Assert.Equal((D1, (DateTime?)null), (both[1].AttendanceDate, both[1].CheckOutAtUtc));
    }

    [Fact]
    public async Task A_day_shifts_forgotten_check_out_is_not_carried_into_the_morning()
    {
        // Nine to six: last night's open row is a forgotten check-out, not a night in progress — the scan opens today.
        using var h = new Harness(new TimeOnly(9, 0), new TimeOnly(18, 0));
        h.Seed(D0, Utc(D0, 9, 0));
        var now = Utc(D1, 8, 30);

        Assert.Null(Today(await h.At(now).MyToday()));

        Assert.Equal("CheckIn", Action(await h.At(now).Scan(h.Poster())));
    }

    [Fact]
    public async Task A_day_with_its_own_row_answers_as_before_and_is_never_marked_carried()
    {
        using var h = new Harness(new TimeOnly(22, 0), new TimeOnly(6, 0));
        h.Seed(D0, Utc(D0, 22, 5), Utc(D1, 6, 0));        // last night, closed
        var mine = h.Seed(D1, Utc(D1, 9, 0));               // an arrival today

        var today = Today(await h.At(Utc(D1, 10, 0)).MyToday());

        Assert.NotNull(today);
        Assert.Equal(mine, today!.RecordId);
        Assert.False(today.CarriedOver);
    }

    // ─── «Elastik qrafik» ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_flexible_night_under_twelve_hours_is_carried_and_the_scan_closes_it()
    {
        using var h = new Harness(new TimeOnly(9, 0), new TimeOnly(18, 0), flexible: true);
        var night = h.Seed(D0, Utc(D0, 20, 0));
        var now = Utc(D1, 6, 0);   // 10 hours

        var today = Today(await h.At(now).MyToday());
        Assert.True(today?.CarriedOver);
        Assert.Equal(night, today!.RecordId);

        Assert.Equal("CheckOut", Action(await h.At(now).Scan(h.Poster())));
        Assert.Single(await h.RecordsAsync());
    }

    [Fact]
    public async Task A_flexible_night_of_twelve_to_sixteen_hours_is_carried_and_the_scan_asks()
    {
        using var h = new Harness(new TimeOnly(9, 0), new TimeOnly(18, 0), flexible: true);
        h.Seed(D0, Utc(D0, 18, 0));
        var now = Utc(D1, 8, 0);   // 14 hours: «are you leaving, or did you forget to sign out?»

        Assert.True(Today(await h.At(now).MyToday())?.CarriedOver);

        Assert.Equal("ConfirmLongSession", Error(await h.At(now).Scan(h.Poster())));
        Assert.Null((await h.RecordsAsync()).Single().CheckOutAtUtc);
    }

    [Fact]
    public async Task A_flexible_session_over_sixteen_hours_is_a_forgotten_check_out_and_not_carried()
    {
        using var h = new Harness(new TimeOnly(9, 0), new TimeOnly(18, 0), flexible: true);
        h.Seed(D0, Utc(D0, 7, 0));
        var now = Utc(D1, 8, 0);   // 25 hours

        Assert.Null(Today(await h.At(now).MyToday()));

        Assert.Equal("CheckIn", Action(await h.At(now).Scan(h.Poster())));
        Assert.Equal(2, (await h.RecordsAsync()).Count);
    }

    [Fact]
    public async Task A_voided_flexible_session_is_not_carried()
    {
        using var h = new Harness(new TimeOnly(9, 0), new TimeOnly(18, 0), flexible: true);
        h.Seed(D0, Utc(D0, 22, 0), voided: true);

        Assert.Null(Today(await h.At(Utc(D1, 2, 0)).MyToday()));
    }

    [Fact]
    public void The_twelve_and_sixteen_hour_rules_are_the_ones_the_screen_was_told_about()
    {
        // The phone's copy of these (att.ts FLEXIBLE_MAX_SESSION_HOURS and the 12 h question) must move with them.
        Assert.Equal(12, FlexibleScanRules.ConfirmAfterHours);
        Assert.Equal(16, FlexibleScanRules.MaxSessionHours);
    }

    // ─── stubs ───────────────────────────────────────────────────────────────────────────────────────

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
        public System.Threading.Channels.ChannelReader<FaceMatchJob> Reader =>
            System.Threading.Channels.Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class StubFace : IFaceMatchService
    {
        public bool Enabled => false;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(-1);
    }
}
