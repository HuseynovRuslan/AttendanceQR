using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Leaves;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Application.Tests.Leaves;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// HR Faza 0D on the real schema — a person's day leave is changed by one request at a time (LeaveRecordLocks).
///
/// G1: two filings for the same person meet; the second waits for the first's commit and is decided against the leave
/// it wrote. G2: two removals of one leave meet; the second finds it gone and answers 404. Around them: a batch takes its
/// people's locks in one order whatever order they are named in; different people and different companies never wait
/// for each other; a request cancelled while it waits stops; a save that fails under the lock writes nothing and leaves
/// no lock behind; an undefined type never reaches the lock; and the day-note retry (23505) still works inside the
/// transaction. After every meeting the audit agrees with the leave table.
///
/// No timing anywhere: <see cref="LeaveLockProbe"/> stops the first request at an exact point and lets it go on only
/// when the database itself shows the second one waiting for its lock.
/// </summary>
public class LeaveIntegrityPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000001ea0d0");
    private static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-0000001ea0d1");

    private sealed record World(
        Guid Branch, Guid Admin, Guid Admin2, Guid Manager, Guid Manager2, Guid Staff1, Guid Staff2,
        Guid OtherAdmin, Guid OtherStaff, DateOnly Today);

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    /// <summary>The SQL state of every save the database refused.</summary>
    private sealed class RefusedSaves : SaveChangesInterceptor
    {
        public List<string> States { get; } = [];

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception.InnerException is PostgresException pg)
                States.Add(pg.SqlState);
            return Task.CompletedTask;
        }
    }

    private static AppDbContext Context(PgDatabase pg, Guid tenantId, params IInterceptor[] interceptors)
    {
        var tenant = new TenantContext();
        tenant.Resolve(tenantId);
        return pg.Context(tenant, interceptors);
    }

    private static AppDbContext Context(PgDatabase pg, params IInterceptor[] interceptors) => Context(pg, TenantId, interceptors);

    private static async Task<World> SeedAsync(PgDatabase pg)
    {
        var w = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), LeaveWorld.Today);
        var otherBranch = Guid.NewGuid();
        await using (var db = Context(pg))
        {
            db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "leave-0d", DisplayName = "T", IsActive = true });
            db.Tenants.Add(new Tenant { Id = OtherTenantId, Name = "O", Slug = "leave-0d-other", DisplayName = "O", IsActive = true });
            await db.SaveChangesAsync();
        }
        await using (var db = Context(pg))
        {
            db.Locations.Add(Branch(w.Branch));
            foreach (var (id, role, name) in new[]
                     {
                         (w.Admin, EmployeeRole.Admin, "Admin"), (w.Admin2, EmployeeRole.Admin, "İkinci Admin"),
                         (w.Manager, EmployeeRole.Manager, "Menecer"), (w.Manager2, EmployeeRole.Manager, "İkinci Menecer"),
                         (w.Staff1, EmployeeRole.Employee, "Birinci İşçi"), (w.Staff2, EmployeeRole.Employee, "İkinci İşçi"),
                     })
                db.Employees.Add(Person(id, role, name, w.Branch));
            db.ManagedLocations.Add(new ManagedLocation { EmployeeId = w.Manager, LocationId = w.Branch });
            db.ManagedLocations.Add(new ManagedLocation { EmployeeId = w.Manager2, LocationId = w.Branch });
            await db.SaveChangesAsync();
        }
        await using (var db = Context(pg, OtherTenantId))
        {
            db.Locations.Add(Branch(otherBranch));
            db.Employees.Add(Person(w.OtherAdmin, EmployeeRole.Admin, "Başqa Admin", otherBranch));
            db.Employees.Add(Person(w.OtherStaff, EmployeeRole.Employee, "Başqa İşçi", otherBranch));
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

    private static ControllerContext As(Guid who, EmployeeRole role, CancellationToken aborted = default) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
            RequestAborted = aborted,
        },
    };

    private static AdminLeaveController Admin(PgDatabase pg, Guid who, IInterceptor? interceptor = null,
        IDailySummaryService? summaries = null, CancellationToken aborted = default, Guid? tenant = null) =>
        new(interceptor is null ? Context(pg, tenant ?? TenantId) : Context(pg, tenant ?? TenantId, interceptor),
            summaries ?? new RecordingSummaries(), new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(who, EmployeeRole.Admin, aborted) };

    private static ManagerController Desk(PgDatabase pg, Guid who, IInterceptor? interceptor = null) =>
        new(interceptor is null ? Context(pg) : Context(pg, interceptor), new Hasher(), new RecordingSummaries(),
            new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(who, EmployeeRole.Manager) };

    /// <summary>A filing by one of the four desks of this company, as the test names it.</summary>
    private static Task<IActionResult> Filing(PgDatabase pg, World w, string desk, LeaveRecordRequest request, IInterceptor? interceptor = null) =>
        desk switch
        {
            "admin" => Admin(pg, w.Admin, interceptor).Create(request),
            "admin2" => Admin(pg, w.Admin2, interceptor).Create(request),
            "manager" => Desk(pg, w.Manager, interceptor).CreateLeave(request),
            "manager2" => Desk(pg, w.Manager2, interceptor).CreateLeave(request),
            _ => throw new ArgumentOutOfRangeException(nameof(desk)),
        };

    private static Guid ActorOf(World w, string desk) => desk switch
    {
        "admin" => w.Admin, "admin2" => w.Admin2, "manager" => w.Manager, "manager2" => w.Manager2,
        _ => throw new ArgumentOutOfRangeException(nameof(desk)),
    };

    private static LeaveRecordRequest Request(DateOnly from, DateOnly to, params Guid[] who) =>
        new(who[0], from, to, LeaveType.Vacation, null, who);

    private static long Key(Guid employee) => LeaveLockProbe.Shown(TenantId, employee);

    private static async Task<(List<LeaveRecord> Leaves, List<AuditLog> Audit, List<DateOnly> Notes)> StateAsync(PgDatabase pg, Guid? tenant = null)
    {
        await using var db = Context(pg, tenant ?? TenantId);
        var leaves = await db.LeaveRecords.AsNoTracking().ToListAsync();
        var audit = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.LeaveRecordCreated || a.EventType == AuditEventType.LeaveRecordDeleted)
            .ToListAsync();
        var notes = await db.PendingSummaryRebuilds.AsNoTracking().Select(n => n.Date).ToListAsync();
        return (leaves, audit, notes);
    }

    private static async Task AssertAuditMatchesAsync(PgDatabase pg, params Guid[] seeded)
    {
        await using var db = Context(pg);
        await LeaveLockProbe.AssertAuditMatchesLeavesAsync(db, seeded);
    }

    private static async Task<LeaveRecord> StoreAsync(PgDatabase pg, Guid employee, DateOnly from, DateOnly to, Guid by)
    {
        await using var db = Context(pg);
        var leave = new LeaveRecord { EmployeeId = employee, FromDate = from, ToDate = to, Type = LeaveType.Sick, CreatedByEmployeeId = by };
        db.LeaveRecords.Add(leave);
        await db.SaveChangesAsync();
        return leave;
    }

    private static async Task ExecuteAsync(PgDatabase pg, string sql)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>From now on, this test database refuses every <paramref name="operation"/> on <paramref name="table"/>.</summary>
    private static Task RefuseAsync(PgDatabase pg, string table, string operation) => ExecuteAsync(pg, $"""
        CREATE OR REPLACE FUNCTION test_refuse() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION 'refused by the test'; END $$;
        CREATE TRIGGER test_refuse BEFORE {operation} ON "{table}" FOR EACH ROW EXECUTE FUNCTION test_refuse();
        """);

    private static Task AllowAgainAsync(PgDatabase pg, string table) => ExecuteAsync(pg, $"""DROP TRIGGER test_refuse ON "{table}";""");

    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static void AssertOverlapSkip(IActionResult answer, Guid who, DateOnly conflictFrom, DateOnly conflictTo)
    {
        var skip = Assert.Single(Http.Body(answer).GetProperty("skipped").EnumerateArray());
        Assert.Equal(who, skip.GetProperty("employeeId").GetGuid());
        Assert.Equal("Overlaps", skip.GetProperty("reason").GetString());
        Assert.Equal((Iso(conflictFrom), Iso(conflictTo)),
            (skip.GetProperty("conflictFrom").GetString(), skip.GetProperty("conflictTo").GetString()));
    }

    // ─── G1: two filings for one person ──────────────────────────────────────────────────────────────

    [PgTheory]
    [InlineData("admin", "admin2")]
    [InlineData("manager", "manager2")]
    [InlineData("admin", "manager")]
    [InlineData("manager", "admin")]
    public async Task G1_two_filings_of_the_same_days_for_one_person_at_once_file_one_leave_and_the_second_is_told_it_overlaps(
        string first, string second)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var pause = PauseAt.FirstLeaveLock();

        var (firsts, seconds, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Filing(pg, w, first, Request(day, day.AddDays(2), w.Staff1), pause),
            () => Filing(pg, w, second, Request(day, day.AddDays(2), w.Staff1)));
        var answer = await seconds;

        Assert.Equal(Key(w.Staff1), wait!.Key);
        Assert.Equal(200, Http.Status(firsts));
        Assert.Equal(409, Http.Status(answer));
        Assert.Equal("AllOverlap", Http.Error(answer));
        AssertOverlapSkip(answer, w.Staff1, day, day.AddDays(2));
        var (leaves, audit, _) = await StateAsync(pg);
        var leave = Assert.Single(leaves);
        var row = Assert.Single(audit);
        Assert.Equal((AuditEventType.LeaveRecordCreated, leave.Id, ActorOf(w, first)),
            (row.EventType, LeaveRecordAudit.Parse(row.Reason)!.Leave, LeaveRecordAudit.Parse(row.Reason)!.By!.Value));
        await AssertAuditMatchesAsync(pg);
    }

    [PgTheory]
    [InlineData(1, 3, 409)]   // partly the same days
    [InlineData(2, 4, 409)]   // only the first one's last day
    [InlineData(3, 5, 200)]   // the day after: no clash, both filed — one after the other
    public async Task G1_the_second_filing_is_decided_against_the_leave_the_first_one_committed(int fromOffset, int toOffset, int expected)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var pause = PauseAt.FirstLeaveLock();

        var (firsts, seconds, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Filing(pg, w, "admin", Request(day, day.AddDays(2), w.Staff1), pause),
            () => Filing(pg, w, "manager", Request(day.AddDays(fromOffset), day.AddDays(toOffset), w.Staff1)));
        var answer = await seconds;

        Assert.Equal(Key(w.Staff1), wait!.Key);   // the same person: it waits, clash or not
        Assert.Equal(200, Http.Status(firsts));
        Assert.Equal(expected, Http.Status(answer));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Equal(expected == 200 ? 2 : 1, leaves.Count);
        Assert.Equal(leaves.Count, audit.Count);
        if (expected == 409)
            AssertOverlapSkip(answer, w.Staff1, day, day.AddDays(2));
        await AssertAuditMatchesAsync(pg);
    }

    // ─── G2: two removals of one leave ───────────────────────────────────────────────────────────────

    [PgFact]
    public async Task G2_two_removals_of_one_leave_at_once_remove_it_once_and_the_second_is_told_it_is_not_there()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var held = await StoreAsync(pg, w.Staff1, w.Today.AddDays(-4), w.Today.AddDays(-2), w.Admin);
        var pause = PauseAt.FirstLeaveLock();

        var (admins, managers, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Admin(pg, w.Admin, pause).Delete(held.Id),
            () => Desk(pg, w.Manager).DeleteLeave(held.Id));
        var answer = await managers;

        Assert.Equal(Key(w.Staff1), wait!.Key);
        Assert.Equal(200, Http.Status(admins));
        Assert.Equal(404, Http.Status(answer));
        Assert.Equal("NotFound", Http.Error(answer));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Empty(leaves);
        var row = Assert.Single(audit);
        Assert.Equal((AuditEventType.LeaveRecordDeleted, w.Admin), (row.EventType, LeaveRecordAudit.Parse(row.Reason)!.By!.Value));
        await AssertAuditMatchesAsync(pg, held.Id);
    }

    [PgFact]
    public async Task G2_a_leave_gone_some_other_way_after_the_check_is_still_a_concurrency_error_and_not_a_404()
    {
        // Every removal through the desks takes the lock; the database's own cascade (a person deleted for good, G7)
        // does not. A leave that goes that way between the check under the lock and the save is not the race G2 is about,
        // and its error is not turned into a 404: it fails as it always did, and writes nothing.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var held = await StoreAsync(pg, w.Staff1, w.Today.AddDays(-4), w.Today.AddDays(-2), w.Admin);
        var pause = PauseAt.FirstReadAfterLock("LeaveRecords");
        pause.Then = () => ExecuteAsync(pg, $"""DELETE FROM "LeaveRecords" WHERE "Id" = '{held.Id}'""");

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Admin(pg, w.Admin, pause).Delete(held.Id));

        Assert.True(pause.Fired);
        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Empty(leaves);
        Assert.Empty(audit);
        Assert.Empty(notes);
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
    }

    // ─── a filing and a removal for one person ───────────────────────────────────────────────────────

    [PgFact]
    public async Task A_filing_that_meets_a_removal_of_the_persons_leave_finds_the_days_free_once_the_removal_committed()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var held = await StoreAsync(pg, w.Staff1, day, day.AddDays(2), w.Admin);
        var pause = PauseAt.FirstLeaveLock();

        var (removal, filing, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Desk(pg, w.Manager, pause).DeleteLeave(held.Id),
            () => Filing(pg, w, "admin", Request(day, day.AddDays(2), w.Staff1)));
        var filed = await filing;

        Assert.Equal(Key(w.Staff1), wait!.Key);
        Assert.Equal((200, 200), (Http.Status(removal), Http.Status(filed)));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.NotEqual(held.Id, Assert.Single(leaves).Id);
        Assert.Equal(2, audit.Count);
        await AssertAuditMatchesAsync(pg, held.Id);
    }

    [PgFact]
    public async Task A_removal_that_meets_a_filing_for_the_person_lets_it_be_decided_against_the_leave_first()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var held = await StoreAsync(pg, w.Staff1, day, day.AddDays(2), w.Admin);
        var pause = PauseAt.FirstLeaveLock();

        var (filed, removal, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Filing(pg, w, "manager", Request(day.AddDays(1), day.AddDays(1), w.Staff1), pause),
            () => Admin(pg, w.Admin).Delete(held.Id));
        var removed = await removal;

        Assert.Equal(Key(w.Staff1), wait!.Key);
        Assert.Equal(409, Http.Status(filed));
        AssertOverlapSkip(filed, w.Staff1, day, day.AddDays(2));
        Assert.Equal(200, Http.Status(removed));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Empty(leaves);
        Assert.Equal(AuditEventType.LeaveRecordDeleted, Assert.Single(audit).EventType);
        await AssertAuditMatchesAsync(pg, held.Id);
    }

    // ─── batches ─────────────────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Two_batches_naming_the_same_people_in_opposite_orders_lock_them_in_one_order_and_do_not_deadlock()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        // Named lowest key first in one request and highest first in the other — the order that deadlocks two requests
        // that lock people in the order they are named. «Lowest» as the locks are taken: by the signed key, which is not
        // the order of the unsigned numbers pg_locks shows when one key is negative.
        var (low, high) = LeaveRecordLocks.KeyOf(TenantId, w.Staff1) < LeaveRecordLocks.KeyOf(TenantId, w.Staff2)
            ? (w.Staff1, w.Staff2)
            : (w.Staff2, w.Staff1);
        var pause = PauseAt.FirstLeaveLock();
        var seconds = PauseAt.Never();

        var (firsts, secondTask, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Admin(pg, w.Admin, pause).Create(Request(day, day, low, high)),
            () => Admin(pg, w.Admin2, seconds).Create(Request(day, day, high, low)));
        var answer = await secondTask;

        // While the first held only its first lock, the second waited for that same one and held none of its own.
        Assert.Equal(new LockWait(Key(low), 1), wait);
        Assert.Equal(new[] { Key(low), Key(high) }, pause.LockKeys.Select(LeaveLockProbe.Shown));
        Assert.Equal(new[] { Key(low), Key(high) }, seconds.LockKeys.Select(LeaveLockProbe.Shown));
        Assert.Equal(200, Http.Status(firsts));
        Assert.Equal(2, Http.Body(firsts).GetProperty("created").GetArrayLength());
        Assert.Equal(409, Http.Status(answer));
        Assert.Equal(2, Http.Body(answer).GetProperty("skipped").GetArrayLength());
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Equal(new[] { low, high }.Order(), leaves.Select(l => l.EmployeeId).Order());
        Assert.Equal(2, audit.Count);
        await AssertAuditMatchesAsync(pg);
    }

    [PgFact]
    public async Task A_batch_that_meets_a_filing_for_one_of_its_people_files_the_others_and_skips_that_one()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var pause = PauseAt.FirstLeaveLock();

        var (firsts, batch, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Filing(pg, w, "manager", Request(day, day.AddDays(2), w.Staff1), pause),
            () => Filing(pg, w, "admin", Request(day.AddDays(1), day.AddDays(3), w.Staff1, w.Staff2)));
        var answer = await batch;

        Assert.NotNull(wait);
        Assert.Equal(200, Http.Status(firsts));
        Assert.Equal(200, Http.Status(answer));
        Assert.Equal(w.Staff2, Assert.Single(Http.Body(answer).GetProperty("created").EnumerateArray()).GetProperty("employeeId").GetGuid());
        AssertOverlapSkip(answer, w.Staff1, day, day.AddDays(2));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Equal(new[] { w.Staff1, w.Staff2 }.Order(), leaves.Select(l => l.EmployeeId).Order());
        var entries = audit.Select(a => LeaveRecordAudit.Parse(a.Reason)!).ToList();
        Assert.Equal(2, entries.Count);
        Assert.NotEqual(entries[0].Batch, entries[1].Batch);   // two requests, one row each for what each filed
        await AssertAuditMatchesAsync(pg);
    }

    [PgFact]
    public async Task A_batch_naming_one_person_twice_takes_their_lock_once_and_files_them_once()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var locks = PauseAt.Never();

        var answer = await Admin(pg, w.Admin, locks).Create(Request(day, day, w.Staff1, w.Staff1, w.Staff1));

        Assert.Equal(200, Http.Status(answer));
        Assert.Equal(new[] { Key(w.Staff1) }, locks.LockKeys.Select(LeaveLockProbe.Shown));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Single(leaves);
        Assert.Single(audit);
    }

    // ─── who waits for whom ──────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Filings_for_two_different_people_never_wait_for_each_other()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var pause = PauseAt.FirstLeaveLock();

        // The second runs to its end while the first is held at its lock: had it waited, it could not have finished.
        var (firsts, seconds, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Filing(pg, w, "admin", Request(day, day, w.Staff1), pause),
            () => Filing(pg, w, "manager", Request(day, day, w.Staff2)));

        Assert.Null(wait);
        Assert.Equal((200, 200), (Http.Status(firsts), Http.Status(await seconds)));
        Assert.Equal(2, (await StateAsync(pg)).Leaves.Count);
        await AssertAuditMatchesAsync(pg);
    }

    [PgFact]
    public async Task Two_companies_never_wait_for_each_other_and_each_keeps_its_own_leave_and_audit()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var pause = PauseAt.FirstLeaveLock();

        var (firsts, seconds, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Admin(pg, w.Admin, pause).Create(Request(day, day, w.Staff1)),
            () => Admin(pg, w.OtherAdmin, tenant: OtherTenantId).Create(Request(day, day, w.OtherStaff)));

        Assert.Null(wait);
        Assert.Equal((200, 200), (Http.Status(firsts), Http.Status(await seconds)));
        // The company is part of the key: the same person's id would be another lock in another company.
        Assert.NotEqual(LeaveRecordLocks.KeyOf(TenantId, w.Staff1), LeaveRecordLocks.KeyOf(OtherTenantId, w.Staff1));
        var mine = await StateAsync(pg);
        var theirs = await StateAsync(pg, OtherTenantId);
        Assert.Equal((w.Staff1, TenantId), (Assert.Single(mine.Leaves).EmployeeId, mine.Leaves[0].TenantId));
        Assert.Equal((w.OtherStaff, OtherTenantId), (Assert.Single(theirs.Leaves).EmployeeId, theirs.Leaves[0].TenantId));
        Assert.Equal(TenantId, Assert.Single(mine.Audit).TenantId);
        Assert.Equal(OtherTenantId, Assert.Single(theirs.Audit).TenantId);
    }

    // ─── cancelled, failed ───────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_filing_cancelled_while_it_waits_stops_waiting_writes_nothing_and_the_holder_goes_on()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var pause = PauseAt.FirstLeaveLock();
        using var aborted = new CancellationTokenSource();
        Exception? stopped = null;

        var (firsts, _, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Filing(pg, w, "admin", Request(day, day, w.Staff1), pause),
            () => Admin(pg, w.Admin2, aborted: aborted.Token).Create(Request(day, day, w.Staff1)),
            whileWaiting: async (_, waiting) =>
            {
                aborted.Cancel();
                stopped = await Record.ExceptionAsync(() => waiting);
                // It is no longer waiting, while the first still holds its lock.
                Assert.False(await LeaveLockProbe.AnyWaitingAsync(pg));
            });

        Assert.Equal(Key(w.Staff1), wait!.Key);
        Assert.IsAssignableFrom<OperationCanceledException>(stopped);
        Assert.Equal(200, Http.Status(firsts));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Equal(w.Admin, Assert.Single(leaves).CreatedByEmployeeId);
        Assert.Single(audit);
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
        await AssertAuditMatchesAsync(pg);
    }

    [PgFact]
    public async Task A_filing_whose_save_fails_under_the_lock_writes_nothing_and_leaves_no_lock_behind()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(-3);
        await RefuseAsync(pg, "AuditLogs", "INSERT");
        var summaries = new RecordingSummaries();

        await Assert.ThrowsAsync<DbUpdateException>(() => Admin(pg, w.Admin, summaries: summaries).Create(Request(day, day, w.Staff1, w.Staff2)));

        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Empty(leaves);
        Assert.Empty(audit);
        Assert.Empty(notes);
        Assert.Empty(summaries.Rebuilt);

        // And the same people can be filed for straight away: nothing is left holding them.
        await AllowAgainAsync(pg, "AuditLogs");
        Assert.Equal(200, Http.Status(await Filing(pg, w, "manager", Request(day, day, w.Staff1, w.Staff2))));
        await AssertAuditMatchesAsync(pg);
    }

    [PgFact]
    public async Task A_removal_whose_save_fails_under_the_lock_keeps_the_leave_and_leaves_no_lock_behind()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var held = await StoreAsync(pg, w.Staff1, w.Today.AddDays(-4), w.Today.AddDays(-2), w.Admin);
        await RefuseAsync(pg, "LeaveRecords", "DELETE");

        await Assert.ThrowsAsync<DbUpdateException>(() => Desk(pg, w.Manager).DeleteLeave(held.Id));

        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Equal(held.Id, Assert.Single(leaves).Id);
        Assert.Empty(audit);
        Assert.Empty(notes);
        await AllowAgainAsync(pg, "LeaveRecords");
        Assert.Equal(200, Http.Status(await Admin(pg, w.Admin).Delete(held.Id)));
        await AssertAuditMatchesAsync(pg, held.Id);
    }

    // ─── G3 on the real schema ───────────────────────────────────────────────────────────────────────

    [PgTheory]
    [InlineData("admin", 99)]
    [InlineData("admin", -1)]
    [InlineData("admin", 6)]
    [InlineData("manager", 99)]
    [InlineData("manager", 6)]
    public async Task G3_an_undefined_type_is_refused_before_anything_is_locked_or_written(string desk, int value)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(-3);
        var locks = PauseAt.Never();

        var answer = await Filing(pg, w, desk, new LeaveRecordRequest(w.Staff1, day, day, (LeaveType)value, null, [w.Staff1]), locks);

        Assert.Equal(400, Http.Status(answer));
        Assert.Equal("LeaveTypeInvalid", Http.Error(answer));
        Assert.Empty(locks.LockKeys);
        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Empty(leaves);
        Assert.Empty(audit);
        Assert.Empty(notes);
    }

    // ─── the day-note retry, now inside the transaction ──────────────────────────────────────────────

    [PgFact]
    public async Task A_day_note_collision_under_the_lock_is_retried_in_the_same_transaction_and_commits_once()
    {
        // The first request holds its person's lock and has looked for the days' rebuild notes (none). Another person's
        // filing for the same days runs to its end meanwhile — another lock, so it does not wait — and its rebuild fails,
        // so its notes stay. The first then inserts the same notes, Postgres refuses them (23505) INSIDE the first's
        // transaction, EF rolls back to the savepoint it took before the save, and PlanRebuilds.SaveWithNotesAsync saves
        // again without the notes — the leave and its audit row with it — and the transaction commits once.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var (from, to) = (w.Today.AddDays(-6), w.Today.AddDays(-4));
        var pause = PauseAt.FirstReadAfterLock("PendingSummaryRebuilds");
        IActionResult? other = null;
        pause.Then = async () =>
            other = await Admin(pg, w.Admin2, summaries: new RecordingSummaries { Fail = true }).Create(Request(from, to, w.Staff2));
        var refused = new RefusedSaves();
        var summaries = new RecordingSummaries();

        var answer = await new AdminLeaveController(Context(pg, pause, refused), summaries, new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(w.Admin, EmployeeRole.Admin) }.Create(Request(from, to, w.Staff1));

        Assert.True(pause.Fired);
        Assert.Equal([PostgresErrorCodes.UniqueViolation], refused.States);
        Assert.Equal((200, 200), (Http.Status(other!), Http.Status(answer)));
        Assert.Equal(new[] { Key(w.Staff1) }, pause.LockKeys.Select(LeaveLockProbe.Shown));
        Assert.Equal([from, from.AddDays(1), to], summaries.Rebuilt);   // after the commit, every day
        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Equal(new[] { w.Staff1, w.Staff2 }.Order(), leaves.Select(l => l.EmployeeId).Order());
        Assert.Equal(2, audit.Count);
        Assert.Equal(notes.Count, notes.Distinct().Count());
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
        await AssertAuditMatchesAsync(pg);
    }
}
