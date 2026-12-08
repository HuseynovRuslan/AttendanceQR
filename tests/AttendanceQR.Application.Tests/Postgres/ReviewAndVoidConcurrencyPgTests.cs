using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The owner's items 1–3 of 08.12.2026 under requests that arrive at the same moment, on a real PostgreSQL: each request
/// on a context — a connection — of its own, released together. What only a real database decides: the person's advisory
/// lock that serialises a scan with a hand-written change, the foreign key that used to cascade a claim away, and the
/// ledger's unique id.
/// </summary>
public class ReviewAndVoidConcurrencyPgTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    /// <summary>Two (or more) requests released at the same moment — none starts before all are ready.</summary>
    private static async Task<T[]> TogetherAsync<T>(params Func<Task<T>>[] requests)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = requests.Select(r => Task.Run(async () => { await gate.Task; return await r(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(running);
    }

    private static async Task<Guid> AddAdminAsync(PgScanRig rig)
    {
        var id = Guid.NewGuid();
        await using var db = rig.Db();
        db.Employees.Add(new Employee
        {
            Id = id, TenantId = PgScanRig.TenantId, FullName = "Admin", Email = $"{id:N}@t.local", LocationId = rig.LocationId,
            Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task PutOnScheduleAsync(PgScanRig rig, Schedule schedule)
    {
        await using var db = rig.Db();
        db.Schedules.Add(schedule);
        (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = schedule.Id;
        await db.SaveChangesAsync();
    }

    private static AdminAttendanceController Desk(AppDbContext db, Guid adminId, DateTime nowUtc) =>
        new(db, new NoSummary(), new NoFaceQueue(), new NoPhotos(), NullLogger<AdminAttendanceController>.Instance,
            new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(nowUtc))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", adminId.ToString()), new Claim("role", "Admin")], "test")),
                },
            },
        };

    private static MissedCheckoutController OwnClaim(AppDbContext db, Guid employeeId) =>
        new(db, new AppOptions { TimeZone = "Asia/Baku" })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", employeeId.ToString())], "test")),
                },
            },
        };

    // ─── item 1: the evening scan parks the morning while the person files the claim for it ────────────────────────

    [PgFact]
    public async Task A_claim_filed_while_the_evening_scan_parks_its_morning_is_never_lost_and_never_a_server_error()
    {
        // With the old deletion this race lost the claim either way: deleted with the morning by the cascade, or refused by
        // the foreign key (23503 — a 500) when the insert came after the delete. Several rounds, so both orders occur.
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku)).AddDays(-2);
        if (day.DayOfWeek == DayOfWeek.Sunday)
            day = day.AddDays(-1);

        for (var round = 0; round < 4; round++)
        {
            await using var rig = await PgScanRig.CreateAsync();
            await PutOnScheduleAsync(rig, new Schedule
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Gecə növbəsi",
                ShiftStart = new TimeOnly(20, 0), ShiftEnd = new TimeOnly(8, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            await using (var db = rig.Db())
                Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(day, 9)).Scan(rig.Scan(Guid.NewGuid()))));
            Guid morning;
            await using (var db = rig.Db())
                morning = (await db.AttendanceRecords.SingleAsync(r => r.EmployeeId == rig.EmployeeId)).Id;
            var eveningTap = rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Utc(day, 20, 5), fingerprint: "crew-phone");

            await using var claimDb = rig.Db();
            await using var scanDb = rig.Db();
            var answers = await TogetherAsync(
                () => OwnClaim(claimDb, rig.EmployeeId).Submit(new MissedCheckoutRequestBody(morning, Utc(day, 17), "Telefonum söndü")),
                () => rig.Controller(scanDb, DateTime.UtcNow).Scan(eveningTap));

            Assert.Equal(StatusCodes.Status201Created, Assert.IsAssignableFrom<ObjectResult>(answers[0]).StatusCode);
            Assert.Equal("CheckIn", PgScanRig.Action(answers[1]));
            await using var check = rig.Db();
            var kept = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == morning);
            Assert.Equal(AttendanceReview.MorningParked, kept.ReviewReason);
            Assert.Equal(MissedCheckoutStatus.Pending,
                (await check.MissedCheckoutRequests.AsNoTracking().SingleAsync(c => c.AttendanceRecordId == morning)).Status);
            Assert.Equal(2, await check.AttendanceRecords.CountAsync(r => r.EmployeeId == rig.EmployeeId));
        }
    }

    // ─── item 3: two scans kept for a person at the same moment ──────────────────────────────────────────────────

    [PgFact]
    public async Task Two_scans_kept_for_a_person_at_once_are_both_recorded_and_one_time_is_proposed()
    {
        var day = new DateOnly(2026, 10, 6);
        await using var rig = await PgScanRig.CreateAsync();
        // A 24-hour duty from 08:00, one day on and two off, from the duty day.
        await PutOnScheduleAsync(rig, new Schedule
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Sutka",
            ShiftStart = new TimeOnly(8, 0), ShiftEnd = new TimeOnly(7, 59), LateThresholdMinutes = 15, WorkDaysMask = 127,
            WorkCycleDays = 3, WorkCycleOnDays = 1, WorkCycleAnchor = day,
            CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        Guid duty;
        await using (var db = rig.Db())
        {
            var record = new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                AttendanceDate = day, CheckInAtUtc = Utc(day, 7, 45), Status = AttendanceStatus.OnTime,
            };
            db.AttendanceRecords.Add(record);
            await db.SaveChangesAsync();
            duty = record.Id;
        }

        // Relieved after noon, past the handover margin — and tapped twice, on two phones, at once.
        await using var first = rig.Db();
        await using var second = rig.Db();
        var answers = await TogetherAsync(
            () => rig.Controller(first, Utc(day.AddDays(1), 12, 30)).Scan(rig.Scan(Guid.NewGuid())),
            () => rig.Controller(second, Utc(day.AddDays(1), 12, 31)).Scan(rig.Scan(Guid.NewGuid())));

        // Both recorded and answered — neither refused, neither a server error.
        Assert.All(answers, a => Assert.Equal(AttendanceReview.CheckOutDeferred, PgScanRig.Action(a)));
        await using var check = rig.Db();
        var kept = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.EmployeeId);
        Assert.Equal(duty, kept.Id);
        Assert.Null(kept.CheckOutAtUtc);
        Assert.Contains(kept.ProposedCheckOutAtUtc, new DateTime?[] { Utc(day.AddDays(1), 12, 30), Utc(day.AddDays(1), 12, 31) });
        Assert.Equal(2, await check.ProcessedScans.CountAsync(p => p.EmployeeId == rig.EmployeeId
                                                                  && p.RecordedAction == AttendanceReview.CheckOutDeferred));
        Assert.Equal(2, await check.AuditLogs.CountAsync(a => a.EmployeeId == rig.EmployeeId
                                                              && a.EventType == AuditEventType.CheckOutDeferred));
    }

    // ─── item 2: a void and an undone check-out of the same record at once ───────────────────────────────────────

    [PgFact]
    public async Task A_void_and_an_undone_check_out_at_once_never_leave_a_voided_open_record()
    {
        // The state a void is refused for — a voided record left OPEN, which the next scans would close and be refused
        // after — must not come out of two admins' clicks in either order. Several rounds, so both orders occur.
        var day = new DateOnly(2026, 10, 6);
        for (var round = 0; round < 6; round++)
        {
            await using var rig = await PgScanRig.CreateAsync();
            var adminA = await AddAdminAsync(rig);
            var adminB = await AddAdminAsync(rig);
            Guid id;
            await using (var db = rig.Db())
            {
                var record = new AttendanceRecord
                {
                    Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                    AttendanceDate = day, CheckInAtUtc = Utc(day, 7), CheckOutAtUtc = Utc(day, 17), Status = AttendanceStatus.OnTime,
                };
                db.AttendanceRecords.Add(record);
                await db.SaveChangesAsync();
                id = record.Id;
            }

            var next = Utc(day.AddDays(1), 10);
            await using var voidDb = rig.Db();
            await using var clearDb = rig.Db();
            var answers = await TogetherAsync(
                () => Desk(voidDb, adminA, next).VoidFraud(id, new VoidFraudRequest("Saxta şəkil", NotifyEmployee: false), new NoPush()),
                () => Desk(clearDb, adminB, next).ClearCheckOut(id, new AttendanceCorrectionRequest("Səhv çıxış")));

            var voided = answers[0] is OkObjectResult;
            var cleared = answers[1] is OkObjectResult;
            Assert.True(voided ^ cleared, $"exactly one of the two may win (void: {voided}, clear: {cleared})");
            if (voided) Assert.Equal("AlreadyVoided", PgScanRig.Error(answers[1]));
            else Assert.Equal(AdminAttendanceController.VoidOpenRecord, PgScanRig.Error(answers[0]));

            await using var check = rig.Db();
            var row = await check.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == id);
            Assert.False(row.VoidedAtUtc is not null && row.CheckOutAtUtc is null, "a voided record was left open");
        }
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

    private sealed class NoFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class NoPhotos : IPhotoStorageService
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
}
