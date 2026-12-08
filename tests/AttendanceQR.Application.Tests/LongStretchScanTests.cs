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
/// The owner's item 3 of 08.12.2026: «Qanuni 24 saatlıq növbələr və gecikmiş çıxışlar düzgün işləsin. Şübhəli skanlar
/// itirilmədən yoxlamaya göndərilsin.» Through the real Scan endpoint:
///   • a lawful 24-hour duty is closed by its own exit — the next AFTERNOON too, for a duty that starts at noon or later;
///   • a late exit inside the handover margin closes the stretch;
///   • a scan that would close a stretch into more than a hand-typed one may be (28 h), or an after-noon scan past last
///     night's margin, is kept beside the open stretch for a person (AttendanceReview.CheckOutDeferred) — recorded and
///     answered, never refused, nothing opened or closed on a guess — and a person decides it under the hand-typed limits.
/// </summary>
public class LongStretchScanTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000d1d1");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private const double Lat = 40.4093;
    private const double Lng = 49.8671;

    /// <summary>Tuesday 6 October 2026: the duty day. D1 the day after.</summary>
    private static readonly DateOnly D = new(2026, 10, 6);
    private static readonly DateOnly D1 = new(2026, 10, 7);

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    private sealed class Harness : IDisposable
    {
        public AppDbContext Db { get; }
        public Guid WorkerId { get; } = Guid.NewGuid();
        public Guid AdminId { get; } = Guid.NewGuid();
        public Guid LocationId { get; } = Guid.NewGuid();
        private readonly IQrTokenService _qr = new QrTokenService(Options.Create(new QrTokenOptions
        {
            Secret = "test-secret-key-for-long-stretch-scans", TtlSeconds = 300,
        }));

        /// <param name="sutka">On «Sutka» (1 day on, 2 off) from <see cref="D"/>; otherwise every day a working day.</param>
        public Harness(TimeOnly start, TimeOnly end, bool sutka = false)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"long-stretch-{Guid.NewGuid()}")
                    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                    .Options,
                tenant);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = LocationId, TenantId = TenantId, Name = "Növbə postu", Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
                ShiftStart = start, ShiftEnd = end, LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            Db.Employees.Add(new Employee
            {
                Id = WorkerId, TenantId = TenantId, FullName = "Növbətçi", Email = "duty@t.local", LocationId = LocationId,
                Role = EmployeeRole.Employee, IsActive = true, PasswordHash = "x",
                ActivatedAtUtc = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
                WorkCycleDays = sutka ? 3 : null, WorkCycleOnDays = 1, WorkCycleAnchor = sutka ? D : null,
            });
            Db.Employees.Add(new Employee
            {
                Id = AdminId, TenantId = TenantId, FullName = "Admin", Email = "admin@t.local", LocationId = LocationId,
                Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "x",
                ActivatedAtUtc = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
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
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", WorkerId.ToString())], "test")),
                    },
                },
            };

        public AdminAttendanceController Desk(DateTime serverUtc) =>
            new(Db, new NoSummary(), new StubQueue(), new StubPhoto(), NullLogger<AdminAttendanceController>.Instance,
                new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(serverUtc))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            [new Claim("sub", AdminId.ToString()), new Claim("role", "Admin")], "test")),
                    },
                },
            };

        public ScanRequest Poster(Guid? scanId = null) =>
            new(_qr.Generate(LocationId, 1), "device-fp-1", Lat, Lng, ClientScanId: scanId);

        public Guid Seed(DateOnly date, DateTime inUtc)
        {
            var id = Guid.NewGuid();
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = id, TenantId = TenantId, EmployeeId = WorkerId, LocationId = LocationId,
                AttendanceDate = date, CheckInAtUtc = inUtc, Status = AttendanceStatus.OnTime,
            });
            Db.SaveChanges();
            return id;
        }

        public List<AttendanceRecord> Records() =>
            Db.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == WorkerId).OrderBy(r => r.CheckInAtUtc).ToList();

        public void Dispose() => Db.Dispose();
    }

    private static object? Field(IActionResult r, string name) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;

    private static string? Action(IActionResult r) => Field(r, "action") as string;
    private static string? Error(IActionResult r) => Field(r, "error") as string;

    // ─── lawful 24-hour duties ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_24_hour_duty_from_14_00_is_closed_by_its_own_exit_the_next_afternoon()
    {
        // 14:00–13:59, one day on and two off. Its exit at 14:05 the next day used to open a «new day» on the rest day.
        using var h = new Harness(new TimeOnly(14, 0), new TimeOnly(13, 59), sutka: true);
        var duty = h.Seed(D, Utc(D, 13, 55));

        Assert.Equal("CheckOut", Action(await h.At(Utc(D1, 14, 5)).Scan(h.Poster())));

        var only = Assert.Single(h.Records());
        Assert.Equal((duty, (DateTime?)Utc(D1, 14, 5)), (only.Id, only.CheckOutAtUtc));
        Assert.Null(only.ReviewReason);
    }

    [Fact]
    public async Task A_24_hour_duty_from_14_00_relieved_late_inside_the_margin_still_closes()
    {
        using var h = new Harness(new TimeOnly(14, 0), new TimeOnly(13, 59), sutka: true);
        h.Seed(D, Utc(D, 13, 55));

        // 17:30 the next day — three and a half hours past the planned end, inside the four-hour handover; 27 h 35 min.
        Assert.Equal("CheckOut", Action(await h.At(Utc(D1, 17, 30)).Scan(h.Poster())));
        Assert.Equal(Utc(D1, 17, 30), Assert.Single(h.Records()).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_24_hour_duty_from_08_00_relieved_before_noon_closes_as_it_always_did()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(7, 59), sutka: true);
        h.Seed(D, Utc(D, 7, 45));

        Assert.Equal("CheckOut", Action(await h.At(Utc(D1, 10, 30)).Scan(h.Poster())));   // 26 h 45 min
        Assert.Equal(Utc(D1, 10, 30), Assert.Single(h.Records()).CheckOutAtUtc);
    }

    // ─── kept for a person ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_24_hour_duty_relieved_after_noon_is_kept_for_a_person_and_nothing_opens()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(7, 59), sutka: true);
        var duty = h.Seed(D, Utc(D, 7, 45));

        var answer = await h.At(Utc(D1, 12, 30)).Scan(h.Poster());

        // Recorded and answered — the phone shows «qeydə alındı», never a refusal.
        Assert.IsType<OkObjectResult>(answer);
        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(answer));
        Assert.Equal(duty, Field(answer, "recordId"));
        Assert.Equal(Utc(D1, 12, 30), Field(answer, "proposedCheckOutAtUtc"));
        // No phantom arrival on the rest day; the duty stays open, its scan beside it.
        var only = Assert.Single(h.Records());
        Assert.Null(only.CheckOutAtUtc);
        Assert.Equal(AttendanceReview.CheckOutDeferred, only.ReviewReason);
        Assert.Equal(Utc(D1, 12, 30), only.ProposedCheckOutAtUtc);
        var line = Assert.Single(h.Db.AuditLogs.AsNoTracking(), a => a.EventType == AuditEventType.CheckOutDeferred);
        Assert.StartsWith("CheckOutDeferred|AfterHandover|record " + duty, line.Reason);

        // On «Çıxışı unudulan günlər» with the scan's time, for whoever closes it.
        var open = Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(((ObjectResult)await h.Desk(Utc(D1, 18)).Open()).Value!).Cast<object>());
        Assert.Equal(Utc(D1, 12, 30), open.GetType().GetProperty("proposedCheckOutAtUtc")!.GetValue(open));
    }

    [Fact]
    public async Task A_check_out_that_would_make_a_stretch_longer_than_28_hours_is_kept_not_written()
    {
        // A night worker (20:00–08:00) whose stretch was opened at 02:30 and never closed: the next morning's 07:00 scan
        // would have closed it at 28 h 30 min — a scan never writes that (the plan's «əsas mənbə»).
        using var h = new Harness(new TimeOnly(20, 0), new TimeOnly(8, 0));
        var stretch = h.Seed(D, Utc(D, 2, 30));

        var answer = await h.At(Utc(D1, 7, 0)).Scan(h.Poster());

        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(answer));
        var only = Assert.Single(h.Records());
        Assert.Equal((stretch, (DateTime?)null, (DateTime?)Utc(D1, 7, 0)), (only.Id, only.CheckOutAtUtc, only.ProposedCheckOutAtUtc));
        Assert.StartsWith("CheckOutDeferred|OverMaxSpan|", Assert.Single(h.Db.AuditLogs.AsNoTracking(),
            a => a.EventType == AuditEventType.CheckOutDeferred).Reason);
    }

    [Fact]
    public async Task With_a_morning_shift_today_the_same_scan_is_todays_arrival_and_last_night_stays_open()
    {
        // Every day 08:00–07:59: yesterday's stretch opened two hours early (06:00) would run 28 h 30 min at 10:30 — but
        // today has a morning shift, so the scan is today's ARRIVAL (a real arrival is never spent on a stretch nobody may
        // close by scan). Last night stays open on «Çıxışı unudulan günlər», with no time proposed.
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(7, 59));
        var stretch = h.Seed(D, Utc(D, 6, 0));

        Assert.Equal("CheckIn", Action(await h.At(Utc(D1, 10, 30)).Scan(h.Poster())));

        var days = h.Records();
        Assert.Equal(2, days.Count);
        var yesterday = days.Single(r => r.Id == stretch);
        Assert.Null(yesterday.CheckOutAtUtc);
        Assert.Null(yesterday.ReviewReason);
        Assert.Equal((D1, Utc(D1, 10, 30)), (days.Single(r => r.Id != stretch).AttendanceDate, days.Single(r => r.Id != stretch).CheckInAtUtc!.Value));
    }

    [Fact]
    public async Task A_replay_of_the_kept_scan_is_answered_by_the_ledger_and_a_second_scan_keeps_the_first_time()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(7, 59), sutka: true);
        h.Seed(D, Utc(D, 7, 45));
        // One tap, sent as the phone sends it — and, its answer lost, sent again exactly as it was.
        var tap = h.Poster(Guid.NewGuid());

        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(Utc(D1, 12, 30)).Scan(tap)));
        // The same tap again (an answer lost, a queue retried): «recorded», as what it was recorded as.
        var replay = await h.At(Utc(D1, 12, 31)).Scan(tap);
        Assert.Equal("AlreadyRecorded", Action(replay));
        Assert.Equal(AttendanceReview.CheckOutDeferred, Field(replay, "recordedAction"));
        // Another tap twenty minutes later («did it work?»): recorded too, and the first time stays the one proposed.
        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(Utc(D1, 12, 50)).Scan(h.Poster(Guid.NewGuid()))));
        var only = Assert.Single(h.Records());
        Assert.Equal(Utc(D1, 12, 30), only.ProposedCheckOutAtUtc);
        Assert.Equal(2, h.Db.AuditLogs.AsNoTracking().Count(a => a.EventType == AuditEventType.CheckOutDeferred));
    }

    // ─── a person decides ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_person_decides_the_kept_scan_under_the_hand_typed_limits()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(7, 59), sutka: true);
        var duty = h.Seed(D, Utc(D, 7, 45));
        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(Utc(D1, 12, 30)).Scan(h.Poster())));
        var desk = h.Desk(Utc(D1, 18));

        // The scan's own time is 28 h 45 min: never applied by a click — the same refusal typing it would get.
        Assert.Equal(ManualTimeRules.SpanTooLong, Error(await desk.ResolveReview(duty,
            new ReviewDecisionRequest("CheckOut", Utc(D1, 12, 30), "Növbəni gec təhvil verdi"))));
        Assert.Null(Assert.Single(h.Records()).CheckOutAtUtc);

        // A lawful end (here the planned end plus the four-hour handover) closes it and decides the review.
        Assert.IsType<OkObjectResult>(await desk.ResolveReview(duty,
            new ReviewDecisionRequest("CheckOut", Utc(D1, 11, 45), "Təhvil 11:45-də olub, qalanı ayrıca yazılacaq")));
        var closed = Assert.Single(h.Records());
        Assert.Equal(Utc(D1, 11, 45), closed.CheckOutAtUtc);
        Assert.Equal(h.AdminId, closed.ManualByEmployeeId);
        Assert.NotNull(closed.ReviewResolvedAtUtc);
        Assert.Equal(12 * 60 + 30, (int)(closed.ProposedCheckOutAtUtc!.Value - Utc(D1, 0)).TotalMinutes);   // kept for the record
    }

    [Fact]
    public async Task Closing_the_kept_stretch_with_the_ordinary_edit_decides_it_too()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(7, 59), sutka: true);
        var duty = h.Seed(D, Utc(D, 7, 45));
        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(Utc(D1, 12, 30)).Scan(h.Poster())));

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 18)).Update(duty,
            new AdminAttendanceUpdateRequest(null, Utc(D1, 11, 0), "Təhvil 11:00")));

        var closed = Assert.Single(h.Records());
        Assert.Equal(Utc(D1, 11, 0), closed.CheckOutAtUtc);
        Assert.NotNull(closed.ReviewResolvedAtUtc);
        Assert.Empty(Assert.IsAssignableFrom<System.Collections.IEnumerable>(((ObjectResult)await h.Desk(Utc(D1, 18)).ReviewList()).Value!).Cast<object>());
    }

    [Fact]
    public async Task Dismissed_the_stretch_stays_open_for_the_ordinary_close()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(7, 59), sutka: true);
        var duty = h.Seed(D, Utc(D, 7, 45));
        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(Utc(D1, 12, 30)).Scan(h.Poster())));

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 18)).ResolveReview(duty,
            new ReviewDecisionRequest("Dismiss", null, "Bu skan növbənin sonu deyildi")));

        var open = Assert.Single(h.Records());
        Assert.Null(open.CheckOutAtUtc);
        Assert.NotNull(open.ReviewResolvedAtUtc);
    }

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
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
