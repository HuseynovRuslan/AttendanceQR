using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Opt-in company features (TenantFeatures.OptIn): off for every company until the operator switches one on, one
/// company and one feature at a time, every change audited in the console and in the company's own log, enforced
/// on the server on every request, and never reaching another company.
/// </summary>
public class CompanyFeatureFlagsTests
{
    private static readonly string[] OptInKeys =
        [TenantFeatures.SiteVisits, TenantFeatures.HourlyLeave, TenantFeatures.ExitFaceCheck, TenantFeatures.HrLeave];

    // ---- the resolver -------------------------------------------------------------------------------------------

    [Fact]
    public void Every_opt_in_feature_is_off_for_a_company_that_never_switched_it_on()
    {
        foreach (var key in OptInKeys)
        {
            Assert.False(TenantFeatures.IsEnabled(null, null, key));
            Assert.False(TenantFeatures.IsEnabled("", "", key));
            // A company that turned opt-OUT features off is no different.
            Assert.False(TenantFeatures.IsEnabled("payroll,announcements", null, key));
        }
    }

    [Fact]
    public void Switching_one_on_turns_on_that_one_alone()
    {
        var csv = TenantFeatures.ToEnabledCsv(new[] { TenantFeatures.HourlyLeave });
        Assert.True(TenantFeatures.IsEnabled(null, csv, TenantFeatures.HourlyLeave));
        Assert.False(TenantFeatures.IsEnabled(null, csv, TenantFeatures.SiteVisits));
        Assert.False(TenantFeatures.IsEnabled(null, csv, TenantFeatures.ExitFaceCheck));
    }

    [Fact]
    public void An_opt_in_key_is_never_read_from_the_opt_out_list_and_the_old_overload_fails_closed()
    {
        // The disabled list cannot switch an opt-in feature ON by leaving it out, nor can the opt-out
        // overload, which does not see the enabled list.
        foreach (var key in OptInKeys)
        {
            Assert.False(TenantFeatures.IsEnabled(null, key));
            Assert.False(TenantFeatures.IsEnabled("payroll", key));
        }
    }

    [Fact]
    public void Opt_out_features_behave_exactly_as_before()
    {
        Assert.True(TenantFeatures.IsEnabled(null, TenantFeatures.Payroll));
        Assert.True(TenantFeatures.IsEnabled(null, null, TenantFeatures.Payroll));
        Assert.False(TenantFeatures.IsEnabled("payroll", null, TenantFeatures.Payroll));
        Assert.False(TenantFeatures.IsEnabled("payroll", TenantFeatures.Payroll));
        // An opt-out key in the ENABLED list changes nothing.
        Assert.False(TenantFeatures.IsEnabled("payroll", "payroll", TenantFeatures.Payroll));
        // The plan endpoint's CSV still only stores opt-out keys — an opt-in key cannot be parked there.
        Assert.Equal("payroll", TenantFeatures.ToCsv(new[] { "payroll", TenantFeatures.HourlyLeave }));
    }

    [Fact]
    public void The_enabled_list_keeps_known_keys_only_in_catalogue_order()
    {
        var csv = TenantFeatures.ToEnabledCsv(new[] { "EXIT_FACE_CHECK", "nonsense", "payroll", "site_visits", "site_visits" });
        Assert.Equal("site_visits,exit_face_check", csv);
        Assert.Null(TenantFeatures.ToEnabledCsv(Array.Empty<string>()));
        Assert.Null(TenantFeatures.ToEnabledCsv(new[] { "payroll" }));
        Assert.Equal(new[] { TenantFeatures.SiteVisits, TenantFeatures.ExitFaceCheck }, TenantFeatures.ParseEnabled("exit_face_check,bogus,site_visits"));
    }

    // ---- the server gate ----------------------------------------------------------------------------------------

    [Fact]
    public async Task The_gate_refuses_an_opt_in_feature_until_it_is_on_and_only_for_that_company()
    {
        using var w = new AccessWorld();
        var a = Tenant(AccessWorld.TenantA);
        var b = Tenant(AccessWorld.TenantB);
        await using var dbA = w.Context(a);
        await using var dbB = w.Context(b);

        Assert.Equal(StatusCodes.Status403Forbidden, (await GateAsync(dbA, a, TenantFeatures.HourlyLeave)).Status);

        await SetEnabledAsync(w, AccessWorld.TenantA, TenantFeatures.HourlyLeave);

        Assert.Null((await GateAsync(dbA, a, TenantFeatures.HourlyLeave)).Status);              // A: on
        Assert.Equal(StatusCodes.Status403Forbidden, (await GateAsync(dbB, b, TenantFeatures.HourlyLeave)).Status); // B: still off
        Assert.Equal(StatusCodes.Status403Forbidden, (await GateAsync(dbA, a, TenantFeatures.SiteVisits)).Status);  // A: only that one
    }

    [Fact]
    public async Task Switching_off_takes_effect_on_the_next_request()
    {
        using var w = new AccessWorld();
        var a = Tenant(AccessWorld.TenantA);
        await using var db = w.Context(a);
        await SetEnabledAsync(w, AccessWorld.TenantA, TenantFeatures.ExitFaceCheck);
        Assert.Null((await GateAsync(db, a, TenantFeatures.ExitFaceCheck)).Status);

        await SetEnabledAsync(w, AccessWorld.TenantA);
        Assert.Equal(StatusCodes.Status403Forbidden, (await GateAsync(db, a, TenantFeatures.ExitFaceCheck)).Status);
    }

    [Fact]
    public async Task The_gate_leaves_opt_out_features_as_they_were()
    {
        using var w = new AccessWorld();
        var a = Tenant(AccessWorld.TenantA);
        await using var db = w.Context(a);
        Assert.Null((await GateAsync(db, a, TenantFeatures.Payroll)).Status);

        // A company row that cannot be found: an opt-out feature stays on as it always did, an opt-in one stays off.
        var ghost = Tenant(Guid.NewGuid());
        await using var ghostDb = w.Context(ghost);
        Assert.Null((await GateAsync(ghostDb, ghost, TenantFeatures.Payroll)).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await GateAsync(ghostDb, ghost, TenantFeatures.SiteVisits)).Status);
    }

    // ---- the operator console -----------------------------------------------------------------------------------

    [Fact]
    public async Task The_operator_switches_one_feature_and_both_logs_record_it_in_one_save()
    {
        using var h = new ConsoleRig();
        var ok = Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, "hourly_leave", new TenantFeatureRequest(true)));
        Assert.True(Prop<bool>(ok.Value!, "changed"));
        Assert.True(Prop<bool>(ok.Value!, "enabled"));
        Assert.Equal("hourly_leave", h.Customer().EnabledFeatures);

        var companyRow = Assert.Single(h.CompanyAudit());
        Assert.Equal(AuditEventType.CompanyFeatureChanged, companyRow.EventType);
        Assert.Equal(h.CustomerId, companyRow.TenantId);
        Assert.Null(companyRow.EmployeeId);
        Assert.Contains("Saatlıq icazə", companyRow.Reason);
        Assert.Contains("açıldı", companyRow.Reason);

        var consoleRow = Assert.Single(h.ConsoleAudit("TenantFeatureChanged"));
        Assert.Equal(h.CustomerId, consoleRow.TargetTenantId);
        Assert.Contains("bağlı → açıq", consoleRow.Details);
    }

    [Fact]
    public async Task Asking_for_the_state_it_is_already_in_changes_and_audits_nothing()
    {
        using var h = new ConsoleRig();
        await h.Controller.SetFeature(h.CustomerId, TenantFeatures.SiteVisits, new TenantFeatureRequest(true));
        var again = Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.SiteVisits, new TenantFeatureRequest(true)));
        Assert.False(Prop<bool>(again.Value!, "changed"));
        Assert.Single(h.CompanyAudit());
        Assert.Single(h.ConsoleAudit("TenantFeatureChanged"));

        // Off when already off: nothing either.
        var off = Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(false)));
        Assert.False(Prop<bool>(off.Value!, "changed"));
        Assert.Single(h.CompanyAudit());
    }

    [Fact]
    public async Task Each_switch_is_independent_and_switching_one_off_keeps_the_others()
    {
        using var h = new ConsoleRig();
        foreach (var key in OptInKeys)
            await h.Controller.SetFeature(h.CustomerId, key, new TenantFeatureRequest(true));
        Assert.Equal("site_visits,hourly_leave,exit_face_check,hr_leave", h.Customer().EnabledFeatures);

        await h.Controller.SetFeature(h.CustomerId, TenantFeatures.HourlyLeave, new TenantFeatureRequest(false));
        Assert.Equal("site_visits,exit_face_check,hr_leave", h.Customer().EnabledFeatures);
        Assert.Equal(OptInKeys.Length + 1, h.CompanyAudit().Count);
        Assert.Contains(h.CompanyAudit(), r => r.Reason!.Contains("Saatlıq icazə: bağlandı"));
        // The opt-out list is not touched by any of it.
        Assert.Null(h.Customer().DisabledFeatures);
    }

    [Fact]
    public async Task Only_known_opt_in_keys_and_existing_companies_are_accepted()
    {
        using var h = new ConsoleRig();
        Assert.IsType<BadRequestObjectResult>(await h.Controller.SetFeature(h.CustomerId, "payroll", new TenantFeatureRequest(true)));
        Assert.IsType<BadRequestObjectResult>(await h.Controller.SetFeature(h.CustomerId, "teleport", new TenantFeatureRequest(true)));
        Assert.IsType<NotFoundObjectResult>(await h.Controller.SetFeature(Guid.NewGuid(), "site_visits", new TenantFeatureRequest(true)));
        Assert.Null(h.Customer().EnabledFeatures);
        Assert.Empty(h.CompanyAudit());
    }

    [Theory]
    [InlineData(OperatorRoleType.Support)]
    [InlineData(OperatorRoleType.Billing)]
    [InlineData(OperatorRoleType.GroupHead)]
    public async Task Only_an_operator_who_manages_companies_may_switch_features(OperatorRoleType role)
    {
        using var h = new ConsoleRig(role);
        var refused = Assert.IsType<ObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.SiteVisits, new TenantFeatureRequest(true)));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Null(h.Customer().EnabledFeatures);
    }

    [Fact]
    public async Task Someone_who_is_not_an_operator_cannot_switch_anything()
    {
        using var h = new ConsoleRig(notOperator: true);
        var refused = Assert.IsType<ObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.SiteVisits, new TenantFeatureRequest(true)));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task A_new_company_starts_with_every_opt_in_feature_off()
    {
        using var h = new ConsoleRig();
        var ok = Assert.IsType<OkObjectResult>(await h.Controller.CreateTenant(new CreateTenantRequest(
            Slug: "yeni-sirket", DisplayName: "Yeni şirkət", AdminName: "Admin", AdminPhone: "0501234567")));
        var id = Prop<Guid>(ok.Value!, "id");
        var row = h.Db.Tenants.AsNoTracking().Single(t => t.Id == id);
        Assert.Null(row.EnabledFeatures);
        foreach (var key in OptInKeys)
            Assert.False(TenantFeatures.IsEnabled(row.DisabledFeatures, row.EnabledFeatures, key));
    }

    // ---- the client delivery ------------------------------------------------------------------------------------

    [Fact]
    public async Task The_panel_is_told_which_opt_in_features_are_on_for_its_own_company_only()
    {
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        await SetEnabledAsync(w, AccessWorld.TenantB, TenantFeatures.SiteVisits);
        await SetEnabledAsync(w, AccessWorld.TenantA, TenantFeatures.HourlyLeave);

        var me = new MeController(w.Context(AccessWorld.TenantA), new MemoryCache(new MemoryCacheOptions()))
        {
            ControllerContext = Ctx(w.Admin1, "Admin"),
        };
        var ok = Assert.IsType<OkObjectResult>(await me.Access());
        Assert.Equal(new[] { TenantFeatures.HourlyLeave }, Prop<IReadOnlyList<string>>(ok.Value!, "features"));
    }

    // ---- the check-out's copy of the switches (CompanySwitches; owner's decisions 4 and 7, 08.12.2026) ------------
    //
    // A check-out used to read the company's switches every time, on a savepoint of its own inside the scan's
    // transaction, to learn whether «Çıxış selfisi» applies. Now a «no» is kept for half a minute per company. A «yes» is
    // never kept: with more than one server, the operator's switch drops the copy only where it ran, and a «yes» kept on
    // another server would go on taking exit selfies for up to half a minute after the module was switched off.

    [Fact]
    public async Task A_company_without_the_module_is_asked_once_in_half_a_minute_one_with_it_on_every_check_out()
    {
        using var w = new AccessWorld();
        await SetEnabledAsync(w, AccessWorld.TenantA, TenantFeatures.ExitFaceCheck);
        // B has another module on, not this one: its «no» to the exit selfie is kept all the same.
        await SetEnabledAsync(w, AccessWorld.TenantB, TenantFeatures.HourlyLeave);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var reads = new SwitchReads();
        using var a = w.Context(AccessWorld.TenantA);
        using var b = w.Context(AccessWorld.TenantB);

        Assert.False((await CompanySwitches.IsOnAsync(b, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.False((await CompanySwitches.IsOnAsync(b, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.Equal(1, reads.Count);

        // A, with the module on, is asked on every check-out — and the copy is per company: A is never handed B's «no».
        Assert.True((await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.True((await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.Equal(3, reads.Count);

        // And per switch: B's kept «no» to the exit selfie says nothing about B's own module, which is read as it is.
        Assert.True((await CompanySwitches.IsOnAsync(b, cache, TenantFeatures.HourlyLeave, reads.Run)).On);
        Assert.Equal(4, reads.Count);

        // Only the enabled list is read, which cannot answer for an opt-OUT feature: asking for one is a mistake.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CompanySwitches.IsOnAsync(a, cache, TenantFeatures.Payroll, reads.Run));
    }

    [Fact]
    public async Task A_switch_off_made_anywhere_is_obeyed_at_once_a_switch_on_past_the_console_within_half_a_minute()
    {
        using var w = new AccessWorld();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var reads = new SwitchReads();
        using var a = w.Context(AccessWorld.TenantA);
        Assert.False((await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);

        // Switched on straight in the database, past the console: the kept «no» stands until it runs out (30 s). The
        // module starts late, never early.
        await SetEnabledAsync(w, AccessWorld.TenantA, TenantFeatures.ExitFaceCheck);
        Assert.False((await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.Equal(TimeSpan.FromSeconds(30), CompanySwitches.KeptFor);

        // What the console's switch does after its commit: the next check-out reads the list as it now is.
        CompanySwitches.Forget(cache, AccessWorld.TenantA);
        Assert.True((await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);

        // Switched off straight in the database, with nothing forgotten anywhere: the very next check-out obeys it.
        await SetEnabledAsync(w, AccessWorld.TenantA);
        Assert.False((await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.Equal(3, reads.Count);
    }

    [Fact]
    public async Task A_read_that_failed_is_not_kept_nor_one_a_switch_overtook()
    {
        using var w = new AccessWorld();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var reads = new SwitchReads();
        using var a = w.Context(AccessWorld.TenantA);

        // The read failed (the scan's savepoint swallowed it): «off» for this check-out, and nothing kept.
        var (on, failed) = await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck,
            _ => Task.FromResult<Exception?>(new TimeoutException()));
        Assert.False(on);
        Assert.IsType<TimeoutException>(failed);
        await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run);
        Assert.Equal(1, reads.Count);

        // The console's switch lands while a check-out is reading the list: the «no» that check-out read is not kept.
        CompanySwitches.Forget(cache, AccessWorld.TenantA);
        await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, async read =>
        {
            await read();
            CompanySwitches.Forget(cache, AccessWorld.TenantA);
            return null;
        });
        await CompanySwitches.IsOnAsync(a, cache, TenantFeatures.ExitFaceCheck, reads.Run);
        Assert.Equal(2, reads.Count);
    }

    [Fact]
    public async Task The_operators_switch_is_seen_by_the_next_check_out_not_half_a_minute_later()
    {
        using var h = new ConsoleRig();
        using var customer = h.CustomerContext();
        var reads = new SwitchReads();
        Assert.False((await CompanySwitches.IsOnAsync(customer, h.Cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);

        Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(true)));
        Assert.True((await CompanySwitches.IsOnAsync(customer, h.Cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);

        Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(false)));
        Assert.False((await CompanySwitches.IsOnAsync(customer, h.Cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.Equal(3, reads.Count);
    }

    // ---- more than one server (owner's decision 7, 08.12.2026) ------------------------------------------------------
    //
    // Each server has a memory of its own over the one database. The console's switch runs on one of them, and drops
    // only that one's copy.

    [Fact]
    public async Task Two_servers_a_switch_off_on_one_is_obeyed_by_the_others_very_next_check_out()
    {
        using var h = new ConsoleRig();                                     // server A: the console runs here (h.Cache)
        using var customer = h.CustomerContext();
        var serverB = new MemoryCache(new MemoryCacheOptions());           // server B: its own memory, the same database
        var reads = new SwitchReads();

        Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(true)));
        // B's check-outs take exit selfies, each of them asking the database.
        Assert.True((await CompanySwitches.IsOnAsync(customer, serverB, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.True((await CompanySwitches.IsOnAsync(customer, serverB, TenantFeatures.ExitFaceCheck, reads.Run)).On);

        // Switched off on A. A's Forget never reaches B's memory, and B's next check-out takes no selfie all the same.
        Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(false)));
        Assert.False((await CompanySwitches.IsOnAsync(customer, serverB, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.Equal(3, reads.Count);
    }

    [Fact]
    public async Task Two_servers_a_switch_on_reaches_the_other_within_half_a_minute()
    {
        using var h = new ConsoleRig();
        using var customer = h.CustomerContext();
        var serverB = new MemoryCache(new MemoryCacheOptions());
        var reads = new SwitchReads();

        // B has answered «no», and keeps it.
        Assert.False((await CompanySwitches.IsOnAsync(customer, serverB, TenantFeatures.ExitFaceCheck, reads.Run)).On);

        // Switched on at A: A's next check-out sees it at once. B's kept «no» stands until it runs out, so the module starts
        // on B up to 30 s late — and nothing runs there that the company has not allowed.
        Assert.IsType<OkObjectResult>(
            await h.Controller.SetFeature(h.CustomerId, TenantFeatures.ExitFaceCheck, new TenantFeatureRequest(true)));
        Assert.True((await CompanySwitches.IsOnAsync(customer, h.Cache, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.False((await CompanySwitches.IsOnAsync(customer, serverB, TenantFeatures.ExitFaceCheck, reads.Run)).On);
        Assert.Equal(2, reads.Count);
        Assert.Equal(TimeSpan.FromSeconds(30), CompanySwitches.KeptFor);
    }

    /// <summary>The way a check-out makes its read, counted.</summary>
    private sealed class SwitchReads
    {
        public int Count { get; private set; }

        public async Task<Exception?> Run(Func<Task> read)
        {
            Count++;
            await read();
            return null;
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static TenantContext Tenant(Guid id)
    {
        var t = new TenantContext();
        t.Resolve(id);
        return t;
    }

    private static async Task SetEnabledAsync(AccessWorld w, Guid tenantId, params string[] keys)
    {
        await using var db = w.Context(tenantId);
        var row = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        row.EnabledFeatures = TenantFeatures.ToEnabledCsv(keys);
        await db.SaveChangesAsync();
    }

    private static async Task<(int? Status, bool RanNext)> GateAsync(AppDbContext db, ITenantContext tenant, string key)
    {
        var filter = new RequireFeatureFilter(key, tenant, db);
        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
        var ran = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(action, new List<IFilterMetadata>(), new object()));
        });
        return ((context.Result as ObjectResult)?.StatusCode, ran);
    }

    private static ControllerContext Ctx(Guid who, string role) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            // Phase 0 (SEC-005): the console takes only operator-login's session.
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", who.ToString()), new Claim("role", role),
                 new Claim(OperatorSession.ClaimType, OperatorSession.ClaimValue)], "test")),
        },
    };

    private static T Prop<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;

    /// <summary>An operator in their own company and one customer company, as the console sees them.</summary>
    private sealed class ConsoleRig : IDisposable
    {
        private static readonly Guid OperatorTenantId = Guid.Parse("00000000-0000-0000-0000-0000000000f1");
        private readonly string _database = $"features-{Guid.NewGuid()}";
        public AppDbContext Db { get; }
        public SuperAdminController Controller { get; }
        public Guid OperatorId { get; } = Guid.NewGuid();
        public Guid CustomerId { get; } = Guid.NewGuid();

        /// <summary>The server's one cache, as the console and the scan share it.</summary>
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());

        public ConsoleRig(OperatorRoleType? role = null, bool notOperator = false)
        {
            var tenant = new TenantContext();
            tenant.Resolve(OperatorTenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options,
                tenant);
            Db.Tenants.Add(new Tenant { Id = OperatorTenantId, Name = "Operator", Slug = "operator", DisplayName = "Operator", IsActive = true });
            Db.Tenants.Add(new Tenant { Id = CustomerId, Name = "Müştəri", Slug = "musteri", DisplayName = "Müştəri", IsActive = true });
            Db.Employees.Add(new Employee
            {
                Id = OperatorId, TenantId = OperatorTenantId, FullName = "Operator Özü", Role = EmployeeRole.Admin,
                IsActive = true, PasswordHash = "h", LocationId = Guid.NewGuid(),
            });
            if (role is OperatorRoleType r)
                Db.OperatorProfiles.Add(new OperatorProfile { EmployeeId = OperatorId, Role = r });
            Db.SaveChanges();

            Controller = new SuperAdminController(Db, tenant, new Hasher(), new Jwt(),
                new AppOptions
                {
                    SuperAdminEmployeeIds = notOperator ? Guid.NewGuid().ToString() : OperatorId.ToString(),
                    // Phase 0 (SEC-032): an operator with no role row is Full only when the owner names them so.
                    FullOperatorEmployeeIds = role is null && !notOperator ? OperatorId.ToString() : "",
                    TimeZone = "Asia/Baku",
                },
                cache: Cache)
            {
                ControllerContext = Ctx(OperatorId, "Admin"),
            };
        }

        public Tenant Customer() => Db.Tenants.AsNoTracking().Single(t => t.Id == CustomerId);

        /// <summary>A request of the customer company's own — a scan's — on the same database.</summary>
        public AppDbContext CustomerContext()
        {
            var tenant = new TenantContext();
            tenant.Resolve(CustomerId);
            return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options, tenant);
        }

        public List<AuditLog> CompanyAudit() =>
            Db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
                .Where(a => a.TenantId == CustomerId && a.EventType == AuditEventType.CompanyFeatureChanged).ToList();

        public List<SuperAdminAuditLog> ConsoleAudit(string action) =>
            Db.SuperAdminAuditLogs.AsNoTracking().Where(a => a.Action == action).ToList();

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
        public string GenerateImpersonationToken(Employee employee, Guid by, bool readOnly = false) => "imp";
    }
}
