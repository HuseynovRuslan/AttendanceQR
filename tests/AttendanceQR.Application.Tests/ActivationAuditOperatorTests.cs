using System.Security.Claims;
using AttendanceQR.Api;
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

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The operator console switches accounts back on too («İstifadəçini aktiv et» — the way back for a company that locked
/// its own sole admin out). That switch is written into the CUSTOMER's own log as well, against the person, naming the
/// operator — the console's own trail is invisible from inside the company. And the account's card, read from inside,
/// says the platform's support did it, since the operator has no name there. DeactivatePermissionTests covers the
/// company's own desks (ActivationAudit, 04.12.2026).
/// </summary>
public class ActivationAuditOperatorTests
{
    private static readonly Guid OperatorTenant = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid CustomerTenant = Guid.Parse("00000000-0000-0000-0000-0000000000c2");

    private sealed class World : IDisposable
    {
        private readonly string _name = $"activation-audit-op-{Guid.NewGuid()}";

        public AppDbContext Db { get; }
        public SuperAdminController Console { get; }
        public Guid OperatorId { get; } = Guid.NewGuid();
        public Guid OffId { get; } = Guid.NewGuid();
        public Guid OnId { get; } = Guid.NewGuid();

        public World()
        {
            var tenant = new TenantContext();
            tenant.Resolve(OperatorTenant);
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options, tenant);

            Db.Tenants.Add(new Tenant { Id = OperatorTenant, Name = "Op", Slug = "op", DisplayName = "Op", IsActive = true });
            Db.Tenants.Add(new Tenant { Id = CustomerTenant, Name = "Musteri", Slug = "musteri", DisplayName = "Musteri", IsActive = true });
            var opBranch = new Location { TenantId = OperatorTenant, Name = "Ofis", IsActive = true, RadiusMeters = 150 };
            var customerBranch = new Location { TenantId = CustomerTenant, Name = "Filial", IsActive = true, RadiusMeters = 150 };
            Db.Locations.AddRange(opBranch, customerBranch);
            Db.Employees.Add(new Employee
            {
                Id = OperatorId, TenantId = OperatorTenant, FullName = "Operator", Role = EmployeeRole.Admin,
                IsActive = true, PasswordHash = "h", LocationId = opBranch.Id, ActivatedAtUtc = DateTime.UtcNow,
            });
            Db.Employees.Add(new Employee
            {
                Id = OffId, TenantId = CustomerTenant, FullName = "Söndürülmüş Admin", Role = EmployeeRole.Admin,
                IsActive = false, PasswordHash = "h", LocationId = customerBranch.Id, ActivatedAtUtc = DateTime.UtcNow,
            });
            Db.Employees.Add(new Employee
            {
                Id = OnId, TenantId = CustomerTenant, FullName = "Aktiv İşçi", Role = EmployeeRole.Employee,
                IsActive = true, PasswordHash = "h", LocationId = customerBranch.Id, ActivatedAtUtc = DateTime.UtcNow,
            });
            Db.SaveChanges();

            Console = new SuperAdminController(Db, tenant, new StubHasher(), new StubJwt(),
                // The owner named Full in configuration (SEC-032: nobody is Full by default).
                new AppOptions { SuperAdminEmployeeIds = OperatorId.ToString(), FullOperatorEmployeeIds = OperatorId.ToString() })
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim("sub", OperatorId.ToString()),
                            new Claim("role", nameof(EmployeeRole.Admin)),
                            new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue), // operator-login's session
                        }, "test")),
                    },
                },
            };
        }

        /// <summary>The same database, as a request inside the customer's company sees it.</summary>
        public AppDbContext Inside()
        {
            var tenant = new TenantContext();
            tenant.Resolve(CustomerTenant);
            return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options, tenant);
        }

        public List<AuditLog> Rows() => Db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.EventType == AuditEventType.EmployeeActivationChanged)
            .ToList();

        public void Dispose() => Db.Dispose();
    }

    private sealed class StubHasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class StubJwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid impersonatedBy, bool readOnly = false) => "imp";
    }

    [Fact]
    public async Task Switching_an_account_back_on_from_the_console_is_logged_in_the_customers_company()
    {
        using var w = new World();

        Assert.IsType<OkObjectResult>(await w.Console.ReactivateUser(w.OffId));

        var row = Assert.Single(w.Rows());
        Assert.Equal(CustomerTenant, row.TenantId);
        Assert.Equal(w.OffId, row.EmployeeId);
        var entry = ActivationAudit.Parse(row.Reason)!;
        Assert.Equal(ActivationAudit.Actions.Reactivated, entry.Action);
        Assert.Equal(w.OperatorId, entry.By);
        Assert.Equal(ActivationAudit.Via.OperatorReactivate, entry.Via);
        Assert.True(row.Reason!.Length <= RoleChangeAudit.MaxReasonLength(w.Db));

        // Read from inside the company, the operator has no name there: the card says support did it.
        using var inside = w.Inside();
        var change = await ActivationAudit.LastChangeAsync(inside, w.OffId, CancellationToken.None);
        Assert.NotNull(change);
        Assert.False(change!.Deactivated);
        Assert.Null(change.ByName);
        Assert.True(change.BySupport);
    }

    [Fact]
    public async Task An_account_already_on_writes_no_line()
    {
        using var w = new World();

        Assert.IsType<OkObjectResult>(await w.Console.ReactivateUser(w.OnId));

        Assert.Empty(w.Rows());
    }

    [Fact]
    public void A_line_that_would_not_fit_its_column_keeps_the_route_and_drops_the_screen()
    {
        // A row longer than the column fails the whole save it rides in — the switch with it.
        var entry = new ActivationAudit.Entry(1, ActivationAudit.Actions.Deactivated, CustomerTenant, Guid.NewGuid(),
            Guid.NewGuid(), null, ActivationAudit.Via.ManagerEmployeeEdit);
        var full = ActivationAudit.Serialize(entry, 1000);
        var tight = ActivationAudit.Serialize(entry, full.Length - 1);

        Assert.Equal(ActivationAudit.Via.ManagerEmployeeEdit, ActivationAudit.Parse(full)!.Via);
        Assert.Equal("PUT /api/manager/employees/{id}", ActivationAudit.Parse(tight)!.Via);
        Assert.True(tight.Length < full.Length);
    }
}
