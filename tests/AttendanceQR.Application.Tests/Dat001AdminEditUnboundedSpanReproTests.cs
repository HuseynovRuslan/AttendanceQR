using System.Globalization;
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
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// DAT-001 (P1): an admin's manual edit could write 72–120 hours of work onto one day. The edit form's two free
/// date-and-time boxes were checked only for «not in the future» and «check-out not before check-in», so a check-out
/// typed on the wrong date — four or five days after its check-in — was stored and paid as out − in: on the board, in
/// the tabel, in the reports and in payroll.
///
/// About the name. The finding came with an audit test of this name; that file was not available to this change. It is
/// not in this repository, on any of its branches (the audit's claude/qrlog-production-audit-5w8pba included) or in its
/// history, and GitHub's code search does not find it. These tests were written from the finding's description instead,
/// and keep its name so the finding and its regression tests are found by the same word.
///
/// What they pin, path by path — every way a check-in or check-out is written by hand:
/// <list type="bullet">
/// <item>the admin's edit (PUT), the day written for somebody who never scanned (POST), the batch close at shift end,
/// the employee's forgotten-check-out claim and its approval, a self-correction's approval (SelfCorrectionTests), and the
/// field visit closed by hand, which closes the poster day with it;</item>
/// <item>that the audit's shapes are refused: one stretch over 28 hours, a check-in moved onto another date, a stretch
/// over another of the same person's, a day whose stretches add up to more than 28 hours, and an open stretch whose
/// check-in is moved where the scan that closes it would pay days;</item>
/// <item>that real days are not: a night across midnight, a night-arrival after midnight, a 24-hour duty with its
/// handover, a long flexible session, a day already wrong in the database being put right, a forgotten open day whose
/// check-in is fixed, an edit screen resending a time cut to the minute;</item>
/// <item>that a refusal writes nothing — no time, no audit line — and that a correction's audit line keeps both times
/// with their dates, how long, who, and why.</item>
/// </list>
/// The rule's arithmetic on its own is in ManualTimeRulesTests; the same paths over a real PostgreSQL in
/// Postgres/ManualTimePgTests.
/// </summary>
public class Dat001AdminEditUnboundedSpanReproTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000d4001");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    /// <summary>Ten days back: every time written below, up to five days after it, is in the past.</summary>
    private static readonly DateOnly D = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);

    private const string Why = "Çıxış vurmağı unudub";

    /// <summary>Wall-clock time in Baku as the UTC instant the database holds.</summary>
    private static DateTime Local(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(hour, minute)), DateTimeKind.Unspecified), Baku);

    /// <summary>A time as the audit lines spell it (SelfCorrection.Times).</summary>
    private static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed class World : IDisposable
    {
        public AppDbContext Db { get; }
        public Guid AdminId { get; } = Guid.NewGuid();

        /// <summary>No shift of their own: the branch's 09:00–18:00.</summary>
        public Guid WorkerId { get; } = Guid.NewGuid();

        /// <summary>On a 20:00–08:00 night shift.</summary>
        public Guid NightWorkerId { get; } = Guid.NewGuid();

        /// <summary>On «Elastik qrafik».</summary>
        public Guid FlexWorkerId { get; } = Guid.NewGuid();

        /// <summary>On the 24-hour duty, «Sutka», set as the product sets it: 08:00–07:59.</summary>
        public Guid DutyWorkerId { get; } = Guid.NewGuid();

        public Guid LocationId { get; } = Guid.NewGuid();
        private readonly Guid _nightShift = Guid.NewGuid();
        private readonly Guid _flexShift = Guid.NewGuid();
        private readonly Guid _dutyShift = Guid.NewGuid();

        public World(params IInterceptor[] interceptors)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"dat001-{Guid.NewGuid()}").AddInterceptors(interceptors).Options, tenant);

            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = LocationId, TenantId = TenantId, Name = "Mərkəz", Latitude = 40.4093, Longitude = 49.8671,
                RadiusMeters = 150, ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            var longAgo = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Db.Schedules.Add(new Schedule
            {
                Id = _nightShift, TenantId = TenantId, Name = "Gecə növbəsi",
                ShiftStart = new TimeOnly(20, 0), ShiftEnd = new TimeOnly(8, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, CreatedAtUtc = longAgo,
            });
            Db.Schedules.Add(new Schedule
            {
                Id = _flexShift, TenantId = TenantId, Name = "Elastik",
                ShiftStart = new TimeOnly(0, 0), ShiftEnd = new TimeOnly(23, 59), LateThresholdMinutes = 15,
                WorkDaysMask = 127, IsFlexible = true, FlexibleNormMinutes = 480, CreatedAtUtc = longAgo,
            });
            Db.Schedules.Add(new Schedule
            {
                Id = _dutyShift, TenantId = TenantId, Name = "Sutka",
                ShiftStart = new TimeOnly(8, 0), ShiftEnd = new TimeOnly(7, 59), LateThresholdMinutes = 15,
                WorkDaysMask = 127, CreatedAtUtc = longAgo,
            });
            Db.Employees.Add(Person(AdminId, "Admin", EmployeeRole.Admin, null));
            Db.Employees.Add(Person(WorkerId, "Gündüz İşçi", EmployeeRole.Employee, null));
            Db.Employees.Add(Person(NightWorkerId, "Gecə Gözətçisi", EmployeeRole.Employee, _nightShift));
            Db.Employees.Add(Person(FlexWorkerId, "Elastik İşçi", EmployeeRole.Employee, _flexShift));
            Db.Employees.Add(Person(DutyWorkerId, "Növbətçi", EmployeeRole.Employee, _dutyShift));
            Db.SaveChanges();
        }

        private Employee Person(Guid id, string name, EmployeeRole role, Guid? scheduleId) => new()
        {
            Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@t.local", LocationId = LocationId,
            ScheduleId = scheduleId, Role = role, IsActive = true, PasswordHash = "x", CanFieldCheckIn = true,
            ActivatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        public AttendanceRecord Record(Guid employeeId, DateOnly date, DateTime? checkIn, DateTime? checkOut)
        {
            var record = new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = employeeId, LocationId = LocationId, AttendanceDate = date,
                CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut,
                Status = checkOut is null ? AttendanceStatus.Incomplete : AttendanceStatus.OnTime,
            };
            Db.AttendanceRecords.Add(record);
            Db.SaveChanges();
            return record;
        }

        public FieldVisit Visit(Guid employeeId, DateOnly date, DateTime checkIn)
        {
            var visit = new FieldVisit
            {
                TenantId = TenantId, EmployeeId = employeeId, VisitDate = date,
                Status = FieldVisitStatus.CheckedIn, CheckInAtUtc = checkIn, TargetLabel = "Şəhər parkı",
            };
            Db.FieldVisits.Add(visit);
            Db.SaveChanges();
            return visit;
        }

        private static ControllerContext As(Guid who, EmployeeRole role) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim("sub", who.ToString()),
                    new Claim("role", role.ToString()),
                }, "test")),
            },
        };

        private static AppOptions Options => new() { TimeZone = "Asia/Baku" };

        public AdminAttendanceController Desk() =>
            new(Db, new NoSummary(), new NoQueue(), new NoPhotos(), NullLogger<AdminAttendanceController>.Instance, Options)
            { ControllerContext = As(AdminId, EmployeeRole.Admin) };

        /// <summary>The desk with its clock pinned at <paramref name="utcNow"/>.</summary>
        public AdminAttendanceController DeskAt(DateTime utcNow) =>
            new(Db, new NoSummary(), new NoQueue(), new NoPhotos(), NullLogger<AdminAttendanceController>.Instance, Options,
                new FixedClock(utcNow))
            { ControllerContext = As(AdminId, EmployeeRole.Admin) };

        /// <summary>A voided record, as void-fraud leaves it.</summary>
        public AttendanceRecord Voided(Guid employeeId, DateOnly date, DateTime? checkIn, DateTime? checkOut)
        {
            var record = Record(employeeId, date, checkIn, checkOut);
            record.VoidedAtUtc = DateTime.UtcNow;
            record.VoidedByEmployeeId = AdminId;
            record.VoidReason = "Giriş şəkli saxtadır";
            Db.SaveChanges();
            return record;
        }

        public AdminMissedCheckoutController MissedDesk() =>
            new(Db, new NoSummary(), Options) { ControllerContext = As(AdminId, EmployeeRole.Admin) };

        public MissedCheckoutController WorkersOwnClaim() =>
            new(Db, Options) { ControllerContext = As(WorkerId, EmployeeRole.Employee) };

        public FieldVisitController FieldDesk() =>
            new(Db, new NoPhotos(), new NoPush(), Options, new NoSummary(), NullLogger<FieldVisitController>.Instance)
            { ControllerContext = As(AdminId, EmployeeRole.Admin) };

        /// <summary>The worker's own app, checking out of their field visit.</summary>
        public FieldVisitController WorkersOwnField() =>
            new(Db, new NoPhotos(), new NoPush(), Options, new NoSummary(), NullLogger<FieldVisitController>.Instance)
            { ControllerContext = As(WorkerId, EmployeeRole.Employee) };

        /// <summary>The stored row, read past the change tracker so a refused write cannot look applied.</summary>
        public AttendanceRecord Row(Guid id) => Db.AttendanceRecords.AsNoTracking().Single(r => r.Id == id);

        public List<AuditLog> Audit() => Db.AuditLogs.AsNoTracking().ToList();

        public void Dispose() => Db.Dispose();
    }

    private static string? Error(IActionResult result) =>
        result is ObjectResult { Value: { } v } ? v.GetType().GetProperty("error")?.GetValue(v) as string : null;

    private static T Prop<T>(object value, string name) => (T)value.GetType().GetProperty(name)!.GetValue(value)!;

    private static void Refused(IActionResult result, string error)
    {
        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(error, Error(result));
    }

    // ─────────────────────────── the finding ───────────────────────────

    [Theory]
    [InlineData(72)]
    [InlineData(120)]
    public async Task An_admin_edit_no_longer_writes_days_of_work_onto_one_day(int hours)
    {
        using var w = new World();
        var day = w.Record(w.WorkerId, D, Local(D, 9), Local(D, 18));

        var result = await w.Desk().Update(day.Id, new AdminAttendanceUpdateRequest(null, Local(D, 9).AddHours(hours), Why));

        Refused(result, ManualTimeRules.SpanTooLong);
        var stored = w.Row(day.Id);
        Assert.Equal(Local(D, 18), stored.CheckOutAtUtc);
        Assert.Null(stored.ManualByEmployeeId);
        Assert.Empty(w.Audit());
    }

    [Fact]
    public async Task Nor_by_moving_the_check_in_days_back()
    {
        using var w = new World();
        var day = w.Record(w.WorkerId, D, Local(D, 9), Local(D, 18));

        Refused(await w.Desk().Update(day.Id, new AdminAttendanceUpdateRequest(Local(D.AddDays(-4), 18), null, Why)),
            ManualTimeRules.CheckInOutsideDay);
        Assert.Equal(Local(D, 9), w.Row(day.Id).CheckInAtUtc);
        Assert.Empty(w.Audit());
    }

    [Fact]
    public async Task Nor_by_writing_a_plausible_day_onto_another_date()
    {
        // Nine hours, but of the 13th typed onto the 10th: one day's work paid on two dates.
        using var w = new World();
        var day = w.Record(w.WorkerId, D, Local(D, 9), null);

        Refused(await w.Desk().Update(day.Id,
                new AdminAttendanceUpdateRequest(Local(D.AddDays(3), 9), Local(D.AddDays(3), 18), Why)),
            ManualTimeRules.CheckInOutsideDay);
        Assert.Null(w.Row(day.Id).CheckOutAtUtc);
    }

    // ─────────────────────────── real days still go in ───────────────────────────

    [Fact]
    public async Task A_night_closed_after_midnight_is_written_as_one_stretch()
    {
        using var w = new World();
        var night = w.Record(w.NightWorkerId, D, Local(D, 20), null);

        Assert.IsType<OkObjectResult>(await w.Desk().Update(night.Id,
            new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 8, 15), Why)));
        Assert.Equal(Local(D.AddDays(1), 8, 15), w.Row(night.Id).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_night_arrival_after_midnight_is_corrected_on_its_own_night()
    {
        // Filed under D by the night-arrival rule (in at 00:40 of the next morning). The admin knows they came in
        // before midnight and left at eight: both times written, on the night they belong to.
        using var w = new World();
        var night = w.Record(w.NightWorkerId, D, Local(D.AddDays(1), 0, 40), null);

        Assert.IsType<OkObjectResult>(await w.Desk().Update(night.Id,
            new AdminAttendanceUpdateRequest(Local(D, 23, 50), Local(D.AddDays(1), 8), Why)));
        var stored = w.Row(night.Id);
        Assert.Equal((Local(D, 23, 50), Local(D.AddDays(1), 8)), (stored.CheckInAtUtc!.Value, stored.CheckOutAtUtc!.Value));
    }

    [Fact]
    public async Task A_24_hour_duty_with_its_handover_is_written_and_past_the_limit_is_not()
    {
        // The review's case: «Sutka» in at 07:45, relieved at 08:10 the next morning — 24 h 25 min, lawful. A 24-hour
        // limit left the admin only one way to close it: falsifying the time.
        using var w = new World();
        var duty = w.Record(w.WorkerId, D, Local(D, 7, 45), null);

        Refused(await w.Desk().Update(duty.Id, new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 11, 46), Why)),
            ManualTimeRules.SpanTooLong);
        Assert.IsType<OkObjectResult>(await w.Desk().Update(duty.Id,
            new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 8, 10), Why)));
        Assert.Equal(Local(D.AddDays(1), 8, 10), w.Row(duty.Id).CheckOutAtUtc);

        // And once written it stays correctable: the check-in fixed by two minutes, both times resent as the screens do.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(duty.Id,
            new AdminAttendanceUpdateRequest(Local(D, 7, 43), Local(D.AddDays(1), 8, 10), Why)));
        Assert.Equal(Local(D, 7, 43), w.Row(duty.Id).CheckInAtUtc);
    }

    [Fact]
    public async Task A_long_flexible_session_is_written_like_any_other()
    {
        using var w = new World();
        var session = w.Record(w.FlexWorkerId, D, Local(D, 7), null);

        Assert.IsType<OkObjectResult>(await w.Desk().Update(session.Id,
            new AdminAttendanceUpdateRequest(null, Local(D, 23, 30), Why)));
        Assert.Equal(Local(D, 23, 30), w.Row(session.Id).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_time_sent_with_the_companys_offset_is_the_moment_it_names()
    {
        // «18:00+04:00» arrives as a Local DateTime: compared as it came, it was a wall clock, not a moment.
        using var w = new World();
        var day = w.Record(w.WorkerId, D, Local(D, 9), null);
        var sixInBaku = new DateTimeOffset(D.ToDateTime(new TimeOnly(18, 0)), TimeSpan.FromHours(4));

        Assert.IsType<OkObjectResult>(await w.Desk().Update(day.Id,
            new AdminAttendanceUpdateRequest(null, sixInBaku.LocalDateTime, Why)));
        Assert.Equal(Local(D, 18), w.Row(day.Id).CheckOutAtUtc);
    }

    // ─────────────────────────── a day is not one row ───────────────────────────

    [Fact]
    public async Task A_check_out_moved_over_the_next_days_stretch_is_refused()
    {
        // Evening overtime closed at 10:00 next morning, when that morning was already a day of its own from 09:00:
        // two places at once, and the same hour paid on both dates.
        using var w = new World();
        var evening = w.Record(w.WorkerId, D, Local(D, 20), null);
        w.Record(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 9), Local(D.AddDays(1), 18));

        Refused(await w.Desk().Update(evening.Id, new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 10), Why)),
            ManualTimeRules.OverlapsAnotherRecord);
        Assert.Null(w.Row(evening.Id).CheckOutAtUtc);

        // Closed before the next morning began: written.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(evening.Id,
            new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 2), Why)));
    }

    [Fact]
    public async Task An_open_stretch_counts_from_its_check_in()
    {
        using var w = new World();
        var evening = w.Record(w.WorkerId, D, Local(D, 20), null);
        w.Record(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 9), null);

        Refused(await w.Desk().Update(evening.Id, new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 10), Why)),
            ManualTimeRules.OverlapsAnotherRecord);
    }

    [Fact]
    public async Task Sessions_of_one_day_together_are_held_to_the_limit()
    {
        // Each session lawful on its own, together more than any day can be: the audit's other shape.
        using var w = new World();
        w.Record(w.FlexWorkerId, D, Local(D, 0, 30), Local(D, 12, 30));
        var second = w.Record(w.FlexWorkerId, D, Local(D, 13), null);

        // Twelve and seventeen hours: 29.
        Refused(await w.Desk().Update(second.Id, new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 6), Why)),
            ManualTimeRules.DayTooLong);
        Assert.Null(w.Row(second.Id).CheckOutAtUtc);

        // Twelve and fifteen hours: 27 in all, written.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(second.Id,
            new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 4), Why)));
    }

    [Fact]
    public async Task A_voided_scan_is_not_presence_and_blocks_nothing()
    {
        using var w = new World();
        var voided = w.Record(w.WorkerId, D, Local(D, 9), Local(D, 18));
        voided.VoidedAtUtc = Local(D.AddDays(1), 10);
        w.Db.SaveChanges();
        var real = w.Record(w.WorkerId, D, Local(D, 9, 5), null);

        Assert.IsType<OkObjectResult>(await w.Desk().Update(real.Id, new AdminAttendanceUpdateRequest(null, Local(D, 18), Why)));
    }

    // ─────────────────────────── an open stretch: the scan closes it, so it is judged when typed ───────────────────────────

    [Fact]
    public async Task An_open_nights_check_in_is_not_moved_where_the_morning_scan_would_pay_days()
    {
        // The security review's case. The night of D-1 is open since 20:05 and the night before it was worked,
        // D-2 20:00 to D-1 08:00. Typed a day early, the check-in made the 08:05 scan on D close 36 hours on D-1, all of
        // the night before paid twice: the scan's check-out judges no length, and the guard let an open stretch through.
        using var w = new World();
        var dayBefore = D.AddDays(-1);
        w.Record(w.NightWorkerId, D.AddDays(-2), Local(D.AddDays(-2), 20), Local(dayBefore, 8));
        var night = w.Record(w.NightWorkerId, dayBefore, Local(dayBefore, 20, 5), null);

        Refused(await w.Desk().Update(night.Id, new AdminAttendanceUpdateRequest(Local(D.AddDays(-2), 20), null, Why)),
            ManualTimeRules.CheckInOutsideDay);
        // On its own date, but over the night before — the open stretch is judged from its check-in until now.
        Refused(await w.Desk().Update(night.Id, new AdminAttendanceUpdateRequest(Local(dayBefore, 7), null, Why)),
            ManualTimeRules.OverlapsAnotherRecord);
        Assert.Equal(Local(dayBefore, 20, 5), w.Row(night.Id).CheckInAtUtc);
        Assert.Empty(w.Audit());

        // The real arrival, five minutes earlier: written, still open for the morning scan.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(night.Id, new AdminAttendanceUpdateRequest(Local(dayBefore, 20), null, Why)));
        Assert.Equal((Local(dayBefore, 20), (DateTime?)null), (w.Row(night.Id).CheckInAtUtc!.Value, w.Row(night.Id).CheckOutAtUtc));
    }

    [Fact]
    public async Task An_open_day_created_by_hand_is_judged_until_now()
    {
        using var w = new World();
        var dayBefore = D.AddDays(-1);
        w.Record(w.NightWorkerId, D.AddDays(-2), Local(D.AddDays(-2), 20), Local(dayBefore, 8));

        Refused(await w.Desk().Create(new AdminAttendanceCreateRequest(w.NightWorkerId, dayBefore, Local(D.AddDays(-2), 20), null, Why)),
            ManualTimeRules.CheckInOutsideDay);
        Refused(await w.Desk().Create(new AdminAttendanceCreateRequest(w.NightWorkerId, dayBefore, Local(dayBefore, 7), null, Why)),
            ManualTimeRules.OverlapsAnotherRecord);
        Assert.DoesNotContain(w.Db.AttendanceRecords.AsNoTracking().ToList(), r => r.AttendanceDate == dayBefore);

        Assert.IsType<OkObjectResult>(await w.Desk().Create(
            new AdminAttendanceCreateRequest(w.NightWorkerId, dayBefore, Local(dayBefore, 20), null, Why)));
    }

    [Fact]
    public async Task A_forgotten_open_day_can_still_have_its_check_in_fixed()
    {
        // Open since D-3 and never closed, while the person worked D-2 and D-1: «until now» lies over both, and did before
        // the edit just as much — a check-in fixed by five minutes adds nothing, so it is not refused.
        using var w = new World();
        var forgotten = w.Record(w.WorkerId, D.AddDays(-3), Local(D.AddDays(-3), 9), null);
        w.Record(w.WorkerId, D.AddDays(-2), Local(D.AddDays(-2), 9), Local(D.AddDays(-2), 18));
        w.Record(w.WorkerId, D.AddDays(-1), Local(D.AddDays(-1), 9), Local(D.AddDays(-1), 18));

        Assert.IsType<OkObjectResult>(await w.Desk().Update(forgotten.Id,
            new AdminAttendanceUpdateRequest(Local(D.AddDays(-3), 8, 55), null, Why)));
        // And closed with its real end, judged like any close.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(forgotten.Id,
            new AdminAttendanceUpdateRequest(null, Local(D.AddDays(-3), 18), Why)));
        Assert.Equal(Local(D.AddDays(-3), 18), w.Row(forgotten.Id).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_check_out_is_undone_only_on_a_check_in_the_next_scan_could_close()
    {
        // A row filed under D with its check-in typed at 13:00 the day before — inside the window a closed row may have,
        // so stored. Its check-out undone, the person's scan at 18:00 on D would close it: 29 hours, and a scan's check-out
        // judges no length. Refused; the real check-out is typed instead.
        using var w = new World();
        var early = w.Record(w.WorkerId, D, Local(D.AddDays(-1), 13), Local(D.AddDays(-1), 22));

        Refused(await w.Desk().ClearCheckOut(early.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.CheckInOutsideDay);
        Assert.Equal(Local(D.AddDays(-1), 22), w.Row(early.Id).CheckOutAtUtc);
        Assert.Empty(w.Audit());
        Assert.IsType<OkObjectResult>(await w.Desk().Update(early.Id, new AdminAttendanceUpdateRequest(null, Local(D.AddDays(-1), 22, 30), Why)));

        // An accidental scan-out after a scan's own check-in is undone as before — and so is a night's, filed after midnight.
        var tapped = w.Record(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 9), Local(D.AddDays(1), 9, 2));
        Assert.IsType<OkObjectResult>(await w.Desk().ClearCheckOut(tapped.Id, new AttendanceCorrectionRequest(Why)));
        Assert.Null(w.Row(tapped.Id).CheckOutAtUtc);
        var lateNight = w.Record(w.NightWorkerId, D, Local(D.AddDays(1), 0, 40), Local(D.AddDays(1), 0, 45));
        Assert.IsType<OkObjectResult>(await w.Desk().ClearCheckOut(lateNight.Id, new AttendanceCorrectionRequest(Why)));
        Assert.Null(w.Row(lateNight.Id).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_check_out_undone_under_a_later_stretch_is_refused_while_a_scan_could_close_it()
    {
        // The review's case, on a day a scan can still close: 07:00–11:00 and 22:00–23:30. Undone, the morning is open
        // again and the next scan closes it over the evening's own block — on the day itself the 23:45 scan made it 16¾
        // hours paid for 5½. The real end is typed instead.
        using var w = new World();
        var yesterday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku)).AddDays(-1);
        var morning = w.Record(w.WorkerId, yesterday, Local(yesterday, 7), Local(yesterday, 11));
        w.Record(w.WorkerId, yesterday, Local(yesterday, 22), Local(yesterday, 23, 30));

        Refused(await w.Desk().ClearCheckOut(morning.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.OverlapsAnotherRecord);
        Assert.Equal(Local(yesterday, 11), w.Row(morning.Id).CheckOutAtUtc);
        Assert.Empty(w.Audit());
        Assert.IsType<OkObjectResult>(await w.Desk().Update(morning.Id, new AdminAttendanceUpdateRequest(null, Local(yesterday, 15), Why)));

        // A night worker's 02:30–08:00 block under the night that began at 17:55: undone, the morning scan would close
        // it over that whole night — 30½ hours.
        var before = w.Record(w.NightWorkerId, yesterday, Local(yesterday, 2, 30), Local(yesterday, 8));
        w.Record(w.NightWorkerId, yesterday, Local(yesterday, 17, 55), Local(yesterday.AddDays(1), 8));
        Refused(await w.Desk().ClearCheckOut(before.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.OverlapsAnotherRecord);
        Assert.Equal(Local(yesterday, 8), w.Row(before.Id).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_check_out_undone_where_only_an_offline_scan_could_close_it_is_refused_too()
    {
        // The same shape ten days back. No live scan reaches a record that old, but an offline scan is filed by its
        // phone's clock, trusted thirty days back: undone, a queued — or forged — offline scan stamped 23:45 that day
        // closed the morning over the evening, 16¾ hours, measured on the code that judged only two days back.
        using var w = new World();
        var morning = w.Record(w.WorkerId, D, Local(D, 7), Local(D, 11));
        w.Record(w.WorkerId, D, Local(D, 22), Local(D, 23, 30));

        Refused(await w.Desk().ClearCheckOut(morning.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.OverlapsAnotherRecord);
        Assert.Equal(Local(D, 11), w.Row(morning.Id).CheckOutAtUtc);
        Assert.Empty(w.Audit());
        // The real end is written instead, judged as every typed one is.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(morning.Id, new AdminAttendanceUpdateRequest(null, Local(D, 15), Why)));
    }

    [Fact]
    public async Task A_check_out_undone_is_judged_only_as_far_as_a_scan_could_close_it()
    {
        // The claim of a reopened record ends where the last thing nobody types could close it — not at now
        // (ManualTimeRules.LastScanCloseUtc). A gate double-scan five days back (09:00–09:05), the person's day two days
        // later open since 09:00: no scan closes the old day over that one, so it is undone as it always was
        // (OpenRecordsManagerScopeTests pins the same case).
        using var w = new World();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku));
        var day = today.AddDays(-5);
        var tapped = w.Record(w.WorkerId, day, Local(day, 9), Local(day, 9, 5));
        w.Record(w.WorkerId, day.AddDays(2), Local(day.AddDays(2), 9), null);
        Assert.IsType<OkObjectResult>(await w.Desk().ClearCheckOut(tapped.Id, new AttendanceCorrectionRequest(Why)));
        Assert.Null(w.Row(tapped.Id).CheckOutAtUtc);

        // Nor over the person's next shift when it starts after noon (the third review's case, refused by the code that
        // counted a field visit's 28 hours on the scan's clock): a night worker's 20:00 double-scan and the next night from
        // 20:00; a 12:50 double-scan and the next day from 12:50. The day's scans stop at midnight, the night's morning
        // scan at noon, a flexible session sixteen hours on; a field visit's check-out is stamped by the server's clock,
        // and its 28 hours are long past.
        var nightDay = today.AddDays(-7);
        var nightTap = w.Record(w.NightWorkerId, nightDay, Local(nightDay, 20), Local(nightDay, 20, 5));
        w.Record(w.NightWorkerId, nightDay.AddDays(1), Local(nightDay.AddDays(1), 20), Local(nightDay.AddDays(2), 8));
        Assert.IsType<OkObjectResult>(await w.Desk().ClearCheckOut(nightTap.Id, new AttendanceCorrectionRequest(Why)));
        Assert.Null(w.Row(nightTap.Id).CheckOutAtUtc);
        var noonDay = today.AddDays(-9);
        var noonTap = w.Record(w.WorkerId, noonDay, Local(noonDay, 12, 50), Local(noonDay, 12, 55));
        w.Record(w.WorkerId, noonDay.AddDays(1), Local(noonDay.AddDays(1), 12, 50), Local(noonDay.AddDays(1), 22));
        Assert.IsType<OkObjectResult>(await w.Desk().ClearCheckOut(noonTap.Id, new AttendanceCorrectionRequest(Why)));
        Assert.Null(w.Row(noonTap.Id).CheckOutAtUtc);

        // A night does reach into the next morning: its morning scan closes last night's record until noon while nothing
        // is filed under the new date. Twelve days back, a double-scan at 20:00 and the rest of that night filed under it
        // from 01:00: undone, an offline scan stamped 07:30 the next morning would close the 20:00 record over all of it.
        var earlier = today.AddDays(-12);
        var second = w.Record(w.NightWorkerId, earlier, Local(earlier, 20), Local(earlier, 20, 5));
        w.Record(w.NightWorkerId, earlier, Local(earlier.AddDays(1), 1), Local(earlier.AddDays(1), 8));
        Refused(await w.Desk().ClearCheckOut(second.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.OverlapsAnotherRecord);
        Assert.Equal(Local(earlier, 20, 5), w.Row(second.Id).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_stretch_typed_where_an_open_record_of_its_day_can_still_be_closed_is_refused_until_that_close_is_typed()
    {
        // The third review's other order: the undo first, the evening's block typed after it — each lawful on its own, and
        // the 23:45 scan then closed the reopened morning over the block, 16¾ hours paid for 5½. The day's own scans close an
        // open row at any moment until its date's midnight, for everybody, so a stretch typed there is refused until the
        // open row's own close is typed.
        using var w = new World();
        var block = w.Record(w.WorkerId, D, Local(D, 5), Local(D, 6));
        var morning = w.Record(w.WorkerId, D, Local(D, 7), Local(D, 11));
        Assert.IsType<OkObjectResult>(await w.Desk().ClearCheckOut(morning.Id, new AttendanceCorrectionRequest(Why)));

        Refused(await w.Desk().Update(block.Id, new AdminAttendanceUpdateRequest(Local(D, 22), Local(D, 23, 30), Why)),
            ManualTimeRules.OverlapsAnotherRecord);
        Assert.Equal((Local(D, 5), Local(D, 6)), (w.Row(block.Id).CheckInAtUtc, w.Row(block.Id).CheckOutAtUtc));
        // Nor filed under the next date while it lies before that midnight.
        Refused(await w.Desk().Create(new AdminAttendanceCreateRequest(w.WorkerId, D.AddDays(1), Local(D, 22), Local(D, 23, 30), Why)),
            ManualTimeRules.OverlapsAnotherRecord);
        // The next day itself is not the open row's to claim: a forgotten check-out does not hold up the day after it.
        Assert.IsType<OkObjectResult>(await w.Desk().Create(
            new AdminAttendanceCreateRequest(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 8), Local(D.AddDays(1), 17), Why)));

        // The morning's real end typed first, the evening's block is written.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(morning.Id, new AdminAttendanceUpdateRequest(null, Local(D, 11), Why)));
        Assert.IsType<OkObjectResult>(await w.Desk().Update(block.Id, new AdminAttendanceUpdateRequest(Local(D, 22), Local(D, 23, 30), Why)));

        // No undo is needed for the same: a morning simply left open, the evening's block typed beside it.
        var day = D.AddDays(-5);
        var dayBlock = w.Record(w.WorkerId, day, Local(day, 5), Local(day, 6));
        w.Record(w.WorkerId, day, Local(day, 7), null);
        Refused(await w.Desk().Update(dayBlock.Id, new AdminAttendanceUpdateRequest(Local(day, 22), Local(day, 23, 30), Why)),
            ManualTimeRules.OverlapsAnotherRecord);

        // A date no scan reaches any more — past the month an offline scan's clock is trusted for — is closed only by a
        // person, whose close is judged then: its open row claims nothing but its check-in, and holds up nothing else.
        var old = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku))
            .AddDays(-(2 + AttendanceController.OfflineTrustWindowHours / 24 + 8));
        var oldBlock = w.Record(w.WorkerId, old, Local(old, 5), Local(old, 6));
        var oldMorning = w.Record(w.WorkerId, old, Local(old, 7), null);
        Assert.IsType<OkObjectResult>(await w.Desk().Update(oldBlock.Id, new AdminAttendanceUpdateRequest(Local(old, 22), Local(old, 23, 30), Why)));
        Refused(await w.Desk().Update(oldMorning.Id, new AdminAttendanceUpdateRequest(null, Local(old, 23), Why)),
            ManualTimeRules.OverlapsAnotherRecord);
    }

    [Fact]
    public async Task A_check_out_undone_on_a_day_no_scan_closes_any_more_is_left_as_it_was()
    {
        // The same shape forty days back: past the two days a live scan reaches and the thirty an offline scan's clock is
        // trusted for. No scan closes a record that old — only a person does, and that close is judged then — so undoing
        // its check-out is not refused for what it claims until now.
        using var w = new World();
        var old = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku))
            .AddDays(-(2 + AttendanceController.OfflineTrustWindowHours / 24 + 8));
        var morning = w.Record(w.WorkerId, old, Local(old, 7), Local(old, 11));
        w.Record(w.WorkerId, old, Local(old, 22), Local(old, 23, 30));

        Assert.IsType<OkObjectResult>(await w.Desk().ClearCheckOut(morning.Id, new AttendanceCorrectionRequest(Why)));
        Assert.Null(w.Row(morning.Id).CheckOutAtUtc);
        // Its close comes back through the guard: over the evening, refused; the real end, written.
        Refused(await w.Desk().Update(morning.Id, new AdminAttendanceUpdateRequest(null, Local(old, 23), Why)),
            ManualTimeRules.OverlapsAnotherRecord);
        Assert.IsType<OkObjectResult>(await w.Desk().Update(morning.Id, new AdminAttendanceUpdateRequest(null, Local(old, 15), Why)));
    }

    // ─────────────────────────── what the edit screens send ───────────────────────────

    [Fact]
    public async Task A_check_in_resent_cut_to_the_minute_is_not_a_move()
    {
        // The review's case: the screens resend both times cut to the minute. A session voided and closed at the new
        // arrival, 09:03:27, then restored, touches the next one; editing the next one's check-out sent its check-in as
        // 09:03:00 — a 27-second «overlap», refused. The stored time is kept, seconds and all.
        using var w = new World();
        var arrival = Local(D, 9, 3).AddSeconds(27);
        w.Record(w.FlexWorkerId, D, Local(D, 7), arrival);
        var next = w.Record(w.FlexWorkerId, D, arrival, null);

        Assert.IsType<OkObjectResult>(await w.Desk().Update(next.Id, new AdminAttendanceUpdateRequest(Local(D, 9, 3), Local(D, 17), Why)));
        Assert.Equal((arrival, Local(D, 17)), (w.Row(next.Id).CheckInAtUtc!.Value, w.Row(next.Id).CheckOutAtUtc!.Value));
    }

    [Fact]
    public async Task A_stored_check_in_off_its_day_resent_by_the_screen_is_not_judged_again()
    {
        // A row from before the rule, filed under D with a check-in on D-2, its check-out corrected from the profile —
        // which resends the check-in, cut to the minute. Not a move: the check-out alone is judged.
        using var w = new World();
        var offDay = w.Record(w.WorkerId, D, Local(D.AddDays(-2), 9).AddSeconds(41), null);

        Assert.IsType<OkObjectResult>(await w.Desk().Update(offDay.Id,
            new AdminAttendanceUpdateRequest(Local(D.AddDays(-2), 9), Local(D.AddDays(-2), 18), Why)));
        Assert.Equal(Local(D.AddDays(-2), 18), w.Row(offDay.Id).CheckOutAtUtc);
    }

    // ─────────────────────────── a wrong day can always be put right ───────────────────────────

    [Fact]
    public async Task A_120_hour_day_from_before_the_rule_can_be_corrected()
    {
        using var w = new World();
        var corrupt = w.Record(w.WorkerId, D, Local(D, 9), Local(D, 9).AddHours(120));

        Assert.IsType<OkObjectResult>(await w.Desk().Update(corrupt.Id, new AdminAttendanceUpdateRequest(null, Local(D, 18), Why)));
        Assert.Equal(Local(D, 18), w.Row(corrupt.Id).CheckOutAtUtc);
    }

    [Fact]
    public async Task A_check_in_already_off_its_day_does_not_block_correcting_the_check_out()
    {
        // Written before the rule: filed under D-3 with a check-in on D-6. Its check-out alone is corrected first —
        // the stored check-in is not re-judged — and then the check-in is put back on its own day, which is judged and
        // passes.
        using var w = new World();
        var offDay = w.Record(w.WorkerId, D.AddDays(-3), Local(D.AddDays(-6), 9), Local(D.AddDays(-6), 9).AddHours(80));

        Assert.IsType<OkObjectResult>(await w.Desk().Update(offDay.Id,
            new AdminAttendanceUpdateRequest(null, Local(D.AddDays(-6), 18), Why)));
        Assert.IsType<OkObjectResult>(await w.Desk().Update(offDay.Id,
            new AdminAttendanceUpdateRequest(Local(D.AddDays(-3), 9), Local(D.AddDays(-3), 18), Why)));
        var stored = w.Row(offDay.Id);
        Assert.Equal((Local(D.AddDays(-3), 9), Local(D.AddDays(-3), 18)), (stored.CheckInAtUtc!.Value, stored.CheckOutAtUtc!.Value));
    }

    [Fact]
    public async Task A_visit_impossible_already_does_not_block_correcting_the_days_attendance()
    {
        // The review's case: a visit closed at «now» three days after it began (before force-checkout refused that)
        // cannot be corrected from these screens. Counted into the day, it refused putting the poster arrival right.
        using var w = new World();
        var poster = w.Record(w.WorkerId, D, Local(D, 9, 15), Local(D, 18));
        w.Db.FieldVisits.Add(new FieldVisit
        {
            TenantId = TenantId, EmployeeId = w.WorkerId, VisitDate = D, Status = FieldVisitStatus.Completed,
            CheckInAtUtc = Local(D, 10), CheckOutAtUtc = Local(D.AddDays(3), 10), TargetLabel = "Şəhər parkı",
        });
        w.Db.SaveChanges();

        Assert.IsType<OkObjectResult>(await w.Desk().Update(poster.Id, new AdminAttendanceUpdateRequest(Local(D, 8, 45), null, Why)));
        Assert.Equal(Local(D, 8, 45), w.Row(poster.Id).CheckInAtUtc);
    }

    [Fact]
    public async Task Two_overlapping_rows_from_before_the_rule_can_be_shortened_but_not_widened()
    {
        using var w = new World();
        w.Record(w.FlexWorkerId, D, Local(D, 9), Local(D, 18));
        var second = w.Record(w.FlexWorkerId, D, Local(D, 12), Local(D, 20));

        // Still lying over the first, but no more than before: allowed.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(second.Id, new AdminAttendanceUpdateRequest(null, Local(D, 19), Why)));
        // Further over it: refused.
        Refused(await w.Desk().Update(second.Id, new AdminAttendanceUpdateRequest(Local(D, 10), null, Why)),
            ManualTimeRules.OverlapsAnotherRecord);
        // Clear of it: allowed.
        Assert.IsType<OkObjectResult>(await w.Desk().Update(second.Id, new AdminAttendanceUpdateRequest(Local(D, 18), null, Why)));
    }

    // ─────────────────────────── the audit line ───────────────────────────

    [Fact]
    public async Task The_audit_line_keeps_both_times_with_their_dates_how_long_who_and_why()
    {
        using var w = new World();
        var night = w.Record(w.NightWorkerId, D, Local(D, 20), null);

        Assert.IsType<OkObjectResult>(await w.Desk().Update(night.Id,
            new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 8, 30), "Gecə növbəsi, çıxışı unudub")));

        var line = Assert.Single(w.Audit());
        Assert.Equal(AuditEventType.RecordEditedByAdmin, line.EventType);
        Assert.Equal(w.NightWorkerId, line.EmployeeId);
        Assert.Contains($"By {w.AdminId}", line.Reason);
        Assert.Contains($"record {night.Id}", line.Reason);
        Assert.Contains($"edited {Date(D)}", line.Reason);
        // A check-out moved by a day used to read the same «08:30» before and after; now the date and the hours say it.
        Assert.Contains(
            $"{Stamp(Local(D, 20))}–— UTC → {Stamp(Local(D, 20))}–{Stamp(Local(D.AddDays(1), 8, 30))} UTC (12:30 saat)",
            line.Reason);
        Assert.Contains("Səbəb: Gecə növbəsi, çıxışı unudub", line.Reason);
    }

    // ─────────────────────────── a day written for somebody who never scanned ───────────────────────────

    [Fact]
    public async Task A_day_created_by_hand_is_held_to_the_same_limits()
    {
        using var w = new World();

        Refused(await w.Desk().Create(new AdminAttendanceCreateRequest(w.WorkerId, D, Local(D, 9), Local(D, 9).AddHours(120), Why)),
            ManualTimeRules.SpanTooLong);
        Refused(await w.Desk().Create(new AdminAttendanceCreateRequest(w.WorkerId, D, Local(D.AddDays(-3), 9), Local(D.AddDays(-3), 18), Why)),
            ManualTimeRules.CheckInOutsideDay);
        w.Record(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 9), Local(D.AddDays(1), 18));
        Refused(await w.Desk().Create(new AdminAttendanceCreateRequest(w.WorkerId, D, Local(D, 20), Local(D.AddDays(1), 10), Why)),
            ManualTimeRules.OverlapsAnotherRecord);

        Assert.DoesNotContain(w.Db.AttendanceRecords.AsNoTracking().ToList(), r => r.AttendanceDate == D);
        Assert.Empty(w.Audit());
    }

    [Fact]
    public async Task A_night_created_by_hand_with_its_check_out_after_midnight_is_written()
    {
        using var w = new World();

        Assert.IsType<OkObjectResult>(await w.Desk().Create(
            new AdminAttendanceCreateRequest(w.NightWorkerId, D, Local(D, 20), Local(D.AddDays(1), 8), Why)));

        var created = w.Db.AttendanceRecords.AsNoTracking().Single(r => r.EmployeeId == w.NightWorkerId);
        Assert.Equal((D, Local(D, 20), Local(D.AddDays(1), 8)),
            (created.AttendanceDate, created.CheckInAtUtc!.Value, created.CheckOutAtUtc!.Value));
        var line = Assert.Single(w.Audit());
        Assert.Contains($"created {Date(D)}, —–— UTC → {Stamp(Local(D, 20))}–{Stamp(Local(D.AddDays(1), 8))} UTC (12:00 saat)", line.Reason);
    }

    // ─────────────────────────── closing forgotten days at shift end ───────────────────────────

    [Fact]
    public async Task The_batch_close_never_makes_an_impossible_day_and_says_how_many_it_left()
    {
        using var w = new World();
        // An ordinary forgotten check-out: closed at the branch's 18:00.
        var forgotten = w.Record(w.WorkerId, D, Local(D, 9), null);
        // A stray scan after midnight by the 20:00–08:00 night worker: its «shift end» is the next morning, 31 hours on.
        var stray = w.Record(w.NightWorkerId, D, Local(D, 1), null);
        // Filed under last night and begun an hour ago: its end has not come, so it is not a forgotten check-out.
        var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku));
        var running = w.Record(w.WorkerId, todayLocal.AddDays(-1), DateTime.UtcNow.AddHours(-1), null);

        var result = await w.Desk().CloseOpenDays(new CloseOpenDaysRequest([forgotten.Id, stray.Id, running.Id], Why));

        var ok = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal((1, 1, 1), (Prop<int>(ok, "closed"), Prop<int>(ok, "implausible"), Prop<int>(ok, "skipped")));
        Assert.Equal(Local(D, 18), w.Row(forgotten.Id).CheckOutAtUtc);
        Assert.Null(w.Row(stray.Id).CheckOutAtUtc);
        // Before DAT-001 this was closed eight hours in the future.
        Assert.Null(w.Row(running.Id).CheckOutAtUtc);

        var line = Assert.Single(w.Audit());
        Assert.Contains($"record {forgotten.Id}: closed at shift end {Date(D)}, {Stamp(Local(D, 9))}–— UTC → ", line.Reason);
        Assert.Contains("(9:00 saat)", line.Reason);
    }

    [Fact]
    public async Task A_batch_of_only_impossible_days_closes_nothing_and_says_why()
    {
        using var w = new World();
        var stray = w.Record(w.NightWorkerId, D, Local(D, 1), null);

        var ok = Assert.IsType<OkObjectResult>(await w.Desk().CloseOpenDays(new CloseOpenDaysRequest([stray.Id], Why))).Value!;

        Assert.Equal((0, 1), (Prop<int>(ok, "closed"), Prop<int>(ok, "implausible")));
        Assert.Null(w.Row(stray.Id).CheckOutAtUtc);
        Assert.Empty(w.Audit());
    }

    [Fact]
    public async Task The_batch_close_holds_an_end_nobody_typed_to_the_shift_itself()
    {
        // The review's case: the 20:00–08:00 night worker's stray 07:00 scan. Its «shift end» is the next morning's 08:00:
        // 25 hours — under the 28 a typed duty may have, but thirteen more than the night itself. Left for a person.
        using var w = new World();
        var stray = w.Record(w.NightWorkerId, D, Local(D, 7), null);
        // The 24-hour duty begun at 07:45 for its 08:00 start still closes at its own end, 07:59 the next morning.
        var duty = w.Record(w.DutyWorkerId, D, Local(D, 7, 45), null);
        // In three hours before the branch's 09:00, a day still closes at 18:00; in five hours before, it does not.
        var early = w.Record(w.WorkerId, D, Local(D, 6), null);
        var tooEarly = w.Record(w.WorkerId, D.AddDays(-1), Local(D.AddDays(-1), 4), null);
        // Exactly four hours early is in, for a night as for a day: the night's length is counted to the tick across
        // midnight (it came out a tick short and left this one open while a day four hours early closed).
        var nightEarly = w.Record(w.NightWorkerId, D.AddDays(-4), Local(D.AddDays(-4), 16), null);
        var dayEarly = w.Record(w.WorkerId, D.AddDays(-4), Local(D.AddDays(-4), 5), null);

        var ok = Assert.IsType<OkObjectResult>(await w.Desk().CloseOpenDays(
            new CloseOpenDaysRequest([stray.Id, duty.Id, early.Id, tooEarly.Id, nightEarly.Id, dayEarly.Id], Why))).Value!;

        Assert.Equal((4, 2, 0), (Prop<int>(ok, "closed"), Prop<int>(ok, "implausible"), Prop<int>(ok, "skipped")));
        Assert.Null(w.Row(stray.Id).CheckOutAtUtc);
        Assert.Equal(Local(D.AddDays(1), 7, 59), w.Row(duty.Id).CheckOutAtUtc);
        Assert.Equal(Local(D, 18), w.Row(early.Id).CheckOutAtUtc);
        Assert.Null(w.Row(tooEarly.Id).CheckOutAtUtc);
        Assert.Equal(Local(D.AddDays(-3), 8), w.Row(nightEarly.Id).CheckOutAtUtc);
        Assert.Equal(Local(D.AddDays(-4), 18), w.Row(dayEarly.Id).CheckOutAtUtc);
    }

    // ─────────────────────────── the forgotten check-out the employee claims ───────────────────────────

    [Fact]
    public async Task A_claimed_check_out_days_later_is_refused_where_it_is_typed()
    {
        using var w = new World();
        var open = w.Record(w.WorkerId, D, Local(D, 9), null);

        Refused(await w.WorkersOwnClaim().Submit(new MissedCheckoutRequestBody(open.Id, Local(D, 9).AddHours(120), "Unutmuşam")),
            ManualTimeRules.SpanTooLong);
        Assert.Empty(w.Db.MissedCheckoutRequests.AsNoTracking().ToList());

        var filed = Assert.IsType<ObjectResult>(await w.WorkersOwnClaim()
            .Submit(new MissedCheckoutRequestBody(open.Id, Local(D, 18, 10), "Unutmuşam")));
        Assert.Equal(StatusCodes.Status201Created, filed.StatusCode);
    }

    [Fact]
    public async Task A_claim_filed_before_the_rule_is_not_approved_into_a_120_hour_day()
    {
        using var w = new World();
        var open = w.Record(w.WorkerId, D, Local(D, 9), null);
        var claim = new MissedCheckoutRequest
        {
            TenantId = TenantId, EmployeeId = w.WorkerId, AttendanceRecordId = open.Id, AttendanceDate = D,
            RequestedCheckOutAtUtc = Local(D, 9).AddHours(120), Reason = "Unutmuşam", Status = MissedCheckoutStatus.Pending,
        };
        w.Db.MissedCheckoutRequests.Add(claim);
        w.Db.SaveChanges();

        Refused(await w.MissedDesk().Approve(claim.Id, new AttendanceCorrectionRequest("İşçinin dediyi saat")),
            ManualTimeRules.SpanTooLong);

        Assert.Null(w.Row(open.Id).CheckOutAtUtc);
        // Still waiting: «Rədd et», or the day closed by hand with the real time.
        Assert.Equal(MissedCheckoutStatus.Pending, w.Db.MissedCheckoutRequests.AsNoTracking().Single().Status);
        Assert.Empty(w.Audit());
    }

    [Fact]
    public async Task An_approved_claim_says_the_day_before_and_after_with_dates()
    {
        using var w = new World();
        var open = w.Record(w.WorkerId, D, Local(D, 9), null);
        var claim = new MissedCheckoutRequest
        {
            TenantId = TenantId, EmployeeId = w.WorkerId, AttendanceRecordId = open.Id, AttendanceDate = D,
            RequestedCheckOutAtUtc = Local(D, 18, 10), Reason = "Unutmuşam", Status = MissedCheckoutStatus.Pending,
        };
        w.Db.MissedCheckoutRequests.Add(claim);
        w.Db.SaveChanges();

        Assert.IsType<OkObjectResult>(await w.MissedDesk().Approve(claim.Id, new AttendanceCorrectionRequest("İşçinin dediyi saat")));

        Assert.Equal(Local(D, 18, 10), w.Row(open.Id).CheckOutAtUtc);
        var line = Assert.Single(w.Audit()).Reason!;
        Assert.Contains($"By {w.AdminId}", line);
        Assert.Contains($"record {open.Id}: {Date(D)}, tələb olunan çıxış {Stamp(Local(D, 18, 10))} UTC", line);
        Assert.Contains($"{Stamp(Local(D, 9))}–— UTC → {Stamp(Local(D, 9))}–{Stamp(Local(D, 18, 10))} UTC (9:10 saat)", line);
        Assert.Contains("Səbəb: İşçinin dediyi saat", line);
    }

    // ─────────────────────────── a field visit closed by hand ───────────────────────────

    [Fact]
    public async Task A_visit_left_open_for_days_is_not_force_closed_at_now()
    {
        using var w = new World();
        var visit = w.Visit(w.WorkerId, D, Local(D, 10));

        // Without a reason, nothing — like every correction (the owner's rule of 2026-10-15).
        Refused(await w.FieldDesk().ForceCheckOut(visit.Id), "ReasonRequired");
        Refused(await w.FieldDesk().ForceCheckOut(visit.Id, new ForceCheckOutRequest(Local(D, 16), "  ")), "ReasonRequired");
        // «Now», ten days on.
        Refused(await w.FieldDesk().ForceCheckOut(visit.Id, new ForceCheckOutRequest(null, Why)), ManualTimeRules.SpanTooLong);

        var stored = w.Db.FieldVisits.AsNoTracking().Single(v => v.Id == visit.Id);
        Assert.Equal((FieldVisitStatus.CheckedIn, (DateTime?)null), (stored.Status, stored.CheckOutAtUtc));
        Assert.Empty(w.Audit());

        // With the real time: closed, and said in the audit — who, which visit, the day, both times, how long and why.
        Assert.IsType<OkObjectResult>(await w.FieldDesk().ForceCheckOut(visit.Id, new ForceCheckOutRequest(Local(D, 16), "İşçi 16:00-da getdiyini dedi")));
        var line = Assert.Single(w.Audit()).Reason!;
        Assert.Contains($"By {w.AdminId}: field visit {visit.Id} force-closed, {Date(D)}", line);
        Assert.Contains($"→ {Stamp(Local(D, 10))}–{Stamp(Local(D, 16))} UTC (6:00 saat)", line);
        Assert.EndsWith("Səbəb: İşçi 16:00-da getdiyini dedi", line);
    }

    [Fact]
    public async Task A_visit_closed_by_hand_closes_the_poster_day_and_says_so()
    {
        using var w = new World();
        var poster = w.Record(w.WorkerId, D, Local(D, 9), null);
        var visit = w.Visit(w.WorkerId, D, Local(D, 10));

        var ok = Assert.IsType<OkObjectResult>(await w.FieldDesk().ForceCheckOut(visit.Id, new ForceCheckOutRequest(Local(D, 17), Why))).Value!;

        Assert.True(Prop<bool>(ok, "closedAttendanceDay"));
        Assert.Equal(Local(D, 17), w.Row(poster.Id).CheckOutAtUtc);
        Assert.Contains(w.Audit(), a => a.Reason!.Contains(
            $"By {w.AdminId}: record {poster.Id}: closed by field visit {visit.Id}, {Date(D)}, "
            + $"{Stamp(Local(D, 9))}–— UTC → {Stamp(Local(D, 9))}–{Stamp(Local(D, 17))} UTC (8:00 saat). Səbəb: {Why}"));
    }

    [Fact]
    public async Task A_visit_closed_by_hand_never_closes_the_poster_day_past_the_limit()
    {
        using var w = new World();
        // A poster day whose check-in is the evening before (a row from before the rule); the visit the next morning.
        var poster = w.Record(w.WorkerId, D, Local(D.AddDays(-1), 20), null);
        var visit = w.Visit(w.WorkerId, D, Local(D, 10));

        var ok = Assert.IsType<OkObjectResult>(await w.FieldDesk()
            .ForceCheckOut(visit.Id, new ForceCheckOutRequest(Local(D.AddDays(1), 5), Why))).Value!;

        // The visit itself (19 hours) is closed; the poster day would have been 33 hours, and is left for a person.
        Assert.False(Prop<bool>(ok, "closedAttendanceDay"));
        Assert.Null(w.Row(poster.Id).CheckOutAtUtc);
        Assert.Equal(FieldVisitStatus.Completed, w.Db.FieldVisits.AsNoTracking().Single(v => v.Id == visit.Id).Status);
    }

    [Fact]
    public async Task A_visit_closed_by_hand_never_closes_the_poster_day_over_the_next_days_stretch()
    {
        // The security review's case: the visit's end typed a day late, «D+1 08:59». The poster day would be 23:59 —
        // within the limit — but 59 minutes over the next morning's own stretch, paid twice. The admin edit refuses that
        // close; the force-checkout used to write it.
        using var w = new World();
        var poster = w.Record(w.WorkerId, D, Local(D, 9), null);
        w.Record(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 8), Local(D.AddDays(1), 17));
        var visit = w.Visit(w.WorkerId, D, Local(D, 10));

        var ok = Assert.IsType<OkObjectResult>(await w.FieldDesk()
            .ForceCheckOut(visit.Id, new ForceCheckOutRequest(Local(D.AddDays(1), 8, 59), Why))).Value!;

        Assert.False(Prop<bool>(ok, "closedAttendanceDay"));
        Assert.Null(w.Row(poster.Id).CheckOutAtUtc);
        // Only the visit's own line: the poster day was not touched.
        Assert.Single(w.Audit());
    }

    [Fact]
    public async Task An_admin_closing_their_own_visit_does_not_close_their_own_day()
    {
        // The owner's rule of 2026-10-15: nobody corrects the day they are paid for — the attendance screens send one's
        // own day through the self-correction path, and a field visit is not a way around it.
        using var w = new World();
        var poster = w.Record(w.AdminId, D, Local(D, 9), null);
        var visit = w.Visit(w.AdminId, D, Local(D, 10));

        var ok = Assert.IsType<OkObjectResult>(await w.FieldDesk()
            .ForceCheckOut(visit.Id, new ForceCheckOutRequest(Local(D, 17), Why))).Value!;

        Assert.False(Prop<bool>(ok, "closedAttendanceDay"));
        Assert.Null(w.Row(poster.Id).CheckOutAtUtc);
        Assert.DoesNotContain(w.Audit(), a => a.Reason!.Contains($"record {poster.Id}"));
    }

    /// <summary>
    /// The first save that would close a poster day fails — as a dropped connection, or a row lock held past the wait,
    /// fails it on PostgreSQL. Nothing is written; the change tracker still holds the close.
    /// </summary>
    private sealed class FailingDayClose : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<AttendanceRecord>()
                    .Any(e => e.State == EntityState.Modified && e.Property(r => r.CheckOutAtUtc).IsModified))
            {
                Armed = false;
                throw new DbUpdateException("The day's close did not reach the database.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task A_field_check_out_whose_day_close_fails_does_not_save_that_close_with_its_ticks()
    {
        // The review of 08.12.2026 (nit 9): the worker's field check-out closes the poster day under the person's lock,
        // and a close that fails leaves the day open. Left in the change tracker, it was written after all by the ticks'
        // save right after it — outside the lock, never judged under it. It is dropped instead; the departure and the
        // ticks stand.
        var failing = new FailingDayClose();
        using var w = new World(failing);
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, Baku));
        var poster = w.Record(w.WorkerId, today, now.AddHours(-5), null);
        var visit = w.Visit(w.WorkerId, today, now.AddHours(-4));
        var tick = new FieldVisitChecklistItem { TenantId = TenantId, FieldVisitId = visit.Id, Label = "Ərazi təmizləndi", SortOrder = 1 };
        w.Db.FieldVisitChecklistItems.Add(tick);
        await w.Db.SaveChangesAsync();

        failing.Armed = true;
        Assert.IsType<OkObjectResult>(await w.WorkersOwnField()
            .CheckOut(visit.Id, new FieldCheckOutRequest(40.4093, 49.8671, DoneItemIds: [tick.Id])));

        Assert.False(failing.Armed); // the close was tried, and failed
        var day = w.Row(poster.Id);
        Assert.Equal((null, null), (day.CheckOutAtUtc, day.ClosedByFieldVisitId));
        Assert.Equal(FieldVisitStatus.Completed, w.Db.FieldVisits.AsNoTracking().Single(v => v.Id == visit.Id).Status);
        Assert.True(w.Db.FieldVisitChecklistItems.AsNoTracking().Single(i => i.Id == tick.Id).IsDone);
    }

    [Fact]
    public async Task A_force_checkout_whose_day_close_fails_does_not_save_that_close_with_the_rebuild()
    {
        // The same for the admin's force-checkout: the summary rebuild after it saves on this same context (on PostgreSQL
        // the summary service does; here, the rebuild note's removal), and wrote the failed close and its audit line.
        var failing = new FailingDayClose();
        using var w = new World(failing);
        var poster = w.Record(w.WorkerId, D, Local(D, 9), null);
        var visit = w.Visit(w.WorkerId, D, Local(D, 10));

        failing.Armed = true;
        var ok = Assert.IsType<OkObjectResult>(await w.FieldDesk()
            .ForceCheckOut(visit.Id, new ForceCheckOutRequest(Local(D, 17), Why))).Value!;

        Assert.False(failing.Armed);
        Assert.False(Prop<bool>(ok, "closedAttendanceDay"));
        Assert.Null(w.Row(poster.Id).CheckOutAtUtc);
        Assert.DoesNotContain(w.Audit(), a => a.Reason!.Contains($"record {poster.Id}"));
        var stored = w.Db.FieldVisits.AsNoTracking().Single(v => v.Id == visit.Id);
        Assert.Equal((FieldVisitStatus.Completed, (DateTime?)Local(D, 17)), (stored.Status, stored.CheckOutAtUtc));
    }

    // ─────────────────────────── the day written between 00:00 and 04:00 in Baku (08.12.2026) ───────────────────────────

    /// <summary>Wednesday 9 December 2026, 01:30 in Baku — still Tuesday the 8th on the UTC calendar (21:30).</summary>
    private static readonly DateOnly Wednesday = new(2026, 12, 9);

    private static readonly DateTime HalfPastOneInBaku = Local(Wednesday, 1, 30);

    [Fact]
    public async Task A_day_written_between_midnight_and_four_in_baku_is_today_not_the_future()
    {
        using var w = new World();
        Assert.Equal(new DateOnly(2026, 12, 8), DateOnly.FromDateTime(HalfPastOneInBaku)); // the UTC date is yesterday

        // A shift from 00:30, still running: written at 01:30 for somebody whose phone died — the day that has just begun.
        var open = await w.DeskAt(HalfPastOneInBaku).Create(
            new AdminAttendanceCreateRequest(w.WorkerId, Wednesday, Local(Wednesday, 0, 30), null, Why));
        // And a short one already over, for a night worker.
        var closed = await w.DeskAt(HalfPastOneInBaku).Create(
            new AdminAttendanceCreateRequest(w.NightWorkerId, Wednesday, Local(Wednesday, 0, 10), Local(Wednesday, 1, 20), Why));

        Assert.IsType<OkObjectResult>(open);
        Assert.IsType<OkObjectResult>(closed);
        var rows = w.Db.AttendanceRecords.AsNoTracking().Where(r => r.AttendanceDate == Wednesday).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.EmployeeId == w.WorkerId && r.CheckInAtUtc == Local(Wednesday, 0, 30) && r.CheckOutAtUtc == null);
        Assert.Equal(2, w.Audit().Count(a => a.Reason!.Contains($"created {Date(Wednesday)}")));
    }

    [Fact]
    public async Task Tomorrow_is_still_the_future_and_today_does_not_begin_before_midnight_in_baku()
    {
        using var w = new World();

        // At 01:30 on Wednesday in Baku, Thursday has not begun.
        var thursday = Wednesday.AddDays(1);
        Assert.Equal("DateInFuture", Error(await w.DeskAt(HalfPastOneInBaku).Create(
            new AdminAttendanceCreateRequest(w.WorkerId, thursday, Local(Wednesday, 0, 30), null, Why))));
        // At 23:59 on Tuesday in Baku, Wednesday has not begun either.
        Assert.Equal("DateInFuture", Error(await w.DeskAt(Local(Wednesday.AddDays(-1), 23, 59)).Create(
            new AdminAttendanceCreateRequest(w.WorkerId, Wednesday, Local(Wednesday.AddDays(-1), 23, 0), null, Why))));
        // And the day that has begun takes no time that has not come yet.
        Refused(await w.DeskAt(HalfPastOneInBaku).Create(
                new AdminAttendanceCreateRequest(w.WorkerId, Wednesday, Local(Wednesday, 0, 30), Local(Wednesday, 3, 0), Why)),
            ManualTimeRules.CheckOutInFuture);

        Assert.Empty(w.Db.AttendanceRecords.AsNoTracking().ToList());
        Assert.Empty(w.Audit());
    }

    // ─────────────────────────── a voided day restored (08.12.2026) ───────────────────────────

    [Fact]
    public async Task A_voided_day_is_not_restored_into_a_day_nobody_could_have_worked()
    {
        using var w = new World();
        // A legacy 72-hour row, voided because it was wrong.
        var long72 = w.Voided(w.WorkerId, D.AddDays(-4), Local(D.AddDays(-4), 9), Local(D.AddDays(-4), 9).AddHours(72));
        // A check-in typed onto the day before, voided.
        var offDay = w.Voided(w.WorkerId, D.AddDays(-6), Local(D.AddDays(-8), 9), Local(D.AddDays(-8), 18));
        // A night voided, and the next morning since written by hand: restored, both would be paid for 07:00–08:00.
        var night = w.Voided(w.WorkerId, D, Local(D, 20), Local(D.AddDays(1), 8));
        w.Record(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 7), Local(D.AddDays(1), 16));
        // A day that already holds 14 hours: restoring 15 more of the same day is a 29-hour day.
        w.Record(w.WorkerId, D.AddDays(-2), Local(D.AddDays(-3), 13), Local(D.AddDays(-2), 3));
        var tooMuch = w.Voided(w.WorkerId, D.AddDays(-2), Local(D.AddDays(-2), 3), Local(D.AddDays(-2), 18));

        Refused(await w.Desk().Unvoid(long72.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.SpanTooLong);
        Refused(await w.Desk().Unvoid(offDay.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.CheckInOutsideDay);
        Refused(await w.Desk().Unvoid(night.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.OverlapsAnotherRecord);
        Refused(await w.Desk().Unvoid(tooMuch.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.DayTooLong);

        // Refused, nothing changed: each stays voided, and no line says otherwise.
        foreach (var id in new[] { long72.Id, offDay.Id, night.Id, tooMuch.Id })
            Assert.NotNull(w.Row(id).VoidedAtUtc);
        Assert.Empty(w.Audit());
    }

    [Fact]
    public async Task A_voided_open_day_is_restored_only_where_the_next_scan_could_not_close_it_over_another()
    {
        using var w = new World();
        // Open, voided; the next day since written by hand. Restored open, a scan could close it at noon the next day —
        // over 07:00–12:00 of that day's work. Weighed as an undone check-out is, but it counted for nothing before.
        var open = w.Voided(w.WorkerId, D, Local(D, 8), null);
        w.Record(w.WorkerId, D.AddDays(1), Local(D.AddDays(1), 7), Local(D.AddDays(1), 16));
        // Open, voided, its check-in before its own date: restored open, the next scan would pay from the day before.
        var early = w.Voided(w.NightWorkerId, D.AddDays(-3), Local(D.AddDays(-4), 22), null);

        Refused(await w.Desk().Unvoid(open.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.OverlapsAnotherRecord);
        Refused(await w.Desk().Unvoid(early.Id, new AttendanceCorrectionRequest(Why)), ManualTimeRules.CheckInOutsideDay);
        Assert.NotNull(w.Row(open.Id).VoidedAtUtc);
        Assert.NotNull(w.Row(early.Id).VoidedAtUtc);
        Assert.Empty(w.Audit());
    }

    [Fact]
    public async Task A_lawful_day_is_restored_as_it_was_and_the_line_says_which_hours_came_back()
    {
        using var w = new World();
        var night = w.Voided(w.NightWorkerId, D, Local(D, 20), Local(D.AddDays(1), 8));
        var duty = w.Voided(w.DutyWorkerId, D, Local(D, 7, 45), Local(D.AddDays(1), 8, 10));
        var open = w.Voided(w.WorkerId, D.AddDays(-2), Local(D.AddDays(-2), 9), null);

        Assert.IsType<OkObjectResult>(await w.Desk().Unvoid(night.Id, new AttendanceCorrectionRequest(Why)));
        Assert.IsType<OkObjectResult>(await w.Desk().Unvoid(duty.Id, new AttendanceCorrectionRequest(Why)));
        Assert.IsType<OkObjectResult>(await w.Desk().Unvoid(open.Id, new AttendanceCorrectionRequest(Why)));

        Assert.Equal((null, Local(D, 20), Local(D.AddDays(1), 8)),
            (w.Row(night.Id).VoidedAtUtc, w.Row(night.Id).CheckInAtUtc, w.Row(night.Id).CheckOutAtUtc));
        Assert.Null(w.Row(duty.Id).VoidedAtUtc);
        Assert.Null(w.Row(open.Id).VoidedAtUtc);
        var line = Assert.Single(w.Audit(), a => a.Reason!.Contains($"Void reversed by {w.AdminId}") && a.EmployeeId == w.NightWorkerId);
        Assert.Contains($"{Date(D)}, {Stamp(Local(D, 20))}–{Stamp(Local(D.AddDays(1), 8))} UTC (12:00 saat)", line.Reason);
        Assert.Contains("ləğvin səbəbi: Giriş şəkli saxtadır", line.Reason);
        Assert.Contains($"Səbəb: {Why}", line.Reason);
        Assert.Contains(w.Audit(), a => a.EmployeeId == w.DutyWorkerId && a.Reason!.Contains("(24:25 saat)"));
    }

    // ─────────────────────────── a change that waited too long for the person's lock ───────────────────────────

    [Fact]
    public void A_change_that_gave_up_waiting_for_the_persons_lock_is_answered_person_busy_and_nothing_else_is()
    {
        static ExceptionContext ContextFor(Exception e) =>
            new(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>())
            { Exception = e };
        var filter = new AttendanceQR.Api.PersonBusyRefusalAttribute();

        foreach (var busy in new Exception[]
                 {
                     new AttendanceQR.Api.ScanBusyException(),
                     new DbUpdateException("row lock", new PostgresException("lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable)),
                 })
        {
            var context = ContextFor(busy);
            filter.OnException(context);
            Assert.True(context.ExceptionHandled);
            var conflict = Assert.IsType<ConflictObjectResult>(context.Result);
            Assert.Equal(AttendanceQR.Api.ManualTimeGuard.PersonBusy, Error(conflict));
        }

        var other = ContextFor(new DbUpdateException("unique", new PostgresException("dup", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)));
        filter.OnException(other);
        Assert.False(other.ExceptionHandled);
        Assert.Null(other.Result);
    }

    // ─────────────────────────── stubs ───────────────────────────

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class NoPush : IPushNotifier
    {
        public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> ids, string t, string b, string? u, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string p, DateTime o, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }
}
