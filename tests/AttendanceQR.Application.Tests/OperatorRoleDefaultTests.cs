using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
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
/// SEC-032 (audit 06.12.2026): an operator with no profile row used to be Full — so whoever was put on the allowlist held
/// every power until somebody remembered to give them a role, and a row lost in a restore made its owner Full without a
/// trace. Now: a name in App:FullOperatorEmployeeIds is Full (and the console cannot change it), a row is what it says,
/// and no row is the least the console offers. Nothing is Full by default — not even before anybody is named (the owner's
/// decision of 07.12.2026: «Full operator konfiqurasiyası olmadıqda avtomatik tam səlahiyyət verilməməlidir»).
/// </summary>
public class OperatorRoleDefaultTests
{
    private static readonly Guid Owner = Guid.Parse("00000000-0000-0000-0000-0000000c0001");
    private static readonly Guid Newcomer = Guid.Parse("00000000-0000-0000-0000-0000000c0002");
    private static readonly Guid GroupHead = Guid.Parse("00000000-0000-0000-0000-0000000c0003");

    // The allowlist is not an input of the rule any more: who else is an operator, and whether anybody is named, never
    // makes a row-less operator Full. Kept in the helper's signature so every case still says which operators exist.
    private static OperatorRoleType Role(
        Guid id, Guid[] operators, Dictionary<Guid, OperatorRoleType> rows, params Guid[] namedFull)
    {
        Assert.Contains(id, operators);
        return OperatorAccess.EffectiveRole(id, rows, namedFull);
    }

    // ─── the rule ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void An_operator_with_no_role_is_not_Full_once_the_owner_is_named()
    {
        // The audit's own test: a row-less id gets nothing like Full.
        Guid[] operators = [Owner, Newcomer];
        Assert.Equal(OperatorRoleType.GroupHead, Role(Newcomer, operators, new(), namedFull: Owner));
        Assert.Equal(OperatorRoleType.GroupHead,
            Role(Newcomer, operators, new() { [Owner] = OperatorRoleType.Full }, namedFull: Owner));
        Assert.Empty(OperatorAccess.PermissionsFor(Role(Newcomer, operators, new(), namedFull: Owner)));
    }

    [Fact]
    public void A_name_in_configuration_is_Full_whatever_a_row_says()
    {
        Guid[] operators = [Owner, Newcomer];
        Assert.Equal(OperatorRoleType.Full, Role(Owner, operators, new(), namedFull: Owner));
        // A row cannot demote the owner's own designation — that is what keeping it next to the allowlist buys.
        Assert.Equal(OperatorRoleType.Full,
            Role(Owner, operators, new() { [Owner] = OperatorRoleType.GroupHead }, namedFull: Owner));
    }

    [Fact]
    public void A_row_is_what_it_says()
    {
        Guid[] operators = [Owner, GroupHead];
        Assert.Equal(OperatorRoleType.GroupHead,
            Role(GroupHead, operators, new() { [GroupHead] = OperatorRoleType.GroupHead }, namedFull: Owner));
        Assert.Equal(OperatorRoleType.Support,
            Role(GroupHead, operators, new() { [GroupHead] = OperatorRoleType.Support }, namedFull: Owner));
    }

    [Fact]
    public void Nobody_is_Full_by_default_not_even_before_anybody_is_named()
    {
        // Production as found on 06.12.2026: two operators, one row (the customer's group head), the owner with none —
        // Full by the old default. Without a name in configuration that default is gone: nobody is Full, both only read.
        Guid[] operators = [Owner, GroupHead];
        var rows = new Dictionary<Guid, OperatorRoleType> { [GroupHead] = OperatorRoleType.GroupHead };

        Assert.Equal(OperatorRoleType.GroupHead, Role(Owner, operators, rows));
        Assert.Equal(OperatorRoleType.GroupHead, Role(GroupHead, operators, rows));
        Assert.Empty(OperatorAccess.PermissionsFor(Role(Owner, operators, rows)));

        // Naming the owner is what makes them Full; a new row-less operator still gets the least role.
        Guid[] grown = [Owner, GroupHead, Newcomer];
        Assert.Equal(OperatorRoleType.Full, Role(Owner, grown, rows, namedFull: Owner));
        Assert.Equal(OperatorRoleType.GroupHead, Role(Newcomer, grown, rows, namedFull: Owner));
    }

    [Fact]
    public void A_role_row_created_without_a_role_is_the_least_role()
    {
        // OperatorRoleType.Full is the enum's 0, so a row nobody set a role on used to be Full.
        Assert.Equal(OperatorRoleType.GroupHead, new OperatorProfile { EmployeeId = Newcomer }.Role);
    }

    [Fact]
    public void Promoting_somebody_to_Full_on_the_team_screen_does_not_demote_the_owner()
    {
        // The owner named in configuration promotes a colleague: both are Full, the owner by the name, the colleague by
        // the row the owner gave. A Full row is a role somebody gave, not a default — it counts with or without a name.
        Guid[] operators = [Owner, GroupHead];
        var after = new Dictionary<Guid, OperatorRoleType> { [GroupHead] = OperatorRoleType.Full };
        Assert.Equal(OperatorRoleType.Full, Role(Owner, operators, after, namedFull: Owner));
        Assert.Equal(OperatorRoleType.Full, Role(GroupHead, operators, after, namedFull: Owner));
        Assert.Equal(OperatorRoleType.Full, Role(GroupHead, operators, after));
        Assert.Equal(OperatorRoleType.GroupHead, Role(Owner, operators, after));
    }

    [Fact]
    public void A_name_that_is_not_on_the_allowlist_counts_for_nothing()
    {
        var stranger = Guid.NewGuid();
        var options = new AppOptions
        {
            SuperAdminEmployeeIds = $"{Owner},{Newcomer}",
            FullOperatorEmployeeIds = $"{stranger}, not-a-guid ,{Owner}",
        };
        Assert.Equal([Owner], options.FullOperatorIdList());
    }

    [Fact]
    public void The_last_Full_guard_counts_a_name_in_configuration()
    {
        Guid[] operators = [Owner, Newcomer];
        // The only Full row may be demoted while the owner is named Full in configuration.
        Assert.False(OperatorAccess.WouldLeaveNoFull(operators,
            new Dictionary<Guid, OperatorRoleType> { [Newcomer] = OperatorRoleType.Full }, Newcomer, OperatorRoleType.Support,
            [Owner]));
        // Every operator with a row and none of them Full, nobody named: refused, as before.
        Assert.True(OperatorAccess.WouldLeaveNoFull(operators,
            new Dictionary<Guid, OperatorRoleType> { [Owner] = OperatorRoleType.Full, [Newcomer] = OperatorRoleType.Support },
            Owner, OperatorRoleType.Billing));
        // A row-less operator is no Full the guard could lean on: demoting the only Full row leaves none.
        Assert.True(OperatorAccess.WouldLeaveNoFull(operators,
            new Dictionary<Guid, OperatorRoleType> { [Newcomer] = OperatorRoleType.Full }, Newcomer, OperatorRoleType.Support));
    }

    // ─── through the console ───────────────────────────────────────────────────────────────────────

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000c00aa");

    private sealed class Console : IDisposable
    {
        private readonly AppDbContext _db;
        private readonly TenantContext _tenant = new();
        private readonly AppOptions _options;

        public Console(string allowlist, string namedFull, params (Guid Id, OperatorRoleType Role)[] rows)
        {
            _tenant.Resolve(TenantId);
            _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"sec032-{Guid.NewGuid()}").Options, _tenant);
            _db.Tenants.Add(new Tenant { Id = TenantId, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            foreach (var id in new[] { Owner, Newcomer, GroupHead })
                _db.Employees.Add(new Employee
                {
                    Id = id, TenantId = TenantId, FullName = id.ToString()[^4..], Role = EmployeeRole.Admin,
                    IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
                });
            foreach (var (id, role) in rows)
                _db.OperatorProfiles.Add(new OperatorProfile { EmployeeId = id, Role = role });
            _db.SaveChanges();
            _options = new AppOptions { SuperAdminEmployeeIds = allowlist, FullOperatorEmployeeIds = namedFull };
        }

        public SuperAdminController As(Guid who) => new(_db, _tenant, new PasswordHasher(), new JwtStub(), _options)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("sub", who.ToString()),
                        new Claim("role", nameof(EmployeeRole.Admin)),
                        new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue),
                    ], "test")),
                },
            },
        };

        public void Dispose() => _db.Dispose();
    }

    private sealed class JwtStub : IJwtService
    {
        public string GenerateToken(Employee employee) => "t";
        public string GenerateImpersonationToken(Employee employee, Guid impersonatedBy, bool readOnly = false) => "imp";
    }

    private static object? Prop(object o, string name) => o.GetType().GetProperty(name)?.GetValue(o);

    private static int StatusOf(IActionResult r) => r is ObjectResult o ? o.StatusCode ?? 200 : 200;

    [Fact]
    public async Task A_new_operator_without_a_role_reads_the_board_and_changes_nothing()
    {
        using var c = new Console($"{Owner},{Newcomer}", Owner.ToString());
        var newcomer = c.As(Newcomer);

        var me = Assert.IsType<OkObjectResult>(await newcomer.Me()).Value!;
        Assert.Equal(nameof(OperatorRoleType.GroupHead), Prop(me, "role"));
        Assert.Empty((string[])Prop(me, "permissions")!);

        // No company, no team screen, no platform business — the three things a Full default used to hand them.
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await newcomer.CreateTenant(new CreateTenantRequest("yeni"))));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await newcomer.Team()));
        Assert.Equal(StatusCodes.Status403Forbidden,
            StatusOf(await newcomer.SetOperatorRole(Owner, new OperatorRoleRequest(nameof(OperatorRoleType.Support)))));
    }

    [Fact]
    public async Task The_named_owner_is_Full_and_the_team_screen_says_where_that_comes_from()
    {
        using var c = new Console($"{Owner},{GroupHead}", Owner.ToString(), (GroupHead, OperatorRoleType.GroupHead));

        var me = Assert.IsType<OkObjectResult>(await c.As(Owner).Me()).Value!;
        Assert.Equal(nameof(OperatorRoleType.Full), Prop(me, "role"));

        var team = Assert.IsType<OkObjectResult>(await c.As(Owner).Team()).Value!;
        var rows = ((System.Collections.IEnumerable)Prop(team, "rows")!).Cast<object>().ToList();
        var owner = rows.Single(r => (Guid)Prop(r, "employeeId")! == Owner);
        var head = rows.Single(r => (Guid)Prop(r, "employeeId")! == GroupHead);
        Assert.Equal((nameof(OperatorRoleType.Full), true), ((string)Prop(owner, "role")!, (bool)Prop(owner, "roleFromConfig")!));
        Assert.Equal((nameof(OperatorRoleType.GroupHead), false), ((string)Prop(head, "role")!, (bool)Prop(head, "roleFromConfig")!));
    }

    [Fact]
    public async Task The_console_cannot_change_a_role_set_in_configuration()
    {
        // Two Full operators: one named in configuration, one by a row. The row-Full one cannot demote the owner.
        using var c = new Console($"{Owner},{Newcomer}", Owner.ToString(), (Newcomer, OperatorRoleType.Full));

        var result = Assert.IsType<BadRequestObjectResult>(
            await c.As(Newcomer).SetOperatorRole(Owner, new OperatorRoleRequest(nameof(OperatorRoleType.Support))));
        Assert.Contains("RoleSetInConfig", result.Value!.ToString());
    }

    [Fact]
    public async Task Before_anybody_is_named_nobody_can_change_anything()
    {
        // Deployed before the owner sets App__FullOperatorEmployeeIds, on production's shape: the console only reads —
        // for the owner too. That is the owner's choice over a default that hands out every power; the start-up log warns.
        using var c = new Console($"{Owner},{GroupHead}", namedFull: "", (GroupHead, OperatorRoleType.GroupHead));
        var owner = c.As(Owner);

        var me = Assert.IsType<OkObjectResult>(await owner.Me()).Value!;
        Assert.Equal(nameof(OperatorRoleType.GroupHead), Prop(me, "role"));
        Assert.Empty((string[])Prop(me, "permissions")!);
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await owner.CreateTenant(new CreateTenantRequest("yeni"))));
        Assert.Equal(StatusCodes.Status403Forbidden, StatusOf(await owner.Team()));
        Assert.Equal(StatusCodes.Status403Forbidden,
            StatusOf(await owner.SetOperatorRole(GroupHead, new OperatorRoleRequest(nameof(OperatorRoleType.Full)))));
    }

    [Fact]
    public async Task Naming_the_owner_gives_the_console_back_on_the_next_request()
    {
        // The same database, the owner's id now in App__FullOperatorEmployeeIds: Full, with nothing else to do.
        using var c = new Console($"{Owner},{GroupHead}", namedFull: Owner.ToString(), (GroupHead, OperatorRoleType.GroupHead));

        var me = Assert.IsType<OkObjectResult>(await c.As(Owner).Me()).Value!;
        Assert.Equal(nameof(OperatorRoleType.Full), Prop(me, "role"));
        Assert.Equal(StatusCodes.Status200OK, StatusOf(await c.As(Owner).Team()));
    }

    [Fact]
    public async Task A_Full_row_given_on_the_team_screen_counts_when_nobody_is_named()
    {
        // Not a default: a Full operator gave it, and the operator audit log says so. The row-less owner stays read-only.
        using var c = new Console($"{Owner},{GroupHead}", namedFull: "", (GroupHead, OperatorRoleType.Full));

        Assert.Equal(nameof(OperatorRoleType.Full),
            Prop(Assert.IsType<OkObjectResult>(await c.As(GroupHead).Me()).Value!, "role"));
        Assert.Equal(nameof(OperatorRoleType.GroupHead),
            Prop(Assert.IsType<OkObjectResult>(await c.As(Owner).Me()).Value!, "role"));
    }
}
