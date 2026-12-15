using System.Collections;
using System.Security.Claims;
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
/// What «Qrup rəhbəri» reads in the operator console (isolation review of 04.12.2026, audit P2-14).
///
/// The role is the CUSTOMER — the head of a group of companies — and is defined by not holding ViewBusiness: plans,
/// prices, invoices, the operator audit log (GroupHeadRoleTests). Every console read checked only the allowlist, so
/// the company list, a company's detail and the health board handed him exactly that business anyway. Blank for him
/// now; every other operator role reads what it read before.
/// </summary>
public class GroupHeadBusinessTests
{
    private static readonly Guid OperatorTenantId = Guid.Parse("00000000-0000-0000-0000-0000000000c2");

    private sealed class Harness : IDisposable
    {
        public AppDbContext Db { get; }
        public SuperAdminController Controller { get; }
        public Guid OperatorId { get; } = Guid.NewGuid();
        public Guid CustomerId { get; } = Guid.NewGuid();

        public Harness(OperatorRoleType? role)
        {
            var tenant = new TenantContext();
            tenant.Resolve(OperatorTenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"grouphead-{Guid.NewGuid()}").Options, tenant);

            Db.Tenants.Add(new Tenant { Id = OperatorTenantId, Name = "Operator", Slug = "operator", DisplayName = "Operator", IsActive = true });
            Db.Tenants.Add(new Tenant
            {
                Id = CustomerId, Name = "Müştəri", Slug = "musteri", DisplayName = "Müştəri", IsActive = true,
                Plan = "Pro", MaxEmployees = 100, MaxLocations = 5, MonthlyPriceOverride = 199m,
                TrialEndsAtUtc = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc),
                TaxId = "1234567890", Industry = "Təmizlik", ContactName = "Əlaqə Şəxsi",
                ContactEmail = "elaqe@example.az", ContactPhone = "+994501112233",
            });
            Db.Employees.Add(new Employee
            {
                Id = OperatorId, TenantId = OperatorTenantId, FullName = "Operator", Role = EmployeeRole.Admin,
                IsActive = true, PasswordHash = "h", LocationId = Guid.NewGuid(),
            });
            if (role is OperatorRoleType r)
                Db.OperatorProfiles.Add(new OperatorProfile { EmployeeId = OperatorId, Role = r });
            Db.SuperAdminAuditLogs.Add(new SuperAdminAuditLog
            {
                ActorEmployeeId = OperatorId, ActorName = "Operator", Action = "InvoicePaid", TargetTenantId = CustomerId,
                Details = "2026-11 · 199 AZN",
            });
            Db.SaveChanges();

            // No role row: the owner named Full in configuration (SEC-032: nobody is Full by default).
            Controller = new SuperAdminController(Db, tenant, new Hasher(), new Jwt(),
                new AppOptions
                {
                    SuperAdminEmployeeIds = OperatorId.ToString(), TimeZone = "Asia/Baku",
                    FullOperatorEmployeeIds = role is null ? OperatorId.ToString() : "",
                })
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            [new Claim("sub", OperatorId.ToString()), new Claim("role", nameof(EmployeeRole.Admin)),
                             new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue)], "test")),
                    },
                },
            };
        }

        public void Dispose() => Db.Dispose();
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class Jwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid impersonatedBy, bool readOnly = false) => "imp";
    }

    private static object? Prop(object value, string name) => value.GetType().GetProperty(name)?.GetValue(value);

    private static object CustomerRow(Harness h, IActionResult result)
    {
        var rows = Assert.IsAssignableFrom<IEnumerable>(Assert.IsType<OkObjectResult>(result).Value).Cast<object>();
        return rows.Single(r => (Guid)Prop(r, "id")! == h.CustomerId);
    }

    [Fact]
    public async Task The_company_list_shows_a_group_head_no_price_plan_tax_id_or_contact()
    {
        using var h = new Harness(OperatorRoleType.GroupHead);

        var row = CustomerRow(h, await h.Controller.Tenants());

        foreach (var field in new[] { "plan", "maxEmployees", "maxLocations", "monthlyPriceOverride", "trialEndsAtUtc",
                                      "taxId", "industry", "contactName", "contactEmail", "contactPhone" })
            Assert.Null(Prop(row, field));
        // His own attendance view stays: the company and its use are there.
        Assert.Equal("Müştəri", Prop(row, "displayName"));
    }

    [Fact]
    public async Task A_company_detail_shows_a_group_head_neither_the_business_nor_the_operator_log()
    {
        using var h = new Harness(OperatorRoleType.GroupHead);

        var detail = Assert.IsType<OkObjectResult>(await h.Controller.TenantDetail(h.CustomerId)).Value!;

        Assert.Null(Prop(detail, "monthlyPriceOverride"));
        Assert.Null(Prop(detail, "taxId"));
        Assert.Null(Prop(detail, "contactPhone"));
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable>(Prop(detail, "recentActions")!).Cast<object>());
    }

    [Theory]
    [InlineData(null)] // no profile row, named Full in configuration (the owner)
    [InlineData(OperatorRoleType.Full)]
    [InlineData(OperatorRoleType.Support)]
    [InlineData(OperatorRoleType.Billing)]
    public async Task Every_other_operator_reads_it_as_before(OperatorRoleType? role)
    {
        using var h = new Harness(role);

        var row = CustomerRow(h, await h.Controller.Tenants());
        Assert.Equal("Pro", Prop(row, "plan"));
        Assert.Equal(199m, Prop(row, "monthlyPriceOverride"));
        Assert.Equal("1234567890", Prop(row, "taxId"));

        var detail = Assert.IsType<OkObjectResult>(await h.Controller.TenantDetail(h.CustomerId)).Value!;
        Assert.Single(Assert.IsAssignableFrom<IEnumerable>(Prop(detail, "recentActions")!).Cast<object>());
    }
}
