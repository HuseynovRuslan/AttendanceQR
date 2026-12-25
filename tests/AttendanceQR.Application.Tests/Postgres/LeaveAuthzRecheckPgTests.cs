using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Leaves;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Tests.Leaves;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// HR Faza 0D — the manager desk asks again, under the person's lock, whom it may act on (ManagerController
/// .LeaveSubjectsNowAsync). Its gate answers before the request waits at the lock; whatever changes while it waits — the
/// person moved to another branch or company, the branch taken off the manager, the manager demoted, switched off, or
/// their assignment revoked, the company suspended or switched back to today's rule — is what the request is decided
/// by. Refused under the lock, a filing answers as the gate does (403 «EmployeeNotManaged», or the person skipped in a
/// batch) and a removal as a leave out of reach (404 «NotFound»), and neither writes a leave, an audit row, a rebuild
/// note or a rebuild. A change that does not touch the request's reach changes nothing.
///
/// Each test meets two requests without timing (<see cref="LeaveLockProbe"/>): an admin's filing for the same person is
/// stopped holding that person's lock, the manager's request is started and seen waiting for it in pg_locks, the change
/// is committed from a connection of its own, and only then does the admin go on.
/// </summary>
public class LeaveAuthzRecheckPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000001ea0d5");
    private static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-0000001ea0d6");

    /// <summary>The manager's day: past, so a request that got through would leave rebuild notes and a rebuild. The
    /// admin's holding filing is for <see cref="LeaveWorld.Future"/>, which leaves neither.</summary>
    private static readonly DateOnly Day = LeaveWorld.Today.AddDays(-3);

    private sealed record World(
        Guid Branch, Guid OtherBranch, Guid ForeignBranch, Guid Admin, Guid Manager, Guid Manager2, Guid Timekeeper,
        Guid Staff1, Guid Staff2);

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class CapturingSink : IAuthzShadowSink
    {
        public List<ShadowRecord> Records { get; } = [];

        public Task RecordAsync(AppDbContext db, ShadowRecord record, CancellationToken ct)
        {
            lock (Records)
                Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private static AppDbContext Context(PgDatabase pg, Guid tenantId, IAuthzObserver? observer = null, params IInterceptor[] interceptors)
    {
        var tenant = new TenantContext();
        tenant.Resolve(tenantId);
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(pg.ConnectionString)
            .AddInterceptors(interceptors)
            .Options, tenant, observer);
    }

    private static AppDbContext Context(PgDatabase pg) => Context(pg, TenantId);

    private static async Task<World> SeedAsync(PgDatabase pg, AuthzMode mode = AuthzMode.Legacy)
    {
        var w = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var db = Context(pg))
        {
            db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "leave-0d-recheck", DisplayName = "T", IsActive = true, AuthzMode = mode });
            db.Tenants.Add(new Tenant { Id = OtherTenantId, Name = "O", Slug = "leave-0d-recheck-o", DisplayName = "O", IsActive = true });
            await db.SaveChangesAsync();
        }
        await using (var db = Context(pg))
        {
            db.Locations.Add(Branch(w.Branch));
            db.Locations.Add(Branch(w.OtherBranch));
            foreach (var (id, role, name) in new[]
                     {
                         (w.Admin, EmployeeRole.Admin, "Admin"), (w.Manager, EmployeeRole.Manager, "Menecer"),
                         (w.Manager2, EmployeeRole.Manager, "İkinci Menecer"), (w.Timekeeper, EmployeeRole.Employee, "Tabelçi"),
                         (w.Staff1, EmployeeRole.Employee, "Birinci İşçi"), (w.Staff2, EmployeeRole.Employee, "İkinci İşçi"),
                     })
                db.Employees.Add(Person(id, role, name, w.Branch));
            db.ManagedLocations.Add(new ManagedLocation { EmployeeId = w.Manager, LocationId = w.Branch });
            db.ManagedLocations.Add(new ManagedLocation { EmployeeId = w.Manager2, LocationId = w.Branch });
            // The timekeeper: plain staff by today's role, «leaves.manage» over the branch by the permission model.
            var timekeeping = new AccessRole
            {
                Name = "Tabelçi (test)",
                Permissions = [AccessPermissions.EmployeesView, AccessPermissions.LeavesView, AccessPermissions.LeavesManage],
            };
            db.AccessRoles.Add(timekeeping);
            db.RoleAssignments.Add(new RoleAssignment
            {
                EmployeeId = w.Timekeeper, AccessRoleId = timekeeping.Id, Scope = AccessScopeType.Branch, LocationId = w.Branch,
                CreatedByEmployeeId = w.Admin,
            });
            await db.SaveChangesAsync();
        }
        await using (var db = Context(pg, OtherTenantId))
        {
            db.Locations.Add(Branch(w.ForeignBranch));
            await db.SaveChangesAsync();
        }
        return w;
    }

    private static Location Branch(Guid id) => new()
    {
        Id = id, Name = "Ofis", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
        LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
    };

    private static Employee Person(Guid id, EmployeeRole role, string name, Guid branch) => new()
    {
        Id = id, FullName = name, Email = $"{id:N}@t.local", Role = role, LocationId = branch, IsActive = true,
        PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddYears(-1),
    };

    private static ControllerContext As(Guid who, EmployeeRole role) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
        },
    };

    private static AdminLeaveController AdminDesk(PgDatabase pg, World w, IInterceptor pause) =>
        new(Context(pg, TenantId, null, pause), new RecordingSummaries(), new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(w.Admin, EmployeeRole.Admin) };

    /// <summary>The manager desk as <paramref name="who"/>. With <paramref name="sink"/> its context carries the permission
    /// model's observer, as a request's does — the company's mode decides; without it, today's rule decides.</summary>
    private static ManagerController ManagerDesk(PgDatabase pg, Guid who, RecordingSummaries summaries, CapturingSink? sink = null)
    {
        var observer = sink is null
            ? null
            : new AuthzObserver(sink, new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthzObserver>.Instance,
                new OperatorAllowlist(new HashSet<Guid>()));
        return new ManagerController(Context(pg, TenantId, observer), new Hasher(), summaries, new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(who, EmployeeRole.Manager) };
    }

    private static LeaveRecordRequest Request(DateOnly day, params Guid[] people) => new(people[0], day, day, LeaveType.Vacation, null, people);

    private static async Task SqlAsync(PgDatabase pg, string sql)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>What is committed while the manager's request waits, by name.</summary>
    private static string Change(World w, string change) => change switch
    {
        "the person moved to another branch" => $"""UPDATE "Employees" SET "LocationId" = '{w.OtherBranch}' WHERE "Id" = '{w.Staff1}'""",
        "the person moved to another company" =>
            $"""UPDATE "Employees" SET "TenantId" = '{OtherTenantId}', "LocationId" = '{w.ForeignBranch}' WHERE "Id" = '{w.Staff1}'""",
        "the branch taken off the manager" => $"""DELETE FROM "ManagedLocations" WHERE "EmployeeId" = '{w.Manager}'""",
        // As AdminController.Update demotes: the role and the token's version. The branches are left on purpose — the
        // role alone must be enough.
        "the manager demoted" =>
            $"""UPDATE "Employees" SET "Role" = {(int)EmployeeRole.Employee}, "TokenVersion" = "TokenVersion" + 1 WHERE "Id" = '{w.Manager}'""",
        "the manager switched off" => $"""UPDATE "Employees" SET "IsActive" = false WHERE "Id" = '{w.Manager}'""",
        "the company suspended" => $"""UPDATE "Tenants" SET "IsActive" = false WHERE "Id" = '{TenantId}'""",
        "the assignment revoked" => $"""UPDATE "RoleAssignments" SET "RevokedAtUtc" = now() WHERE "EmployeeId" = '{w.Timekeeper}'""",
        "the company back on today's rule" => $"""UPDATE "Tenants" SET "AuthzMode" = {(int)AuthzMode.Legacy} WHERE "Id" = '{TenantId}'""",
        // Changes beside the request's reach.
        "another person moved" => $"""UPDATE "Employees" SET "LocationId" = '{w.OtherBranch}' WHERE "Id" = '{w.Staff2}'""",
        "the person renamed" => $"""UPDATE "Employees" SET "FullName" = 'Yeni Ad' WHERE "Id" = '{w.Staff1}'""",
        "another manager's branch taken" => $"""DELETE FROM "ManagedLocations" WHERE "EmployeeId" = '{w.Manager2}'""",
        _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
    };

    /// <summary>
    /// The admin files <see cref="LeaveWorld.Future"/> for <paramref name="held"/> and is stopped holding that person's
    /// lock; <paramref name="manager"/> is started there; once the database shows it waiting for that very lock,
    /// <paramref name="change"/> is committed; then the admin goes on, and the manager's answer is returned.
    /// </summary>
    private static async Task<IActionResult> WhileTheManagerWaitsAsync(
        PgDatabase pg, World w, Guid held, Func<Task<IActionResult>> manager, string change)
    {
        var pause = PauseAt.FirstLeaveLock();
        var (admin, second, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => AdminDesk(pg, w, pause).Create(Request(LeaveWorld.Future, held)),
            manager,
            async (_, _) => await SqlAsync(pg, Change(w, change)));

        Assert.Equal(200, Http.Status(admin));
        Assert.Equal(LeaveLockProbe.Shown(TenantId, held), Assert.IsType<LockWait>(wait).Key);
        return await second;
    }

    /// <summary>Leaves on the manager's <see cref="Day"/>, in either company.</summary>
    private static async Task<List<LeaveRecord>> ManagersLeavesAsync(PgDatabase pg)
    {
        await using var db = Context(pg);
        return await db.LeaveRecords.IgnoreQueryFilters().AsNoTracking().Where(l => l.FromDate == Day).ToListAsync();
    }

    private static async Task<List<AuditLog>> LeaveAuditAsync(PgDatabase pg, AuditEventType type)
    {
        await using var db = Context(pg);
        return await db.AuditLogs.IgnoreQueryFilters().AsNoTracking().Where(a => a.EventType == type).ToListAsync();
    }

    /// <summary>Nothing of the manager's request is anywhere: no leave on its day, no audit row of its own (the admin's
    /// one filing is the only «created»), no rebuild note, no rebuild, no lock left behind.</summary>
    private static async Task AssertTheManagerWroteNothingAsync(PgDatabase pg, World w, RecordingSummaries summaries, params Guid[] seeded)
    {
        Assert.Empty((await ManagersLeavesAsync(pg)).Where(l => !seeded.Contains(l.Id)));
        var created = Assert.Single(await LeaveAuditAsync(pg, AuditEventType.LeaveRecordCreated));
        Assert.Contains(w.Admin.ToString(), created.Reason, StringComparison.Ordinal);
        Assert.Empty(await LeaveAuditAsync(pg, AuditEventType.LeaveRecordDeleted));
        await using (var db = Context(pg))
            Assert.Equal(0, await db.PendingSummaryRebuilds.IgnoreQueryFilters().CountAsync());
        Assert.Empty(summaries.Rebuilt);
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
        await using (var db = Context(pg))
            await LeaveLockProbe.AssertAuditMatchesLeavesAsync(db, seeded);
    }

    private static async Task<LeaveRecord> SeedLeaveAsync(PgDatabase pg, World w)
    {
        var leave = new LeaveRecord
        {
            EmployeeId = w.Staff1, FromDate = Day, ToDate = Day, Type = LeaveType.Sick, CreatedByEmployeeId = w.Manager,
        };
        await using var db = Context(pg);
        db.LeaveRecords.Add(leave);
        await db.SaveChangesAsync();
        return leave;
    }

    // ─── filing ──────────────────────────────────────────────────────────────────────────────────────

    [PgTheory]
    [InlineData("the person moved to another branch")]
    [InlineData("the person moved to another company")]
    [InlineData("the branch taken off the manager")]
    [InlineData("the manager demoted")]
    [InlineData("the manager switched off")]
    [InlineData("the company suspended")]
    public async Task A_filing_whose_reach_is_lost_while_it_waits_for_the_lock_is_refused_as_the_gate_refuses_and_writes_nothing(string change)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var summaries = new RecordingSummaries();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Manager, summaries).CreateLeave(Request(Day, w.Staff1)), change);

        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(answer), Http.Error(answer)));
        await AssertTheManagerWroteNothingAsync(pg, w, summaries);
    }

    [PgTheory]
    [InlineData("another person moved")]
    [InlineData("the person renamed")]
    [InlineData("another manager's branch taken")]
    public async Task A_filing_that_waits_through_a_change_beside_its_reach_is_filed(string change)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var summaries = new RecordingSummaries();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Manager, summaries).CreateLeave(Request(Day, w.Staff1)), change);

        Assert.Equal(200, Http.Status(answer));
        var leave = Assert.Single(await ManagersLeavesAsync(pg));
        Assert.Equal((w.Staff1, w.Manager), (leave.EmployeeId, leave.CreatedByEmployeeId));
        Assert.Equal(2, (await LeaveAuditAsync(pg, AuditEventType.LeaveRecordCreated)).Count);
        Assert.Equal([Day], summaries.Rebuilt);
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
        await using var db = Context(pg);
        await LeaveLockProbe.AssertAuditMatchesLeavesAsync(db);
    }

    [PgFact]
    public async Task A_manager_demoted_while_their_own_leave_waits_for_the_lock_is_not_filed_it()
    {
        // Their own leave needs no branch — only being a manager, which is what the role says now.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var summaries = new RecordingSummaries();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Manager,
            () => ManagerDesk(pg, w.Manager, summaries).CreateLeave(Request(Day, w.Manager)), "the manager demoted");

        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(answer), Http.Error(answer)));
        await AssertTheManagerWroteNothingAsync(pg, w, summaries);
    }

    [PgFact]
    public async Task A_batch_whose_one_person_is_moved_away_while_it_waits_files_the_rest_and_skips_that_one()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var summaries = new RecordingSummaries();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Manager, summaries).CreateLeave(Request(Day, w.Staff1, w.Staff2)),
            "the person moved to another branch");

        Assert.Equal(200, Http.Status(answer));
        var body = Http.Body(answer);
        Assert.Equal([w.Staff2.ToString()], body.GetProperty("created").EnumerateArray().Select(c => c.GetProperty("employeeId").GetString()));
        var skipped = Assert.Single(body.GetProperty("skipped").EnumerateArray());
        Assert.Equal((w.Staff1.ToString(), "EmployeeNotManaged"),
            (skipped.GetProperty("employeeId").GetString(), skipped.GetProperty("reason").GetString()));
        Assert.Equal([w.Staff2], (await ManagersLeavesAsync(pg)).Select(l => l.EmployeeId));
        var created = await LeaveAuditAsync(pg, AuditEventType.LeaveRecordCreated);
        // The admin's, and Staff2's. Both sides in one order: the ids are random.
        Assert.Equal(new Guid?[] { w.Staff1, w.Staff2 }.Order(), created.Select(a => a.EmployeeId).Order());
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
        await using var db = Context(pg);
        await LeaveLockProbe.AssertAuditMatchesLeavesAsync(db);
    }

    // ─── removing ────────────────────────────────────────────────────────────────────────────────────

    [PgTheory]
    [InlineData("the person moved to another branch")]
    [InlineData("the person moved to another company")]
    [InlineData("the branch taken off the manager")]
    [InlineData("the manager demoted")]
    [InlineData("the manager switched off")]
    [InlineData("the company suspended")]
    public async Task A_removal_whose_reach_is_lost_while_it_waits_for_the_lock_is_answered_as_out_of_reach_and_keeps_the_leave(string change)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var seeded = await SeedLeaveAsync(pg, w);
        var summaries = new RecordingSummaries();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Manager, summaries).DeleteLeave(seeded.Id), change);

        Assert.Equal((404, "NotFound"), (Http.Status(answer), Http.Error(answer)));
        Assert.Equal([seeded.Id], (await ManagersLeavesAsync(pg)).Select(l => l.Id));
        await AssertTheManagerWroteNothingAsync(pg, w, summaries, seeded.Id);
    }

    [PgFact]
    public async Task A_removal_that_waits_through_a_change_beside_its_reach_removes_the_leave()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var seeded = await SeedLeaveAsync(pg, w);
        var summaries = new RecordingSummaries();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Manager, summaries).DeleteLeave(seeded.Id), "the person renamed");

        Assert.Equal(200, Http.Status(answer));
        Assert.Empty(await ManagersLeavesAsync(pg));
        Assert.Equal(seeded.Id, LeaveRecordAudit.Parse(Assert.Single(await LeaveAuditAsync(pg, AuditEventType.LeaveRecordDeleted)).Reason)!.Leave);
        Assert.Equal([Day], summaries.Rebuilt);
        await using var db = Context(pg);
        await LeaveLockProbe.AssertAuditMatchesLeavesAsync(db, seeded.Id);
    }

    // ─── the permission model's modes ────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Shadow_refuses_by_todays_rule_under_the_lock_and_records_only_what_the_gate_compared()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg, AuthzMode.Shadow);
        var summaries = new RecordingSummaries();
        var sink = new CapturingSink();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Manager, summaries, sink).CreateLeave(Request(Day, w.Staff1)),
            "the person moved to another branch");

        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(answer), Http.Error(answer)));
        await AssertTheManagerWroteNothingAsync(pg, w, summaries);
        // The manager holds no assignment, so the model disagrees with today's rule — once, at the gate. Asked again
        // under the lock, nothing more is compared or written.
        Assert.Single(sink.Records, r => r.Kind == ShadowRules.LeaveSubject);
        Assert.Single(sink.Records, r => r.Kind == ShadowRules.ManagedSet);
        Assert.Equal(2, sink.Records.Count);
    }

    [PgFact]
    public async Task Shadow_files_as_today_when_nothing_changes_while_it_waits()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg, AuthzMode.Shadow);
        var summaries = new RecordingSummaries();
        var sink = new CapturingSink();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Manager, summaries, sink).CreateLeave(Request(Day, w.Staff1)), "the person renamed");

        Assert.Equal(200, Http.Status(answer));
        Assert.Single(await ManagersLeavesAsync(pg));
        Assert.Equal(2, sink.Records.Count);
    }

    [PgTheory]
    [InlineData("the person renamed", 200)]
    [InlineData("the assignment revoked", 403)]
    [InlineData("the person moved to another branch", 403)]
    [InlineData("the company back on today's rule", 403)]
    public async Task Enforced_a_timekeeper_is_decided_under_the_lock_by_the_live_assignments_not_by_what_the_gate_loaded(
        string change, int expected)
    {
        // The gate loaded the assignments and the company's mode for this request (cached in the observer); under the
        // lock they are read again. Back on today's rule, the timekeeper is plain staff and reaches nobody.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg, AuthzMode.Enforced);
        var summaries = new RecordingSummaries();

        var answer = await WhileTheManagerWaitsAsync(pg, w, w.Staff1,
            () => ManagerDesk(pg, w.Timekeeper, summaries, new CapturingSink()).CreateLeave(Request(Day, w.Staff1)), change);

        Assert.Equal(expected, Http.Status(answer));
        if (expected == 200)
        {
            Assert.Equal((w.Staff1, w.Timekeeper), (await ManagersLeavesAsync(pg)).Select(l => (l.EmployeeId, l.CreatedByEmployeeId)).Single());
            return;
        }
        Assert.Equal("EmployeeNotManaged", Http.Error(answer));
        await AssertTheManagerWroteNothingAsync(pg, w, summaries);
    }
}
