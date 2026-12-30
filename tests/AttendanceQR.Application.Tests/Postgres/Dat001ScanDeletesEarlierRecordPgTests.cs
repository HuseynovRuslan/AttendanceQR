using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// KNOWN ISSUE, NOT fixed here — the finding docs/dat-001-skan-qeydi-silir.md (DAT-001, the owner's item 4 of 08.12.2026),
/// over a real PostgreSQL. Dat001ScanDeletesEarlierRecordFindingTests shows the scan deleting an open morning; what only the
/// real database shows is what goes with it: the person's own «çıxışı unutdum» for that morning, waiting for an admin, is
/// deleted by the foreign key's cascade (MissedCheckoutRequestConfiguration) — the claim that would have paid the morning
/// is gone before anybody saw it.
///
/// A claim is taken only for a past day (MissedCheckoutController, «NotPastDay»), and a live evening scan deletes the morning
/// that same evening — before any claim for it can exist. The two meet when the evening scan reaches the server late: tapped
/// offline and held in a phone's queue (here a crew phone, which several workers take turns at), and sent only after the
/// worker has filed the claim from their own phone. The server files a replayed tap by the phone's clock, up to 30 days back
/// (AttendanceController.OfflineTrustWindowHours), so it lands on the morning's day and deletes the morning there.
/// Pinned as it is TODAY; the fix will turn this red on purpose.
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

    [PgFact]
    public async Task Known_issue_the_waiting_forgotten_check_out_of_the_deleted_morning_is_deleted_with_it()
    {
        // The claim endpoint and the replay both read the real clock, so the day is two days back: a past day for the claim,
        // well inside the 30 days a phone's clock is trusted for. Never a Sunday, which the rig's branch does not work.
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku)).AddDays(-2);
        if (day.DayOfWeek == DayOfWeek.Sunday)
            day = day.AddDays(-1);

        await using var rig = await PgScanRig.CreateAsync();
        // The first employee works nights: 20:00–08:00, every day.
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

        // 09:00, no night before: in — a day shift covered, nobody put it on the plan. Out at 17:00 without a scan.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(day, 9)).Scan(rig.Scan(Guid.NewGuid()))));
        Guid morning;
        await using (var db = rig.Db())
            morning = (await db.AttendanceRecords.SingleAsync(r => r.EmployeeId == rig.EmployeeId)).Id;

        // 20:05: in for the night — on the crew phone, with no signal at the site. The tap waits in that phone's queue.
        var eveningTap = rig.Scan(Guid.NewGuid(), offline: true, takenUtc: Utc(day, 20, 5), fingerprint: "crew-phone");

        // Later, from their own phone, the worker asks for the 17:00 they forgot — through the real endpoint, which takes it
        // for a past day only. It waits for an admin.
        await using (var db = rig.Db())
        {
            var filed = await OwnClaim(db, rig.EmployeeId).Submit(new MissedCheckoutRequestBody(morning, Utc(day, 17), "Telefonum söndü"));
            Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(filed).StatusCode);
        }
        await using (var db = rig.Db())
            Assert.Equal(MissedCheckoutStatus.Pending, (await db.MissedCheckoutRequests.SingleAsync(c => c.AttendanceRecordId == morning)).Status);

        // Then the crew phone finds a signal and sends the queued tap. The server files it by the phone's clock: 20:05, the
        // morning's day.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, DateTime.UtcNow).Scan(eveningTap)));

        await using (var db = rig.Db())
        {
            // TODAY: the morning is deleted, and its waiting claim with it — nothing is left to pay 09:00–17:00 from.
            Assert.False(await db.AttendanceRecords.AnyAsync(r => r.Id == morning));
            Assert.False(await db.MissedCheckoutRequests.AnyAsync(c => c.EmployeeId == rig.EmployeeId));
            var only = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.EmployeeId);
            Assert.Equal((day, Utc(day, 20, 5), (DateTime?)null), (only.AttendanceDate, only.CheckInAtUtc!.Value, only.CheckOutAtUtc));
            // The one line about it names neither the record nor its times.
            Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EmployeeId == rig.EmployeeId && a.Reason == "StrayMorningReplaced"));
        }
    }
}
