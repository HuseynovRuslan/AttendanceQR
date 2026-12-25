using System.Reflection;
using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0A — the seven day-leave endpoints, as the router and the permission gate see them. PermissionCoverageTests
/// proves every endpoint names a permission; this pins WHICH: the route, the role the endpoint is written for, the
/// permission and its scope flag — and what the gate answers for each kind of caller, in a Legacy company and in an
/// Enforced one. Moving the leave code (0B) must leave this table exactly as it is.
/// </summary>
public class LeaveEndpointGateTests
{
    private static readonly (Type Controller, string Action)[] Endpoints =
    [
        (typeof(AdminLeaveController), nameof(AdminLeaveController.List)),
        (typeof(AdminLeaveController), nameof(AdminLeaveController.Create)),
        (typeof(AdminLeaveController), nameof(AdminLeaveController.Delete)),
        (typeof(ManagerController), nameof(ManagerController.Leaves)),
        (typeof(ManagerController), nameof(ManagerController.LeaveSubjectList)),
        (typeof(ManagerController), nameof(ManagerController.CreateLeave)),
        (typeof(ManagerController), nameof(ManagerController.DeleteLeave)),
    ];

    private static MethodInfo Method((Type Controller, string Action) e) =>
        e.Controller.GetMethod(e.Action, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;

    [Fact]
    public void Each_endpoint_keeps_its_route_role_and_permission()
    {
        string Describe((Type Controller, string Action) e)
        {
            var method = Method(e);
            var prefix = e.Controller.GetCustomAttribute<RouteAttribute>()!.Template;
            var http = method.GetCustomAttributes<HttpMethodAttribute>().Single();
            var route = string.IsNullOrEmpty(http.Template) ? prefix : $"{prefix}/{http.Template}";
            var roles = string.Join(",", e.Controller.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Roles)
                .Concat(method.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Roles)));
            var p = method.GetCustomAttribute<PermissionAttribute>()!;
            var flags = string.Join(",", new[]
            {
                p.AtCompany ? "AtCompany" : null, p.Twin ? "Twin" : null, p.Scoped ? "Scoped" : null,
                p.LegacyRoles is { } legacy ? $"LegacyRoles={legacy}" : null,
            }.Where(f => f is not null));
            return $"{http.HttpMethods.Single()} {route} roles={roles} {p.Key} {flags}";
        }

        Assert.Equal(
            [
                "GET api/admin/leaves roles=Admin leaves.view AtCompany",
                "POST api/admin/leaves roles=Admin leaves.manage AtCompany",
                "DELETE api/admin/leaves/{id:guid} roles=Admin leaves.manage AtCompany",
                "GET api/manager/leaves roles=Manager leaves.view Twin",
                "GET api/manager/leave-subjects roles=Manager leaves.view Twin",
                "POST api/manager/leaves roles=Manager leaves.manage Twin",
                "DELETE api/manager/leaves/{id:guid} roles=Manager leaves.manage Twin",
            ],
            Endpoints.Select(Describe).ToList());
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

    /// <summary>Roles that exist only in the permission model, so only an Enforced company lets them in.</summary>
    private static readonly (string Role, EffectiveAccess Access)[] ModelOnly =
    [
        ("Timekeeper", Access(Grant(AccessRoleTemplates.TimekeeperTemplate, AccessScopeType.Branch, Branch))),
        ("StructureOperator", Access(Grant(AccessRoleTemplates.StructureOperatorTemplate, AccessScopeType.Branch, Branch))),
        ("Observer", Access(Grant(AccessRoleTemplates.ObserverTemplate, AccessScopeType.Branch, Branch))),
        ("CompanyObserver", Access(Grant(AccessRoleTemplates.ObserverTemplate, AccessScopeType.Company))),
    ];

    [Fact]
    public void The_gate_lets_in_exactly_these_callers_in_a_legacy_and_an_enforced_company()
    {
        string Row((Type Controller, string Action) e)
        {
            var method = Method(e);
            var authorize = AuthzShadowMiddleware.AuthorizeAttributesOf(method).ToList();
            var permission = AuthzShadowMiddleware.PermissionOf(method)!;
            static string Mark(bool yes) => yes ? "+" : "-";

            var cells = Todays.Select(r =>
            {
                var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("role", r.Role)], "test"));
                return $"{r.Role} {Mark(AuthzShadowMiddleware.LegacyAllows(authorize, permission, user))}" +
                       $"{Mark(PermissionGateHandler.Allows(authorize, permission, r.Access))}";
            }).Concat(ModelOnly.Select(r => $"{r.Role} {Mark(PermissionGateHandler.Allows(authorize, permission, r.Access))}"));
            return $"{e.Controller.Name}.{e.Action}: {string.Join(" | ", cells)}";
        }

        // «+-» = Legacy lets in, Enforced does not. Model-only roles have one mark: Enforced.
        Assert.Equal(
            [
                "AdminLeaveController.List: Admin ++ | Manager -- | Employee -- | Timekeeper - | StructureOperator - | Observer - | CompanyObserver -",
                "AdminLeaveController.Create: Admin ++ | Manager -- | Employee -- | Timekeeper - | StructureOperator - | Observer - | CompanyObserver -",
                "AdminLeaveController.Delete: Admin ++ | Manager -- | Employee -- | Timekeeper - | StructureOperator - | Observer - | CompanyObserver -",
                "ManagerController.Leaves: Admin -+ | Manager ++ | Employee -- | Timekeeper + | StructureOperator + | Observer + | CompanyObserver +",
                "ManagerController.LeaveSubjectList: Admin -+ | Manager ++ | Employee -- | Timekeeper + | StructureOperator + | Observer + | CompanyObserver +",
                "ManagerController.CreateLeave: Admin -+ | Manager ++ | Employee -- | Timekeeper + | StructureOperator + | Observer - | CompanyObserver -",
                "ManagerController.DeleteLeave: Admin -+ | Manager ++ | Employee -- | Timekeeper + | StructureOperator + | Observer - | CompanyObserver -",
            ],
            Endpoints.Select(Row).ToList());
    }
}
