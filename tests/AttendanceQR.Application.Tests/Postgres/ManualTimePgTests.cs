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
using Microsoft.EntityFrameworkCore;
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

        public AppDbContext Db()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            return Database.Context(tenant);
        }

        public AdminAttendanceController Desk(AppDbContext db) =>
            new(db, new NoSummary(), new NoQueue(), new NoPhotos(), NullLogger<AdminAttendanceController>.Instance,
                new AppOptions { TimeZone = "Asia/Baku" })
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim("sub", AdminId.ToString()),
                            new Claim("role", nameof(EmployeeRole.Admin)),
                        }, "test")),
                    },
                },
            };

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

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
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
