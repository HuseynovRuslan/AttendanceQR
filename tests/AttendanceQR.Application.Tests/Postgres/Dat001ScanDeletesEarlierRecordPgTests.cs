using System.Security.Claims;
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
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// FIXED (integration, 08.12.2026 — the owner's item 1) — the finding docs/dat-001-skan-qeydi-silir.md, over a real
/// PostgreSQL. The evening arrival used to DELETE an open morning, and the database's cascade
/// (MissedCheckoutRequestConfiguration, ON DELETE CASCADE) took the person's own «çıxışı unutdum» for that morning with
/// it — the claim that would have paid it was gone before anybody saw it. Only a real database shows that cascade, so only
/// a real database can show it no longer fires: the morning is parked, not deleted, and the claim waits — and approving it
/// brings the morning back with the claimed end.
///
/// The two meet when the evening scan reaches the server late: tapped offline on a crew phone (several workers take turns
/// at it) and sent only after the worker filed the claim from their own phone. The server files a replayed tap by the
/// phone's clock, up to 30 days back (AttendanceController.OfflineTrustWindowHours), so it lands on the morning's day.
/// </summary>
public class Dat001ScanDeletesEarlierRecordPgTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    /// <summary>The worker's own app, asking for the time they left a day they forgot to scan out of.</summary>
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

    /// <summary>The admin deciding the claim.</summary>
    private static AdminMissedCheckoutController Desk(AppDbContext db, Guid adminId) =>
        new(db, new NoSummary(), new AppOptions { TimeZone = "Asia/Baku" })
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

    [PgFact]
    public async Task The_waiting_claim_survives_the_evening_scan_and_approving_it_brings_the_morning_back()
    {
        // The claim endpoint and the replay both read the real clock, so the day is two days back: a past day for the claim,
        // well inside the 30 days a phone's clock is trusted for. Never a Sunday, which the rig's branch does not work.
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku)).AddDays(-2);
        if (day.DayOfWeek == DayOfWeek.Sunday)
            day = day.AddDays(-1);

        await using var rig = await PgScanRig.CreateAsync();
        var adminId = Guid.NewGuid();
        // The first employee works nights: 20:00–08:00, every day. And the company's admin.
        await using (var db = rig.Db())
        {
            var night = new Schedule
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Gecə növbəsi",
                ShiftStart = new TimeOnly(20, 0), ShiftEnd = new TimeOnly(8, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            db.Schedules.Add(night);
            (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = night.Id;
            db.Employees.Add(new Employee
            {
                Id = adminId, TenantId = PgScanRig.TenantId, FullName = "Admin", Email = $"{adminId:N}@t.local",
                LocationId = rig.LocationId, Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "x",
                ActivatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        // 09:00, no night before: in — a day shift covered, nobody put it on the plan. Out at 17:00 without a scan.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(day, 9)).Scan(rig.Scan(Guid.NewGuid()))));
        Guid morning;
        await using (var db = rig.Db())
            morning = (await db.AttendanceRecords.SingleAsync(r => r.EmployeeId == rig.EmployeeId)).Id;

        // 20:05: in for the night — on the crew phone, with no signal at the site. The tap waits in that phone's queue.
        var eveningTap = rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Utc(day, 20, 5), fingerprint: "crew-phone");

        // Later, from their own phone, the worker asks for the 17:00 they forgot — through the real endpoint. It waits.
        await using (var db = rig.Db())
        {
            var filed = await OwnClaim(db, rig.EmployeeId).Submit(new MissedCheckoutRequestBody(morning, Utc(day, 17), "Telefonum söndü"));
            Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(filed).StatusCode);
        }

        // Then the crew phone finds a signal and sends the queued tap: filed by the phone's clock, 20:05 on the morning's day.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, DateTime.UtcNow).Scan(eveningTap)));

        Guid claimId;
        await using (var db = rig.Db())
        {
            // The morning is still there, parked: closed at its own check-in, a system void, waiting for review.
            var parked = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == morning);
            Assert.Equal((DateTime?)Utc(day, 9), parked.CheckOutAtUtc);
            Assert.NotNull(parked.VoidedAtUtc);
            Assert.Equal(AttendanceReview.MorningParked, parked.ReviewReason);
            // Its claim survived the evening scan — no cascade, because nothing was deleted.
            var claim = await db.MissedCheckoutRequests.AsNoTracking().SingleAsync(c => c.AttendanceRecordId == morning);
            Assert.Equal(MissedCheckoutStatus.Pending, claim.Status);
            claimId = claim.Id;
            // The night opened at its real time beside it.
            var nightRecord = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.EmployeeId && r.Id != morning);
            Assert.Equal((day, Utc(day, 20, 5), (DateTime?)null), (nightRecord.AttendanceDate, nightRecord.CheckInAtUtc!.Value, nightRecord.CheckOutAtUtc));
            // The audit line names the record.
            Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EmployeeId == rig.EmployeeId
                                                              && a.Reason!.StartsWith("StrayMorningParked|record " + morning)));
            Assert.Equal(0, await db.AuditLogs.CountAsync(a => a.Reason == "StrayMorningReplaced"));
        }

        // The admin approves the claim: the morning comes back with the claimed end, counted again, and decided.
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, adminId).Approve(claimId, new AttendanceCorrectionRequest("İşçinin sözü təsdiqləndi")));
        await using (var db = rig.Db())
        {
            var restored = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == morning);
            Assert.Null(restored.VoidedAtUtc);
            Assert.Equal((Utc(day, 9), (DateTime?)Utc(day, 17)), (restored.CheckInAtUtc!.Value, restored.CheckOutAtUtc));
            Assert.NotNull(restored.ReviewResolvedAtUtc);
            Assert.Equal(MissedCheckoutStatus.Approved,
                (await db.MissedCheckoutRequests.AsNoTracking().SingleAsync(c => c.Id == claimId)).Status);
        }
    }

    [PgFact]
    public async Task The_employee_can_still_claim_a_parked_morning_the_next_day()
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku)).AddDays(-2);
        if (day.DayOfWeek == DayOfWeek.Sunday)
            day = day.AddDays(-1);

        await using var rig = await PgScanRig.CreateAsync();
        await using (var db = rig.Db())
        {
            var night = new Schedule
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Gecə növbəsi",
                ShiftStart = new TimeOnly(20, 0), ShiftEnd = new TimeOnly(8, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            db.Schedules.Add(night);
            (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = night.Id;
            await db.SaveChangesAsync();
        }
        // Live this time: in at 09:00, the night arrival at 20:05 the same evening parks the morning.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(day, 9)).Scan(rig.Scan(Guid.NewGuid()))));
        Guid morning;
        await using (var db = rig.Db())
            morning = (await db.AttendanceRecords.SingleAsync(r => r.EmployeeId == rig.EmployeeId)).Id;
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(day, 20, 5)).Scan(rig.Scan(Guid.NewGuid()))));
        // And the night ends as nights do, at the next morning's exit.
        await using (var db = rig.Db())
            Assert.Equal("CheckOut", PgScanRig.Action(await rig.Controller(db, Utc(day.AddDays(1), 8, 5)).Scan(rig.Scan(Guid.NewGuid()))));

        // The next days, the worker's banner offers the morning — a forgotten check-out to them — and takes the claim.
        await using (var db = rig.Db())
        {
            var status = await OwnClaim(db, rig.EmployeeId).Status();
            var openDay = PgScanRig.Field(status, "openDay");
            Assert.NotNull(openDay);
            Assert.Equal(morning, openDay!.GetType().GetProperty("recordId")!.GetValue(openDay));
        }
        await using (var db = rig.Db())
        {
            var filed = await OwnClaim(db, rig.EmployeeId).Submit(new MissedCheckoutRequestBody(morning, Utc(day, 17), "Çıxışı vurmağı unutdum"));
            Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(filed).StatusCode);
        }
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }
}
