using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// KNOWN ISSUE, NOT fixed here — the finding docs/dat-001-skan-qeydi-silir.md (DAT-001, the owner's item 4 of 08.12.2026),
/// over a real PostgreSQL. Dat001ScanDeletesEarlierRecordFindingTests shows the scan deleting an open morning; what only the
/// real database shows is what goes with it: the person's own «çıxışı unutdum» for that morning, waiting for an admin, is
/// deleted by the foreign key's cascade (MissedCheckoutRequestConfiguration) — the claim that would have paid the morning
/// is gone before anybody saw it. Pinned as it is TODAY; the fix will turn this red on purpose.
/// </summary>
public class Dat001ScanDeletesEarlierRecordPgTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    /// <summary>Tuesday 10 November 2026.</summary>
    private static readonly DateOnly Day = new(2026, 11, 10);

    private static DateTime Utc(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    [PgFact]
    public async Task Known_issue_the_waiting_forgotten_check_out_of_the_deleted_morning_is_deleted_with_it()
    {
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

        // 09:00, no night before: in — a day shift covered, nobody put it on the plan.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(Day, 9)).Scan(rig.Scan(Guid.NewGuid()))));
        Guid morning;
        await using (var db = rig.Db())
        {
            morning = (await db.AttendanceRecords.SingleAsync(r => r.EmployeeId == rig.EmployeeId)).Id;
            // Out at 17:00 without a scan; the worker asks for it («çıxışı unutdum»), and it waits for an admin.
            db.MissedCheckoutRequests.Add(new MissedCheckoutRequest
            {
                TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, AttendanceRecordId = morning, AttendanceDate = Day,
                RequestedCheckOutAtUtc = Utc(Day, 17), Reason = "Telefonum söndü", Status = MissedCheckoutStatus.Pending,
                RequestedAtUtc = Utc(Day, 17, 30),
            });
            await db.SaveChangesAsync();
        }

        // 20:05: in for the night.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", PgScanRig.Action(await rig.Controller(db, Utc(Day, 20, 5)).Scan(rig.Scan(Guid.NewGuid()))));

        await using (var db = rig.Db())
        {
            // TODAY: the morning is deleted, and its waiting claim with it — nothing is left to pay 09:00–17:00 from.
            Assert.False(await db.AttendanceRecords.AnyAsync(r => r.Id == morning));
            Assert.False(await db.MissedCheckoutRequests.AnyAsync(c => c.EmployeeId == rig.EmployeeId));
            var only = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.EmployeeId == rig.EmployeeId);
            Assert.Equal((Day, Utc(Day, 20, 5), (DateTime?)null), (only.AttendanceDate, only.CheckInAtUtc!.Value, only.CheckOutAtUtc));
            // The one line about it names neither the record nor its times.
            Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EmployeeId == rig.EmployeeId && a.Reason == "StrayMorningReplaced"));
        }
    }
}
