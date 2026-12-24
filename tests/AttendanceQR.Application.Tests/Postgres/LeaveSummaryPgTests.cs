using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Application.Tests.Leaves;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// HR Faza 0A — what a day leave filed or removed for PAST days does to the stored daily summaries, with the real
/// summary service on the real schema (LeaveRebuildDurabilityTests prove the rebuild runs to the end with a stand-in;
/// AttendanceCalculatorTests prove the type→status rule in isolation). The tabel and payroll read these rows, so this is
/// the end-to-end of «İcazə yazıldı → gün dəyişdi», and of taking it back.
/// </summary>
public class LeaveSummaryPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000001ea5d1");

    private sealed record World(Guid Admin, Guid Manager, Guid Staff, DateOnly Today);

    private static AppDbContext Context(PgDatabase pg)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return pg.Context(tenant);
    }

    /// <param name="hasWorked">Gives the person a first check-in a month ago. Someone who has never scanned is still
    /// «onboarding» (DailySummaryService): their empty days are not stored at all, rather than stored as Qayıb.</param>
    private static async Task<World> SeedAsync(PgDatabase pg, bool hasWorked = true)
    {
        var w = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), LeaveWorld.Today);
        var branch = Guid.NewGuid();
        await using var db = Context(pg);
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "leave-summary-pg", DisplayName = "T", IsActive = true });
        // Every day a working day, so «no leave and no scan» is always Qayıb (Absent).
        db.Locations.Add(new Location
        {
            Id = branch, Name = "Ofis", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
        });
        foreach (var (id, role) in new[] { (w.Admin, EmployeeRole.Admin), (w.Manager, EmployeeRole.Manager), (w.Staff, EmployeeRole.Employee) })
            db.Employees.Add(new Employee
            {
                Id = id, FullName = role.ToString(), Email = $"{id:N}@t.local", Role = role, LocationId = branch, IsActive = true,
                PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddYears(-1),
            });
        db.ManagedLocations.Add(new ManagedLocation { EmployeeId = w.Manager, LocationId = branch });
        if (hasWorked)
        {
            var first = w.Today.AddDays(-30);
            var start = TimeZoneInfo.ConvertTimeToUtc(first.ToDateTime(new TimeOnly(9, 0)), TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku"));
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                EmployeeId = w.Staff, LocationId = branch, AttendanceDate = first, CheckInAtUtc = start,
                CheckOutAtUtc = start.AddHours(9), Status = AttendanceStatus.OnTime,
            });
        }
        await db.SaveChangesAsync();
        return w;
    }

    private static ControllerContext As(Guid who, EmployeeRole role) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
        },
    };

    private static AppOptions Baku => new() { TimeZone = "Asia/Baku" };

    private static AdminLeaveController Admin(PgDatabase pg, World w) =>
        new(Context(pg), new DailySummaryService(Context(pg), Baku), Baku) { ControllerContext = As(w.Admin, EmployeeRole.Admin) };

    private static ManagerController Desk(PgDatabase pg, World w) =>
        new(Context(pg), new Hasher(), new DailySummaryService(Context(pg), Baku), Baku) { ControllerContext = As(w.Manager, EmployeeRole.Manager) };

    private static async Task<Dictionary<DateOnly, DailySummaryStatus>> StatusesAsync(PgDatabase pg, World w)
    {
        await using var db = Context(pg);
        return await db.DailySummaries.AsNoTracking().Where(s => s.EmployeeId == w.Staff)
            .ToDictionaryAsync(s => s.SummaryDate, s => s.Status);
    }

    private static LeaveRecordRequest Request(Guid who, DateOnly from, DateOnly to, LeaveType type) => new(who, from, to, type, null);

    [PgFact]
    public async Task A_past_leave_turns_its_days_into_leave_and_removing_it_turns_them_back_into_absence()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var (from, to) = (w.Today.AddDays(-5), w.Today.AddDays(-3));

        var filed = await Admin(pg, w).Create(Request(w.Staff, from, to, LeaveType.Sick));
        Assert.Equal(200, Http.Status(filed));
        var during = await StatusesAsync(pg, w);
        Assert.All(new[] { from, from.AddDays(1), to }, d => Assert.Equal(DailySummaryStatus.OnLeave, during[d]));

        var id = Http.Body(filed).GetProperty("created")[0].GetProperty("id").GetGuid();
        Assert.Equal(200, Http.Status(await Admin(pg, w).Delete(id)));
        var after = await StatusesAsync(pg, w);
        Assert.All(new[] { from, from.AddDays(1), to }, d => Assert.Equal(DailySummaryStatus.Absent, after[d]));
    }

    [PgFact]
    public async Task For_someone_who_has_never_scanned_the_leave_is_stored_and_removing_it_removes_the_days()
    {
        // The onboarding rule gives way to a leave (it is somebody's decision), and takes the days back when it goes:
        // no row at all, not Qayıb — the same as any day before the person's first scan.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg, hasWorked: false);
        var day = w.Today.AddDays(-4);

        var filed = await Admin(pg, w).Create(Request(w.Staff, day, day, LeaveType.Vacation));
        Assert.Equal(DailySummaryStatus.OnLeave, (await StatusesAsync(pg, w))[day]);

        Assert.Equal(200, Http.Status(await Admin(pg, w).Delete(Http.Body(filed).GetProperty("created")[0].GetProperty("id").GetGuid())));
        Assert.False((await StatusesAsync(pg, w)).ContainsKey(day));
    }

    [PgTheory]
    [InlineData(LeaveType.Vacation, DailySummaryStatus.OnLeave)]
    [InlineData(LeaveType.Sick, DailySummaryStatus.OnLeave)]
    [InlineData(LeaveType.Unpaid, DailySummaryStatus.OnLeave)]
    [InlineData(LeaveType.BusinessTrip, DailySummaryStatus.OnLeave)]
    [InlineData(LeaveType.Permission, DailySummaryStatus.Permission)]
    [InlineData(LeaveType.Rest, DailySummaryStatus.DayOff)]
    public async Task Each_type_filed_from_the_desk_is_stored_as_its_status(LeaveType type, DailySummaryStatus expected)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(-2);

        Assert.Equal(200, Http.Status(await Admin(pg, w).Create(Request(w.Staff, day, day, type))));

        Assert.Equal(expected, (await StatusesAsync(pg, w))[day]);
    }

    [PgFact]
    public async Task G3_an_undefined_type_is_refused_at_the_desk_and_one_stored_before_the_check_still_counts_as_leave()
    {
        // Before 0D a 99 filed from the desk was stored and its day counted as leave (this theory had that case). Now the
        // desk refuses it and the day stays as it was. A row stored before the check is left as it is — nothing changes
        // or removes such rows on its own (owner, 24.12.2026) — and its day still counts as leave when rebuilt.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var (refusedDay, storedDay) = (w.Today.AddDays(-2), w.Today.AddDays(-3));

        var refused = await Admin(pg, w).Create(Request(w.Staff, refusedDay, refusedDay, (LeaveType)99));
        Assert.Equal((400, "LeaveTypeInvalid"), (Http.Status(refused), Http.Error(refused)));
        await using (var db = Context(pg))
        {
            Assert.Empty(await db.LeaveRecords.AsNoTracking().ToListAsync());
            db.LeaveRecords.Add(new LeaveRecord
            {
                EmployeeId = w.Staff, FromDate = storedDay, ToDate = storedDay, Type = (LeaveType)99, CreatedByEmployeeId = w.Admin,
            });
            await db.SaveChangesAsync();
        }
        await new DailySummaryService(Context(pg), Baku).GenerateForDateAsync(storedDay);
        await new DailySummaryService(Context(pg), Baku).GenerateForDateAsync(refusedDay);

        var statuses = await StatusesAsync(pg, w);
        Assert.Equal(DailySummaryStatus.OnLeave, statuses[storedDay]);
        Assert.Equal(DailySummaryStatus.Absent, statuses[refusedDay]);
    }

    [PgFact]
    public async Task A_managers_past_leave_and_its_removal_reach_the_stored_days_the_same_way()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(-4);

        var filed = await Desk(pg, w).CreateLeave(Request(w.Staff, day, day, LeaveType.Permission));
        Assert.Equal(DailySummaryStatus.Permission, (await StatusesAsync(pg, w))[day]);

        var id = Http.Body(filed).GetProperty("created")[0].GetProperty("id").GetGuid();
        Assert.Equal(200, Http.Status(await Desk(pg, w).DeleteLeave(id)));
        Assert.Equal(DailySummaryStatus.Absent, (await StatusesAsync(pg, w))[day]);
    }

    [PgFact]
    public async Task A_day_the_person_actually_worked_keeps_its_scan_status_under_a_leave()
    {
        // A leave filed over a day with a check-in does not turn the worked day into leave: the scan decides.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(-3);
        await using (var db = Context(pg))
        {
            var branch = await db.Employees.Where(e => e.Id == w.Staff).Select(e => e.LocationId).SingleAsync();
            var start = TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(9, 0)), TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku"));
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                EmployeeId = w.Staff, LocationId = branch, AttendanceDate = day, CheckInAtUtc = start,
                CheckOutAtUtc = start.AddHours(9), Status = AttendanceStatus.OnTime,
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(200, Http.Status(await Admin(pg, w).Create(Request(w.Staff, day, day, LeaveType.Vacation))));

        Assert.NotEqual(DailySummaryStatus.OnLeave, (await StatusesAsync(pg, w))[day]);
        Assert.NotEqual(DailySummaryStatus.Absent, (await StatusesAsync(pg, w))[day]);
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }
}
