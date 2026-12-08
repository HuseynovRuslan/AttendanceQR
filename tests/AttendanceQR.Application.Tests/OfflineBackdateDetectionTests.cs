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
/// SEC-003 — «oflayn rejimdə telefonun vaxtına həddindən artıq etibar», through the real scan endpoint, the review
/// endpoint and the reports.
///
/// The hole: an offline scan is written at the phone's time (inside thirty days), and the phone's clock is the person's to
/// change. Date set back, a tap at the poster, the date put right, and the queue syncs an arrival onto a day the person was
/// not at work. The fix does NOT refuse such a scan — the queue exists for people who really had no internet, and every
/// signal has an honest explanation — it records the server's receipt beside the phone's time and MARKS the scan when the
/// time cannot be believed: on «Problemlər», on the board, in the tabel and the reports, until an admin checks or voids it.
///
/// (The audit's own reproduction test, «Sec003OfflineBackdateReproTests», was not in this repository; these are written
/// from the description of the finding.)
/// </summary>
public class OfflineBackdateDetectionTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000005e3");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private const double Lat = 40.4093;
    private const double Lng = 49.8671;

    /// <summary>A Baku wall-clock instant, as the UTC the endpoint and the database see.</summary>
    private static DateTime Utc(int year, int month, int day, int hour, int minute) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified), Baku);

    /// <summary>Monday 07.12.2026, 10:00 in Baku — when the queue reaches the server.</summary>
    private static readonly DateTime Now = Utc(2026, 12, 7, 10, 0);

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class Harness : IDisposable
    {
        public AppDbContext Db { get; }
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public Guid AdminId { get; } = Guid.NewGuid();
        public Guid LocationId { get; } = Guid.NewGuid();
        public Guid OtherBranchId { get; } = Guid.NewGuid();
        public Guid OwnManagerId { get; } = Guid.NewGuid();
        public Guid OtherManagerId { get; } = Guid.NewGuid();
        private readonly IQrTokenService _qr = new QrTokenService(Options.Create(new QrTokenOptions
        {
            Secret = "test-secret-key-for-offline-backdate-tests",
            TtlSeconds = 300,
        }));

        /// <param name="shiftStart">The branch's hours; an end earlier than the start makes them overnight.</param>
        public Harness(TimeOnly? shiftStart = null, TimeOnly? shiftEnd = null)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"sec003-{Guid.NewGuid()}")
                    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                    .Options,
                tenant);

            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            foreach (var (id, name) in new[] { (LocationId, "Fəvvarələr"), (OtherBranchId, "Başqa filial") })
                Db.Locations.Add(new Location
                {
                    Id = id, TenantId = TenantId, Name = name,
                    Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
                    ShiftStart = shiftStart ?? new TimeOnly(7, 0), ShiftEnd = shiftEnd ?? new TimeOnly(17, 0),
                    LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
                });
            Db.Employees.Add(Person(EmployeeId, "Oflayn İşçi", EmployeeRole.Employee, LocationId));
            Db.Employees.Add(Person(AdminId, "Admin", EmployeeRole.Admin, LocationId));
            Db.Employees.Add(Person(OwnManagerId, "Öz Menecer", EmployeeRole.Manager, LocationId));
            Db.Employees.Add(Person(OtherManagerId, "Başqa Menecer", EmployeeRole.Manager, OtherBranchId));
            Db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantId, EmployeeId = OwnManagerId, LocationId = LocationId });
            Db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantId, EmployeeId = OtherManagerId, LocationId = OtherBranchId });
            Db.SaveChanges();
        }

        private static Employee Person(Guid id, string name, EmployeeRole role, Guid locationId) => new()
        {
            Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@baki.local", LocationId = locationId,
            Role = role, IsActive = true, PasswordHash = "x",
            ActivatedAtUtc = Utc(2026, 1, 1, 8, 0), CreatedAtUtc = Utc(2026, 1, 1, 8, 0),
        };

        /// <summary>The scan endpoint as the employee reaches it at <paramref name="serverNowUtc"/> — one per request.</summary>
        public AttendanceController Scanner(DateTime serverNowUtc) =>
            new(Db, _qr, new AttendanceQueryService(Db), new StubPhoto(), new StubQueue(), new PhotoUploadQueue(),
                new StubFace(), new DeviceBindingOptions { AutoBind = true },
                new AppOptions { TimeZone = "Asia/Baku" },
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<AttendanceController>.Instance,
                clock: new FixedClock(serverNowUtc))
            {
                ControllerContext = Context(EmployeeId, EmployeeRole.Employee),
            };

        public AdminAttendanceController Admin(Guid? as_ = null, EmployeeRole role = EmployeeRole.Admin) =>
            new(Db, new StubSummary(), new StubQueue(), new StubPhoto(),
                NullLogger<AdminAttendanceController>.Instance, new AppOptions { TimeZone = "Asia/Baku" })
            {
                ControllerContext = Context(as_ ?? AdminId, role),
            };

        public ReportQueryService Reports(DateTime nowUtc) =>
            new(Db, new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(nowUtc));

        private static ControllerContext Context(Guid who, EmployeeRole role) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
            },
        };

        /// <summary>A scan from the offline queue: the phone's time of the tap, the phone's clock as it sends, and the
        /// latest server time the phone had seen before the tap. A null for either of the last two is an older app.</summary>
        public ScanRequest Offline(DateTime phoneUtc, DateTime? sentUtc, DateTime? seenUtc, Guid? clientScanId = null) =>
            new(_qr.Generate(LocationId, 1), "device-fp-1", Lat, Lng,
                ClientScanId: clientScanId ?? Guid.NewGuid(), ClientTimestampUtc: phoneUtc, Offline: true,
                ClientSentAtUtc: sentUtc, LastServerTimeUtc: seenUtc);

        public void SeedOpenDay(DateOnly date, DateTime checkInUtc)
        {
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = EmployeeId, LocationId = LocationId,
                AttendanceDate = date, CheckInAtUtc = checkInUtc, Status = AttendanceStatus.OnTime,
            });
            Db.SaveChanges();
        }

        /// <summary>Another scan of this person that reached the server ONLINE at <paramref name="receivedUtc"/>.</summary>
        public void SeedOnlineScan(DateTime receivedUtc)
        {
            Db.ProcessedScans.Add(new ProcessedScan
            {
                TenantId = TenantId, ClientScanId = Guid.NewGuid(), EmployeeId = EmployeeId,
                ProcessedAtUtc = receivedUtc, RecordedAction = "CheckIn", RecordedAtUtc = receivedUtc,
            });
            Db.SaveChanges();
        }

        /// <summary>A scan of this person from the offline QUEUE that reached the server at <paramref name="receivedUtc"/>,
        /// timed by the phone at <paramref name="tappedUtc"/> — not evidence that the phone was online.</summary>
        public void SeedQueuedScan(DateTime receivedUtc, DateTime tappedUtc)
        {
            Db.ProcessedScans.Add(new ProcessedScan
            {
                TenantId = TenantId, ClientScanId = Guid.NewGuid(), EmployeeId = EmployeeId,
                ProcessedAtUtc = receivedUtc, RecordedAction = "CheckIn", RecordedAtUtc = tappedUtc,
            });
            Db.SaveChanges();
        }

        public Task<List<AttendanceRecord>> RecordsAsync() =>
            Db.AttendanceRecords.AsNoTracking().OrderBy(r => r.CheckInAtUtc).ToListAsync();

        public Task<List<AuditLog>> DoubtsAsync() =>
            Db.AuditLogs.AsNoTracking().Where(a => a.EventType == AuditEventType.OfflineScanSuspicious).ToListAsync();

        public void Dispose() => Db.Dispose();
    }

    private static string? Action(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("action")?.GetValue(v) as string : null;

    private static string? Error(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("error")?.GetValue(v) as string : null;

    private static object? Field(IActionResult r, string name) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;

    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode ?? (r as StatusCodeResult)?.StatusCode;

    // ─── fake dates ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The classic: date set back two days, a tap, the date put right, the queue syncs.</summary>
    private static ScanRequest Backdated(Harness h, Guid? id = null) =>
        h.Offline(Utc(2026, 12, 5, 8, 55), sentUtc: Now.AddSeconds(4), seenUtc: Utc(2026, 12, 7, 9, 20), clientScanId: id);

    [Fact]
    public async Task A_backdated_scan_is_recorded_not_refused_with_both_times_and_its_reasons()
    {
        using var h = new Harness();

        var result = await h.Scanner(Now).Scan(Backdated(h));

        // Recorded — refusing on a guess would cost an honest crew its day.
        Assert.Equal("CheckIn", Action(result));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(new DateOnly(2026, 12, 5), record.AttendanceDate);
        // The phone's time stays the record's time; the server's receipt sits beside it.
        Assert.Equal(Utc(2026, 12, 5, 8, 55), record.CheckInAtUtc);
        Assert.Equal(Now, record.CheckInReceivedAtUtc);
        Assert.True(record.WasOffline);
        Assert.Equal(OfflineScanFlags.LateSync | OfflineScanFlags.ClockBehindServer, record.CheckInOfflineFlags);
        Assert.Equal(OfflineScanFlags.None, record.CheckOutOfflineFlags);
        Assert.Null(record.CheckOutReceivedAtUtc);
        Assert.True(record.OfflineNeedsReview);

        // One line for «Problemlər», with everything needed to act on it.
        var doubt = Assert.Single(await h.DoubtsAsync());
        Assert.Equal(h.EmployeeId, doubt.EmployeeId);
        Assert.StartsWith("OfflineSuspicious|Giriş · gün 05.12.2026 · telefon 05.12 08:55 · server 07.12 10:00 · ", doubt.Reason);
    }

    [Fact]
    public async Task A_backdated_scan_shows_on_the_problems_screen_and_in_the_list_to_check()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));

        // The audit line's own day (it is stamped when written).
        var doubt = Assert.Single(await h.DoubtsAsync());
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(doubt.CreatedAtUtc, Baku));
        var (access, problems) = await h.Reports(Now).GetProblemsAsync(day, day, h.AdminId, EmployeeRole.Admin);
        Assert.Equal(ReportAccess.Allowed, access);
        var row = Assert.Single(problems!.Rows, r => r.Reason == "OfflineSuspicious");
        Assert.Equal("Scan", row.Action);
        Assert.StartsWith("Giriş · gün 05.12.2026 · telefon 05.12 08:55 · server 07.12 10:00", row.Detail);

        var (listAccess, list) = await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin);
        Assert.Equal(ReportAccess.Allowed, listAccess);
        var suspect = Assert.Single(list);
        Assert.Equal(new DateOnly(2026, 12, 5), suspect.Date);
        Assert.Equal(Utc(2026, 12, 5, 8, 55), suspect.CheckInAtUtc);
        Assert.Equal(Now, suspect.CheckInReceivedAtUtc);
        Assert.Equal(["ClockBehindServer", "LateSync"], suspect.CheckInFlags);
        Assert.Empty(suspect.CheckOutFlags);
        Assert.Equal("Fəvvarələr", suspect.LocationName);
        Assert.False(suspect.IsOwn);
    }

    [Fact]
    public async Task A_same_day_backdate_is_caught_by_the_server_time_the_phone_had_already_seen()
    {
        // Came at 11:00, set the clock to 08:00, tapped, put it right, synced at 11:05. Not a day late — but the app had
        // talked to the server at 10:40 that morning, so a tap «at 08:00» happened before something the phone had seen.
        using var h = new Harness();
        var received = Utc(2026, 12, 7, 11, 5);

        var result = await h.Scanner(received).Scan(
            h.Offline(Utc(2026, 12, 7, 8, 0), sentUtc: received, seenUtc: Utc(2026, 12, 7, 10, 40)));

        Assert.Equal("CheckIn", Action(result));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(Utc(2026, 12, 7, 8, 0), record.CheckInAtUtc);
        Assert.Equal(OfflineScanFlags.ClockBehindServer, record.CheckInOfflineFlags);
        Assert.Single(await h.DoubtsAsync());
    }

    [Fact]
    public async Task A_phone_still_living_in_the_past_when_it_syncs_is_marked_for_its_clock()
    {
        using var h = new Harness();
        var phone = Utc(2026, 12, 5, 8, 55);

        await h.Scanner(Now).Scan(h.Offline(phone, sentUtc: phone.AddMinutes(3), seenUtc: null));

        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(OfflineScanFlags.LateSync | OfflineScanFlags.ClockSkew, record.CheckInOfflineFlags);
    }

    [Fact]
    public async Task Another_online_scan_between_the_tap_and_its_arrival_marks_it()
    {
        // The phone was online at 12:00 (another scan reached the server), yet this 09:00 tap arrives at 17:30.
        using var h = new Harness();
        var received = Utc(2026, 12, 7, 17, 30);
        h.SeedOnlineScan(Utc(2026, 12, 7, 12, 0));

        await h.Scanner(received).Scan(h.Offline(Utc(2026, 12, 7, 9, 0), sentUtc: received, seenUtc: Utc(2026, 12, 7, 8, 30)));

        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(OfflineScanFlags.OnlineSinceScan, record.CheckInOfflineFlags);
    }

    [Fact]
    public async Task The_same_drain_s_other_scans_are_not_evidence()
    {
        // A queue sends its taps minutes apart; one that reached the server ten minutes ago is the same drain.
        using var h = new Harness();
        var received = Utc(2026, 12, 7, 17, 30);
        h.SeedOnlineScan(received.AddMinutes(-10));

        await h.Scanner(received).Scan(h.Offline(Utc(2026, 12, 7, 9, 0), sentUtc: received, seenUtc: Utc(2026, 12, 7, 8, 30)));

        Assert.Equal(OfflineScanFlags.None, Assert.Single(await h.RecordsAsync()).CheckInOfflineFlags);
        Assert.Empty(await h.DoubtsAsync());
    }

    [Fact]
    public async Task A_stalled_drain_s_own_earlier_scans_are_not_evidence()
    {
        // The queue sent the morning's arrival at 12:00 and stopped (weak line); this tap went at 17:30 with the rest.
        // That 12:00 arrival was itself the phone's time, not proof the phone was online — this must stay unmarked.
        using var h = new Harness();
        var received = Utc(2026, 12, 7, 17, 30);
        h.SeedQueuedScan(Utc(2026, 12, 7, 12, 0), tappedUtc: Utc(2026, 12, 7, 8, 30));

        await h.Scanner(received).Scan(h.Offline(Utc(2026, 12, 7, 9, 0), sentUtc: received, seenUtc: Utc(2026, 12, 7, 8, 0)));

        Assert.Equal(OfflineScanFlags.None, Assert.Single(await h.RecordsAsync()).CheckInOfflineFlags);
    }

    [Fact]
    public async Task A_crafted_ancient_server_time_is_ignored_not_a_server_error()
    {
        using var h = new Harness();

        var result = await h.Scanner(Now).Scan(h.Offline(Utc(2026, 12, 7, 7, 55), sentUtc: Now, seenUtc: DateTime.MinValue.AddMinutes(5)));

        Assert.Equal("CheckIn", Action(result));
        Assert.Equal(OfflineScanFlags.None, Assert.Single(await h.RecordsAsync()).CheckInOfflineFlags);
    }

    // ─── honest people without internet ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_honest_offline_arrival_is_recorded_unmarked_and_still_keeps_its_receipt_time()
    {
        using var h = new Harness();
        var phone = Utc(2026, 12, 7, 7, 55);

        var result = await h.Scanner(Now).Scan(h.Offline(phone, sentUtc: Now.AddSeconds(2), seenUtc: Utc(2026, 12, 6, 18, 0)));

        Assert.Equal("CheckIn", Action(result));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(phone, record.CheckInAtUtc);
        Assert.Equal(Now, record.CheckInReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.None, record.CheckInOfflineFlags);
        Assert.False(record.OfflineNeedsReview);
        Assert.Empty(await h.DoubtsAsync());
        Assert.Empty((await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin)).Rows);
    }

    [Fact]
    public async Task A_twenty_hour_outage_is_not_marked()
    {
        // No signal at the site all afternoon and evening, the phone syncs at the next morning's scan.
        using var h = new Harness();
        var phone = Now.AddHours(-20);

        await h.Scanner(Now).Scan(h.Offline(phone, sentUtc: Now, seenUtc: phone.AddHours(-2)));

        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(phone, record.CheckInAtUtc);
        Assert.Equal(OfflineScanFlags.None, record.CheckInOfflineFlags);
    }

    [Fact]
    public async Task A_two_day_outage_is_recorded_and_only_marked_late()
    {
        // A weekend with the phone off: still the day the person worked, recorded — and shown, because a day that old
        // filled in afterwards is worth a look before it is paid.
        using var h = new Harness();
        var phone = Now.AddDays(-2);

        var result = await h.Scanner(Now).Scan(h.Offline(phone, sentUtc: Now, seenUtc: phone.AddHours(-1)));

        Assert.Equal("CheckIn", Action(result));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(phone, record.CheckInAtUtc);
        Assert.Equal(OfflineScanFlags.LateSync, record.CheckInOfflineFlags);
    }

    [Fact]
    public async Task An_older_app_that_sends_neither_clock_is_judged_on_what_the_server_measures()
    {
        using var h = new Harness();

        await h.Scanner(Now).Scan(h.Offline(Now.AddDays(-2), sentUtc: null, seenUtc: null));

        Assert.Equal(OfflineScanFlags.LateSync, Assert.Single(await h.RecordsAsync()).CheckInOfflineFlags);
    }

    [Fact]
    public async Task An_online_scan_is_never_marked_and_carries_no_receipt_time()
    {
        using var h = new Harness();
        var online = h.Offline(Now, null, null) with { Offline = false, ClientTimestampUtc = null };

        Assert.Equal("CheckIn", Action(await h.Scanner(Now).Scan(online)));

        var record = Assert.Single(await h.RecordsAsync());
        Assert.False(record.WasOffline);
        Assert.Null(record.CheckInReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.None, record.CheckInOfflineFlags);
    }

    [Theory]
    [InlineData(-31 * 24 * 60)]   // past the thirty-day window
    [InlineData(11)]              // from the future, past the ten minutes a fast phone is allowed
    public async Task The_trust_window_still_refuses_what_it_refused(int minutesFromNow)
    {
        using var h = new Harness();

        var result = await h.Scanner(Now).Scan(h.Offline(Now.AddMinutes(minutesFromNow), Now, null));

        Assert.Equal("OfflineTooOld", Error(result));
        Assert.Empty(await h.RecordsAsync());
        Assert.Empty(await h.DoubtsAsync());
    }

    // ─── repeated sync ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_same_scan_sent_again_is_one_record_and_one_mark()
    {
        // The phone lost the first answer and the queue sends the scan again a minute later, with a newer send time.
        using var h = new Harness();
        var id = Guid.NewGuid();
        var first = Backdated(h, id);

        Assert.Equal("CheckIn", Action(await h.Scanner(Now).Scan(first)));
        var again = await h.Scanner(Now.AddMinutes(1)).Scan(first with { ClientSentAtUtc = Now.AddMinutes(1) });

        Assert.Null(Error(again));
        Assert.Equal("AlreadyRecorded", Action(again));
        Assert.Equal("CheckIn", Field(again, "recordedAction"));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(Now, record.CheckInReceivedAtUtc);           // the first receipt, not the resend
        Assert.Single(await h.DoubtsAsync());
        Assert.Single(await h.Db.ProcessedScans.AsNoTracking().ToListAsync());
    }

    // ─── night shifts ────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_night_worker_s_offline_check_out_closes_the_night_and_marks_only_its_own_side()
    {
        using var h = new Harness(new TimeOnly(19, 0), new TimeOnly(7, 0));
        h.SeedOpenDay(new DateOnly(2026, 12, 6), Utc(2026, 12, 6, 19, 2));   // online arrival last evening
        var phone = Utc(2026, 12, 7, 7, 5);

        var result = await h.Scanner(Now).Scan(h.Offline(phone, sentUtc: Now, seenUtc: Utc(2026, 12, 6, 18, 50)));

        Assert.Equal("CheckOut", Action(result));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(new DateOnly(2026, 12, 6), record.AttendanceDate);
        Assert.Equal(phone, record.CheckOutAtUtc);
        Assert.Equal(Now, record.CheckOutReceivedAtUtc);
        Assert.Null(record.CheckInReceivedAtUtc);                 // the arrival was online: its time is the server's
        Assert.Equal(OfflineScanFlags.None, record.CheckOutOfflineFlags);
        Assert.Equal(OfflineScanFlags.None, record.CheckInOfflineFlags);
        Assert.Empty(await h.DoubtsAsync());
    }

    [Fact]
    public async Task A_night_check_out_synced_two_days_late_closes_the_night_and_is_marked_as_a_departure()
    {
        using var h = new Harness(new TimeOnly(19, 0), new TimeOnly(7, 0));
        h.SeedOpenDay(new DateOnly(2026, 12, 6), Utc(2026, 12, 6, 19, 2));
        var phone = Utc(2026, 12, 7, 7, 5);
        var received = Utc(2026, 12, 9, 9, 0);

        var result = await h.Scanner(received).Scan(h.Offline(phone, sentUtc: received, seenUtc: Utc(2026, 12, 6, 18, 50)));

        Assert.Equal("CheckOut", Action(result));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(phone, record.CheckOutAtUtc);
        Assert.Equal(received, record.CheckOutReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.LateSync, record.CheckOutOfflineFlags);
        Assert.Equal(OfflineScanFlags.None, record.CheckInOfflineFlags);
        var doubt = Assert.Single(await h.DoubtsAsync());
        Assert.StartsWith("OfflineSuspicious|Çıxış · gün 06.12.2026 · telefon 07.12 07:05 · server 09.12 09:00 · ", doubt.Reason);
    }

    // ─── the admin's side: checked, voided, reopened ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Checking_a_record_takes_it_off_the_list_and_the_tabel_and_keeps_its_times()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));
        var record = Assert.Single(await h.RecordsAsync());

        var result = await h.Admin().OfflineReview(record.Id, new OfflineReviewRequest("Rəhbəri təsdiqlədi"));

        Assert.Equal(200, Status(result));
        Assert.Equal(false, Field(result, "already"));
        var after = Assert.Single(await h.RecordsAsync());
        Assert.NotNull(after.OfflineReviewedAtUtc);
        Assert.Equal(h.AdminId, after.OfflineReviewedByEmployeeId);
        Assert.False(after.OfflineNeedsReview);
        Assert.Equal(record.CheckInAtUtc, after.CheckInAtUtc);           // nothing about the day moved
        Assert.Equal(record.CheckInOfflineFlags, after.CheckInOfflineFlags); // the reasons stay on record
        Assert.Contains(await h.Db.AuditLogs.AsNoTracking().ToListAsync(),
            a => a.EventType == AuditEventType.RecordEditedByAdmin && a.Reason!.StartsWith("Offline time reviewed by"));
        Assert.Empty((await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin)).Rows);

        // Pressed a second time: the first stands, and saying so is not an error.
        var twice = await h.Admin().OfflineReview(record.Id, null);
        Assert.Equal(200, Status(twice));
        Assert.Equal(true, Field(twice, "already"));
    }

    [Fact]
    public async Task A_doubtful_check_out_arriving_after_the_check_in_was_checked_opens_the_record_again()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(200, Status(await h.Admin().OfflineReview(record.Id, null)));

        // The same faked day's departure, synced later.
        var later = Now.AddMinutes(20);
        var result = await h.Scanner(later).Scan(
            h.Offline(Utc(2026, 12, 5, 17, 30), sentUtc: later, seenUtc: Utc(2026, 12, 7, 9, 20)));

        Assert.Equal("CheckOut", Action(result));
        var after = Assert.Single(await h.RecordsAsync());
        Assert.Equal(later, after.CheckOutReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.LateSync | OfflineScanFlags.ClockBehindServer, after.CheckOutOfflineFlags);
        Assert.Null(after.OfflineReviewedAtUtc);
        Assert.True(after.OfflineNeedsReview);
        Assert.Equal(2, (await h.DoubtsAsync()).Count);
        Assert.Single((await h.Reports(later).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin)).Rows);
    }

    [Fact]
    public async Task Checking_what_was_shown_is_refused_when_a_doubtful_side_arrived_since()
    {
        // The list showed a doubtful arrival; a doubtful departure synced onto the same record before the press.
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));
        var shown = await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin);
        var row = Assert.Single(shown.Rows);
        var later = Now.AddMinutes(20);
        await h.Scanner(later).Scan(h.Offline(Utc(2026, 12, 5, 17, 30), sentUtc: later, seenUtc: Utc(2026, 12, 7, 9, 20)));

        var stale = await h.Admin().OfflineReview(row.RecordId,
            new OfflineReviewRequest(null, row.CheckInFlags.ToList(), row.CheckOutFlags.ToList()));

        Assert.Equal("Changed", Error(stale));
        Assert.True(Assert.Single(await h.RecordsAsync()).OfflineNeedsReview);

        // Reloaded, the same press goes through.
        var fresh = Assert.Single((await h.Reports(later).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin)).Rows);
        Assert.Equal(200, Status(await h.Admin().OfflineReview(fresh.RecordId,
            new OfflineReviewRequest(null, fresh.CheckInFlags.ToList(), fresh.CheckOutFlags.ToList()))));
        Assert.False(Assert.Single(await h.RecordsAsync()).OfflineNeedsReview);
    }

    [Fact]
    public async Task A_cleared_doubtful_check_out_takes_its_doubts_with_it_and_the_next_online_one_is_plain()
    {
        using var h = new Harness();
        h.SeedOpenDay(new DateOnly(2026, 12, 7), Utc(2026, 12, 7, 7, 50));                   // online arrival
        var received = Utc(2026, 12, 7, 17, 30);
        // A departure from the queue whose phone still showed 12:01 as it sent at 17:30: ClockSkew.
        await h.Scanner(received).Scan(h.Offline(Utc(2026, 12, 7, 12, 0), sentUtc: Utc(2026, 12, 7, 12, 1), seenUtc: null));
        var record = Assert.Single(await h.RecordsAsync());
        Assert.Equal(OfflineScanFlags.ClockSkew, record.CheckOutOfflineFlags);

        // Judged false: the admin clears the departure.
        Assert.Equal(200, Status(await h.Admin().ClearCheckOut(record.Id, new AttendanceCorrectionRequest("Saxta çıxış"))));
        var cleared = Assert.Single(await h.RecordsAsync());
        Assert.Null(cleared.CheckOutAtUtc);
        Assert.Null(cleared.CheckOutReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.None, cleared.CheckOutOfflineFlags);
        Assert.False(cleared.OfflineNeedsReview);

        // The real departure, online: server time, nothing borrowed from the cleared scan.
        var online = h.Offline(Now, null, null) with { Offline = false, ClientTimestampUtc = null };
        Assert.Equal("CheckOut", Action(await h.Scanner(Utc(2026, 12, 7, 17, 45)).Scan(online)));
        var after = Assert.Single(await h.RecordsAsync());
        Assert.Equal(Utc(2026, 12, 7, 17, 45), after.CheckOutAtUtc);
        Assert.Null(after.CheckOutReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.None, after.CheckOutOfflineFlags);
    }

    [Fact]
    public async Task A_time_typed_in_by_the_admin_replaces_the_phone_s_and_its_doubts()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));
        var record = Assert.Single(await h.RecordsAsync());

        var result = await h.Admin().Update(record.Id,
            new AdminAttendanceUpdateRequest(Utc(2026, 12, 5, 11, 0), null, "Əsl gəliş vaxtı kamera yazısından"));

        Assert.Null(Error(result));
        var after = Assert.Single(await h.RecordsAsync());
        Assert.Equal(Utc(2026, 12, 5, 11, 0), after.CheckInAtUtc);
        Assert.Null(after.CheckInReceivedAtUtc);
        Assert.Equal(OfflineScanFlags.None, after.CheckInOfflineFlags);
        Assert.Equal(h.AdminId, after.ManualByEmployeeId);
        Assert.Empty((await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin)).Rows);
        // The audit line of the doubt stays: what the phone said is still on record.
        Assert.Single(await h.DoubtsAsync());
    }

    [Fact]
    public async Task Nobody_checks_their_own_day_and_a_record_with_nothing_doubtful_cannot_be_checked()
    {
        using var h = new Harness();
        var own = new AttendanceRecord
        {
            TenantId = TenantId, EmployeeId = h.AdminId, LocationId = h.LocationId, AttendanceDate = new DateOnly(2026, 12, 5),
            CheckInAtUtc = Utc(2026, 12, 5, 8, 0), WasOffline = true, CheckInReceivedAtUtc = Now,
            CheckInOfflineFlags = OfflineScanFlags.LateSync,
        };
        var plain = new AttendanceRecord
        {
            TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId, AttendanceDate = new DateOnly(2026, 12, 4),
            CheckInAtUtc = Utc(2026, 12, 4, 8, 0),
        };
        h.Db.AttendanceRecords.AddRange(own, plain);
        await h.Db.SaveChangesAsync();

        Assert.Equal(403, Status(await h.Admin().OfflineReview(own.Id, null)));
        Assert.Equal("NotSuspicious", Error(await h.Admin().OfflineReview(plain.Id, null)));
        Assert.Equal(404, Status(await h.Admin().OfflineReview(Guid.NewGuid(), null)));

        // The requester's own doubtful day is on their list, marked as theirs — somebody else has to check it.
        var row = Assert.Single((await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin)).Rows);
        Assert.True(row.IsOwn);
    }

    [Fact]
    public async Task A_manager_outside_the_branch_cannot_check_it_or_see_it()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));
        var record = Assert.Single(await h.RecordsAsync());

        Assert.Empty((await h.Reports(Now).GetOfflineSuspectsAsync(h.OtherManagerId, EmployeeRole.Manager)).Rows);
        Assert.Equal(403, Status(await h.Admin(h.OtherManagerId, EmployeeRole.Manager).OfflineReview(record.Id, null)));

        Assert.Single((await h.Reports(Now).GetOfflineSuspectsAsync(h.OwnManagerId, EmployeeRole.Manager)).Rows);
        Assert.Equal(200, Status(await h.Admin(h.OwnManagerId, EmployeeRole.Manager).OfflineReview(record.Id, null)));

        var (employeeAccess, _) = await h.Reports(Now).GetOfflineSuspectsAsync(h.EmployeeId, EmployeeRole.Employee);
        Assert.Equal(ReportAccess.Forbidden, employeeAccess);
    }

    [Fact]
    public async Task A_voided_record_leaves_the_list()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));
        var record = await h.Db.AttendanceRecords.SingleAsync();
        record.VoidedAtUtc = Now.AddMinutes(5);
        record.VoidedByEmployeeId = h.AdminId;
        await h.Db.SaveChangesAsync();

        Assert.False(record.OfflineNeedsReview);
        Assert.Empty((await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin)).Rows);
        Assert.Equal("AlreadyVoided", Error(await h.Admin().OfflineReview(record.Id, null)));
    }

    // ─── the tabel and the summary ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_tabel_marks_the_unchecked_day_and_drops_the_mark_once_checked()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));

        var row = await TabelRowAsync(h);
        Assert.Equal([5], row.OfflineSuspectDays);

        var record = await h.Db.AttendanceRecords.AsNoTracking().SingleAsync();
        await h.Admin().OfflineReview(record.Id, null);
        Assert.True((await TabelRowAsync(h)).OfflineSuspectDays is null or { Count: 0 });
    }

    [Fact]
    public async Task An_honest_offline_day_is_not_marked_in_the_tabel()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(h.Offline(Utc(2026, 12, 7, 7, 55), sentUtc: Now, seenUtc: Utc(2026, 12, 6, 18, 0)));

        Assert.True((await TabelRowAsync(h)).OfflineSuspectDays is null or { Count: 0 });
    }

    [Fact]
    public async Task The_summary_counts_offline_days_and_the_unchecked_doubtful_ones()
    {
        using var h = new Harness();
        await h.Scanner(Now).Scan(Backdated(h));                                                      // 05.12 — doubtful
        await h.Scanner(Now).Scan(h.Offline(Utc(2026, 12, 6, 8, 0), sentUtc: Now, seenUtc: Utc(2026, 12, 6, 7, 0)));
        // 06.12 is honest offline: synced a day and two hours later, so LateSync marks it too — move it inside the day.
        var honest = await h.Db.AttendanceRecords.SingleAsync(r => r.AttendanceDate == new DateOnly(2026, 12, 6));
        honest.CheckInOfflineFlags = OfflineScanFlags.None;
        // The finished days as the nightly summary leaves them — the summary report reads its days from these.
        foreach (var day in new[] { 5, 6 })
            h.Db.DailySummaries.Add(new DailySummary
            {
                TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId,
                SummaryDate = new DateOnly(2026, 12, day), Status = DailySummaryStatus.Incomplete,
            });
        await h.Db.SaveChangesAsync();

        var (access, report) = await h.Reports(Now).GetSummaryAsync(
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 6), null, h.AdminId, EmployeeRole.Admin);

        Assert.Equal(ReportAccess.Allowed, access);
        var row = Assert.Single(report!.Rows, r => r.EmployeeId == h.EmployeeId);
        Assert.Equal(2, row.OfflineDays);
        Assert.Equal(1, row.OfflineSuspectDays);
    }

    // ─── a day of several stretches ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_doubtful_later_stretch_of_a_split_day_shows_on_the_board_behind_an_ordinary_first_one()
    {
        // 05.12: 08:00–11:00 scanned online; 16:00–20:00 from the offline queue, received two days later. The row's own
        // offline fields are the FIRST stretch's — before this the evening stretch was visible nowhere on the board.
        using var h = new Harness();
        var day = new DateOnly(2026, 12, 5);
        var morningId = Guid.NewGuid();
        var eveningId = Guid.NewGuid();
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = morningId, TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId, AttendanceDate = day,
            CheckInAtUtc = Utc(2026, 12, 5, 4, 0), CheckOutAtUtc = Utc(2026, 12, 5, 7, 0), Status = AttendanceStatus.OnTime,
        });
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = eveningId, TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId, AttendanceDate = day,
            CheckInAtUtc = Utc(2026, 12, 5, 12, 0), CheckOutAtUtc = Utc(2026, 12, 5, 16, 0), Status = AttendanceStatus.OnTime,
            WasOffline = true,
            CheckInReceivedAtUtc = Now, CheckOutReceivedAtUtc = Now.AddSeconds(4),
            CheckInOfflineFlags = OfflineScanFlags.LateSync | OfflineScanFlags.ClockBehindServer,
            CheckOutOfflineFlags = OfflineScanFlags.LateSync,
        });
        await h.Db.SaveChangesAsync();

        var row = await BoardRowAsync(h, day);
        Assert.False(row.WasOffline);                // the first stretch's, as before
        Assert.False(row.OfflineNeedsReview);
        Assert.Equal(2, row.BlockSpans!.Count);
        var (morning, evening) = (row.BlockSpans[0], row.BlockSpans[1]);
        Assert.Equal(morningId, morning.RecordId);
        Assert.False(morning.WasOffline);
        Assert.Empty(morning.InOfflineFlags!);
        Assert.Equal(eveningId, evening.RecordId);
        Assert.True(evening.WasOffline);
        Assert.True(evening.OfflineNeedsReview);
        Assert.Equal(Now, evening.InReceivedAtUtc);
        Assert.Equal(["ClockBehindServer", "LateSync"], evening.InOfflineFlags);
        Assert.Equal(["LateSync"], evening.OutOfflineFlags);

        // Checked on «Problemlər»: the stretch keeps its times and reasons, and stops asking for a look.
        Assert.Equal(200, Status(await h.Admin().OfflineReview(eveningId, null)));
        var after = (await BoardRowAsync(h, day)).BlockSpans![1];
        Assert.True(after.WasOffline);
        Assert.False(after.OfflineNeedsReview);
        Assert.Equal(["ClockBehindServer", "LateSync"], after.InOfflineFlags);
    }

    [Fact]
    public async Task Each_stretch_of_a_split_day_is_its_own_row_on_the_list_to_check()
    {
        using var h = new Harness();
        var day = new DateOnly(2026, 12, 5);
        foreach (var (inAt, outAt) in new[] { (Utc(2026, 12, 5, 4, 0), Utc(2026, 12, 5, 7, 0)), (Utc(2026, 12, 5, 12, 0), Utc(2026, 12, 5, 16, 0)) })
            h.Db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId, AttendanceDate = day,
                CheckInAtUtc = inAt, CheckOutAtUtc = outAt, Status = AttendanceStatus.OnTime, WasOffline = true,
                CheckInReceivedAtUtc = Now, CheckInOfflineFlags = OfflineScanFlags.LateSync,
            });
        await h.Db.SaveChangesAsync();

        var (access, rows) = await h.Reports(Now).GetOfflineSuspectsAsync(h.AdminId, EmployeeRole.Admin);

        Assert.Equal(ReportAccess.Allowed, access);
        Assert.Equal(2, rows!.Count(r => r.Date == day));
    }

    private static async Task<DayAttendanceRow> BoardRowAsync(Harness h, DateOnly day)
    {
        var rows = await h.Reports(Now).GetTodayAttendanceAsync(h.AdminId, EmployeeRole.Admin, day);
        return Assert.Single(rows, r => r.EmployeeId == h.EmployeeId);
    }

    // ─── payroll: a warning beside the pay, never a change to it ─────────────────────────────────────────────────────

    /// <summary>04.12 and 05.12 as the nightly summary leaves them, and a salary — the payroll reads both.
    /// The money is DAT-002/003's arithmetic (#95): salary × paid working days ÷ the month's norm. The branch works all
    /// seven days, so December's norm is 31 and the two days come to 600 × 2 ÷ 31 = 38.71; one day is 19.35.
    /// A hire date long before the period: without one, row 4 of the sheet carries #95's «əmək müddəti məlum deyil»
    /// notice on every line (<see cref="The_payroll_sheet_puts_the_employment_notice_under_the_offline_warning"/>).</summary>
    private static async Task SeedPayrollAsync(Harness h, bool withHireDate = true)
    {
        var person = await h.Db.Employees.SingleAsync(e => e.Id == h.EmployeeId);
        person.MonthlySalary = 600m;
        if (withHireDate)
            person.HireDate = new DateOnly(2025, 3, 1);
        foreach (var day in new[] { 4, 5 })
            h.Db.DailySummaries.Add(new DailySummary
            {
                TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId,
                SummaryDate = new DateOnly(2026, 12, day), Status = DailySummaryStatus.OnTime,
            });
        await h.Db.SaveChangesAsync();
    }

    private static async Task<PayrollRow> PayrollRowAsync(Harness h)
    {
        var (access, report) = await h.Reports(Now).GetPayrollAsync(
            new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 5), null, h.AdminId, EmployeeRole.Admin);
        Assert.Equal(ReportAccess.Allowed, access);
        return Assert.Single(report!.Rows, r => r.EmployeeId == h.EmployeeId);
    }

    [Fact]
    public async Task Payroll_pays_a_doubtful_day_exactly_as_before_and_says_how_much_rests_on_it()
    {
        using var h = new Harness();
        await SeedPayrollAsync(h);
        await h.Scanner(Now).Scan(Backdated(h));                       // 05.12 — the arrival itself is doubtful

        var row = await PayrollRowAsync(h);

        // The pay: two worked days of two, nothing deducted — the same as for an ordinary day. Owner's rule, unchanged.
        Assert.Equal(2, row.WorkDays);
        Assert.Equal(0m, row.Deduction);
        Assert.Equal(38.71m, row.Payable);                                // 600 × 2 ÷ 31
        // The warning beside it: one unchecked doubtful day, it is the day's only arrival, and voiding it would cost a day.
        Assert.Equal(1, row.OfflineSuspectDays);
        Assert.Equal(1, row.OfflineDoubtfulPresenceDays);
        Assert.Equal(row.PerDay, row.OfflineAtStake);
        Assert.Equal(19.35m, row.OfflineAtStake);                         // 38.71 − 19.36, the line priced with 05.12 voided

        // Checked: the warning goes, the pay does not move.
        var record = await h.Db.AttendanceRecords.AsNoTracking().SingleAsync();
        await h.Admin().OfflineReview(record.Id, null);
        var after = await PayrollRowAsync(h);
        Assert.Equal((0, 0, 0m), (after.OfflineSuspectDays, after.OfflineDoubtfulPresenceDays, after.OfflineAtStake));
        Assert.Equal(row.Payable, after.Payable);
        Assert.Equal(row.Deduction, after.Deduction);
    }

    [Fact]
    public async Task A_doubtful_departure_or_a_doubtful_second_stretch_is_warned_about_but_puts_no_money_at_stake()
    {
        using var h = new Harness();
        await SeedPayrollAsync(h);
        // 04.12: arrived online at 08:00; the departure came from the queue, doubtful. Presence is not in question.
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId,
            AttendanceDate = new DateOnly(2026, 12, 4), CheckInAtUtc = Utc(2026, 12, 4, 4, 0),
            CheckOutAtUtc = Utc(2026, 12, 4, 14, 0), Status = AttendanceStatus.OnTime, WasOffline = true,
            CheckOutReceivedAtUtc = Now, CheckOutOfflineFlags = OfflineScanFlags.LateSync,
        });
        // 05.12: an ordinary morning, then a doubtful evening stretch. The day is worked whatever the evening was.
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId,
            AttendanceDate = new DateOnly(2026, 12, 5), CheckInAtUtc = Utc(2026, 12, 5, 4, 0),
            CheckOutAtUtc = Utc(2026, 12, 5, 7, 0), Status = AttendanceStatus.OnTime,
        });
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.LocationId,
            AttendanceDate = new DateOnly(2026, 12, 5), CheckInAtUtc = Utc(2026, 12, 5, 12, 0),
            CheckOutAtUtc = Utc(2026, 12, 5, 16, 0), Status = AttendanceStatus.OnTime, WasOffline = true,
            CheckInReceivedAtUtc = Now, CheckInOfflineFlags = OfflineScanFlags.LateSync,
        });
        await h.Db.SaveChangesAsync();

        var row = await PayrollRowAsync(h);

        Assert.Equal(38.71m, row.Payable);                                // both days paid: 600 × 2 ÷ 31
        Assert.Equal(2, row.OfflineSuspectDays);
        Assert.Equal(0, row.OfflineDoubtfulPresenceDays);
        Assert.Equal(0m, row.OfflineAtStake);
    }

    [Fact]
    public async Task The_payroll_sheet_carries_the_warning_only_when_there_is_one()
    {
        using var h = new Harness();
        await SeedPayrollAsync(h);
        var exporter = new ExcelReportExporter();
        async Task<ClosedXML.Excel.IXLWorksheet> Sheet()
        {
            var (_, report) = await h.Reports(Now).GetPayrollAsync(
                new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 5), null, h.AdminId, EmployeeRole.Admin);
            var wb = new ClosedXML.Excel.XLWorkbook(new MemoryStream(exporter.BuildPayroll(report!)));
            return wb.Worksheet("Maaş");
        }

        var plain = await Sheet();
        Assert.True(plain.Cell(4, 1).IsEmpty());
        Assert.True(plain.Cell(5, 26).IsEmpty());              // twenty-five columns (#95 added seven), nothing after them

        await h.Scanner(Now).Scan(Backdated(h));
        var warned = await Sheet();
        Assert.StartsWith("⚠ Diqqət: 1 işçinin 1 günü yoxlanılmamış şübhəli oflayn", warned.Cell(4, 1).GetString());
        Assert.Contains("ən çox 19.35 ₼", warned.Cell(4, 1).GetString());
        Assert.Equal("Şübhəli oflayn gün (yoxlanılmayıb)", warned.Cell(5, 26).GetString());
        Assert.Equal("Təsir, ən çox (₼)", warned.Cell(5, 27).GetString());
        Assert.Equal(1, warned.Cell(6, 26).GetValue<int>());
        Assert.Equal(19.35m, warned.Cell(6, 27).GetValue<decimal>());
        Assert.Equal(38.71m, warned.Cell(6, 16).GetValue<decimal>()); // «Ödəniləcək» — unchanged by the warning
        Assert.True(warned.Column(1).Width < 60, "the merged warning must not stretch column A");
    }

    /// <summary>Both branches write their notice in row 4 — SEC-003 (#93) the offline warning, DAT-002/003 (#95) the
    /// unknown employment period. Found at integration: the second is added under the first, never over it.</summary>
    [Fact]
    public async Task The_payroll_sheet_puts_the_employment_notice_under_the_offline_warning()
    {
        using var h = new Harness();
        await SeedPayrollAsync(h, withHireDate: false);
        await h.Scanner(Now).Scan(Backdated(h));

        var (_, report) = await h.Reports(Now).GetPayrollAsync(
            new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 5), null, h.AdminId, EmployeeRole.Admin);
        var sheet = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report!))).Worksheet("Maaş");
        var notice = sheet.Cell(4, 1).GetString();

        var lines = notice.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("⚠ Diqqət: 1 işçinin 1 günü yoxlanılmamış şübhəli oflayn", lines[0]);
        Assert.Contains("ən çox 19.35 ₼", lines[0]);
        Assert.StartsWith("Diqqət: 1 işçinin əmək müddəti məlum deyil", lines[1]);
        // The money and the offline columns are where they are with one notice.
        Assert.Equal(38.71m, sheet.Cell(6, 16).GetValue<decimal>());
        Assert.Equal(1, sheet.Cell(6, 26).GetValue<int>());
        Assert.Equal(19.35m, sheet.Cell(6, 27).GetValue<decimal>());
        Assert.True(sheet.Column(1).Width < 60, "the notices must not stretch column A");
    }

    /// <summary>Decision list Q-12 writes row 4 too: the warning that another branch's table counts this salary again goes
    /// under both notices above — the offline one first, the employment period second, this third — and moves no column.
    /// The branch's own table: 03.12 was written under the other branch (where the person was when that day was built).</summary>
    [Fact]
    public async Task The_payroll_sheet_puts_the_other_branch_notice_under_the_offline_and_employment_notices()
    {
        using var h = new Harness();
        await SeedPayrollAsync(h, withHireDate: false);
        await h.Scanner(Now).Scan(Backdated(h));
        h.Db.DailySummaries.Add(new DailySummary
        {
            TenantId = TenantId, EmployeeId = h.EmployeeId, LocationId = h.OtherBranchId,
            SummaryDate = new DateOnly(2026, 12, 3), Status = DailySummaryStatus.OnTime,
        });
        await h.Db.SaveChangesAsync();

        var (_, report) = await h.Reports(Now).GetPayrollAsync(
            new DateOnly(2026, 12, 3), new DateOnly(2026, 12, 5), h.LocationId, h.AdminId, EmployeeRole.Admin);
        var line = Assert.Single(report!.Rows);
        Assert.Equal(1, line.OtherBranchDays);
        Assert.True(report.PartialScope);
        var sheet = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report))).Worksheet("Maaş");

        var lines = sheet.Cell(4, 1).GetString().Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("⚠ Diqqət: 1 işçinin 1 günü yoxlanılmamış şübhəli oflayn", lines[0]);
        Assert.StartsWith("Diqqət: 1 işçinin əmək müddəti məlum deyil", lines[1]);
        Assert.StartsWith("Diqqət: 1 işçinin maaşı başqa filialın cədvəlində də hesablanır.", lines[2]);
        // Every column where it was, the money the line's own.
        Assert.Equal(line.Payable, sheet.Cell(6, 16).GetValue<decimal>());
        Assert.Equal(1, sheet.Cell(6, 26).GetValue<int>());
        Assert.Equal(line.OfflineAtStake, sheet.Cell(6, 27).GetValue<decimal>());
        Assert.Contains("1 gün başqa filialda qeydə alınıb", sheet.Cell(6, 25).GetString());
        Assert.True(sheet.Column(1).Width < 60, "the notices must not stretch column A");
    }

    /// <summary>The sheet's «no effect» sentence names its reason only when it is the reason. Since the integration the
    /// amount at stake is the line priced again with the doubtful days voided (DAT-002/003), so a doubtful ARRIVAL can
    /// cost nothing too — a flexible schedule, a day off, a day outside the employment dates. Then the sheet must not
    /// say the doubt is only about a departure.</summary>
    [Theory]
    [InlineData(0, "şübhə yalnız çıxış vaxtında", "ləğv edilsə də")]
    [InlineData(1, "bu günlər ləğv edilsə də «Ödəniləcək» dəyişməz", "çıxış vaxtında")]
    public void The_sheet_gives_the_no_effect_reason_only_when_it_is_the_reason(int presenceInDoubt, string says, string doesNotSay)
    {
        var day = new DateOnly(2026, 12, 5);
        var row = new PayrollRow(
            Guid.NewGuid(), "Test İşçi", "Mərkəz", 600m, ScheduledDays: 2, WorkDays: 2, AbsentDays: 0, LeaveDays: 0,
            PermissionDays: 0, OvertimeHours: 0, PerDay: 19.35m, Deduction: 0m, Payable: 38.71m,
            OfflineSuspectDays: 1, OfflineDoubtfulPresenceDays: presenceInDoubt, OfflineAtStake: 0m,
            NormDays: 31, Accrued: 38.71m);
        var report = new PayrollReport(
            day.AddDays(-1), day, "Test", [row], TotalMonthlySalary: 600m, TotalDeduction: 0m, TotalPayable: 38.71m,
            TotalOfflineSuspectDays: 1, TotalOfflineAtStake: 0m, TotalAccrued: 38.71m, ActualTo: day);

        var notice = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)))
            .Worksheet("Maaş").Cell(4, 1).GetString();

        Assert.Contains("Məbləğə təsir yoxdur", notice);
        Assert.Contains(says, notice);
        Assert.DoesNotContain(doesNotSay, notice);
    }

    private static async Task<TabelRow> TabelRowAsync(Harness h)
    {
        var (access, report) = await h.Reports(Now).GetTabelAsync(2026, 12, null, h.AdminId, EmployeeRole.Admin);
        Assert.Equal(ReportAccess.Allowed, access);
        return Assert.Single(report!.Rows, r => r.EmployeeId == h.EmployeeId);
    }

    // ─── stubs ───────────────────────────────────────────────────────────────────────────────────────────────────────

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

    private sealed class StubSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }
}
