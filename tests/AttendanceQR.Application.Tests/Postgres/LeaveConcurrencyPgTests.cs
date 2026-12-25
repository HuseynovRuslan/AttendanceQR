using System.Data.Common;
using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Application.Tests.Leaves;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// HR Faza 0A — day leave on the real schema, where two requests can meet. No timing and no Task.Delay: a command
/// interceptor stops the first request right after it has read what leave already exists, runs the second request to
/// its end, and only then lets the first one go on. What each test shows is therefore what happens EVERY time two
/// requests interleave that way — today, with no lock and no constraint between the check and the write.
///
/// G1 and G2 were gaps, fixed in 0D with a per-person advisory lock (LeaveRecordLocks): their tests now pin the fixed
/// answer — one leave, and the second filing told it overlaps; one removal, and the second told the leave is not there.
/// A second request for the SAME person can no longer be run inside the first while the first holds that person's lock
/// (it would wait for a request that is waiting for it), so G1 meets the way LeaveIntegrityPgTests do: the first is
/// stopped at its lock and goes on once the database shows the second one waiting. The rest — a refused batch writes
/// nothing, a cancelled request writes nothing, two people's notes for one day do not fail a leave — are what the fix
/// had to keep.
/// </summary>
public class LeaveConcurrencyPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000001ea9c1");

    private sealed record World(Guid Branch, Guid Admin, Guid Manager, Guid Staff1, Guid Staff2, DateOnly Today);

    /// <summary>Lets <see cref="Then"/> run once, right after the first query that reads LeaveRecords has executed.</summary>
    private sealed class AfterFirstLeaveRead : DbCommandInterceptor
    {
        public Func<Task>? Then { get; set; }
        public bool Fired { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Fired && Then is not null && command.CommandText.Contains("FROM \"LeaveRecords\"", StringComparison.Ordinal))
            {
                Fired = true;
                await Then();
            }
            return result;
        }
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
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "leave-pg", DisplayName = "T", IsActive = true });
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

    private static ControllerContext As(Guid who, EmployeeRole role, CancellationToken aborted = default) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", who.ToString()), new Claim("role", role.ToString())], "test")),
            RequestAborted = aborted,
        },
    };

    private static AdminLeaveController Admin(PgDatabase pg, World w, IDailySummaryService? summaries = null,
        IInterceptor? interceptor = null, CancellationToken aborted = default) =>
        new(interceptor is null ? Context(pg) : Context(pg, interceptor), summaries ?? new RecordingSummaries(),
            new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(w.Admin, EmployeeRole.Admin, aborted) };

    private static ManagerController Desk(PgDatabase pg, World w, IInterceptor? interceptor = null) =>
        new(interceptor is null ? Context(pg) : Context(pg, interceptor), new Hasher(), new RecordingSummaries(),
            new AppOptions { TimeZone = "Asia/Baku" })
        { ControllerContext = As(w.Manager, EmployeeRole.Manager) };

    private static LeaveRecordRequest Request(DateOnly from, DateOnly to, params Guid[] who) =>
        new(who[0], from, to, LeaveType.Vacation, null, who);

    private static async Task<List<LeaveRecord>> LeavesAsync(PgDatabase pg)
    {
        await using var db = Context(pg);
        return await db.LeaveRecords.AsNoTracking().ToListAsync();
    }

    private static async Task<List<DateOnly>> NotesAsync(PgDatabase pg)
    {
        await using var db = Context(pg);
        return await db.PendingSummaryRebuilds.AsNoTracking().Select(n => n.Date).OrderBy(d => d).ToListAsync();
    }

    // ─── two requests at once ───────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task G1_a_manager_and_an_admin_filing_overlapping_days_at_once_file_one_leave_and_the_second_is_told_it_overlaps()
    {
        // Before 0D both answered 200 and the person had two leaves over the same days.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = new DateOnly(2031, 3, 10);
        var pause = PauseAt.FirstLeaveLock();

        var (managers, admin, wait) = await LeaveLockProbe.MeetAsync(pg, pause,
            () => Desk(pg, w, pause).CreateLeave(Request(day.AddDays(1), day.AddDays(3), w.Staff1)),
            () => Admin(pg, w).Create(Request(day, day.AddDays(2), w.Staff1)));
        var admins = await admin;

        Assert.Equal(LeaveLockProbe.Shown(TenantId, w.Staff1), wait!.Key);
        Assert.Equal(200, Http.Status(managers));
        Assert.Equal(409, Http.Status(admins));
        Assert.Equal("AllOverlap", Http.Error(admins));
        var leave = Assert.Single(await LeavesAsync(pg));
        Assert.Equal((w.Staff1, day.AddDays(1), day.AddDays(3)), (leave.EmployeeId, leave.FromDate, leave.ToDate));
    }

    [PgFact]
    public async Task G2_two_removals_of_one_leave_at_once_remove_it_once_and_the_second_is_told_it_is_not_there()
    {
        // The second removal found the leave before the first committed. Before 0D its save deleted nothing and threw
        // (DbUpdateConcurrencyException → 500 «ServerError»); now it reads again under the person's lock and answers 404.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = new DateOnly(2031, 3, 10);
        Guid id;
        await using (var db = Context(pg))
        {
            var leave = new LeaveRecord { EmployeeId = w.Staff1, FromDate = day, ToDate = day, Type = LeaveType.Sick, CreatedByEmployeeId = w.Admin };
            db.LeaveRecords.Add(leave);
            await db.SaveChangesAsync();
            id = leave.Id;
        }
        IActionResult? managers = null;
        var pause = new AfterFirstLeaveRead { Then = async () => managers = await Desk(pg, w).DeleteLeave(id) };

        var admins = await Admin(pg, w, interceptor: pause).Delete(id);

        Assert.True(pause.Fired);
        Assert.Equal(200, Http.Status(managers!));
        Assert.Equal(404, Http.Status(admins));
        Assert.Equal("NotFound", Http.Error(admins));
        Assert.Empty(await LeavesAsync(pg));
        await using var check = Context(pg);
        var removal = Assert.Single(await check.AuditLogs.Where(a => a.EventType == AuditEventType.LeaveRecordDeleted).ToListAsync());
        Assert.Equal(w.Manager, AttendanceQR.Api.Leaves.LeaveRecordAudit.Parse(removal.Reason)!.By);
    }

    [PgFact]
    public async Task Two_people_filed_for_the_same_past_days_at_once_both_keep_their_leave_and_the_second_reuses_the_first_ones_day_notes()
    {
        // One rebuild note per company and day (a unique index). The first request runs whole while the second is paused
        // right after its leave read — before it reads the notes — and the first one's rebuild is made to fail, so its
        // notes are still there. The second request therefore FINDS them when it reads the notes, adds none of its own,
        // and its save never meets the unique index: no 23505 happens here. What this pins is that both leaves are kept
        // and the second request rebuilds every day. The 23505 path itself — a note written between the read and the
        // save — is LeaveRecordAuditPgTests.A_save_retried_after_a_day_note_collision_writes_each_leave_and_its_row_once.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var (from, to) = (w.Today.AddDays(-6), w.Today.AddDays(-4));
        IActionResult? first = null;
        var pause = new AfterFirstLeaveRead
        {
            Then = async () => first = await Admin(pg, w, new RecordingSummaries { Fail = true }).Create(Request(from, to, w.Staff2)),
        };
        var summaries = new RecordingSummaries();

        var second = await Admin(pg, w, summaries, pause).Create(Request(from, to, w.Staff1));

        Assert.True(pause.Fired);
        Assert.Equal(200, Http.Status(first!));
        Assert.Equal(200, Http.Status(second));
        Assert.Equal(new[] { w.Staff1, w.Staff2 }.Order(), (await LeavesAsync(pg)).Select(l => l.EmployeeId).Order());
        Assert.Equal([from, from.AddDays(1), to], summaries.Rebuilt);
    }

    // ─── a request that does not finish ────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_request_cancelled_before_its_save_writes_neither_leave_nor_notes()
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        using var aborted = new CancellationTokenSource();
        var pause = new AfterFirstLeaveRead { Then = () => { aborted.Cancel(); return Task.CompletedTask; } };
        var day = w.Today.AddDays(-3);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Admin(pg, w, interceptor: pause, aborted: aborted.Token).Create(Request(day, day, w.Staff1, w.Staff2)));

        Assert.True(pause.Fired);
        Assert.Empty(await LeavesAsync(pg));
        Assert.Empty(await NotesAsync(pg));
    }

    [PgFact]
    public async Task A_batch_whose_save_fails_in_the_database_writes_nobodys_leave()
    {
        // One person of the batch is deleted between the check and the save: their row breaks the foreign key, and the
        // whole batch — the others' leave and every rebuild note — is rolled back with it. The caller gets 500.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var pause = new AfterFirstLeaveRead
        {
            Then = async () =>
            {
                await using var db = Context(pg);
                await db.Employees.Where(e => e.Id == w.Staff2).ExecuteDeleteAsync();
            },
        };
        var day = w.Today.AddDays(-3);

        var failure = await Assert.ThrowsAsync<DbUpdateException>(
            () => Admin(pg, w, interceptor: pause).Create(Request(day, day.AddDays(1), w.Staff1, w.Staff2)));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
        Assert.Empty(await LeavesAsync(pg));
        Assert.Empty(await NotesAsync(pg));
    }

    // ─── a person removed for good ──────────────────────────────────────────────────────────────────

    [PgFact]
    [Trait("Category", "KnownGap")]
    public async Task G7_deleting_a_person_for_good_takes_their_leave_with_them_and_leaves_no_trace_of_it()
    {
        // Documented, not decided (owner, 23.12.2026): solved before the balance module starts. The leave rows go by
        // the database's cascade; nothing in the audit log names them.
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var day = new DateOnly(2031, 3, 10);
        Assert.Equal(200, Http.Status(await Admin(pg, w).Create(Request(day, day, w.Staff1, w.Staff2))));
        var gone = (await LeavesAsync(pg)).Single(l => l.EmployeeId == w.Staff2);

        var deleted = await new AdminController(Context(pg), Options.Create(new InvitationOptions()), new PasswordHasher(),
            new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions())), new AppOptions { TimeZone = "Asia/Baku" },
            new NoPhotos(), NullLogger<AdminController>.Instance)
        { ControllerContext = As(w.Admin, EmployeeRole.Admin) }.Delete(w.Staff2);
        Assert.Equal(200, Http.Status(deleted));

        var left = await LeavesAsync(pg);
        Assert.Equal(w.Staff1, Assert.Single(left).EmployeeId);
        await using var check = Context(pg);
        // Since 0C the filing of the leave is audited, and that row outlives the person (EmployeeId set null by the
        // database, the leave's id kept in its JSON). Its removal by the cascade still writes nothing: the gap.
        var trace = await check.AuditLogs.Where(a => a.Reason != null && a.Reason.Contains(gone.Id.ToString())).ToListAsync();
        var filed = Assert.Single(trace);
        Assert.Equal(AuditEventType.LeaveRecordCreated, filed.EventType);
        Assert.Null(filed.EmployeeId);
    }

    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("f");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }
}
