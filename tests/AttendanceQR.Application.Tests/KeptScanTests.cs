using System.Security.Claims;
using System.Threading.Channels;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The owner's rule of 08.12.2026 (round 2): «Real skan heç bir halda səssizcə itirilməsin. Sistem avtomatik qərar verə
/// bilmirsə, orijinal skanı saxlasın və adminin yoxlamasına göndərsin.» Through the real Scan endpoint and the real admin
/// desk — online, offline, a replay of the same tap, a queue drained late, a night shift, a flexible schedule:
///   • a scan the path cannot decide is KEPT as it came (KeptScan: time, branch, GPS, offline marks, selfie, the stretch it
///     was judged against) and the attendance does not change; the answer is still the one an older phone understands,
///     with kept = true beside it, and the ledger answers its replay as recorded — never kept twice;
///   • a true duplicate (inside the cool-off of an event on the books) is not kept: what it repeats is recorded;
///   • a person decides each kept scan under the hand-typed limits: dismissed, an arrival, an exit, or a new stretch.
/// </summary>
public class KeptScanTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000c4c4");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private const double Lat = 40.4093;
    private const double Lng = 49.8671;
    /// <summary>A tiny JPEG-looking selfie (the magic bytes are what the photo endpoint reads).</summary>
    private static readonly byte[] Selfie = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly string SelfieBase64 = "data:image/jpeg;base64," + Convert.ToBase64String(Selfie);

    /// <summary>Tuesday 6 October 2026, and the day after.</summary>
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
            Secret = "test-secret-key-for-kept-scans-0123", TtlSeconds = 300,
        }));

        /// <param name="flexible">On «Elastik qrafik»; otherwise the branch's own hours, every day a working day.</param>
        public Harness(TimeOnly start, TimeOnly end, bool flexible = false)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"kept-scans-{Guid.NewGuid()}")
                    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                    .Options,
                tenant);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = LocationId, TenantId = TenantId, Name = "Mərkəz", Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
                ShiftStart = start, ShiftEnd = end, LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            Guid? scheduleId = null;
            if (flexible)
            {
                scheduleId = Guid.NewGuid();
                Db.Schedules.Add(new Schedule
                {
                    Id = scheduleId.Value, TenantId = TenantId, Name = "Elastik",
                    ShiftStart = new TimeOnly(0, 0), ShiftEnd = new TimeOnly(23, 59), LateThresholdMinutes = 15,
                    WorkDaysMask = 127, IsFlexible = true, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                });
            }
            Db.Employees.Add(new Employee
            {
                Id = WorkerId, TenantId = TenantId, FullName = "İşçi", Email = "w@t.local", LocationId = LocationId,
                Role = EmployeeRole.Employee, IsActive = true, PasswordHash = "x", ScheduleId = scheduleId,
                ActivatedAtUtc = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
            });
            Db.Employees.Add(new Employee
            {
                Id = AdminId, TenantId = TenantId, FullName = "Admin", Email = "a@t.local", LocationId = LocationId,
                Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "x",
                ActivatedAtUtc = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
            });
            Db.SaveChanges();
        }

        public AttendanceController At(DateTime serverUtc, Guid? who = null) =>
            new(Db, _qr, new AttendanceQueryService(Db), new StubPhoto(), new StubQueue(), new PhotoUploadQueue(),
                new StubFace(), new DeviceBindingOptions { AutoBind = true }, new AppOptions { TimeZone = "Asia/Baku" },
                new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance,
                clock: new FixedClock(serverUtc))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", (who ?? WorkerId).ToString())], "test")),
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

        /// <summary>A tap at the poster — live, or (with <paramref name="takenUtc"/>) replayed from the phone's queue.</summary>
        public ScanRequest Poster(Guid? scanId = null, DateTime? takenUtc = null, bool photo = false, bool confirm = false,
            string? longSession = null) =>
            new(_qr.Generate(LocationId, 1), "device-fp-1", Lat, Lng,
                PhotoBase64: photo ? SelfieBase64 : null,
                ClientScanId: scanId ?? Guid.NewGuid(),
                ClientTimestampUtc: takenUtc,
                Offline: takenUtc is not null,
                ConfirmEarlyCheckOut: confirm,
                LongSession: longSession,
                Accuracy: 12);

        public List<AttendanceRecord> Records() =>
            Db.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == WorkerId).OrderBy(r => r.CheckInAtUtc).ToList();

        public List<KeptScan> Kept() => Db.KeptScans.AsNoTracking().OrderBy(k => k.ScanAtUtc).ToList();

        /// <summary>08:00 in, 17:00 out on <see cref="D"/> — a finished day.</summary>
        public async Task<AttendanceRecord> FinishedDayAsync()
        {
            Assert.Equal("CheckIn", Action(await At(Utc(D, 8)).Scan(Poster())));
            Assert.Equal("CheckOut", Action(await At(Utc(D, 17)).Scan(Poster())));
            return Assert.Single(Records());
        }

        public void Dispose() => Db.Dispose();
    }

    private static object? Field(IActionResult r, string name) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;

    private static string? Action(IActionResult r) => Field(r, "action") as string;
    private static string? Error(IActionResult r) => Field(r, "error") as string;
    private static bool IsKept(IActionResult r) => Field(r, "kept") is true;

    private static List<object> Rows(IActionResult r) =>
        Assert.IsAssignableFrom<System.Collections.IEnumerable>(Assert.IsType<OkObjectResult>(r).Value!).Cast<object>().ToList();

    private static object? Prop(object row, string name) => row.GetType().GetProperty(name)?.GetValue(row);

    // ─── a finished day ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_scan_after_a_finished_day_is_kept_as_it_came_and_answered_as_an_older_phone_expects()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        var day = await h.FinishedDayAsync();

        var answer = await h.At(Utc(D, 19)).Scan(h.Poster(photo: true));

        // The code an older phone reads («Bu gün tamamlanıb»), and kept = true beside it for the new one.
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(answer).StatusCode);
        Assert.Equal("AlreadyCompleted", Error(answer));
        Assert.True(IsKept(answer));
        Assert.Equal(KeptScanReason.AfterDayClosed, Field(answer, "keptReason"));
        // The attendance did not change.
        var only = Assert.Single(h.Records());
        Assert.Equal((Utc(D, 8), (DateTime?)Utc(D, 17)), (only.CheckInAtUtc!.Value, only.CheckOutAtUtc));
        // The scan itself is kept, with everything it carried.
        var kept = Assert.Single(h.Kept());
        Assert.Equal((Field(answer, "keptScanId"), KeptScanReason.AfterDayClosed, Utc(D, 19), D, day.Id),
            ((object?)kept.Id, kept.Reason, kept.ScanAtUtc, kept.AttendanceDate, kept.RelatedRecordId));
        Assert.Equal((h.WorkerId, h.LocationId, false, 12), (kept.EmployeeId, kept.LocationId, kept.Offline, kept.AccuracyMeters));
        Assert.Equal(Selfie, kept.Photo);
        Assert.Null(kept.ResolvedAtUtc);
        // With its ledger row and its audit line, in the same commit.
        Assert.Equal(AttendanceController.KeptForReview,
            Assert.Single(h.Db.ProcessedScans.AsNoTracking(), p => p.RecordedAtUtc == Utc(D, 19)).RecordedAction);
        var line = Assert.Single(h.Db.AuditLogs.AsNoTracking(), a => a.EventType == AuditEventType.ScanKeptForReview);
        Assert.StartsWith("Kept|AfterDayClosed|skan 06.10 19:00", line.Reason);
    }

    [Fact]
    public async Task The_same_scan_from_the_phones_queue_is_kept_with_its_own_time_and_the_time_it_arrived()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();

        // Taken at 19:00 with no signal, drained the next morning.
        var answer = await h.At(Utc(D1, 7, 30)).Scan(h.Poster(takenUtc: Utc(D, 19), photo: true));

        Assert.Equal("AlreadyCompleted", Error(answer));
        Assert.True(IsKept(answer));
        var kept = Assert.Single(h.Kept());
        Assert.Equal((Utc(D, 19), Utc(D1, 7, 30), true, D), (kept.ScanAtUtc, kept.ReceivedAtUtc, kept.Offline, kept.AttendanceDate));
        Assert.Equal(Selfie, kept.Photo);
        Assert.Single(h.Records());
    }

    [Fact]
    public async Task A_replay_of_a_kept_scan_is_answered_as_recorded_and_never_kept_twice()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();
        var tap = h.Poster(Guid.NewGuid());

        Assert.True(IsKept(await h.At(Utc(D, 19)).Scan(tap)));
        // The answer was lost; the phone queued the same tap and sends it again — online, and from the queue.
        var again = await h.At(Utc(D, 19, 1)).Scan(tap);
        var queued = await h.At(Utc(D, 21)).Scan(tap with { Offline = true, ClientTimestampUtc = Utc(D, 19) });

        foreach (var replay in new[] { again, queued })
        {
            Assert.Equal("AlreadyRecorded", Action(replay));
            Assert.Equal(AttendanceController.KeptForReview, Field(replay, "recordedAction"));
        }
        Assert.Single(h.Kept());
        Assert.Single(h.Db.ProcessedScans.AsNoTracking(), p => p.ClientScanId == tap.ClientScanId);
    }

    [Fact]
    public async Task A_new_tap_minutes_after_a_kept_scan_is_kept_as_its_own_and_its_resend_is_not()
    {
        // Until the audit of 09.12.2026 (RQ-08) a new tap inside five minutes of a pending kept scan was answered as that
        // one — and its own selfie and position were lost. A new tap is a row of its own; only the SAME tap sent again is
        // its repeat, and the ledger answers that.
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();

        var first = await h.At(Utc(D, 19)).Scan(h.Poster());
        var again = h.Poster();
        var second = await h.At(Utc(D, 19, 2)).Scan(again);

        Assert.True(IsKept(first) && IsKept(second));
        Assert.NotEqual(Field(first, "keptScanId"), Field(second, "keptScanId"));
        Assert.Equal(2, h.Kept().Count);
        // Its own tap is on the ledger, so its replay is answered and not kept again.
        Assert.Equal("AlreadyRecorded", Action(await h.At(Utc(D, 19, 3)).Scan(again)));
        Assert.Equal(2, h.Kept().Count);
        Assert.True(IsKept(await h.At(Utc(D, 19, 30)).Scan(h.Poster())));
        Assert.Equal(3, h.Kept().Count);
    }

    [Fact]
    public async Task A_double_tap_inside_the_cool_off_of_the_exit_is_not_kept_what_it_repeats_is_recorded()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();

        var tap = await h.At(Utc(D, 17, 3)).Scan(h.Poster());
        var queuedArrivalRetry = await h.At(Utc(D, 18)).Scan(h.Poster(takenUtc: Utc(D, 8, 2)));

        Assert.Equal("AlreadyCompleted", Error(tap));
        Assert.False(IsKept(tap));
        Assert.Equal("AlreadyCompleted", Error(queuedArrivalRetry));
        Assert.False(IsKept(queuedArrivalRetry));
        Assert.Empty(h.Kept());
    }

    [Fact]
    public async Task A_queued_scan_from_inside_the_finished_day_is_kept_never_laid_over_it()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        var day = await h.FinishedDayAsync();

        var answer = await h.At(Utc(D, 20)).Scan(h.Poster(takenUtc: Utc(D, 12)));

        Assert.True(IsKept(answer));
        var kept = Assert.Single(h.Kept());
        Assert.Equal((KeptScanReason.InsideDay, day.Id), (kept.Reason, kept.RelatedRecordId));
        Assert.Single(h.Records());
    }

    [Fact]
    public async Task A_queued_scan_from_before_the_day_began_is_kept_as_its_earlier_arrival()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        var day = await h.FinishedDayAsync();

        var answer = await h.At(Utc(D, 20)).Scan(h.Poster(takenUtc: Utc(D, 7, 40)));

        Assert.Equal("OutOfOrder", Error(answer));
        Assert.True(IsKept(answer));
        var kept = Assert.Single(h.Kept());
        Assert.Equal((KeptScanReason.OutOfOrder, day.Id, Utc(D, 7, 40)), (kept.Reason, kept.RelatedRecordId, kept.ScanAtUtc));
    }

    // ─── an early exit nobody confirmed ────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_offline_early_exit_nobody_confirmed_is_kept_and_the_day_stays_open()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        Assert.Equal("CheckIn", Action(await h.At(Utc(D, 8)).Scan(h.Poster())));

        var answer = await h.At(Utc(D, 12)).Scan(h.Poster(takenUtc: Utc(D, 9, 30)));

        Assert.Equal("ConfirmEarlyCheckOut", Error(answer));
        Assert.True(IsKept(answer));
        var open = Assert.Single(h.Records());
        Assert.Null(open.CheckOutAtUtc);
        var kept = Assert.Single(h.Kept());
        Assert.Equal((KeptScanReason.EarlyExitUnconfirmed, open.Id), (kept.Reason, kept.RelatedRecordId));
    }

    [Fact]
    public async Task A_later_scan_does_not_settle_an_unconfirmed_early_exit_a_person_decides_with_both_times()
    {
        // 08:00 in; at 09:30 a real exit from the queue, unconfirmed — kept; back at 13:00, the live tap closes the open
        // stretch there. Was 09:30 the end and 13:00 a return, or 09:30 a retry and 13:00 the end? Only a person can tell
        // (independent review, round 2): the kept scan waits, beside the stretch as it now stands, its selfie with it.
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.At(Utc(D, 8)).Scan(h.Poster());
        Assert.True(IsKept(await h.At(Utc(D, 12)).Scan(h.Poster(takenUtc: Utc(D, 9, 30), photo: true))));

        Assert.Equal("CheckOut", Action(await h.At(Utc(D, 13)).Scan(h.Poster())));

        var kept = Assert.Single(h.Kept());
        Assert.Null(kept.ResolvedAtUtc);
        Assert.Equal(Selfie, kept.Photo);
        var row = Assert.Single(Rows(await h.Desk(Utc(D, 14)).KeptScans()));
        Assert.Equal(Utc(D, 13), Prop(Prop(row, "related")!, "checkOutAtUtc"));
        // Its time may become the exit; never the arrival (that would shorten the stretch from the other end).
        Assert.Equal((false, true), (Prop(row, "canCheckIn"), Prop(row, "canCheckOut")));
    }

    [Fact]
    public async Task An_early_tap_online_is_still_asked_about_and_not_kept()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.At(Utc(D, 8)).Scan(h.Poster());

        var asked = await h.At(Utc(D, 9, 30)).Scan(h.Poster());

        Assert.Equal("ConfirmEarlyCheckOut", Error(asked));
        Assert.False(IsKept(asked));
        Assert.Empty(h.Kept());
    }

    // ─── a night shift ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_second_morning_scan_after_the_night_exit_is_kept_beyond_the_cool_off()
    {
        using var h = new Harness(new TimeOnly(20, 0), new TimeOnly(8, 0));
        Assert.Equal("CheckIn", Action(await h.At(Utc(D, 20)).Scan(h.Poster())));
        Assert.Equal("CheckOut", Action(await h.At(Utc(D1, 8)).Scan(h.Poster())));

        var doubleTap = await h.At(Utc(D1, 8, 3)).Scan(h.Poster());
        var later = await h.At(Utc(D1, 9, 30)).Scan(h.Poster());

        Assert.Equal("AlreadyCompleted", Error(doubleTap));
        Assert.False(IsKept(doubleTap));
        Assert.Equal("AlreadyCompleted", Error(later));
        Assert.True(IsKept(later));
        var kept = Assert.Single(h.Kept());
        Assert.Equal((KeptScanReason.AfterNightClosed, Assert.Single(h.Records()).Id), (kept.Reason, kept.RelatedRecordId));
        // No stray day was opened by either.
        Assert.Single(h.Records());
    }

    [Fact]
    public async Task A_late_synced_batch_of_a_night_after_a_morning_closed_after_noon_is_recorded_whole()
    {
        // The owner's item 1 through a queue drained late: the morning ran 09:00 → 13:00, then the night's arrival (19:00)
        // and its exit (08:00 next day) were taken with no signal and both reach the server at 09:00 the next day.
        using var h = new Harness(new TimeOnly(20, 0), new TimeOnly(8, 0));
        await h.At(Utc(D, 9)).Scan(h.Poster());
        await h.At(Utc(D, 13)).Scan(h.Poster(confirm: true));

        Assert.Equal("CheckIn", Action(await h.At(Utc(D1, 9)).Scan(h.Poster(takenUtc: Utc(D, 19)))));
        Assert.Equal("CheckOut", Action(await h.At(Utc(D1, 9)).Scan(h.Poster(takenUtc: Utc(D1, 8)))));

        var days = h.Records();
        Assert.Equal(2, days.Count);
        Assert.Equal((Utc(D, 19), (DateTime?)Utc(D1, 8)), (days[1].CheckInAtUtc!.Value, days[1].CheckOutAtUtc));
        Assert.Empty(h.Kept());
    }

    // ─── a flexible schedule ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_flexible_offline_scan_inside_a_recorded_session_is_kept_not_doubled()
    {
        using var h = new Harness(new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        Assert.Equal("CheckIn", Action(await h.At(Utc(D, 9)).Scan(h.Poster())));
        Assert.Equal("CheckOut", Action(await h.At(Utc(D, 13)).Scan(h.Poster())));

        var answer = await h.At(Utc(D, 18)).Scan(h.Poster(takenUtc: Utc(D, 11)));

        Assert.True(IsKept(answer));
        Assert.Equal(KeptScanReason.InsideDay, Assert.Single(h.Kept()).Reason);
        Assert.Single(h.Records());
    }

    [Theory]
    [InlineData(12, 30, "OutOfOrder")]   // the gap between two sessions: the next one begins after it
    [InlineData(8, 30, "OutOfOrder")]    // before the first session
    [InlineData(10, 30, "InsideDay")]    // inside the first
    public async Task A_flexible_queued_scan_beside_recorded_sessions_never_opens_one_over_them(int hour, int minute, string reason)
    {
        // Independent review, round 2: a session opened at the queued scan's time was closed by the person's next scan —
        // 12:30 → 19:00 over 13:00–18:00, paying five hours twice. Now it is kept for a person.
        using var h = new Harness(new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        foreach (var at in new[] { Utc(D, 9), Utc(D, 12), Utc(D, 13), Utc(D, 18) })
            Assert.Null(Error(await h.At(at).Scan(h.Poster())));
        Assert.Equal(2, h.Records().Count);

        var answer = await h.At(Utc(D, 18, 30)).Scan(h.Poster(takenUtc: Utc(D, hour, minute)));

        Assert.True(IsKept(answer));
        Assert.Equal(reason, Assert.Single(h.Kept()).Reason);
        Assert.Equal(2, h.Records().Count);
        // The person's next live scan opens a session of its own; nothing lies over the recorded ones.
        Assert.Equal("CheckIn", Action(await h.At(Utc(D, 19)).Scan(h.Poster())));
        Assert.Equal(Utc(D, 19), h.Records()[2].CheckInAtUtc);
    }

    [Fact]
    public async Task A_flexible_queued_night_sent_after_the_next_mornings_live_session_is_kept_and_made_whole_in_one_decision()
    {
        // Re-review, round 2: the next morning's 08:00–12:00 was recorded live first (the queue lost its race), then the
        // queue sends the night: 22:00 and 06:00. Whether a session opened at 22:00 would be closed by its own 06:00 or by a
        // scan after the morning cannot be known while 22:00 is decided — so both are kept, nothing is laid over the
        // morning, and a person writes the night with both times in front of them.
        using var h = new Harness(new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        Assert.Equal("CheckIn", Action(await h.At(Utc(D1, 8)).Scan(h.Poster())));
        Assert.Equal("CheckOut", Action(await h.At(Utc(D1, 12)).Scan(h.Poster())));

        Assert.True(IsKept(await h.At(Utc(D1, 12, 30)).Scan(h.Poster(takenUtc: Utc(D, 22)))));
        Assert.True(IsKept(await h.At(Utc(D1, 12, 30)).Scan(h.Poster(takenUtc: Utc(D1, 6)))));
        Assert.Single(h.Records());

        // Hours before the morning's arrival: not offered as that arrival — moved there, the morning would run from last night.
        var rows = Rows(await h.Desk(Utc(D1, 13)).KeptScans());
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(false, Prop(r, "canCheckIn")));

        var nightScan = h.Kept().Single(k => k.ScanAtUtc == Utc(D, 22)).Id;
        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 13)).KeptScanDecision(nightScan,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, Utc(D1, 6), "Gecə növbəsi, telefon internetsiz idi")));
        var sessions = h.Records();
        Assert.Equal(2, sessions.Count);
        Assert.Equal((Utc(D, 22), (DateTime?)Utc(D1, 6)), (sessions[0].CheckInAtUtc!.Value, sessions[0].CheckOutAtUtc));
    }

    [Fact]
    public async Task A_flexible_queued_scan_before_a_live_session_after_midnight_is_kept_never_laid_over_it()
    {
        // Re-review, round 2: a queued 23:30, and the live 00:30–06:00 recorded first. Opened, the 23:30 session was closed
        // by the 08:00 scan over the whole recorded night — five and a half hours paid on both dates.
        using var h = new Harness(new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        Assert.Equal("CheckIn", Action(await h.At(Utc(D1, 0, 30)).Scan(h.Poster())));
        Assert.Equal("CheckOut", Action(await h.At(Utc(D1, 6)).Scan(h.Poster())));

        Assert.True(IsKept(await h.At(Utc(D1, 6, 30)).Scan(h.Poster(takenUtc: Utc(D, 23, 30)))));
        Assert.Equal(KeptScanReason.OutOfOrder, Assert.Single(h.Kept()).Reason);

        // The next live scan opens a session of its own; nothing spans the recorded night.
        Assert.Equal("CheckIn", Action(await h.At(Utc(D1, 8)).Scan(h.Poster())));
        Assert.Equal(2, h.Records().Count);
    }

    [Fact]
    public async Task A_flexible_queued_tap_inside_the_cool_off_of_a_recorded_exit_is_its_double_tap()
    {
        using var h = new Harness(new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        foreach (var at in new[] { Utc(D, 9), Utc(D, 12), Utc(D, 13), Utc(D, 18) })
            await h.At(at).Scan(h.Poster());

        var tap = await h.At(Utc(D, 18, 30)).Scan(h.Poster(takenUtc: Utc(D, 11, 57)));

        Assert.Equal("TooSoonAfterCheckOut", Error(tap));
        Assert.False(IsKept(tap));
        Assert.Empty(h.Kept());
        Assert.Equal(2, h.Records().Count);
    }

    [Fact]
    public async Task A_flexible_queued_scan_after_every_recorded_session_still_opens_its_own()
    {
        using var h = new Harness(new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        foreach (var at in new[] { Utc(D, 9), Utc(D, 12) })
            await h.At(at).Scan(h.Poster());

        Assert.Equal("CheckIn", Action(await h.At(Utc(D, 14)).Scan(h.Poster(takenUtc: Utc(D, 13)))));
        Assert.Equal((2, Utc(D, 13)), (h.Records().Count, h.Records()[1].CheckInAtUtc!.Value));
        Assert.Empty(h.Kept());
    }

    [Fact]
    public async Task A_flexible_offline_early_exit_nobody_confirmed_is_kept()
    {
        using var h = new Harness(new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        await h.At(Utc(D, 9)).Scan(h.Poster());

        var answer = await h.At(Utc(D, 12)).Scan(h.Poster(takenUtc: Utc(D, 9, 40)));

        Assert.Equal("ConfirmEarlyCheckOut", Error(answer));
        Assert.Equal(true, Field(answer, "flexible"));
        Assert.True(IsKept(answer));
        Assert.Null(Assert.Single(h.Records()).CheckOutAtUtc);
    }

    // ─── a person decides ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_list_shows_what_waits_with_its_stretch_and_what_its_time_could_become()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        var day = await h.FinishedDayAsync();
        await h.At(Utc(D, 19)).Scan(h.Poster(photo: true));

        var row = Assert.Single(Rows(await h.Desk(Utc(D, 20)).KeptScans()));

        Assert.Equal((KeptScanReason.AfterDayClosed, "İşçi", "Mərkəz", true),
            (Prop(row, "reason"), Prop(row, "employeeName"), Prop(row, "locationName"), Prop(row, "hasPhoto")));
        Assert.Equal((false, true, true), (Prop(row, "canCheckIn"), Prop(row, "canCheckOut"), Prop(row, "decidable")));
        Assert.Equal(day.Id, Prop(Prop(row, "related")!, "recordId"));
        // The selfie, from the row itself, never cached.
        var photo = Assert.IsType<FileContentResult>(await h.Desk(Utc(D, 20)).KeptScanPhoto((Guid)Prop(row, "keptScanId")!));
        Assert.Equal("image/jpeg", photo.ContentType);
        Assert.Equal(Selfie, photo.FileContents);
    }

    [Fact]
    public async Task Dismissed_nothing_changes_and_the_selfie_goes()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        var day = await h.FinishedDayAsync();
        await h.At(Utc(D, 19)).Scan(h.Poster(photo: true));
        var id = Assert.Single(h.Kept()).Id;

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D, 20)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.Dismiss, null, "Səhv təkrar skan idi")));

        var kept = Assert.Single(h.Kept());
        Assert.Equal((KeptScanResolution.Dismissed, (Guid?)h.AdminId, (Guid?)null), (kept.Resolution, kept.ResolvedByEmployeeId, kept.ResultRecordId));
        Assert.Null(kept.Photo);
        Assert.Equal("Səhv təkrar skan idi", kept.ResolutionNote);
        var only = Assert.Single(h.Records());
        Assert.Equal((day.CheckInAtUtc, day.CheckOutAtUtc), (only.CheckInAtUtc, only.CheckOutAtUtc));
        Assert.Contains(h.Db.AuditLogs.AsNoTracking(), a => a.EventType == AuditEventType.ScanKeptForReview
                                                            && a.Reason != null && a.Reason.StartsWith("Dismissed|kept " + id));
        Assert.Empty(Rows(await h.Desk(Utc(D, 20)).KeptScans()));
    }

    [Fact]
    public async Task Made_the_arrival_the_earlier_offline_tap_becomes_the_days_arrival()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        // 08:20 live (late: 08:00 and fifteen minutes' grace), and the 07:55 tap from the queue after it.
        Assert.Equal("CheckIn", Action(await h.At(Utc(D, 8, 20)).Scan(h.Poster())));
        Assert.Equal(AttendanceStatus.Late, Assert.Single(h.Records()).Status);
        Assert.Equal("OutOfOrder", Error(await h.At(Utc(D, 8, 30)).Scan(h.Poster(takenUtc: Utc(D, 7, 55)))));
        var id = Assert.Single(h.Kept()).Id;

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D, 9)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckIn, null, "Telefon internetsiz idi, 07:55-də gəlib")));

        var day = Assert.Single(h.Records());
        Assert.Equal((Utc(D, 7, 55), AttendanceStatus.OnTime, (Guid?)h.AdminId), (day.CheckInAtUtc!.Value, day.Status, day.ManualByEmployeeId));
        var kept = Assert.Single(h.Kept());
        Assert.Equal((KeptScanResolution.CheckIn, (Guid?)day.Id), (kept.Resolution, kept.ResultRecordId));
    }

    [Fact]
    public async Task Made_the_exit_an_unconfirmed_early_exit_closes_the_day_at_its_time()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.At(Utc(D, 8)).Scan(h.Poster());
        Assert.True(IsKept(await h.At(Utc(D, 12)).Scan(h.Poster(takenUtc: Utc(D, 9, 30)))));
        var id = Assert.Single(h.Kept()).Id;

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 9)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.CheckOut, null, "Xəstələnib, 09:30-da çıxıb")));

        Assert.Equal(Utc(D, 9, 30), Assert.Single(h.Records()).CheckOutAtUtc);
    }

    [Fact]
    public async Task Made_a_new_stretch_a_scan_after_the_day_closed_becomes_a_second_stretch_with_its_selfie()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();
        await h.At(Utc(D, 19)).Scan(h.Poster(photo: true));
        var id = Assert.Single(h.Kept()).Id;

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 9)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, Utc(D, 22), "Axşam əlavə iş, 22:00-dək")));

        var days = h.Records();
        Assert.Equal(2, days.Count);
        var evening = days[1];
        Assert.Equal((D, Utc(D, 19), (DateTime?)Utc(D, 22), h.LocationId), (evening.AttendanceDate, evening.CheckInAtUtc!.Value,
            evening.CheckOutAtUtc, evening.LocationId));
        Assert.Equal(((double?)Lat, (double?)Lng, (int?)12), (evening.CheckInLatitude, evening.CheckInLongitude, evening.CheckInAccuracyMeters));
        // The selfie goes to the durable photo queue as that stretch's arrival photo.
        var photo = Assert.Single(h.Db.PendingPhotoUploads.AsNoTracking());
        Assert.Equal(evening.Id, photo.RecordId);
        Assert.Equal(Selfie, photo.Bytes);
        Assert.Equal((KeptScanResolution.NewStretch, (Guid?)evening.Id), (Assert.Single(h.Kept()).Resolution, Assert.Single(h.Kept()).ResultRecordId));
    }

    [Fact]
    public async Task A_new_stretch_of_a_past_day_needs_its_exit()
    {
        // Left open, a past day's stretch is a forgotten check-out the moment it is written — no scan will close it.
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();
        await h.At(Utc(D, 19)).Scan(h.Poster());
        var id = Assert.Single(h.Kept()).Id;

        Assert.Equal("CheckOutRequired", Error(await h.Desk(Utc(D1, 9)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, null, "Axşam qayıdıb"))));
        Assert.Single(h.Records());
        Assert.Null(Assert.Single(h.Kept()).ResolvedAtUtc);
    }

    [Fact]
    public async Task A_new_stretch_left_open_today_is_closed_by_the_persons_next_scan()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();
        await h.At(Utc(D, 19)).Scan(h.Poster());
        var id = Assert.Single(h.Kept()).Id;

        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D, 19, 30)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, null, "İşə qayıdıb, hələ işdədir")));
        Assert.Equal("CheckOut", Action(await h.At(Utc(D, 22)).Scan(h.Poster())));

        var evening = h.Records()[1];
        Assert.Equal((Utc(D, 19), (DateTime?)Utc(D, 22)), (evening.CheckInAtUtc!.Value, evening.CheckOutAtUtc));
    }

    [Fact]
    public async Task A_night_workers_morning_new_stretch_needs_its_exit_tonights_arrival_would_set_it_aside()
    {
        // Independent review, round 2: left open, a 09:30 stretch on a night worker's day is not closed by their next scan
        // — tonight's arrival sets an open morning aside (the evening rule). Its exit is typed with the decision.
        using var h = new Harness(new TimeOnly(20, 0), new TimeOnly(8, 0));
        await h.At(Utc(D, 20)).Scan(h.Poster());
        await h.At(Utc(D1, 8)).Scan(h.Poster());
        Assert.True(IsKept(await h.At(Utc(D1, 9, 30)).Scan(h.Poster())));
        var id = Assert.Single(h.Kept()).Id;
        var desk = h.Desk(Utc(D1, 10));

        Assert.Equal("CheckOutRequired", Error(await desk.KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, null, "Səhər əlavə iş"))));
        Assert.IsType<OkObjectResult>(await h.Desk(Utc(D1, 13)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, Utc(D1, 12), "Səhər əlavə iş, 12:00-dək")));
        // And tonight still opens beside it (the morning's stretches all began before noon).
        Assert.Equal("CheckIn", Action(await h.At(Utc(D1, 19, 55)).Scan(h.Poster())));
        Assert.Equal(2, h.Records().Count(r => r.AttendanceDate == D1));
    }

    [Fact]
    public async Task A_decision_that_would_lay_a_stretch_over_another_is_refused_and_the_scan_still_waits()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();
        await h.At(Utc(D, 20)).Scan(h.Poster(takenUtc: Utc(D, 12)));
        var id = Assert.Single(h.Kept()).Id;

        var refused = await h.Desk(Utc(D1, 9)).KeptScanDecision(id,
            new KeptScanDecisionRequest(KeptScanDecisionRequest.NewStretch, Utc(D, 13), "Nahar fasiləsi"));

        Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(refused));
        Assert.Single(h.Records());
        Assert.Null(Assert.Single(h.Kept()).ResolvedAtUtc);
    }

    [Fact]
    public async Task A_second_decision_on_the_same_scan_is_refused_by_name()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();
        await h.At(Utc(D, 19)).Scan(h.Poster());
        var id = Assert.Single(h.Kept()).Id;
        var desk = h.Desk(Utc(D, 20));

        Assert.IsType<OkObjectResult>(await desk.KeptScanDecision(id, new KeptScanDecisionRequest("Dismiss", null, "Təkrar skan")));
        Assert.Equal("AlreadyResolved", Error(await h.Desk(Utc(D, 20)).KeptScanDecision(id,
            new KeptScanDecisionRequest("NewStretch", Utc(D, 22), "Yenə də yaz"))));
        Assert.Single(h.Records());
    }

    [Fact]
    public async Task A_decision_needs_a_reason_and_a_known_outcome()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        await h.FinishedDayAsync();
        await h.At(Utc(D, 19)).Scan(h.Poster());
        var id = Assert.Single(h.Kept()).Id;

        Assert.Equal(CorrectionReason.Required, Error(await h.Desk(Utc(D, 20)).KeptScanDecision(id,
            new KeptScanDecisionRequest("Dismiss", null, " "))));
        Assert.Equal("InvalidOutcome", Error(await h.Desk(Utc(D, 20)).KeptScanDecision(id,
            new KeptScanDecisionRequest("Delete", null, "Silinsin"))));
        Assert.Null(Assert.Single(h.Kept()).ResolvedAtUtc);
    }

    [Fact]
    public async Task Nobody_decides_a_kept_scan_of_their_own()
    {
        using var h = new Harness(new TimeOnly(8, 0), new TimeOnly(17, 0));
        // The admin's own finished day, and a scan of theirs kept after it.
        await h.At(Utc(D, 8), h.AdminId).Scan(h.Poster() with { DeviceFingerprint = "admin-phone" });
        await h.At(Utc(D, 17), h.AdminId).Scan(h.Poster() with { DeviceFingerprint = "admin-phone" });
        Assert.True(IsKept(await h.At(Utc(D, 19), h.AdminId).Scan(h.Poster() with { DeviceFingerprint = "admin-phone" })));
        var id = Assert.Single(h.Kept()).Id;

        var own = await h.Desk(Utc(D, 20)).KeptScanDecision(id, new KeptScanDecisionRequest("NewStretch", Utc(D, 22), "Öz işim"));

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<ObjectResult>(own).StatusCode);
        Assert.Equal("OwnAttendance", Error(own));
        Assert.Null(Assert.Single(h.Kept()).ResolvedAtUtc);
        Assert.Equal(false, Prop(Assert.Single(Rows(await h.Desk(Utc(D, 20)).KeptScans())), "decidable"));
    }

    [Fact]
    public async Task A_later_exit_beside_a_deferred_one_is_kept_too_and_the_first_time_stays_proposed()
    {
        // A night stretch opened at 02:30 and never closed: the next morning's scans would close it past 28 hours. The
        // first time is proposed on the record (AttendanceReview) and, since the audit of 09.12.2026 (AUD-22), kept with
        // what it carried (CheckOutDeferred); every later one is kept beside it (DeferredAgain).
        using var h = new Harness(new TimeOnly(20, 0), new TimeOnly(8, 0));
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            TenantId = TenantId, EmployeeId = h.WorkerId, LocationId = h.LocationId, AttendanceDate = D,
            CheckInAtUtc = Utc(D, 2, 30), Status = AttendanceStatus.OnTime,
        });
        h.Db.SaveChanges();

        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(Utc(D1, 7)).Scan(h.Poster())));
        Assert.Equal(AttendanceReview.CheckOutDeferred, Action(await h.At(Utc(D1, 8, 30)).Scan(h.Poster())));

        var record = Assert.Single(h.Records());
        Assert.Equal(Utc(D1, 7), record.ProposedCheckOutAtUtc);
        var kept = h.Kept().OrderBy(k => k.ScanAtUtc).ToList();
        Assert.Equal(2, kept.Count);
        Assert.Equal((KeptScanReason.CheckOutDeferred, Utc(D1, 7), (Guid?)record.Id), (kept[0].Reason, kept[0].ScanAtUtc, kept[0].RelatedRecordId));
        Assert.Equal((KeptScanReason.DeferredAgain, Utc(D1, 8, 30), (Guid?)record.Id), (kept[1].Reason, kept[1].ScanAtUtc, kept[1].RelatedRecordId));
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
