using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0A — who the manager desk lets a leave be filed for, in each of the three modes a company can be in
/// (docs/strukturlar-ve-selahiyyetler.md): Legacy decides by today's rule; Shadow still decides by it and records where
/// the permission model would differ; Enforced lets the model decide — a branch- or structure-scoped role reaches its
/// people, and a «no» from the model is a no. Every company is on Legacy today; these tests pin what switching one
/// would do to leave, so the refactoring (0B) keeps it.
///
/// The world is <see cref="AccessWorld"/>: M1 manages B1+B2 and works at B1; M3 manages B3 but works at B4; E1…E5 are
/// staff at B1…B5; the operator's row is at B2.
/// </summary>
public class LeaveAuthzModeTests
{
    private static readonly DateOnly D = LeaveWorld.Future;

    private sealed class CapturingSink : IAuthzShadowSink
    {
        public List<ShadowRecord> Records { get; } = [];
        public Task RecordAsync(AppDbContext db, ShadowRecord record, CancellationToken ct)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private static async Task<AccessWorld> WorldAsync(AuthzMode mode, Func<AccessWorld, Task>? arrange = null)
    {
        var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        if (arrange is not null)
            await arrange(w);
        using var db = w.Context(AccessWorld.TenantA);
        db.Tenants.Single(t => t.Id == AccessWorld.TenantA).AuthzMode = mode;
        await db.SaveChangesAsync();
        return w;
    }

    /// <summary>The desk as <paramref name="who"/>, on a context that consults the company's mode — a request's own.</summary>
    private static (ManagerController Desk, CapturingSink Sink) DeskAs(AccessWorld w, Guid who, EmployeeRole role)
    {
        var sink = new CapturingSink();
        var observer = new AuthzObserver(sink, new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthzObserver>.Instance,
            new OperatorAllowlist(new HashSet<Guid> { w.Operator }));
        var desk = new ManagerController(w.Context(AccessWorld.TenantA, observer), new Hasher(), new NoSummary(), w.Options)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
                },
            },
        };
        return (desk, sink);
    }

    private static async Task GiveAsync(AccessWorld w, Guid employee, string template, AccessScopeType scope,
        Guid? structure = null, Guid? branch = null)
    {
        using var db = w.Context(AccessWorld.TenantA);
        db.RoleAssignments.Add(new RoleAssignment
        {
            TenantId = AccessWorld.TenantA, EmployeeId = employee, AccessRoleId = db.AccessRoles.Single(r => r.TemplateKey == template).Id,
            Scope = scope, StructureId = structure, LocationId = branch, CreatedByEmployeeId = w.Admin1,
        });
        await db.SaveChangesAsync();
    }

    private static LeaveRecord Seed(AccessWorld w, Guid employee, DateOnly day)
    {
        using var db = w.Context(AccessWorld.TenantA);
        var leave = new LeaveRecord
        {
            TenantId = AccessWorld.TenantA, EmployeeId = employee, FromDate = day, ToDate = day, Type = LeaveType.Vacation,
            CreatedByEmployeeId = w.Admin1,
        };
        db.LeaveRecords.Add(leave);
        db.SaveChanges();
        return leave;
    }

    private static int Leaves(AccessWorld w, Guid employee)
    {
        using var db = w.Context(AccessWorld.TenantA);
        return db.LeaveRecords.AsNoTracking().Count(l => l.EmployeeId == employee);
    }

    private static LeaveRecordRequest Request(params Guid[] who) => new(who[0], D, D, LeaveType.Vacation, null, who);

    private static Task TimekeeperOfB1(AccessWorld w) => GiveAsync(w, w.E2, AccessRoleTemplates.Timekeeper, AccessScopeType.Branch, branch: w.B1);

    // ─── one person, three modes: E2 is plain staff at B2 and the company's timekeeper of B1 ─────────

    [Fact]
    public async Task Legacy_a_timekeeper_who_is_plain_staff_reaches_nobody_and_nothing_is_compared()
    {
        using var w = await WorldAsync(AuthzMode.Legacy, TimekeeperOfB1);
        var (desk, sink) = DeskAs(w, w.E2, EmployeeRole.Employee);

        var result = await desk.CreateLeave(Request(w.E1));

        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(result), Http.Error(result)));
        Assert.Empty(sink.Records);
        Assert.Equal(0, Leaves(w, w.E1));
    }

    [Fact]
    public async Task Shadow_today_still_refuses_and_the_disagreement_is_recorded()
    {
        using var w = await WorldAsync(AuthzMode.Shadow, TimekeeperOfB1);
        var (desk, sink) = DeskAs(w, w.E2, EmployeeRole.Employee);

        var result = await desk.CreateLeave(Request(w.E1));

        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(result), Http.Error(result)));
        var record = Assert.Single(sink.Records, r => r.Kind == ShadowRules.LeaveSubject);
        Assert.Equal((w.E2, w.E1.ToString(), false, true), (record.EmployeeId, record.TargetKey, record.Legacy, record.New));
        Assert.Equal(0, Leaves(w, w.E1));
    }

    [Fact]
    public async Task Enforced_the_timekeeper_reaches_their_branch_and_only_it()
    {
        using var w = await WorldAsync(AuthzMode.Enforced, TimekeeperOfB1);
        var (desk, _) = DeskAs(w, w.E2, EmployeeRole.Employee);

        var result = await desk.CreateLeave(Request(w.E1, w.E3));

        Assert.Equal(200, Http.Status(result));
        Assert.Equal(1, Http.Body(result).GetProperty("created").GetArrayLength());
        var skipped = Http.Body(result).GetProperty("skipped")[0];
        Assert.Equal((w.E3, "EmployeeNotManaged"), (skipped.GetProperty("employeeId").GetGuid(), skipped.GetProperty("reason").GetString()));
        Assert.Equal(1, Leaves(w, w.E1));
    }

    [Fact]
    public async Task Legacy_reads_a_leave_beyond_reach_as_not_found_and_enforced_lets_the_timekeeper_remove_it()
    {
        using var legacy = await WorldAsync(AuthzMode.Legacy, TimekeeperOfB1);
        var before = Seed(legacy, legacy.E1, D);
        var refused = await DeskAs(legacy, legacy.E2, EmployeeRole.Employee).Desk.DeleteLeave(before.Id);
        Assert.Equal((404, "NotFound"), (Http.Status(refused), Http.Error(refused)));

        using var enforced = await WorldAsync(AuthzMode.Enforced, TimekeeperOfB1);
        var after = Seed(enforced, enforced.E1, D);
        Assert.Equal(200, Http.Status(await DeskAs(enforced, enforced.E2, EmployeeRole.Employee).Desk.DeleteLeave(after.Id)));
        Assert.Equal(0, Leaves(enforced, enforced.E1));
    }

    // ─── a structure-scoped role ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Enforced_a_structure_operator_reaches_every_branch_of_the_structure_and_no_other()
    {
        var structure = Guid.NewGuid();
        using var w = await WorldAsync(AuthzMode.Enforced, async aw =>
        {
            using (var db = aw.Context(AccessWorld.TenantA))
            {
                db.Structures.Add(new Structure { Id = structure, TenantId = AccessWorld.TenantA, Name = "Mərkəz strukturu" });
                await db.SaveChangesAsync();
                foreach (var branch in new[] { aw.B1, aw.B2 })
                    db.Locations.Single(l => l.Id == branch).StructureId = structure;
                await db.SaveChangesAsync();
            }
            await GiveAsync(aw, aw.E4, AccessRoleTemplates.StructureOperator, AccessScopeType.Structure, structure: structure);
        });
        var (desk, _) = DeskAs(w, w.E4, EmployeeRole.Employee);

        var result = await desk.CreateLeave(Request(w.E1, w.E2, w.E3, w.Operator));

        Assert.Equal(200, Http.Status(result));
        Assert.Equal([w.E1, w.E2], Http.Body(result).GetProperty("created").EnumerateArray().Select(c => c.GetProperty("employeeId").GetGuid()));
        Assert.Equal([w.E3, w.Operator], Http.Body(result).GetProperty("skipped").EnumerateArray().Select(c => c.GetProperty("employeeId").GetGuid()));

        // The same role in a Legacy company reaches nobody.
        using var legacy = await WorldAsync(AuthzMode.Legacy, async lw =>
        {
            using (var db = lw.Context(AccessWorld.TenantA))
            {
                db.Structures.Add(new Structure { Id = structure, TenantId = AccessWorld.TenantA, Name = "Mərkəz strukturu" });
                await db.SaveChangesAsync();
                db.Locations.Single(l => l.Id == lw.B1).StructureId = structure;
                await db.SaveChangesAsync();
            }
            await GiveAsync(lw, lw.E4, AccessRoleTemplates.StructureOperator, AccessScopeType.Structure, structure: structure);
        });
        var refused = await DeskAs(legacy, legacy.E4, EmployeeRole.Employee).Desk.CreateLeave(Request(legacy.E1));
        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(refused), Http.Error(refused)));
    }

    // ─── today's managers once the model decides ────────────────────────────────────────────────────

    [Fact]
    public async Task Enforced_a_manager_reaches_exactly_the_people_legacy_gives_them()
    {
        foreach (var mode in new[] { AuthzMode.Legacy, AuthzMode.Enforced })
        {
            using var w = await WorldAsync(mode);
            var (desk, _) = DeskAs(w, w.M1, EmployeeRole.Manager);

            var result = await desk.CreateLeave(Request(w.E1, w.E2, w.M2, w.Admin1, w.M1, w.E3, w.Operator, w.OtherCompanyManager));

            var created = Http.Body(result).GetProperty("created").EnumerateArray().Select(c => c.GetProperty("employeeId").GetGuid()).ToHashSet();
            Assert.True(new HashSet<Guid> { w.E1, w.E2, w.M2, w.Admin1, w.M1 }.SetEquals(created), $"{mode}: {string.Join(", ", created.Select(w.Name))}");
        }
    }

    [Fact]
    public async Task An_operators_leave_is_refused_by_name_in_every_mode()
    {
        foreach (var mode in new[] { AuthzMode.Legacy, AuthzMode.Shadow, AuthzMode.Enforced })
        {
            using var w = await WorldAsync(mode);
            var leave = Seed(w, w.Operator, D);

            var result = await DeskAs(w, w.M1, EmployeeRole.Manager).Desk.DeleteLeave(leave.Id);

            Assert.Equal((403, "CannotManageOperator"), (Http.Status(result), Http.Error(result)));
        }
    }

    // ─── self ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Legacy_a_manager_may_always_file_and_remove_their_own_leave_even_where_they_manage_nothing_they_work_at()
    {
        // M3 manages B3 and works at B4.
        using var w = await WorldAsync(AuthzMode.Legacy);
        var (desk, _) = DeskAs(w, w.M3, EmployeeRole.Manager);

        Assert.Equal(200, Http.Status(await desk.CreateLeave(Request(w.M3))));
        var own = Seed(w, w.M3, D.AddDays(5));
        Assert.Equal(200, Http.Status(await DeskAs(w, w.M3, EmployeeRole.Manager).Desk.DeleteLeave(own.Id)));
    }

    [Fact]
    public async Task Enforced_and_shadow_agree_that_a_manager_may_file_and_remove_their_own_leave()
    {
        // M3 manages B3 and works at B4, so no grant of theirs covers their own branch — and still the model says yes
        // for self, as today's rule does: nothing is refused and nothing is recorded. (Checked because the opposite
        // was expected; OutOfScope is not reached through self.)
        using var enforced = await WorldAsync(AuthzMode.Enforced);
        Assert.Equal(200, Http.Status(await DeskAs(enforced, enforced.M3, EmployeeRole.Manager).Desk.CreateLeave(Request(enforced.M3))));
        var own = Seed(enforced, enforced.M3, D.AddDays(5));
        Assert.Equal(200, Http.Status(await DeskAs(enforced, enforced.M3, EmployeeRole.Manager).Desk.DeleteLeave(own.Id)));

        using var shadow = await WorldAsync(AuthzMode.Shadow);
        var (desk, sink) = DeskAs(shadow, shadow.M3, EmployeeRole.Manager);
        Assert.Equal(200, Http.Status(await desk.CreateLeave(Request(shadow.M3))));
        Assert.DoesNotContain(sink.Records, r => r.Kind == ShadowRules.LeaveSubject);
    }
}
