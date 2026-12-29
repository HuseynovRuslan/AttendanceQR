using System.Reflection;
using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace AttendanceQR.Application.Tests.Hr;

/// <summary>
/// HR Faza 1A — the four HR endpoints as the router and the permission gate see them: the route, the role, the
/// permission and its scope, the company's switch, and what the gate answers for each kind of caller in a Legacy company
/// and an Enforced one. The owner's decision 3: a branch manager sees no HR card, in either mode — and neither does
/// anyone else short of the company administrator, even one given both HR rights company-wide.
/// </summary>
public class HrEndpointGateTests
{
    private static readonly string[] Actions =
    [
        nameof(AdminHrController.List),
        nameof(AdminHrController.Card),
        nameof(AdminHrController.SetPriorService),
        nameof(AdminHrController.History),
    ];

    private static MethodInfo Method(string action) =>
        typeof(AdminHrController).GetMethod(action, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;

    [Fact]
    public void Each_endpoint_keeps_its_route_role_and_permission_and_the_desk_has_no_other()
    {
        string Describe(string action)
        {
            var method = Method(action);
            var prefix = typeof(AdminHrController).GetCustomAttribute<RouteAttribute>()!.Template;
            var http = method.GetCustomAttributes<HttpMethodAttribute>().Single();
            var roles = string.Join(",", typeof(AdminHrController).GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Roles)
                .Concat(method.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Roles)));
            var p = method.GetCustomAttribute<PermissionAttribute>()!;
            var flags = string.Join(",", new[]
            {
                p.AtCompany ? "AtCompany" : null, p.Twin ? "Twin" : null, p.Scoped ? "Scoped" : null,
                p.LegacyRoles is { } legacy ? $"LegacyRoles={legacy}" : null,
            }.Where(f => f is not null));
            return $"{http.HttpMethods.Single()} {prefix}/{http.Template} roles={roles} {p.Key} {flags}";
        }

        Assert.Equal(
            [
                "GET api/admin/hr/employees roles=Admin hr.profile.view AtCompany",
                "GET api/admin/hr/employees/{id:guid} roles=Admin hr.profile.view AtCompany",
                "PUT api/admin/hr/employees/{id:guid}/prior-service roles=Admin hr.profile.manage AtCompany",
                "GET api/admin/hr/employees/{id:guid}/history roles=Admin hr.profile.view AtCompany",
            ],
            Actions.Select(Describe).ToList());

        // Nothing else is served from here: a fifth endpoint has to be added to this table on purpose.
        var served = typeof(AdminHrController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
            .Select(m => m.Name)
            .Order()
            .ToList();
        Assert.Equal(Actions.Order().ToList(), served);
    }

    [Fact]
    public void The_whole_desk_is_behind_the_companys_hr_switch_which_starts_off()
    {
        var feature = typeof(AdminHrController).GetCustomAttribute<RequireFeatureAttribute>()!;
        Assert.Equal(new object[] { TenantFeatures.HrLeave }, feature.Arguments);
        Assert.Equal("hr_leave", TenantFeatures.HrLeave);
        Assert.True(TenantFeatures.IsOptIn(TenantFeatures.HrLeave));
        Assert.False(TenantFeatures.IsEnabled(null, null, TenantFeatures.HrLeave));
        // The opt-out list cannot switch it on.
        Assert.False(TenantFeatures.IsEnabled("site_visits", null, TenantFeatures.HrLeave));
        Assert.True(TenantFeatures.IsEnabled(null, TenantFeatures.HrLeave, TenantFeatures.HrLeave));
    }

    [Fact]
    public void The_two_rights_are_company_wide_only_and_named_for_the_access_screen()
    {
        Assert.Equal("hr.profile.view", AccessPermissions.HrProfileView);
        Assert.Equal("hr.profile.manage", AccessPermissions.HrProfileManage);
        Assert.Contains(AccessPermissions.HrProfileView, AccessPermissions.CompanyOnly);
        Assert.Contains(AccessPermissions.HrProfileManage, AccessPermissions.CompanyOnly);
        Assert.Contains(AccessPermissions.HrProfileView, AccessPermissions.All);
        Assert.Contains(AccessPermissions.HrProfileManage, AccessPermissions.All);
        // The company administrator holds both; no template below it does.
        Assert.Contains(AccessPermissions.HrProfileView, AccessRoleTemplates.CompanyAdminTemplate.Permissions);
        Assert.Contains(AccessPermissions.HrProfileManage, AccessRoleTemplates.CompanyAdminTemplate.Permissions);
        Assert.All(
            new[]
            {
                AccessRoleTemplates.LegacyManagerTemplate, AccessRoleTemplates.TimekeeperTemplate,
                AccessRoleTemplates.StructureOperatorTemplate, AccessRoleTemplates.ObserverTemplate,
                AccessRoleTemplates.PinHelperTemplate,
            },
            t =>
            {
                Assert.DoesNotContain(AccessPermissions.HrProfileView, t.Permissions);
                Assert.DoesNotContain(AccessPermissions.HrProfileManage, t.Permissions);
            });
    }

    private static ResolvedGrant Grant(AccessRoleTemplate template, AccessScopeType scope, Guid? branch = null) =>
        new(Guid.NewGuid(), template.Key, template.PeersManageable, template.Permissions.ToHashSet(), scope, null,
            branch is Guid b ? new HashSet<Guid> { b } : new HashSet<Guid>());

    private static EffectiveAccess Access(params ResolvedGrant[] grants) => new(Guid.NewGuid(), grants);

    private static readonly Guid Branch = Guid.NewGuid();

    /// <summary>Today's roles: the claim Legacy reads, and the grants the seeder mirrors them into for Enforced.</summary>
    private static readonly (string Role, EffectiveAccess Access)[] Todays =
    [
        ("Admin", Access(Grant(AccessRoleTemplates.CompanyAdminTemplate, AccessScopeType.Company))),
        ("Manager", Access(
            Grant(AccessRoleTemplates.LegacyManagerTemplate, AccessScopeType.Branch, Branch),
            Grant(AccessRoleTemplates.PinHelperTemplate, AccessScopeType.Company))),
        ("Employee", Access()),
    ];

    /// <summary>Roles that exist only in the permission model — and one made up to hold both HR rights company-wide
    /// without being the company administrator: still out.</summary>
    private static readonly (string Role, EffectiveAccess Access)[] ModelOnly =
    [
        ("Timekeeper", Access(Grant(AccessRoleTemplates.TimekeeperTemplate, AccessScopeType.Branch, Branch))),
        ("StructureOperator", Access(Grant(AccessRoleTemplates.StructureOperatorTemplate, AccessScopeType.Branch, Branch))),
        ("CompanyObserver", Access(Grant(AccessRoleTemplates.ObserverTemplate, AccessScopeType.Company))),
        ("HrRightsCompanyWide", Access(new ResolvedGrant(Guid.NewGuid(), "custom_hr", false,
            new HashSet<string> { AccessPermissions.HrProfileView, AccessPermissions.HrProfileManage },
            AccessScopeType.Company, null, new HashSet<Guid>()))),
    ];

    [Fact]
    public void The_gate_lets_in_only_the_company_administrator_in_a_legacy_and_an_enforced_company()
    {
        string Row(string action)
        {
            var method = Method(action);
            var authorize = AuthzShadowMiddleware.AuthorizeAttributesOf(method).ToList();
            var permission = AuthzShadowMiddleware.PermissionOf(method)!;
            static string Mark(bool yes) => yes ? "+" : "-";

            var cells = Todays.Select(r =>
            {
                var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("role", r.Role)], "test"));
                return $"{r.Role} {Mark(AuthzShadowMiddleware.LegacyAllows(authorize, permission, user))}" +
                       $"{Mark(PermissionGateHandler.Allows(authorize, permission, r.Access))}";
            }).Concat(ModelOnly.Select(r => $"{r.Role} {Mark(PermissionGateHandler.Allows(authorize, permission, r.Access))}"));
            return $"{action}: {string.Join(" | ", cells)}";
        }

        // «++» = Legacy and Enforced both let in. Model-only roles have one mark: Enforced.
        const string OnlyTheAdmin =
            "Admin ++ | Manager -- | Employee -- | Timekeeper - | StructureOperator - | CompanyObserver - | HrRightsCompanyWide -";
        Assert.Equal(Actions.Select(a => $"{a}: {OnlyTheAdmin}").ToList(), Actions.Select(Row).ToList());
    }
}
