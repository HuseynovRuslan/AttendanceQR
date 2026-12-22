using System.Globalization;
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
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// DAT-001 over a real PostgreSQL (Dat001AdminEditUnboundedSpanReproTests has the same paths in memory). What only the
/// real database answers: that the guard's queries — the person's neighbouring rows by date, with the record being
/// changed left out (a nullable parameter), voided rows left out, and the day's field visits by status — translate and
/// return what they should; that a refused edit leaves the stored day and the audit exactly as they were; and that a
/// time sent with an offset is stored as the instant it names (Npgsql refuses a non-UTC DateTime for timestamptz, which
/// made such an edit a 500 before the times were normalised).
///
/// And what no in-memory store can show at all (the owner's items of 08.12.2026): that two hand-written changes of the same
/// person made at the same moment — a double-click, two admins, a change typed while the person's scan is being saved —
/// are judged one after the other, under the lock a scan takes (ManualTimeGuard.LockPersonAsync), and so can no longer
/// leave the day with two stretches over one another; that a day is written between 00:00 and 04:00 in Baku; and that a
/// voided record is restored only where typing its times would be allowed.
/// </summary>
public class ManualTimePgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000d4002");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private static readonly DateOnly D = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);
    private const string Why = "Çıxış vurmağı unudub";

    private static DateTime Local(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(hour, minute)), DateTimeKind.Unspecified), Baku);

    private sealed class Rig : IAsyncDisposable
    {
        public PgDatabase Database { get; private init; } = null!;
        public Guid AdminId { get; } = Guid.NewGuid();
        public Guid WorkerId { get; } = Guid.NewGuid();
        public Guid LocationId { get; } = Guid.NewGuid();

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig { Database = await PgDatabase.CreateAsync() };
            await using var db = rig.Db();
            db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            db.Locations.Add(new Location
            {
                Id = rig.LocationId, TenantId = TenantId, Name = "Mərkəz", Latitude = 40.4093, Longitude = 49.8671,
                RadiusMeters = 150, ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
                WorkDaysMask = 127, // every day a working day: nothing here may depend on which weekday the run falls on
            });
            foreach (var (id, name, role) in new[] { (rig.AdminId, "Admin", EmployeeRole.Admin), (rig.WorkerId, "İşçi", EmployeeRole.Employee) })
                db.Employees.Add(new Employee
                {
                    Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@t.local", LocationId = rig.LocationId,
                    Role = role, IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
                });
            await db.SaveChangesAsync();
            return rig;
        }

        public AppDbContext Db(params IInterceptor[] interceptors)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            return Database.Context(tenant, interceptors);
        }

        /// <summary>The admin's attendance desk; its clock pinned at <paramref name="nowUtc"/> where given.</summary>
        public AdminAttendanceController Desk(AppDbContext db, DateTime? nowUtc = null) =>
            new(db, new NoSummary(), new NoQueue(), new NoPhotos(), NullLogger<AdminAttendanceController>.Instance,
                new AppOptions { TimeZone = "Asia/Baku" }, nowUtc is DateTime now ? new FixedClock(now) : null)
            { ControllerContext = AsAdmin() };

        /// <summary>The admin's desk for forgotten check-outs.</summary>
        public AdminMissedCheckoutController MissedDesk(AppDbContext db) =>
            new(db, new NoSummary(), new AppOptions { TimeZone = "Asia/Baku" }) { ControllerContext = AsAdmin() };

        /// <summary>Field visits: the admin's force-checkout, or — <paramref name="asWorker"/> — the worker's own app.</summary>
        public FieldVisitController Field(AppDbContext db, bool asWorker = false) =>
            new(db, new NoPhotos(), new NoPush(), new AppOptions { TimeZone = "Asia/Baku" }, new NoSummary(),
                NullLogger<FieldVisitController>.Instance)
            { ControllerContext = asWorker ? AsWorker() : AsAdmin() };

        private ControllerContext AsWorker() => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim("sub", WorkerId.ToString()),
                    new Claim("role", nameof(EmployeeRole.Employee)),
                }, "test")),
            },
        };

        /// <summary>The worker on a field visit since <paramref name="checkIn"/>, not checked out.</summary>
        public async Task<Guid> OpenVisitAsync(DateOnly date, DateTime checkIn)
        {
            await using var db = Db();
            var visit = new FieldVisit
            {
                TenantId = TenantId, EmployeeId = WorkerId, VisitDate = date, Status = FieldVisitStatus.CheckedIn,
                CheckInAtUtc = checkIn, TargetLabel = "Obyekt",
            };
            db.FieldVisits.Add(visit);
            await db.SaveChangesAsync();
            return visit.Id;
        }

        /// <summary>
        /// A write of the person's that closes <paramref name="recordId"/> at <paramref name="checkOut"/> — their own scan,
        /// or another admin's — under the person's lock, and not committed until the caller commits it: whatever else
        /// writes the person's days meanwhile has to wait for it.
        /// </summary>
        public async Task<ScanUnitOfWork> ClosingAsync(AppDbContext db, Guid recordId, DateTime checkOut)
        {
            var work = await ScanUnitOfWork.BeginAsync(db, WorkerId, CancellationToken.None);
            var row = await db.AttendanceRecords.SingleAsync(r => r.Id == recordId);
            row.CheckOutAtUtc = checkOut;
            row.Status = AttendanceStatus.OnTime;
            await db.SaveChangesAsync();
            return work;
        }

        /// <summary>Like <see cref="ClosingAsync"/>, a write of the person's not yet committed: a new stretch of theirs.</summary>
        public async Task<ScanUnitOfWork> WritingAsync(AppDbContext db, DateOnly date, DateTime checkIn, DateTime checkOut)
        {
            var work = await ScanUnitOfWork.BeginAsync(db, WorkerId, CancellationToken.None);
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = WorkerId, LocationId = LocationId, AttendanceDate = date,
                CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut, Status = AttendanceStatus.OnTime,
            });
            await db.SaveChangesAsync();
            return work;
        }

        private ControllerContext AsAdmin() => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim("sub", AdminId.ToString()),
                    new Claim("role", nameof(EmployeeRole.Admin)),
                }, "test")),
            },
        };

        /// <summary>A record voided as «Ləğv et» leaves it.</summary>
        public async Task<Guid> VoidedAsync(DateOnly date, DateTime checkIn, DateTime? checkOut)
        {
            var id = await RecordAsync(date, checkIn, checkOut, voidedAt: DateTime.UtcNow);
            await using var db = Db();
            var r = await db.AttendanceRecords.SingleAsync(x => x.Id == id);
            r.VoidedByEmployeeId = AdminId;
            r.VoidReason = "Giriş şəkli saxtadır";
            await db.SaveChangesAsync();
            return id;
        }

        /// <summary>The worker's «çıxışı unutdum» for <paramref name="recordId"/>, waiting for a decision.</summary>
        public async Task<Guid> ClaimAsync(Guid recordId, DateOnly date, DateTime checkOut)
        {
            await using var db = Db();
            var claim = new MissedCheckoutRequest
            {
                TenantId = TenantId, EmployeeId = WorkerId, AttendanceRecordId = recordId, AttendanceDate = date,
                RequestedCheckOutAtUtc = checkOut, Reason = "Telefonum söndü", Status = MissedCheckoutStatus.Pending,
                RequestedAtUtc = DateTime.UtcNow,
            };
            db.MissedCheckoutRequests.Add(claim);
            await db.SaveChangesAsync();
            return claim.Id;
        }

        /// <summary>
        /// Waits until <paramref name="count"/> transactions of this test's database are queued for an advisory lock — a
        /// person's (ScanUnitOfWork, ManualTimeGuard.LockPersonAsync) — and fails after ten seconds. Counted from
        /// PostgreSQL itself (pg_locks), so a change that does not wait for the person is caught, not waited out.
        /// </summary>
        public async Task UntilWaitingForThePersonAsync(int count = 1)
        {
            await using var db = Db();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                var waiting = await db.Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted "
                    + "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())").SingleAsync();
                if (waiting >= count)
                    return;
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"{waiting} of {count} writes are waiting for the person's lock after ten seconds.");
                await Task.Delay(50);
            }
        }

        public async Task<Guid> RecordAsync(DateOnly date, DateTime checkIn, DateTime? checkOut, DateTime? voidedAt = null)
        {
            await using var db = Db();
            var record = new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = WorkerId, LocationId = LocationId, AttendanceDate = date,
                CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut, VoidedAtUtc = voidedAt,
                Status = checkOut is null ? AttendanceStatus.Incomplete : AttendanceStatus.OnTime,
            };
            db.AttendanceRecords.Add(record);
            await db.SaveChangesAsync();
            return record.Id;
        }

        public async Task VisitAsync(DateOnly date, DateTime checkIn, DateTime checkOut, FieldVisitStatus status)
        {
            await using var db = Db();
            db.FieldVisits.Add(new FieldVisit
            {
                TenantId = TenantId, EmployeeId = WorkerId, VisitDate = date, Status = status,
                CheckInAtUtc = checkIn, CheckOutAtUtc = checkOut, TargetLabel = "Obyekt",
            });
            await db.SaveChangesAsync();
        }

        public async Task<(DateTime? In, DateTime? Out)> TimesAsync(Guid id)
        {
            await using var db = Db();
            var r = await db.AttendanceRecords.AsNoTracking().SingleAsync(x => x.Id == id);
            return (r.CheckInAtUtc, r.CheckOutAtUtc);
        }

        public async Task<List<AuditLog>> AuditAsync()
        {
            await using var db = Db();
            return await db.AuditLogs.AsNoTracking().Where(a => a.EmployeeId == WorkerId).ToListAsync();
        }

        public ValueTask DisposeAsync() => Database.DisposeAsync();
    }

    private static string? Error(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("error")?.GetValue(v) as string : null;

    private static T Prop<T>(object value, string name) => (T)value.GetType().GetProperty(name)!.GetValue(value)!;

    /// <summary>A time as the audit lines spell it (SelfCorrection.Times).</summary>
    private static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// The one question «Yarat» asks before it writes a day: is there a record of this person on this date already
    /// (AdminAttendanceController.Create) — where two presses at once must not both hear «no».
    /// </summary>
    private static bool DayExistsQuery(string sql) =>
        sql.Contains("EXISTS") && sql.Contains("FROM \"AttendanceRecords\"") && sql.Contains("\"AttendanceDate\" = ");

    [PgFact]
    public async Task The_guard_reads_the_day_from_postgres_and_a_refusal_writes_nothing()
    {
        await using var rig = await Rig.CreateAsync();
        // The day D: a morning field visit, the office 09–18, an evening stretch still open — and a voided scan and a
        // cancelled visit that must count for nothing.
        await rig.VisitAsync(D, Local(D, 0, 30), Local(D, 8, 30), FieldVisitStatus.Completed);
        await rig.VisitAsync(D, Local(D, 23), Local(D.AddDays(1), 4), FieldVisitStatus.Cancelled);
        var office = await rig.RecordAsync(D, Local(D, 9), Local(D, 18));
        var evening = await rig.RecordAsync(D, Local(D, 19), null);
        await rig.RecordAsync(D, Local(D, 21, 30), Local(D, 23, 30), voidedAt: Local(D.AddDays(1), 9));

        // 120 hours.
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.SpanTooLong, Error(await rig.Desk(db).Update(office,
                new AdminAttendanceUpdateRequest(null, Local(D, 9).AddHours(120), Why))));
        // Over the open evening's check-in.
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await rig.Desk(db).Update(office,
                new AdminAttendanceUpdateRequest(null, Local(D, 20), Why))));
        // The evening to 07:00: with the office and the field morning, 29 hours of one day.
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.DayTooLong, Error(await rig.Desk(db).Update(evening,
                new AdminAttendanceUpdateRequest(null, Local(D.AddDays(1), 7), Why))));

        Assert.Equal((Local(D, 9), Local(D, 18)), await rig.TimesAsync(office));
        Assert.Equal((Local(D, 19), (DateTime?)null), await rig.TimesAsync(evening));
        Assert.Empty(await rig.AuditAsync());

        // The evening to 23:00, sent as Baku time with its offset: 21 hours in all, the voided scan and the cancelled
        // visit ignored — written, as the instant it names.
        var elevenInBaku = new DateTimeOffset(D.ToDateTime(new TimeOnly(23, 0)), TimeSpan.FromHours(4));
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db).Update(evening,
                new AdminAttendanceUpdateRequest(null, elevenInBaku.LocalDateTime, Why)));

        var (_, stored) = await rig.TimesAsync(evening);
        Assert.Equal(Local(D, 23), stored);
        Assert.Equal(DateTimeKind.Utc, stored!.Value.Kind);
        var line = Assert.Single(await rig.AuditAsync());
        Assert.Contains("(4:00 saat)", line.Reason);
    }

    [PgFact]
    public async Task A_day_created_by_hand_is_judged_against_its_neighbours_on_postgres()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.RecordAsync(D, Local(D, 9), Local(D, 18));
        var dayBefore = D.AddDays(-1);

        // A night of the day before, closed at 10:00 — an hour into the next day's office stretch.
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await rig.Desk(db).Create(
                new AdminAttendanceCreateRequest(rig.WorkerId, dayBefore, Local(dayBefore, 20), Local(D, 10), Why))));
        await using (var db = rig.Db())
            Assert.False(await db.AttendanceRecords.AnyAsync(r => r.AttendanceDate == dayBefore));

        // The same night closed at 08:00: written.
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db).Create(
                new AdminAttendanceCreateRequest(rig.WorkerId, dayBefore, Local(dayBefore, 20), Local(D, 8), Why)));
        await using (var db = rig.Db())
        {
            var created = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.AttendanceDate == dayBefore);
            Assert.Equal((Local(dayBefore, 20), Local(D, 8)), (created.CheckInAtUtc!.Value, created.CheckOutAtUtc!.Value));
        }
    }

    [PgFact]
    public async Task An_open_stretch_is_judged_up_to_now_on_postgres()
    {
        // The security review's case over the real database: a night still open, its check-in moved over the night
        // before. Nobody types its end — the morning scan closes it at any length — so it is judged when it is typed.
        await using var rig = await Rig.CreateAsync();
        var dayBefore = D.AddDays(-1);
        await rig.RecordAsync(D.AddDays(-2), Local(D.AddDays(-2), 20), Local(dayBefore, 8));
        var night = await rig.RecordAsync(dayBefore, Local(dayBefore, 20, 5), null);

        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.CheckInOutsideDay, Error(await rig.Desk(db).Update(night,
                new AdminAttendanceUpdateRequest(Local(D.AddDays(-2), 20), null, Why))));
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await rig.Desk(db).Update(night,
                new AdminAttendanceUpdateRequest(Local(dayBefore, 7), null, Why))));
        Assert.Equal((Local(dayBefore, 20, 5), (DateTime?)null), await rig.TimesAsync(night));
        Assert.Empty(await rig.AuditAsync());

        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db).Update(night,
                new AdminAttendanceUpdateRequest(Local(dayBefore, 20), null, Why)));
        Assert.Equal((Local(dayBefore, 20), (DateTime?)null), await rig.TimesAsync(night));
    }

    [PgFact]
    public async Task An_undone_check_out_and_a_stretch_typed_beside_an_open_row_are_judged_on_postgres()
    {
        // The third review's two orders over the real database: undone under the evening's block, the morning is closed
        // over the block by the day's next scan; undone first, the block typed after it ends the same way. Both refused,
        // in either order, and a refusal writes nothing.
        await using var rig = await Rig.CreateAsync();
        var block = await rig.RecordAsync(D, Local(D, 5), Local(D, 6));
        var morning = await rig.RecordAsync(D, Local(D, 7), Local(D, 11));

        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db).ClearCheckOut(morning, new AttendanceCorrectionRequest(Why)));
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await rig.Desk(db).Update(block,
                new AdminAttendanceUpdateRequest(Local(D, 22), Local(D, 23, 30), Why))));
        Assert.Equal((Local(D, 5), Local(D, 6)), await rig.TimesAsync(block));
        Assert.Single(await rig.AuditAsync()); // the undo's own line; nothing for the refusal

        // The morning's real end typed first, the block is written; undone again, the morning is refused while it stands.
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db).Update(morning, new AdminAttendanceUpdateRequest(null, Local(D, 11), Why)));
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db).Update(block,
                new AdminAttendanceUpdateRequest(Local(D, 22), Local(D, 23, 30), Why)));
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await rig.Desk(db).ClearCheckOut(morning,
                new AttendanceCorrectionRequest(Why))));
        Assert.Equal((Local(D, 7), Local(D, 11)), await rig.TimesAsync(morning));
        Assert.Equal((Local(D, 22), Local(D, 23, 30)), await rig.TimesAsync(block));
        Assert.Equal(3, (await rig.AuditAsync()).Count);
    }

    // ─────────────────────────── the owner's items of 08.12.2026 ───────────────────────────

    [PgFact]
    public async Task A_day_written_between_midnight_and_four_in_baku_is_written_on_postgres()
    {
        // Item 1: at 01:30 in Baku the UTC calendar still reads the day before, and «Yarat» refused the day that had just
        // begun as «in the future». The desk's clock pinned there: the day is written, onto its own date, under the lock.
        await using var rig = await Rig.CreateAsync();
        var halfPastOne = Local(D, 1, 30);
        Assert.Equal(D.AddDays(-1), DateOnly.FromDateTime(halfPastOne));

        // Tomorrow has not begun, and today takes no time still to come — refused, nothing written.
        await using (var db = rig.Db())
            Assert.Equal("DateInFuture", Error(await rig.Desk(db, halfPastOne).Create(
                new AdminAttendanceCreateRequest(rig.WorkerId, D.AddDays(1), Local(D, 0, 30), null, Why))));
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.CheckOutInFuture, Error(await rig.Desk(db, halfPastOne).Create(
                new AdminAttendanceCreateRequest(rig.WorkerId, D, Local(D, 0, 30), Local(D, 3), Why))));
        Assert.Empty(await rig.AuditAsync());

        // A shift from 00:30, still running, written at 01:30 for somebody whose phone died.
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db, halfPastOne).Create(
                new AdminAttendanceCreateRequest(rig.WorkerId, D, Local(D, 0, 30), null, Why)));
        // A 24-hour duty and its handover, an earlier day, from the same desk: still lawful under the lock.
        var dutyDay = D.AddDays(-3);
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db, halfPastOne).Create(
                new AdminAttendanceCreateRequest(rig.WorkerId, dutyDay, Local(dutyDay, 7, 45), Local(dutyDay.AddDays(1), 8, 10), Why)));

        await using (var db = rig.Db())
        {
            var rows = await db.AttendanceRecords.AsNoTracking().OrderBy(r => r.AttendanceDate).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal((dutyDay, Local(dutyDay, 7, 45), (DateTime?)Local(dutyDay.AddDays(1), 8, 10)),
                (rows[0].AttendanceDate, rows[0].CheckInAtUtc!.Value, rows[0].CheckOutAtUtc));
            Assert.Equal((D, Local(D, 0, 30), (DateTime?)null), (rows[1].AttendanceDate, rows[1].CheckInAtUtc!.Value, rows[1].CheckOutAtUtc));
        }
        var lines = await rig.AuditAsync();
        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, a => a.Reason!.Contains("(24:25 saat)"));
    }

    [PgFact]
    public async Task Two_presses_writing_the_same_day_at_once_write_it_once()
    {
        // Item 2: a double-click on «Yarat», or two admins writing the same forgotten day. Both requests are made to ask
        // «is the day there yet?» at the same moment: without the person's lock each heard «no» and each wrote it — the same
        // 09:00–18:00 twice, paid twice (a closed day is in no unique index). Under it, the second waits for the first and
        // finds its day.
        await using var rig = await Rig.CreateAsync();
        var meet = new RendezvousInjector(DayExistsQuery);
        var press = new AdminAttendanceCreateRequest(rig.WorkerId, D, Local(D, 9), Local(D, 18), Why);

        await using var first = rig.Db(meet);
        await using var second = rig.Db(meet);
        var answers = await Task.WhenAll(
            Task.Run(() => rig.Desk(first).Create(press)),
            Task.Run(() => rig.Desk(second).Create(press)));

        Assert.Single(answers, a => a is OkObjectResult);
        Assert.Single(answers, a => a is ConflictObjectResult && Error(a) == "RecordAlreadyExists");
        await using (var db = rig.Db())
            Assert.Equal(1, await db.AttendanceRecords.CountAsync(r => r.EmployeeId == rig.WorkerId));
        Assert.Single(await rig.AuditAsync());
        // One after the other: the second asked only once the first had written (it met nobody there).
        Assert.Equal(1, meet.Met);
    }

    [PgFact]
    public async Task Two_admins_writing_overlapping_neighbouring_days_at_once_write_only_one_of_them()
    {
        // Item 2: one admin writes the night before, 20:00 → 10:00; another, at the same moment, the day itself from 08:00.
        // Each alone is a lawful day. Without the lock each was judged on the person's days without the other — and both
        // were written: 08:00–10:00 paid twice. Under it, whichever comes second is judged with the first in the day.
        await using var rig = await Rig.CreateAsync();
        var meet = new RendezvousInjector(DayExistsQuery);
        var night = new AdminAttendanceCreateRequest(rig.WorkerId, D.AddDays(-1), Local(D.AddDays(-1), 20), Local(D, 10), Why);
        var day = new AdminAttendanceCreateRequest(rig.WorkerId, D, Local(D, 8), Local(D, 17), Why);

        await using var one = rig.Db(meet);
        await using var other = rig.Db(meet);
        var answers = await Task.WhenAll(
            Task.Run(() => rig.Desk(one).Create(night)),
            Task.Run(() => rig.Desk(other).Create(day)));

        Assert.Single(answers, a => a is OkObjectResult);
        Assert.Single(answers, a => Error(a) == ManualTimeRules.OverlapsAnotherRecord);
        await using (var db = rig.Db())
            Assert.Equal(1, await db.AttendanceRecords.CountAsync(r => r.EmployeeId == rig.WorkerId));
        Assert.Single(await rig.AuditAsync());
        Assert.Equal(1, meet.Met);
    }

    [PgFact]
    public async Task A_change_typed_while_the_persons_scan_is_being_saved_waits_for_it_and_is_judged_with_it()
    {
        // Item 2, the scan's side: the person scans in at 08:00 — saved under their lock, not yet committed (as
        // AttendanceController holds it, ScanUnitOfWork) — while an admin writes the night before, to 10:00. Judged on the
        // day without the arrival, the night was written over it. Now the change waits for the scan, and is refused.
        await using var rig = await Rig.CreateAsync();
        await using var scanDb = rig.Db();
        await using var scan = await ScanUnitOfWork.BeginAsync(scanDb, rig.WorkerId, CancellationToken.None);
        scanDb.AttendanceRecords.Add(new AttendanceRecord
        {
            TenantId = TenantId, EmployeeId = rig.WorkerId, LocationId = rig.LocationId, AttendanceDate = D,
            CheckInAtUtc = Local(D, 8), Status = AttendanceStatus.Incomplete,
        });
        await scanDb.SaveChangesAsync();

        await using var deskDb = rig.Db();
        var typing = Task.Run(() => rig.Desk(deskDb).Create(
            new AdminAttendanceCreateRequest(rig.WorkerId, D.AddDays(-1), Local(D.AddDays(-1), 20), Local(D, 10), Why)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(typing.IsCompleted);

        await scan.CommitAsync();
        Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await typing));
        await using (var db = rig.Db())
        {
            var only = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.WorkerId);
            Assert.Equal((D, Local(D, 8)), (only.AttendanceDate, only.CheckInAtUtc!.Value));
        }
        Assert.Empty(await rig.AuditAsync());
    }

    [PgFact]
    public async Task A_batch_close_waits_for_the_scan_closing_the_same_day_and_keeps_the_scans_time()
    {
        // Item 2, «Hamısını bağla»: it read the day open, and the person's own check-out scan landed before it wrote — the
        // batch then wrote the shift's 18:00 over the real 17:30. Now it waits for the scan, reads the day again, finds it
        // closed and leaves it: skipped, no line of its own.
        await using var rig = await Rig.CreateAsync();
        var open = await rig.RecordAsync(D, Local(D, 9), null);

        await using var scanDb = rig.Db();
        await using var scan = await ScanUnitOfWork.BeginAsync(scanDb, rig.WorkerId, CancellationToken.None);
        var row = await scanDb.AttendanceRecords.SingleAsync(r => r.Id == open);
        row.CheckOutAtUtc = Local(D, 17, 30);
        row.Status = AttendanceStatus.OnTime;
        await scanDb.SaveChangesAsync();

        await using var deskDb = rig.Db();
        var closing = Task.Run(() => rig.Desk(deskDb).CloseOpenDays(new CloseOpenDaysRequest([open], Why)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(closing.IsCompleted);

        await scan.CommitAsync();
        var answer = Assert.IsType<OkObjectResult>(await closing).Value!;
        Assert.Equal((0, 1), (Prop<int>(answer, "closed"), Prop<int>(answer, "skipped")));
        Assert.Equal((Local(D, 9), (DateTime?)Local(D, 17, 30)), await rig.TimesAsync(open));
        Assert.Empty(await rig.AuditAsync());

        // And with nothing in its way it still closes the day at the shift's end, with its line.
        var another = await rig.RecordAsync(D.AddDays(-1), Local(D.AddDays(-1), 9), null);
        await using (var db = rig.Db())
            Assert.Equal(1, Prop<int>(Assert.IsType<OkObjectResult>(
                await rig.Desk(db).CloseOpenDays(new CloseOpenDaysRequest([another], Why))).Value!, "closed"));
        Assert.Equal((Local(D.AddDays(-1), 9), (DateTime?)Local(D.AddDays(-1), 18)), await rig.TimesAsync(another));
        Assert.Single(await rig.AuditAsync());
    }

    [PgFact]
    public async Task A_batch_close_that_cannot_get_one_persons_lock_closes_the_others_and_counts_that_one()
    {
        // The batch commits day by day. When it gave up waiting for one person's lock (8 s), the whole request used to end
        // in 409 «PersonBusy — heç nə dəyişmədi» while the days before that person were already closed, each with its
        // line: the screen said nothing had changed. Now that person's day is left open and counted as busy, and the
        // others are closed. This test waits out the lock timeout once.
        await using var rig = await Rig.CreateAsync();
        var day = D.AddDays(-1);
        var other = Guid.NewGuid();
        Guid othersDay;
        await using (var db = rig.Db())
        {
            db.Employees.Add(new Employee
            {
                Id = other, TenantId = TenantId, FullName = "İkinci işçi", Email = $"{other:N}@t.local", LocationId = rig.LocationId,
                Role = EmployeeRole.Employee, IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
            });
            var record = new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = other, LocationId = rig.LocationId, AttendanceDate = day,
                CheckInAtUtc = Local(day, 9), Status = AttendanceStatus.Incomplete,
            };
            db.AttendanceRecords.Add(record);
            await db.SaveChangesAsync();
            othersDay = record.Id;
        }
        var busyDay = await rig.RecordAsync(day, Local(day, 9), null);

        // The worker's days are held by a write that is not committed while the batch runs.
        await using var holdDb = rig.Db();
        await using var hold = await ScanUnitOfWork.BeginAsync(holdDb, rig.WorkerId, CancellationToken.None);
        object answer;
        await using (var db = rig.Db())
            answer = Assert.IsType<OkObjectResult>(
                await rig.Desk(db).CloseOpenDays(new CloseOpenDaysRequest([busyDay, othersDay], Why))).Value!;
        await hold.CommitAsync();

        Assert.Equal((1, 1, 0), (Prop<int>(answer, "closed"), Prop<int>(answer, "busy"), Prop<int>(answer, "skipped")));
        Assert.Equal((Local(day, 9), (DateTime?)null), await rig.TimesAsync(busyDay));
        Assert.Empty(await rig.AuditAsync());
        Assert.Equal((Local(day, 9), (DateTime?)Local(day, 18)), await rig.TimesAsync(othersDay));
        await using (var db = rig.Db())
            Assert.Single(await db.AuditLogs.AsNoTracking().Where(a => a.EmployeeId == other).ToListAsync());

        // Let go, the same press closes it.
        await using (var db = rig.Db())
            Assert.Equal(1, Prop<int>(Assert.IsType<OkObjectResult>(
                await rig.Desk(db).CloseOpenDays(new CloseOpenDaysRequest([busyDay], Why))).Value!, "closed"));
        Assert.Equal((Local(day, 9), (DateTime?)Local(day, 18)), await rig.TimesAsync(busyDay));
    }

    // The review of 08.12.2026 (SF3): every path that now takes the person's lock has a race of its own here. Each starts
    // while another write of the person's is uncommitted, checks in PostgreSQL itself that it queued behind the lock
    // (UntilWaitingForThePersonAsync — a path that does not wait fails there), and is then judged on what that write
    // committed.

    [PgFact]
    public async Task An_edit_typed_while_the_persons_scan_closes_the_day_is_written_on_the_closed_day()
    {
        // The edit screen showed the day open (in at 08:00), and the admin corrected the arrival to 07:30 — while the
        // person's own scan was closing the day at 17:30. Read before the scan committed, the edit judged an open day and
        // wrote its audit line about one. Under the lock it waits, and is judged, written and audited on the closed day.
        await using var rig = await Rig.CreateAsync();
        var day = await rig.RecordAsync(D, Local(D, 8), null);

        await using var scanDb = rig.Db();
        await using var scan = await rig.ClosingAsync(scanDb, day, Local(D, 17, 30));
        await using var deskDb = rig.Db();
        var editing = Task.Run(() => rig.Desk(deskDb).Update(day, new AdminAttendanceUpdateRequest(Local(D, 7, 30), null, Why)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(editing.IsCompleted);
        await scan.CommitAsync();

        Assert.IsType<OkObjectResult>(await editing);
        Assert.Equal((Local(D, 7, 30), (DateTime?)Local(D, 17, 30)), await rig.TimesAsync(day));
        var line = Assert.Single(await rig.AuditAsync());
        Assert.Contains($"{Stamp(Local(D, 8))}–{Stamp(Local(D, 17, 30))} UTC (9:30 saat) → "
                        + $"{Stamp(Local(D, 7, 30))}–{Stamp(Local(D, 17, 30))} UTC (10:00 saat)", line.Reason);
    }

    [PgFact]
    public async Task An_undo_pressed_while_the_next_morning_is_being_written_waits_for_it_and_is_refused()
    {
        // One admin undoes the day's check-out (08:00–17:00) while another is writing the next morning, 07:00–11:00. The
        // reopened day would be closed by the next scan right over that morning; judged before the morning committed, the
        // undo saw nothing in the way. Under the lock it waits, sees the morning, and is refused — the day stays closed.
        await using var rig = await Rig.CreateAsync();
        var day = await rig.RecordAsync(D, Local(D, 8), Local(D, 17));

        await using var otherDb = rig.Db();
        await using var other = await rig.WritingAsync(otherDb, D.AddDays(1), Local(D.AddDays(1), 7), Local(D.AddDays(1), 11));
        await using var deskDb = rig.Db();
        var undoing = Task.Run(() => rig.Desk(deskDb).ClearCheckOut(day, new AttendanceCorrectionRequest(Why)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(undoing.IsCompleted);
        await other.CommitAsync();

        Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await undoing));
        Assert.Equal((Local(D, 8), (DateTime?)Local(D, 17)), await rig.TimesAsync(day));
        Assert.Empty(await rig.AuditAsync());
    }

    [PgFact]
    public async Task A_restore_pressed_while_the_real_day_is_being_written_waits_for_it_and_is_refused()
    {
        // A voided 09:00–18:00 is restored while another admin is typing the day's real hours, 10:00–12:00. Judged before
        // they committed, the restore put 09:00–18:00 back over them: the same hours twice. Under the lock it is refused.
        await using var rig = await Rig.CreateAsync();
        var voided = await rig.VoidedAsync(D, Local(D, 9), Local(D, 18));

        await using var otherDb = rig.Db();
        await using var other = await rig.WritingAsync(otherDb, D, Local(D, 10), Local(D, 12));
        await using var deskDb = rig.Db();
        var restoring = Task.Run(() => rig.Desk(deskDb).Unvoid(voided, new AttendanceCorrectionRequest(Why)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(restoring.IsCompleted);
        await other.CommitAsync();

        Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await restoring));
        await using (var db = rig.Db())
            Assert.NotNull((await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == voided)).VoidedAtUtc);
        Assert.Empty(await rig.AuditAsync());
    }

    [PgFact]
    public async Task A_self_correction_approved_while_the_persons_scan_closes_the_day_is_not_applied_over_it()
    {
        // The person asked to have the arrival made 07:30 on a day still open; while an approver approves it, the person's
        // own scan closes the day at 17:30. Read before the scan committed, the approval found the day as it was asked
        // about and applied the request over the scan. Under the lock it finds the day changed and applies nothing.
        await using var rig = await Rig.CreateAsync();
        var day = await rig.RecordAsync(D, Local(D, 8), null);
        Guid request;
        await using (var db = rig.Db())
        {
            request = SelfCorrection.Record(db, rig.WorkerId, day, D, SelfCorrection.Update, Local(D, 8), null,
                Local(D, 7, 30), null, "Saat 07:30-da gəlmişəm", awaitsApproval: true, ip: null).Id;
            await db.SaveChangesAsync();
        }
        var lines = (await rig.AuditAsync()).Count;

        await using var scanDb = rig.Db();
        await using var scan = await rig.ClosingAsync(scanDb, day, Local(D, 17, 30));
        await using var deskDb = rig.Db();
        var deciding = Task.Run(() => rig.Desk(deskDb).DecideSelfCorrection(request, new SelfCorrectionDecisionRequest(true, Why)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(deciding.IsCompleted);
        await scan.CommitAsync();

        Assert.Equal("RecordChanged", Error(await deciding));
        Assert.Equal((Local(D, 8), (DateTime?)Local(D, 17, 30)), await rig.TimesAsync(day));
        Assert.Equal(lines, (await rig.AuditAsync()).Count);
        await using (var db = rig.Db())
            Assert.False(await db.AttendanceSelfCorrections.AnyAsync(c => c.DecisionForId == request));
    }

    [PgFact]
    public async Task A_field_visit_closed_by_an_admin_while_the_persons_scan_closes_the_day_leaves_the_scans_time()
    {
        // The admin force-closes a field visit at 17:00, which closes the poster day too — while the person's own scan is
        // closing that day at 16:30. Read before the scan committed, the day was closed over it at 17:00. Under the lock
        // the visit is closed and the day, found closed, is left with the scan's time.
        await using var rig = await Rig.CreateAsync();
        var day = await rig.RecordAsync(D, Local(D, 9), null);
        var visit = await rig.OpenVisitAsync(D, Local(D, 10));

        await using var scanDb = rig.Db();
        await using var scan = await rig.ClosingAsync(scanDb, day, Local(D, 16, 30));
        await using var deskDb = rig.Db();
        var closing = Task.Run(() => rig.Field(deskDb).ForceCheckOut(visit, new ForceCheckOutRequest(Local(D, 17), Why)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(closing.IsCompleted);
        await scan.CommitAsync();

        Assert.False(Prop<bool>(Assert.IsType<OkObjectResult>(await closing).Value!, "closedAttendanceDay"));
        Assert.Equal((Local(D, 9), (DateTime?)Local(D, 16, 30)), await rig.TimesAsync(day));
        await using var db = rig.Db();
        var closed = await db.FieldVisits.AsNoTracking().SingleAsync(v => v.Id == visit);
        Assert.Equal((FieldVisitStatus.Completed, (DateTime?)Local(D, 17)), (closed.Status, closed.CheckOutAtUtc));
        Assert.DoesNotContain(await rig.AuditAsync(), a => a.Reason!.Contains($"record {day}"));
    }

    [PgFact]
    public async Task A_workers_field_check_out_while_an_admin_closes_the_day_leaves_the_admins_time()
    {
        // Review SF2: the worker's own field check-out closes their open poster day at the moment they leave — and wrote
        // it without the lock. An admin closing the same day meanwhile (17:30, with its audit line) was overwritten with
        // the departure time. Now the check-out waits, finds the day closed and leaves it; its own departure stands.
        await using var rig = await Rig.CreateAsync();
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)); // PostgreSQL keeps microseconds, not ticks
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, Baku));
        var day = await rig.RecordAsync(today, now.AddHours(-5), null);
        var visit = await rig.OpenVisitAsync(today, now.AddHours(-4));
        var adminsTime = now.AddHours(-1);

        await using var adminDb = rig.Db();
        await using var admin = await rig.ClosingAsync(adminDb, day, adminsTime);
        await using var phoneDb = rig.Db();
        var leaving = Task.Run(() => rig.Field(phoneDb, asWorker: true).CheckOut(visit, new FieldCheckOutRequest(40.4093, 49.8671)));
        await rig.UntilWaitingForThePersonAsync();
        Assert.False(leaving.IsCompleted);
        await admin.CommitAsync();

        Assert.IsType<OkObjectResult>(await leaving);
        Assert.Equal((now.AddHours(-5), (DateTime?)adminsTime), await rig.TimesAsync(day));
        await using var db = rig.Db();
        var left = await db.FieldVisits.AsNoTracking().SingleAsync(v => v.Id == visit);
        Assert.Equal(FieldVisitStatus.Completed, left.Status);
        Assert.NotNull(left.CheckOutAtUtc);
        Assert.Null((await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == day)).ClosedByFieldVisitId);
    }

    [PgFact]
    public async Task A_forgotten_check_out_approved_and_rejected_at_once_is_decided_once()
    {
        // The same race on the decision screen: one admin approves the claimed 18:00 while another rejects it. Both read
        // «gözləyir», both decided — the day closed at 18:00 under a request reading «Rədd edildi», or approved twice. Held
        // behind a write of the person's and let go together, the second finds the first's decision.
        await using var rig = await Rig.CreateAsync();
        var open = await rig.RecordAsync(D, Local(D, 9), null);
        var claim = await rig.ClaimAsync(open, D, Local(D, 18));

        await using var holdDb = rig.Db();
        await using var hold = await ScanUnitOfWork.BeginAsync(holdDb, rig.WorkerId, CancellationToken.None);
        await using var approverDb = rig.Db();
        await using var rejecterDb = rig.Db();
        var approve = Task.Run(() => rig.MissedDesk(approverDb).Approve(claim, new AttendanceCorrectionRequest(Why)));
        var reject = Task.Run(() => rig.MissedDesk(rejecterDb).Reject(claim, new AttendanceCorrectionRequest(Why)));
        await rig.UntilWaitingForThePersonAsync(2);
        await hold.CommitAsync();
        var answers = await Task.WhenAll(approve, reject);

        Assert.Single(answers, a => a is OkObjectResult);
        Assert.Single(answers, a => a is ConflictObjectResult && Error(a) == "AlreadyReviewed");
        await using var db = rig.Db();
        var decided = await db.MissedCheckoutRequests.AsNoTracking().SingleAsync(c => c.Id == claim);
        var (_, checkOut) = await rig.TimesAsync(open);
        // The request and the day say the same thing, whichever came first.
        if (decided.Status == MissedCheckoutStatus.Approved)
            Assert.Equal(Local(D, 18), checkOut);
        else
            Assert.Equal((MissedCheckoutStatus.Rejected, (DateTime?)null), (decided.Status, checkOut));
        Assert.Single(await rig.AuditAsync());
    }

    [PgFact]
    public async Task A_voided_day_is_restored_on_postgres_only_where_typing_its_times_would_be_allowed()
    {
        // Item 3: «Ləğvi geri al» puts the hours back into the day as surely as typing them — so it is held to the same rules.
        await using var rig = await Rig.CreateAsync();
        // A 72-hour row voided because it was wrong.
        var long72 = await rig.VoidedAsync(D.AddDays(-4), Local(D.AddDays(-4), 9), Local(D.AddDays(-4), 9).AddHours(72));
        // A night voided, and the next morning written since.
        var night = await rig.VoidedAsync(D, Local(D, 20), Local(D.AddDays(1), 8));
        await rig.RecordAsync(D.AddDays(1), Local(D.AddDays(1), 7), Local(D.AddDays(1), 16));
        // An open day voided, and the next day written since: restored open, the next scan could close it over that day.
        var open = await rig.VoidedAsync(D.AddDays(-2), Local(D.AddDays(-2), 8), null);
        await rig.RecordAsync(D.AddDays(-1), Local(D.AddDays(-1), 7), Local(D.AddDays(-1), 16));
        // An ordinary day voided by mistake.
        var lawful = await rig.VoidedAsync(D.AddDays(-6), Local(D.AddDays(-6), 9), Local(D.AddDays(-6), 18));

        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.SpanTooLong, Error(await rig.Desk(db).Unvoid(long72, new AttendanceCorrectionRequest(Why))));
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await rig.Desk(db).Unvoid(night, new AttendanceCorrectionRequest(Why))));
        await using (var db = rig.Db())
            Assert.Equal(ManualTimeRules.OverlapsAnotherRecord, Error(await rig.Desk(db).Unvoid(open, new AttendanceCorrectionRequest(Why))));
        await using (var db = rig.Db())
            Assert.Equal(3, await db.AttendanceRecords.CountAsync(r => r.VoidedAtUtc != null
                                                                       && (r.Id == long72 || r.Id == night || r.Id == open)));
        Assert.Empty(await rig.AuditAsync());

        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await rig.Desk(db).Unvoid(lawful, new AttendanceCorrectionRequest(Why)));
        await using (var db = rig.Db())
        {
            var restored = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == lawful);
            Assert.Null(restored.VoidedAtUtc);
            Assert.Null(restored.VoidReason);
        }
        var line = Assert.Single(await rig.AuditAsync());
        Assert.Contains($"{D.AddDays(-6):yyyy-MM-dd}, {Stamp(Local(D.AddDays(-6), 9))}–{Stamp(Local(D.AddDays(-6), 18))} UTC (9:00 saat)", line.Reason);
        Assert.Contains("ləğvin səbəbi: Giriş şəkli saxtadır", line.Reason);
    }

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
        public Task<int> NotifyEmployeesAsync(
            IReadOnlyCollection<Guid> employeeIds, string title, string body, string? url, CancellationToken ct = default) =>
            Task.FromResult(0);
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
