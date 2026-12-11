using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The operator's feature switch on the real schema: the migration's column, the transaction-scoped lock that keeps
/// two operators from overwriting each other's change to the same company's list, and the two audit rows committed
/// together with the change.
/// </summary>
public class CompanyFeaturePgTests
{
    private static readonly Guid OperatorTenantId = Guid.Parse("00000000-0000-0000-0000-0000000000f2");

    [PgFact]
    public async Task Two_operators_switching_two_features_at_once_both_land()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var (customerId, a, b) = await SeedAsync(pg);

        // Each operator on its own connection and context, as two requests would be.
        await using var dbA = Context(pg);
        await using var dbB = Context(pg);
        var first = Controller(dbA, a);
        var second = Controller(dbB, b);

        var results = await Task.WhenAll(
            first.SetFeature(customerId, TenantFeatures.HourlyLeave, new TenantFeatureRequest(true)),
            second.SetFeature(customerId, TenantFeatures.SiteVisits, new TenantFeatureRequest(true)));
        Assert.All(results, r => Assert.IsType<OkObjectResult>(r));

        await using var check = Context(pg);
        var row = await check.Tenants.AsNoTracking().SingleAsync(t => t.Id == customerId);
        Assert.Equal("site_visits,hourly_leave", row.EnabledFeatures);
        Assert.Equal(2, await check.AuditLogs.IgnoreQueryFilters()
            .CountAsync(l => l.TenantId == customerId && l.EventType == AuditEventType.CompanyFeatureChanged));
        Assert.Equal(2, await check.SuperAdminAuditLogs.CountAsync(l => l.Action == "TenantFeatureChanged"));
    }

    [PgFact]
    public async Task Switching_off_keeps_the_rest_and_writes_one_pair_of_rows()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var (customerId, a, _) = await SeedAsync(pg);
        await using var db = Context(pg);
        var console = Controller(db, a);

        await console.SetFeature(customerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(true));
        await console.SetFeature(customerId, TenantFeatures.HourlyLeave, new TenantFeatureRequest(true));
        await console.SetFeature(customerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(false));
        // Already off: nothing.
        await console.SetFeature(customerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(false));

        await using var check = Context(pg);
        Assert.Equal("hourly_leave", (await check.Tenants.AsNoTracking().SingleAsync(t => t.Id == customerId)).EnabledFeatures);
        Assert.Equal(3, await check.AuditLogs.IgnoreQueryFilters()
            .CountAsync(l => l.TenantId == customerId && l.EventType == AuditEventType.CompanyFeatureChanged));
    }

    private static AppDbContext Context(PgDatabase pg)
    {
        var tenant = new TenantContext();
        tenant.Resolve(OperatorTenantId);
        return pg.Context(tenant);
    }

    private static async Task<(Guid Customer, Guid OperatorA, Guid OperatorB)> SeedAsync(PgDatabase pg)
    {
        var customer = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var db = Context(pg);
        db.Tenants.Add(new Tenant { Id = OperatorTenantId, Name = "Operator", Slug = "operator-pg", DisplayName = "Operator", IsActive = true });
        db.Tenants.Add(new Tenant { Id = customer, Name = "Müştəri", Slug = "musteri-pg", DisplayName = "Müştəri", IsActive = true });
        var branch = new Location { Id = Guid.NewGuid(), TenantId = OperatorTenantId, Name = "Ofis", IsActive = true, WorkDaysMask = 127, QrVersion = 1 };
        db.Locations.Add(branch);
        foreach (var (id, name) in new[] { (a, "Operator A"), (b, "Operator B") })
            db.Employees.Add(new Employee
            {
                Id = id, TenantId = OperatorTenantId, FullName = name, Role = EmployeeRole.Admin, IsActive = true,
                PasswordHash = "h", LocationId = branch.Id, Email = $"{id:N}@op.local",
            });
        await db.SaveChangesAsync();
        return (customer, a, b);
    }

    private static SuperAdminController Controller(AppDbContext db, Guid operatorId)
    {
        var tenant = new TenantContext();
        tenant.Resolve(OperatorTenantId);
        return new SuperAdminController(db, tenant, new Hasher(), new Jwt(),
            // Phase 0 (SEC-032): an operator with no role row is Full only when the owner names them so.
            new AppOptions { SuperAdminEmployeeIds = operatorId.ToString(), FullOperatorEmployeeIds = operatorId.ToString(), TimeZone = "Asia/Baku" })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", operatorId.ToString()), new Claim("role", "Admin"),
                         new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue)], "test")), // SEC-005
                },
            },
        };
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class Jwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid by, bool readOnly = false) => "imp";
    }
}
