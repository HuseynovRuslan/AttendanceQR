using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.SiteVisits;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// Site visits on the real schema, where the in-memory store cannot answer: the same visit sent twice at once (a
/// phone that lost the first answer and sent again) is one row; two managers deciding one visit at once end as one
/// decision; and every filter of the list, the badge and the background check translate to SQL.
/// </summary>
public class SiteVisitPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000005e1");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    [PgFact]
    public async Task The_same_visit_sent_twice_at_once_is_one_visit()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var face = new SiteVisitTests.FakeFace { Enabled = false };
        var photos = new SiteVisitTests.MemoryPhotos();

        for (var round = 0; round < 5; round++)
        {
            var body = Request(Guid.NewGuid());
            var results = await Task.WhenAll(
                Employee(pg, w, face, photos).Record(body),
                Employee(pg, w, face, photos).Record(body));
            var ids = results.Select(r => ((SiteVisitViews.View)((ObjectResult)r).Value!).Id).Distinct().ToList();
            Assert.Single(ids);
            Assert.All(results, r => Assert.True(((ObjectResult)r).StatusCode is 200 or 201));
        }
        await using var check = Context(pg);
        Assert.Equal(5, await check.SiteVisits.CountAsync());
    }

    [PgFact]
    public async Task Two_managers_deciding_the_same_visit_at_once_end_as_one_decision()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var id = await StoreAsync(pg, w, SiteVisitFaceStatus.NoReference);

        var results = await Task.WhenAll(
            Manager(pg, w, w.Manager1).ReviewVisit(id, new SiteVisitReviewRequest(true)),
            Manager(pg, w, w.Manager2).ReviewVisit(id, new SiteVisitReviewRequest(false, "Üz görünmür")));
        Assert.Single(results, r => r is OkObjectResult);
        Assert.Single(results, r => r is ConflictObjectResult);

        await using var check = Context(pg);
        Assert.NotEqual(SiteVisitReview.None, (await check.SiteVisits.SingleAsync()).Review);
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.SiteVisitReviewed));
    }

    [PgFact]
    public async Task The_retry_key_is_unique_in_the_database()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var key = Guid.NewGuid();
        await using var db = Context(pg);
        for (var i = 0; i < 2; i++)
            db.SiteVisits.Add(Visit(w, SiteVisitFaceStatus.Pending, key));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [PgFact]
    public async Task Every_filter_the_badge_and_the_background_check_run_as_sql()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        await StoreAsync(pg, w, SiteVisitFaceStatus.Verified);
        await StoreAsync(pg, w, SiteVisitFaceStatus.Mismatch);
        var pending = await StoreAsync(pg, w, SiteVisitFaceStatus.Pending);

        var manager = Manager(pg, w, w.Manager1);
        foreach (var status in new[] { "all", "verified", "pending", "review", "approved", "rejected" })
        {
            var ok = Assert.IsType<OkObjectResult>(
                await manager.List(w.Today.AddDays(-3), w.Today, w.Employee, null, w.Branch, status));
            Assert.NotNull(ok.Value);
        }
        var review = (OkObjectResult)await Manager(pg, w, w.Manager1).List(null, null, null, null, null, "review");
        var items = (List<SiteVisitViews.View>)review.Value!.GetType().GetProperty("items")!.GetValue(review.Value)!;
        Assert.Equal("Mismatch", Assert.Single(items).FaceStatus);
        var count = (OkObjectResult)await Manager(pg, w, w.Manager1).ReviewCount();
        Assert.Equal(1, count.Value!.GetType().GetProperty("count")!.GetValue(count.Value));

        var face = new SiteVisitTests.FakeFace { Throw = true };
        var photos = new SiteVisitTests.MemoryPhotos();
        await using (var db = Context(pg))
            Assert.Equal(1, await new SiteVisitFaceCheck(db, face, photos, 90, NullLogger.Instance).RunAsync(At(w.Today, 10), 25, default));
        await using var check = Context(pg);
        var row = await check.SiteVisits.SingleAsync(v => v.Id == pending);
        Assert.Equal(1, row.FaceCheckAttempts);
        Assert.NotNull(row.NextFaceCheckAtUtc);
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

    private static SiteVisitRequest Request(Guid clientId)
    {
        var jpeg = new byte[4096];
        jpeg[0] = 0xFF; jpeg[1] = 0xD8; jpeg[2] = 0xFF; jpeg[3] = 0xE0;
        return new SiteVisitRequest(clientId, 40.41, 49.87, 12, null, false, false, null, Convert.ToBase64String(jpeg));
    }

    private static SiteVisit Visit(World w, SiteVisitFaceStatus face, Guid? clientId = null)
    {
        var at = At(w.Today, 9);
        return new SiteVisit
        {
            EmployeeId = w.Employee, LocationId = w.Branch, VisitedAtUtc = at, ClientReportedAtUtc = at, ReceivedAtUtc = at,
            Latitude = 40.41, Longitude = 49.87, AccuracyMeters = 10, PhotoKey = $"checkins/{Guid.NewGuid():N}.jpg",
            FaceStatus = face, NextFaceCheckAtUtc = face == SiteVisitFaceStatus.Pending ? at : null,
            ClientVisitId = clientId ?? Guid.NewGuid(),
        };
    }

    private static async Task<Guid> StoreAsync(PgDatabase pg, World w, SiteVisitFaceStatus face)
    {
        await using var db = Context(pg);
        var visit = Visit(w, face);
        db.SiteVisits.Add(visit);
        await db.SaveChangesAsync();
        return visit.Id;
    }

    private static async Task<World> SeedAsync(PgDatabase pg)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku));
        var branch = Guid.NewGuid();
        var (employee, m1, m2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = Context(pg);
        db.Tenants.Add(new Tenant
        {
            Id = TenantId, Name = "T", Slug = "visits-pg", DisplayName = "T", IsActive = true,
            EnabledFeatures = TenantFeatures.SiteVisits,
        });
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

    private static TimeProvider Clock(World w) => new FixedClock(new DateTimeOffset(At(w.Today, 10), TimeSpan.Zero));

    private static IOptions<MinioOptions> Storage => Options.Create(new MinioOptions { RetentionDays = 90 });

    private static SiteVisitsController Employee(PgDatabase pg, World w, IFaceMatchService face, IPhotoStorageService photos) =>
        new(Context(pg), NullLogger<SiteVisitsController>.Instance, face, photos, Storage, Clock(w))
        { ControllerContext = Ctx(w.Employee, "Employee") };

    private static AdminSiteVisitsController Manager(PgDatabase pg, World w, Guid who) =>
        new(Context(pg), new AppOptions { TimeZone = "Asia/Baku" }, new SiteVisitTests.MemoryPhotos(), Storage, Clock(w))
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
