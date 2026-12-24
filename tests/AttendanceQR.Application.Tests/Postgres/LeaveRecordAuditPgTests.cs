using System.Data.Common;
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
/// HR Faza 0C on the real schema: a leave and its audit row are ONE save — when either cannot be written, neither is,
/// for filing and for removal alike; a save retried after a day-note collision (23505) writes each leave and its row
/// once; and two requests meeting over one leave never leave a row without a leave, or two rows for one.
///
/// A failure is made by the database itself: a trigger, created in this test's own throwaway database after it is
/// seeded, refuses one statement on one table (RAISE EXCEPTION) — so it is the real transaction that is shown to roll
/// back, not a stand-in. No timing anywhere: where two requests meet, a command interceptor runs the second one at the
/// exact point the first has reached.
/// </summary>
public class LeaveRecordAuditPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000001eac0c");

    private sealed record World(Guid Branch, Guid Admin, Guid Manager, Guid Staff1, Guid Staff2, DateOnly Today);

    /// <summary>Runs <see cref="Then"/> once, right after the first command reading <see cref="Table"/> has executed.</summary>
    private sealed class AfterFirstRead(string table) : DbCommandInterceptor
    {
        public string Table { get; } = table;
        public Func<Task>? Then { get; init; }
        public bool Fired { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Fired && Then is not null && command.CommandText.Contains($"FROM \"{Table}\"", StringComparison.Ordinal))
            {
                Fired = true;
                await Then();
            }
            return result;
        }
    }

    /// <summary>The SQL state of every save that the database refused — the proof that a retry really happened.</summary>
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

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private static AppDbContext Context(PgDatabase pg, params IInterceptor[] interceptors)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return pg.Context(tenant, interceptors);
    }

    private static async Task<World> SeedAsync(PgDatabase pg)
    {
        var w = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), LeaveWorld.Today);
        await using var db = Context(pg);
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "leave-audit-pg", DisplayName = "T", IsActive = true });
        db.Locations.Add(new Location
        {
            Id = w.Branch, Name = "Ofis", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
        });
        foreach (var (id, role, name) in new[]
                 {
                     (w.Admin, EmployeeRole.Admin, "Admin"), (w.Manager, EmployeeRole.Manager, "Menecer"),
                     (w.Staff1, EmployeeRole.Employee, "Birinci İşçi"), (w.Staff2, EmployeeRole.Employee, "İkinci İşçi"),
                 })
            db.Employees.Add(new Employee
            {
                Id = id, FullName = name, Email = $"{id:N}@t.local", Role = role, LocationId = w.Branch, IsActive = true,
                PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddYears(-1),
            });
        db.ManagedLocations.Add(new ManagedLocation { EmployeeId = w.Manager, LocationId = w.Branch });
        await db.SaveChangesAsync();
        return w;
    }

    private static ControllerContext As(Guid who, EmployeeRole role) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
        },
    };

    private static AdminLeaveController Admin(PgDatabase pg, World w, IDailySummaryService? summaries = null, params IInterceptor[] interceptors) =>
        new(Context(pg, interceptors), summaries ?? new RecordingSummaries(),
            new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(w.Admin, EmployeeRole.Admin) };

    private static ManagerController Desk(PgDatabase pg, World w, IInterceptor? interceptor = null) =>
        new(interceptor is null ? Context(pg) : Context(pg, interceptor), new Hasher(), new RecordingSummaries(),
            new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(w.Manager, EmployeeRole.Manager) };

    private static LeaveRecordRequest Request(DateOnly from, DateOnly to, params Guid[] who) =>
        new(who[0], from, to, LeaveType.Vacation, null, who);

    /// <summary>From now on, this test database refuses every <paramref name="operation"/> on <paramref name="table"/>.</summary>
    private static async Task RefuseAsync(PgDatabase pg, string table, string operation)
    {
        await using var connection = new NpgsqlConnection(pg.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            CREATE OR REPLACE FUNCTION test_refuse() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'refused by the test'; END $$;
            CREATE TRIGGER test_refuse_{operation.ToLowerInvariant()} BEFORE {operation} ON "{table}"
            FOR EACH ROW EXECUTE FUNCTION test_refuse();
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<(List<LeaveRecord> Leaves, List<AuditLog> Audit, List<DateOnly> Notes)> StateAsync(PgDatabase pg)
    {
        await using var db = Context(pg);
        var leaves = await db.LeaveRecords.AsNoTracking().ToListAsync();
        var audit = await db.AuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.LeaveRecordCreated || a.EventType == AuditEventType.LeaveRecordDeleted)
            .ToListAsync();
        var notes = await db.PendingSummaryRebuilds.AsNoTracking().Select(n => n.Date).ToListAsync();
        return (leaves, audit, notes);
    }

    private static async Task<LeaveRecord> StoreAsync(PgDatabase pg, Guid employee, DateOnly from, DateOnly to, Guid by)
    {
        await using var db = Context(pg);
        var leave = new LeaveRecord { EmployeeId = employee, FromDate = from, ToDate = to, Type = LeaveType.Sick, CreatedByEmployeeId = by };
        db.LeaveRecords.Add(leave);
        await db.SaveChangesAsync();
        return leave;
    }

    private static void AssertRaisedByTheTest(DbUpdateException e) =>
        Assert.Equal(PostgresErrorCodes.RaiseException, Assert.IsType<PostgresException>(e.InnerException).SqlState);

    // ─── one save: both or neither ──────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task When_the_audit_row_cannot_be_written_no_leave_of_the_batch_is_written_either()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        await RefuseAsync(pg, "AuditLogs", "INSERT");
        var summaries = new RecordingSummaries();
        var day = w.Today.AddDays(-3);

        AssertRaisedByTheTest(await Assert.ThrowsAsync<DbUpdateException>(
            () => Admin(pg, w, summaries).Create(Request(day, day.AddDays(1), w.Staff1, w.Staff2))));

        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Empty(leaves);
        Assert.Empty(audit);
        Assert.Empty(notes);
        Assert.Empty(summaries.Rebuilt);
    }

    [PgFact]
    public async Task When_the_leave_cannot_be_written_no_audit_row_is_written_either()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        await RefuseAsync(pg, "LeaveRecords", "INSERT");
        var day = w.Today.AddDays(-3);

        AssertRaisedByTheTest(await Assert.ThrowsAsync<DbUpdateException>(
            () => Desk(pg, w).CreateLeave(Request(day, day, w.Staff1, w.Manager))));

        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Empty(leaves);
        Assert.Empty(audit);
        Assert.Empty(notes);
    }

    [PgFact]
    public async Task When_the_removals_audit_row_cannot_be_written_the_leave_stays()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var held = await StoreAsync(pg, w.Staff1, w.Today.AddDays(-4), w.Today.AddDays(-2), w.Admin);
        await RefuseAsync(pg, "AuditLogs", "INSERT");

        AssertRaisedByTheTest(await Assert.ThrowsAsync<DbUpdateException>(() => Admin(pg, w).Delete(held.Id)));

        var (leaves, audit, notes) = await StateAsync(pg);
        Assert.Equal(held.Id, Assert.Single(leaves).Id);
        Assert.Empty(audit);
        Assert.Empty(notes);
    }

    [PgFact]
    public async Task When_the_leave_cannot_be_removed_no_removal_is_audited()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var held = await StoreAsync(pg, w.Staff1, w.Today.AddDays(-4), w.Today.AddDays(-2), w.Admin);
        await RefuseAsync(pg, "LeaveRecords", "DELETE");

        AssertRaisedByTheTest(await Assert.ThrowsAsync<DbUpdateException>(() => Desk(pg, w).DeleteLeave(held.Id)));

        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Equal(held.Id, Assert.Single(leaves).Id);
        Assert.Empty(audit);
    }

    [PgFact]
    public async Task A_filing_and_a_removal_that_succeed_commit_their_rows_with_them()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(-3);

        Assert.Equal(200, Http.Status(await Admin(pg, w).Create(Request(day, day, w.Staff1, w.Staff2))));
        var removed = (await StateAsync(pg)).Leaves.Single(l => l.EmployeeId == w.Staff2);
        Assert.Equal(200, Http.Status(await Desk(pg, w).DeleteLeave(removed.Id)));

        var (leaves, audit, _) = await StateAsync(pg);
        var kept = Assert.Single(leaves);
        Assert.Equal(3, audit.Count);
        var entries = audit.Select(a => (a.EventType, Entry: LeaveRecordAudit.Parse(a.Reason)!)).ToList();
        Assert.Equal(kept.Id, entries.Single(e => e.EventType == AuditEventType.LeaveRecordCreated && e.Entry.Target == w.Staff1).Entry.Leave);
        var deleted = entries.Single(e => e.EventType == AuditEventType.LeaveRecordDeleted).Entry;
        Assert.Equal((removed.Id, w.Manager, (Guid?)w.Admin), (deleted.Leave, deleted.By!.Value, deleted.CreatedBy));
        Assert.Equal(removed.CreatedAtUtc, deleted.CreatedAtUtc!.Value, TimeSpan.FromMilliseconds(1));
    }

    // ─── retried and concurrent saves: never a duplicate, never an orphan ──────────────────────────

    [PgFact]
    public async Task A_save_retried_after_a_day_note_collision_writes_each_leave_and_its_row_once()
    {
        // The second request is stopped right after it has looked for the days' rebuild notes and found none. The first
        // runs to its end meanwhile, and its rebuild is made to fail so its notes stay. The second then inserts the same
        // notes, Postgres refuses them (23505), and PlanRebuilds.SaveWithNotesAsync saves again without them — with the
        // leave and its audit row, which the refused save had rolled back.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var (from, to) = (w.Today.AddDays(-6), w.Today.AddDays(-4));
        IActionResult? first = null;
        var pause = new AfterFirstRead("PendingSummaryRebuilds")
        {
            Then = async () => first = await Admin(pg, w, new RecordingSummaries { Fail = true }).Create(Request(from, to, w.Staff2)),
        };

        var refused = new RefusedSaves();

        var second = await Admin(pg, w, new RecordingSummaries(), pause, refused).Create(Request(from, to, w.Staff1));

        Assert.True(pause.Fired);
        Assert.Equal([PostgresErrorCodes.UniqueViolation], refused.States);
        Assert.Equal((200, 200), (Http.Status(first!), Http.Status(second)));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Equal(2, leaves.Count);
        Assert.Equal(leaves.Select(l => l.Id).Order(), audit.Select(a => LeaveRecordAudit.Parse(a.Reason)!.Leave).Order());
    }

    [PgFact]
    public async Task Two_removals_of_one_leave_at_once_audit_it_once()
    {
        // The second removal finds the leave gone once it holds the person's lock and answers 404 (G2, fixed in 0D; before
        // that it failed with a concurrency error). Either way it writes no row: the one removal that happened has the one.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var held = await StoreAsync(pg, w.Staff1, w.Today.AddDays(5), w.Today.AddDays(6), w.Admin);
        IActionResult? inner = null;
        var pause = new AfterFirstRead("LeaveRecords") { Then = async () => inner = await Desk(pg, w).DeleteLeave(held.Id) };

        Assert.Equal(404, Http.Status(await Admin(pg, w, null, pause).Delete(held.Id)));

        Assert.Equal(200, Http.Status(inner!));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Empty(leaves);
        var row = Assert.Single(audit);
        Assert.Equal((AuditEventType.LeaveRecordDeleted, w.Manager), (row.EventType, LeaveRecordAudit.Parse(row.Reason)!.By!.Value));
    }

    [PgFact]
    public async Task Two_filings_at_once_leave_every_leave_with_exactly_one_row()
    {
        // Two requests meeting over the same days end, since 0D, with one leave (before it, with two — G1): each leave
        // written has its one row and each row its leave. The second waits for the first's lock (LeaveLockProbe), so it
        // can no longer be run inside the first.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = w.Today.AddDays(10);
        var pause = PauseAt.FirstLeaveLock();

        var (managers, admin, _) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Desk(pg, w, pause).CreateLeave(Request(day, day, w.Staff1)),
            () => Admin(pg, w).Create(Request(day, day, w.Staff1)));

        Assert.Equal(200, Http.Status(managers));
        Assert.Equal(409, Http.Status(await admin));
        var (leaves, audit, _) = await StateAsync(pg);
        Assert.Single(leaves);
        Assert.Equal(leaves.Select(l => l.Id).Order(), audit.Select(a => LeaveRecordAudit.Parse(a.Reason)!.Leave).Order());
        Assert.All(audit, a => Assert.Equal(AuditEventType.LeaveRecordCreated, a.EventType));
    }
}
