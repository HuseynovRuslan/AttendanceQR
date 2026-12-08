using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using ReferenceStore = AttendanceQR.Application.Tests.ReferencePhotoResetAuditTests.ReferenceStore;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// A reference reset and its audit row are one transaction on a real PostgreSQL (ReferencePhotoAudit). The database is
/// made to refuse one of the two statements — the audit row's INSERT, or the employee's UPDATE — with a trigger, so the
/// other one really has run when the refusal comes, whichever order EF sends them in: refused means neither is there,
/// and no picture is deleted for an account that still names it. Then the success path and the nightly retry's query,
/// which the in-memory provider cannot vouch for.
/// </summary>
public class ReferencePhotoResetPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000009a2");

    private sealed record Seeded(PgDatabase Database, Guid AdminId, (Guid Id, string Key)[] People) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Database.DisposeAsync();
    }

    private static async Task<Seeded> SeedAsync(int people)
    {
        var database = await PgDatabase.CreateAsync();
        var adminId = Guid.NewGuid();
        var branch = Guid.NewGuid();
        await using var db = Context(database);
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
        db.Locations.Add(new Location
        {
            Id = branch, TenantId = TenantId, Name = "Filial", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
            ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
        });
        db.Employees.Add(Person(adminId, branch, EmployeeRole.Admin, key: null));
        var seeded = new (Guid Id, string Key)[people];
        for (var i = 0; i < people; i++)
        {
            var id = Guid.NewGuid();
            seeded[i] = (id, $"reference/{id}/{Guid.NewGuid():N}.jpg");
            db.Employees.Add(Person(id, branch, EmployeeRole.Employee, seeded[i].Key));
        }
        await db.SaveChangesAsync();
        return new Seeded(database, adminId, seeded);
    }

    private static Employee Person(Guid id, Guid branch, EmployeeRole role, string? key) => new()
    {
        Id = id, TenantId = TenantId, FullName = $"İşçi {id.ToString()[..4]}", Email = $"{id:N}@t.local", LocationId = branch,
        Role = role, IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
        ReferencePhotoKey = key, ReferencePhotoTakenAtUtc = key is null ? null : DateTime.UtcNow.AddDays(-3),
    };

    private static AppDbContext Context(PgDatabase database)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return database.Context(tenant);
    }

    private static AdminController Admin(AppDbContext db, Guid adminId, ReferenceStore store) => new(
        db, Options.Create(new InvitationOptions()), new PasswordHasher(),
        new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions())),
        new AppOptions { TimeZone = "Asia/Baku" }, store, NullLogger<AdminController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", adminId.ToString()), new Claim("role", nameof(EmployeeRole.Admin))], "test")),
            },
        },
    };

    /// <summary>Makes PostgreSQL refuse every row <paramref name="trigger"/> fires for, inside the statement itself.</summary>
    private static async Task RefuseAsync(PgDatabase database, string trigger)
    {
        await using var db = Context(database);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION qrlog_test_refuse() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'simulated: refused by the test'; END $$;
            """);
        await db.Database.ExecuteSqlRawAsync(trigger);
    }

    private const string RefuseAuditInsert =
        """CREATE TRIGGER refuse_audit BEFORE INSERT ON "AuditLogs" FOR EACH ROW EXECUTE FUNCTION qrlog_test_refuse();""";

    private const string RefuseReferenceClear =
        """
        CREATE TRIGGER refuse_clear BEFORE UPDATE ON "Employees" FOR EACH ROW
        WHEN (OLD."ReferencePhotoKey" IS DISTINCT FROM NEW."ReferencePhotoKey") EXECUTE FUNCTION qrlog_test_refuse();
        """;

    private static async Task AssertNothingMovedAsync(Seeded s, ReferenceStore store)
    {
        await using var db = Context(s.Database);
        foreach (var (id, key) in s.People)
            Assert.Equal(key, await db.Employees.AsNoTracking().Where(e => e.Id == id).Select(e => e.ReferencePhotoKey).SingleAsync());
        Assert.Equal(0, await db.AuditLogs.CountAsync(a => a.EventType == AuditEventType.ReferencePhotoReset));
        Assert.Equal(0, store.Calls);
        Assert.Empty(store.Deleted);
    }

    [PgFact]
    public async Task One_reset_whose_audit_row_is_refused_leaves_the_reference_as_it_was()
    {
        await using var s = await SeedAsync(1);
        await RefuseAsync(s.Database, RefuseAuditInsert);
        var store = new ReferenceStore();

        await using (var db = Context(s.Database))
            await Assert.ThrowsAnyAsync<DbUpdateException>(
                () => Admin(db, s.AdminId, store).ResetReferencePhoto(s.People[0].Id, new ReferenceResetRequest("Səhv üz")));

        await AssertNothingMovedAsync(s, store);
    }

    [PgFact]
    public async Task One_reset_whose_clear_is_refused_writes_no_row()
    {
        await using var s = await SeedAsync(1);
        await RefuseAsync(s.Database, RefuseReferenceClear);
        var store = new ReferenceStore();

        await using (var db = Context(s.Database))
            await Assert.ThrowsAnyAsync<DbUpdateException>(
                () => Admin(db, s.AdminId, store).ResetReferencePhoto(s.People[0].Id, new ReferenceResetRequest("Səhv üz")));

        await AssertNothingMovedAsync(s, store);
    }

    [PgFact]
    public async Task A_reset_of_everyone_whose_audit_rows_are_refused_clears_nobody()
    {
        await using var s = await SeedAsync(3);
        await RefuseAsync(s.Database, RefuseAuditInsert);
        var store = new ReferenceStore();

        await using (var db = Context(s.Database))
            await Assert.ThrowsAnyAsync<DbUpdateException>(
                () => Admin(db, s.AdminId, store).ResetAllReferencePhotos(new ReferenceResetAllRequest("Təmizlik", 3)));

        await AssertNothingMovedAsync(s, store);
    }

    [PgFact]
    public async Task A_reset_of_everyone_whose_clears_are_refused_writes_no_row()
    {
        await using var s = await SeedAsync(3);
        await RefuseAsync(s.Database, RefuseReferenceClear);
        var store = new ReferenceStore();

        await using (var db = Context(s.Database))
            await Assert.ThrowsAnyAsync<DbUpdateException>(
                () => Admin(db, s.AdminId, store).ResetAllReferencePhotos(new ReferenceResetAllRequest("Təmizlik", 3)));

        await AssertNothingMovedAsync(s, store);
    }

    [PgFact]
    public async Task On_PostgreSQL_the_rows_are_written_and_the_nightly_retry_finds_and_finishes_the_failed_one()
    {
        await using var s = await SeedAsync(3);
        var store = new ReferenceStore();
        store.Refuse.Add(s.People[1].Key);

        await using (var db = Context(s.Database))
            Assert.IsType<OkObjectResult>(
                await Admin(db, s.AdminId, store).ResetAllReferencePhotos(new ReferenceResetAllRequest("Təmizlik", 3)));

        store.Refuse.Clear();
        await using (var db = Context(s.Database))
        {
            var outcome = await ReferencePhotoAudit.RetryAsync(db, store, NullLogger.Instance, DateTime.UtcNow.AddDays(1), default);
            Assert.Equal(new ReferencePhotoAudit.RetryOutcome(1, 1, 0), outcome);
        }

        await using (var db = Context(s.Database))
        {
            var entries = (await db.AuditLogs.AsNoTracking()
                    .Where(a => a.EventType == AuditEventType.ReferencePhotoReset).ToListAsync())
                .Select(a => ReferencePhotoAudit.Parse(a.Reason)!).ToList();
            Assert.Equal(3, entries.Count);
            Assert.All(entries, e => Assert.Equal(ReferencePhotoAudit.Photo.Deleted, e.Photo));
            Assert.Single(entries.Select(e => e.Batch).Distinct());
            Assert.All(s.People, p => Assert.Null(db.Employees.AsNoTracking().Single(e => e.Id == p.Id).ReferencePhotoKey));
        }
        Assert.Equal(s.People.Select(p => p.Key).Order(), store.Deleted.Order());
    }
}
