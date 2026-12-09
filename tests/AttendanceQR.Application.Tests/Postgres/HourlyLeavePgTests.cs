using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// Hourly leave on the real schema, where the in-memory store cannot answer: two overlapping requests racing (one per
/// phone, a double tap) end as one leave and one refusal; two managers deciding the same request at once end as one
/// decision; and the retry key is unique in the database, not only in the controller's check.
/// </summary>
public class HourlyLeavePgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000004d1");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    [PgFact]
    public async Task Two_overlapping_requests_racing_end_as_one_leave_and_one_refusal()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);

        for (var round = 0; round < 5; round++)
        {
            var day = w.Today.AddDays(round + 1);
            var results = await Task.WhenAll(
                Employee(pg, w).Ask(new HourlyLeaveRequestBody(day, "12:00", "14:00", "Birinci telefon")),
                Employee(pg, w).Ask(new HourlyLeaveRequestBody(day, "13:00", "15:00", "İkinci telefon")));
            Assert.Single(results, r => r is ObjectResult { StatusCode: 201 });
            Assert.Single(results, r => r is ConflictObjectResult);
        }
        await using var check = Context(pg);
        Assert.Equal(5, await check.HourlyLeaves.CountAsync());
    }

    [PgFact]
    public async Task Two_managers_deciding_the_same_request_at_once_end_as_one_decision()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var created = (ObjectResult)await Employee(pg, w).Ask(new HourlyLeaveRequestBody(w.Today, "12:00", "13:00", "Həkim"));
        var id = ((AttendanceQR.Api.HourlyLeaves.HourlyLeaveViews.View)created.Value!).Id;

        var results = await Task.WhenAll(
            Manager(pg, w, w.Manager1).Approve(id, new HourlyLeaveDecisionBody(IsPaid: true)),
            Manager(pg, w, w.Manager2).Reject(id, new HourlyLeaveDecisionBody(Note: "Olmaz")));
        Assert.Single(results, r => r is OkObjectResult);
        Assert.Single(results, r => r is ConflictObjectResult);

        await using var check = Context(pg);
        var leave = await check.HourlyLeaves.SingleAsync();
        Assert.NotEqual(HourlyLeaveStatus.Pending, leave.Status);
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.HourlyLeaveDecided));
    }

    [PgFact]
    public async Task The_retry_key_is_unique_in_the_database()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var key = Guid.NewGuid();
        await using var db = Context(pg);
        for (var i = 0; i < 2; i++)
            db.HourlyLeaves.Add(new HourlyLeave
            {
                EmployeeId = w.Employee, Date = w.Today, StartsAtUtc = At(w.Today, 12 + i), EndsAtUtc = At(w.Today, 13 + i),
                Minutes = 60, Reason = "Təkrar", RequestedByEmployeeId = w.Employee, ClientRequestId = key,
            });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [PgFact]
    public async Task The_nightly_job_writes_the_leave_minutes_on_the_real_schema()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var yesterday = w.Today.AddDays(-1);
        await using (var db = Context(pg))
        {
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                EmployeeId = w.Employee, LocationId = w.Branch, AttendanceDate = yesterday,
                CheckInAtUtc = At(yesterday, 9), CheckOutAtUtc = At(yesterday, 16),
            });
            db.HourlyLeaves.Add(new HourlyLeave
            {
                EmployeeId = w.Employee, Date = yesterday, StartsAtUtc = At(yesterday, 16), EndsAtUtc = At(yesterday, 18),
                Minutes = 120, IsPaid = false, Reason = "Ailə", Status = HourlyLeaveStatus.Approved, RequestedByEmployeeId = w.Employee,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = Context(pg))
            await new DailySummaryService(db, new AppOptions { TimeZone = "Asia/Baku" }).GenerateForDateAsync(yesterday);

        await using var check = Context(pg);
        var s = await check.DailySummaries.SingleAsync(x => x.EmployeeId == w.Employee && x.SummaryDate == yesterday);
        Assert.Equal(120, s.LeaveMinutes);
        Assert.Equal(0, s.PaidLeaveMinutes);
        Assert.Equal(120, s.UnpaidLeaveMinutes);
        Assert.Equal(0, s.EarlyLeaveMinutes);
    }

    private sealed record World(Guid Employee, Guid Manager1, Guid Manager2, Guid Branch, DateOnly Today);

    private static DateTime At(DateOnly day, int hour) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(hour, 0)), DateTimeKind.Unspecified), Baku);

    private static AppDbContext Context(PgDatabase pg)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return pg.Context(tenant);
    }

    private static async Task<World> SeedAsync(PgDatabase pg)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku));
        var branch = Guid.NewGuid();
        var (employee, m1, m2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = Context(pg);
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "hourly-pg", DisplayName = "T", IsActive = true });
        db.Locations.Add(new Location
        {
            Id = branch, Name = "Ofis", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
        });
        foreach (var (id, role, name) in new[] { (employee, EmployeeRole.Employee, "İşçi"), (m1, EmployeeRole.Manager, "Menecer 1"), (m2, EmployeeRole.Manager, "Menecer 2") })
            db.Employees.Add(new Employee
            {
                Id = id, FullName = name, Email = $"{id:N}@t.local", Role = role, LocationId = branch, IsActive = true,
                PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddDays(-30),
            });
        db.ManagedLocations.Add(new ManagedLocation { EmployeeId = m1, LocationId = branch });
        db.ManagedLocations.Add(new ManagedLocation { EmployeeId = m2, LocationId = branch });
        await db.SaveChangesAsync();
        return new World(employee, m1, m2, branch, today);
    }

    private static TimeProvider Clock(World w) =>
        new FixedClock(new DateTimeOffset(At(w.Today, 10), TimeSpan.Zero));

    private static HourlyLeavesController Employee(PgDatabase pg, World w) =>
        new(Context(pg), new AppOptions { TimeZone = "Asia/Baku" }, NullLogger<HourlyLeavesController>.Instance, null, Clock(w))
        { ControllerContext = Ctx(w.Employee, "Employee") };

    private static AdminHourlyLeavesController Manager(PgDatabase pg, World w, Guid who) =>
        new(Context(pg), new DailySummaryService(Context(pg), new AppOptions { TimeZone = "Asia/Baku" }),
            new AppOptions { TimeZone = "Asia/Baku" }, NullLogger<AdminHourlyLeavesController>.Instance, null, Clock(w))
        { ControllerContext = Ctx(who, "Manager") };

    private static ControllerContext Ctx(Guid who, string role) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role)], "test")),
        },
    };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
