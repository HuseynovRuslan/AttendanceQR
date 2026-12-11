using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The reference photo is set once (SEC-020), and on a real PostgreSQL that holds when the writers really do arrive
/// together: every request here has its own DbContext and connection, and all of them are held inside the upload
/// until each one has passed the «is there one already?» read — so none of them can be stopped by that read, and the
/// only thing left to decide is the database write itself (ReferencePhoto.StoreIfNoneAsync).
/// </summary>
public class ReferencePhotoOncePgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000005f4");
    private static readonly byte[] JpegBytes = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
    private static readonly string Jpeg = "data:image/jpeg;base64," + Convert.ToBase64String(JpegBytes);

    /// <summary>A fresh object per upload, and a gate that holds every upload until <paramref name="writers"/> of them
    /// are in flight at once.</summary>
    private sealed class GatedStore(int writers) : IPhotoStorageService
    {
        private int _arrived;
        private readonly TaskCompletionSource _allIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentBag<string> Uploaded { get; } = [];
        public ConcurrentBag<string> Deleted { get; } = [];

        public async Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _arrived) == writers)
                _allIn.TrySetResult();
            await _allIn.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            var key = $"reference/{e}/{Guid.NewGuid():N}.jpg";
            Uploaded.Add(key);
            return key;
        }

        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
        {
            foreach (var k in keys) Deleted.Add(k);
            return Task.FromResult(keys.Count);
        }

        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("checkins/x.jpg");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("avatars/x.jpg");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("fieldwork/x.jpg");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class OneFace : IFaceMatchService
    {
        public bool Enabled => true;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(1);
    }

    private sealed class NoFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private static async Task<(PgDatabase Database, Guid EmployeeId)> SeedAsync()
    {
        var database = await PgDatabase.CreateAsync();
        var employeeId = Guid.NewGuid();
        var branch = Guid.NewGuid();
        await using var db = Context(database);
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
        db.Locations.Add(new Location
        {
            Id = branch, TenantId = TenantId, Name = "Filial", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
            ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
        });
        db.Employees.Add(new Employee
        {
            Id = employeeId, TenantId = TenantId, FullName = "Yeni İşçi", Email = $"{employeeId:N}@t.local",
            LocationId = branch, Role = EmployeeRole.Employee, IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
        });
        await db.SaveChangesAsync();
        return (database, employeeId);
    }

    private static AppDbContext Context(PgDatabase database)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return database.Context(tenant);
    }

    private static AttendanceController Endpoint(AppDbContext db, Guid employeeId, IPhotoStorageService store) => new(
        db, new QrTokenService(Options.Create(new QrTokenOptions { Secret = "reference-once-pg-secret-0123456789", TtlSeconds = 300 })),
        new AttendanceQueryService(db), store, new NoFaceQueue(), new PhotoUploadQueue(), new OneFace(),
        new DeviceBindingOptions(), new AppOptions { TimeZone = "Asia/Baku" },
        new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", employeeId.ToString())], "test")),
            },
        },
    };

    private static async Task<Employee> RowAsync(PgDatabase database, Guid employeeId)
    {
        await using var db = Context(database);
        return await db.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId);
    }

    private static void AssertExactlyOneKept(GatedStore store, Employee row, int writers)
    {
        Assert.Equal(writers, store.Uploaded.Count);                       // every writer really got to the write
        Assert.NotNull(row.ReferencePhotoKey);
        Assert.NotNull(row.ReferencePhotoTakenAtUtc);
        Assert.Contains(row.ReferencePhotoKey, store.Uploaded);
        Assert.DoesNotContain(row.ReferencePhotoKey, store.Deleted);          // the kept picture is not deleted
        Assert.Equal(
            store.Uploaded.Where(k => k != row.ReferencePhotoKey).OrderBy(k => k),
            store.Deleted.OrderBy(k => k));                                   // and every other copy is
    }

    [PgFact]
    public async Task Eight_first_login_selfies_at_once_keep_exactly_one()
    {
        const int writers = 8;
        var (database, employeeId) = await SeedAsync();
        await using var cleanup = database;
        var store = new GatedStore(writers);

        var contexts = Enumerable.Range(0, writers).Select(i => Context(database)).ToList();
        try
        {
            var results = await Task.WhenAll(contexts.Select(db =>
                Task.Run(() => Endpoint(db, employeeId, store).SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg)))));

            Assert.Single(results, r => r is OkObjectResult);
            Assert.Equal(writers - 1, results.Count(r => r is ConflictObjectResult));
            AssertExactlyOneKept(store, await RowAsync(database, employeeId), writers);
        }
        finally
        {
            foreach (var db in contexts) await db.DisposeAsync();
        }
    }

    [PgFact]
    public async Task The_first_login_selfie_and_check_in_seeds_at_once_keep_exactly_one()
    {
        // The worker seeding from a check-in writes through the same call; half the writers here are that path.
        const int writers = 6;
        var (database, employeeId) = await SeedAsync();
        await using var cleanup = database;
        var store = new GatedStore(writers);

        var contexts = Enumerable.Range(0, writers).Select(i => Context(database)).ToList();
        try
        {
            var endpointCalls = contexts.Take(writers / 2).Select(db => Task.Run(async () =>
                await Endpoint(db, employeeId, store).SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg)) is OkObjectResult));
            var seedCalls = contexts.Skip(writers / 2).Select(db => Task.Run(async () =>
            {
                var employee = await db.Employees.SingleAsync(e => e.Id == employeeId);
                return await ReferencePhoto.StoreIfNoneAsync(db, store, employee, JpegBytes, DateTime.UtcNow, CancellationToken.None);
            }));

            var won = await Task.WhenAll(endpointCalls.Concat(seedCalls));

            Assert.Equal(1, won.Count(x => x));
            AssertExactlyOneKept(store, await RowAsync(database, employeeId), writers);
        }
        finally
        {
            foreach (var db in contexts) await db.DisposeAsync();
        }
    }

    /// <summary>Fails the reference claim's UPDATE — either before it reaches the server, or after the server ran and
    /// committed it (the answer lost on the way back, as when a connection drops right after a commit).</summary>
    private sealed class FailingClaim(bool afterCommit, bool readFailsToo = false) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private bool _claimFailed;

        private static bool IsClaim(System.Data.Common.DbCommand c) =>
            c.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) && c.CommandText.Contains("ReferencePhotoKey");

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!afterCommit && IsClaim(command))
            {
                _claimFailed = true;
                throw new InvalidOperationException("connection lost before the claim was sent");
            }
            return base.NonQueryExecutingAsync(command, eventData, result, ct);
        }

        /// <summary>With <c>readFailsToo</c>: the database is gone for the read that follows the failed claim as well.</summary>
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken ct = default)
            => readFailsToo && _claimFailed
                ? throw new InvalidOperationException("database unreachable for the follow-up read")
                : base.ReaderExecutingAsync(command, eventData, result, ct);

        public override ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            int result, CancellationToken ct = default)
        {
            if (afterCommit && IsClaim(command))
            {
                _claimFailed = true;
                throw new InvalidOperationException("connection lost after the claim committed");
            }
            return base.NonQueryExecutedAsync(command, eventData, result, ct);
        }
    }

    [PgFact]
    public async Task A_claim_that_committed_but_lost_its_answer_keeps_the_picture_the_row_names()
    {
        // The dangerous order: delete the upload because the UPDATE «failed», while the row already names it — every
        // later check-in an error, until an admin resets it. The row is read first, and it wins.
        var (database, employeeId) = await SeedAsync();
        await using var cleanup = database;
        var store = new GatedStore(writers: 1);
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);

        await using (var db = database.Context(tenant, new FailingClaim(afterCommit: true)))
        {
            var employee = await db.Employees.SingleAsync(e => e.Id == employeeId);
            Assert.True(await ReferencePhoto.StoreIfNoneAsync(db, store, employee, JpegBytes, DateTime.UtcNow, CancellationToken.None));
        }

        var row = await RowAsync(database, employeeId);
        Assert.Equal(Assert.Single(store.Uploaded), row.ReferencePhotoKey);
        Assert.Empty(store.Deleted);   // the picture the row names is still there
    }

    [PgFact]
    public Task A_claim_that_failed_says_so_and_never_deletes_what_the_row_might_name()
        => FailedClaimAsync(readFailsToo: false);

    [PgFact]
    public Task A_claim_that_failed_while_the_database_is_gone_keeps_its_upload_too()
        => FailedClaimAsync(readFailsToo: true);

    private static async Task FailedClaimAsync(bool readFailsToo)
    {
        // Whether the UPDATE ever ran cannot always be known (a statement can still commit after the client gave up),
        // so a failed claim keeps its upload: at worst an unused object, never a row naming a deleted picture. The
        // caller is told it failed — a check-in's photo is retried, a request answers an error.
        var (database, employeeId) = await SeedAsync();
        await using var cleanup = database;
        var store = new GatedStore(writers: 1);
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);

        await using (var db = database.Context(tenant, new FailingClaim(afterCommit: false, readFailsToo)))
        {
            var employee = await db.Employees.SingleAsync(e => e.Id == employeeId);
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReferencePhoto.StoreIfNoneAsync(db, store, employee, JpegBytes, DateTime.UtcNow, CancellationToken.None));
            // The CLAIM's failure is what the caller hears — never the follow-up read's.
            Assert.Equal("connection lost before the claim was sent", thrown.Message);
        }

        Assert.Null((await RowAsync(database, employeeId)).ReferencePhotoKey);
        Assert.Single(store.Uploaded);
        Assert.Empty(store.Deleted);
    }

    [PgFact]
    public async Task A_claim_does_not_carry_other_pending_changes_with_it()
    {
        // The conditional UPDATE is its own statement: something else waiting on the same context (the worker has the
        // check-in row pending) is neither saved early nor lost, and saving it afterwards does not undo the claim.
        var (database, employeeId) = await SeedAsync();
        await using var cleanup = database;
        var store = new GatedStore(writers: 1);

        await using (var db = Context(database))
        {
            var employee = await db.Employees.SingleAsync(e => e.Id == employeeId);
            employee.FullName = "Adı dəyişən İşçi";       // pending, not yet saved
            Assert.True(await ReferencePhoto.StoreIfNoneAsync(db, store, employee, JpegBytes, DateTime.UtcNow, CancellationToken.None));
            Assert.Equal("Yeni İşçi", (await RowAsync(database, employeeId)).FullName);   // not saved early
            await db.SaveChangesAsync();
        }

        var row = await RowAsync(database, employeeId);
        Assert.Equal("Adı dəyişən İşçi", row.FullName);
        Assert.Equal(Assert.Single(store.Uploaded), row.ReferencePhotoKey);                 // and the claim survived it
    }
}
