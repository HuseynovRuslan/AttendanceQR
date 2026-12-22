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
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Referansı sıfırla» on the record (owner's decision of 07.12.2026, after Package A made the reset delete the old
/// picture): every reset — one person or everyone — writes an audit row in the same save as the clear, naming who did it,
/// whose it was, when, the admin's reason and the result; a reset of everyone is confirmed with the number of people it
/// touches; and a picture whose deletion fails is not forgotten but retried until it is gone, never touching a picture
/// somebody still uses (ReferencePhotoAudit). The PostgreSQL half — the transaction really is one — is
/// Postgres/ReferencePhotoResetPgTests.
/// </summary>
public class ReferencePhotoResetAuditTests
{
    internal static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000009a1");

    /// <summary>A bucket that can fail: <see cref="Down"/> — it cannot be reached at all; <see cref="Refuse"/> — it answers,
    /// but does not delete these keys.</summary>
    internal sealed class ReferenceStore : IPhotoStorageService
    {
        public List<string> Deleted { get; } = [];
        public HashSet<string> Refuse { get; } = new(StringComparer.Ordinal);
        public bool Down { get; set; }
        public int Calls { get; private set; }

        public Task<IReadOnlyCollection<string>> DeleteObjectsReportingFailuresAsync(
            IReadOnlyCollection<string> keys, CancellationToken ct = default)
        {
            Calls++;
            if (Down)
                throw new HttpRequestException("simulated: storage cannot be reached");
            var failed = keys.Where(Refuse.Contains).ToList();
            Deleted.AddRange(keys.Except(failed));
            return Task.FromResult<IReadOnlyCollection<string>>(failed);
        }

        // The reset must use the delete that says what failed — a count cannot be retried key by key.
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
            => throw new InvalidOperationException("the reference reset must use DeleteObjectsReportingFailuresAsync");

        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("checkins/x.jpg");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult($"reference/{e}/{Guid.NewGuid():N}.jpg");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("avatars/x.jpg");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("fieldwork/x.jpg");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>The database refusing the save, before anything is written. Off until armed.</summary>
    private sealed class SaveRefusal : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
            => Armed ? throw new DbUpdateException("simulated: the database refused the save") : ValueTask.FromResult(result);
    }

    private sealed class World : IDisposable
    {
        private readonly string _name = $"ref-reset-{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly Guid _branch = Guid.NewGuid();

        public SaveRefusal Refusal { get; } = new();
        public ReferenceStore Store { get; } = new();
        public AppDbContext Db { get; }
        public Guid AdminId { get; } = Guid.NewGuid();

        public World()
        {
            Db = Context();
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = _branch, TenantId = TenantId, Name = "Filial", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15, QrVersion = 1,
                IsActive = true,
            });
            Db.Employees.Add(NewPerson(AdminId, "Admin", EmployeeRole.Admin, key: null));
            Db.SaveChanges();
        }

        public AppDbContext Context()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(_name, _root)
                .AddInterceptors(Refusal)
                .Options, tenant);
        }

        private Employee NewPerson(Guid id, string name, EmployeeRole role, string? key) => new()
        {
            Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@t.local", LocationId = _branch, Role = role,
            IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
            ReferencePhotoKey = key, ReferencePhotoTakenAtUtc = key is null ? null : DateTime.UtcNow.AddDays(-3),
        };

        /// <summary>A person whose reference is <paramref name="key"/>; a fresh reference/ object unless said otherwise.</summary>
        public (Guid Id, string? Key) Person(string? key = "", string name = "İşçi")
        {
            var id = Guid.NewGuid();
            var k = key == "" ? $"reference/{id}/{Guid.NewGuid():N}.jpg" : key;
            using var db = Context();
            db.Employees.Add(NewPerson(id, name, EmployeeRole.Employee, k));
            db.SaveChanges();
            return (id, k);
        }

        public ClaimsPrincipal AdminUser(params Claim[] extra) => new(new ClaimsIdentity(
            new[] { new Claim("sub", AdminId.ToString()), new Claim("role", nameof(EmployeeRole.Admin)) }.Concat(extra), "test"));

        public AdminController Admin(params Claim[] extra) => new(
            Db, Options.Create(new InvitationOptions()), new PasswordHasher(),
            new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions())),
            new AppOptions { TimeZone = "Asia/Baku" }, Store, NullLogger<AdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = AdminUser(extra) } },
        };

        public string? KeyOf(Guid id)
        {
            using var db = Context();
            return db.Employees.AsNoTracking().Single(e => e.Id == id).ReferencePhotoKey;
        }

        public List<(AuditLog Row, ReferencePhotoAudit.Entry Entry)> Rows()
        {
            using var db = Context();
            return db.AuditLogs.AsNoTracking()
                .Where(a => a.EventType == AuditEventType.ReferencePhotoReset)
                .ToList()
                .Select(r => (r, ReferencePhotoAudit.Parse(r.Reason)!))
                .ToList();
        }

        public Task<ReferencePhotoAudit.RetryOutcome> RetryAsync(DateTime nowUtc)
        {
            var db = Context();
            return RunAndDispose(db, ReferencePhotoAudit.RetryAsync(db, Store, NullLogger.Instance, nowUtc, CancellationToken.None));
        }

        private static async Task<T> RunAndDispose<T>(IDisposable owner, Task<T> task)
        {
            using (owner)
                return await task;
        }

        public void SetCreatedAt(Guid rowId, DateTime createdAtUtc)
        {
            using var db = Context();
            db.AuditLogs.Single(a => a.Id == rowId).CreatedAtUtc = createdAtUtc;
            db.SaveChanges();
        }

        public void Dispose() => Db.Dispose();
    }

    private static ReferenceResetRequest Why(string reason = "Quraşdırmada admin üzü düşüb") => new(reason);

    private static object? Prop(IActionResult result, string name)
        => (result as ObjectResult)?.Value?.GetType().GetProperty(name)?.GetValue((result as ObjectResult)!.Value);

    private static int StatusOf(IActionResult result) => (result as ObjectResult)?.StatusCode ?? 0;

    // ─── one person ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_reset_writes_one_row_naming_who_whose_why_and_how_it_went()
    {
        using var w = new World();
        var (person, key) = w.Person();

        var result = await w.Admin().ResetReferencePhoto(person, new ReferenceResetRequest("  Səhv\n\n üz   düşüb  "));

        Assert.IsType<OkObjectResult>(result);
        Assert.Null(w.KeyOf(person));
        var (row, entry) = Assert.Single(w.Rows());
        Assert.Equal(TenantId, row.TenantId);
        Assert.Equal((Guid?)person, row.EmployeeId);
        Assert.Equal((Guid?)w.AdminId, entry.By);
        Assert.Null(entry.Operator);
        Assert.Equal("Səhv üz düşüb", entry.Why);
        Assert.Equal(ReferencePhotoAudit.Actions.Reset, entry.Action);
        Assert.Equal(ReferencePhotoAudit.Results.Cleared, entry.Result);
        Assert.Equal((ReferencePhotoAudit.Photo.Deleted, key, 1), (entry.Photo, entry.Key, entry.Tries));
        Assert.Equal((1, (Guid?)null), (entry.Count, entry.Batch));
        Assert.Equal(ReferencePhotoAudit.Via.AdminReset, entry.Via);
        Assert.NotNull(entry.PhotoAtUtc);
        // Readable in the column as the admin wrote it, not ə-escaped.
        Assert.Contains("Səhv üz düşüb", row.Reason);
        Assert.Equal([key!], w.Store.Deleted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n ")]
    public async Task No_reason_no_reset(string? reason)
    {
        using var w = new World();
        var (person, key) = w.Person();

        var result = await w.Admin().ResetReferencePhoto(person, reason is null ? null : new ReferenceResetRequest(reason));

        Assert.Equal(StatusCodes.Status400BadRequest, StatusOf(result));
        Assert.Equal("ReasonRequired", Prop(result, "error"));
        Assert.Equal(key, w.KeyOf(person));
        Assert.Empty(w.Rows());
        Assert.Equal(0, w.Store.Calls);
    }

    [Fact]
    public async Task A_reason_longer_than_the_row_keeps_is_refused_not_cut()
    {
        using var w = new World();
        var (person, key) = w.Person();

        var result = await w.Admin().ResetReferencePhoto(person, Why(new string('a', ReferencePhotoAudit.MaxReasonLength + 1)));

        Assert.Equal("ReasonTooLong", Prop(result, "error"));
        Assert.Equal(key, w.KeyOf(person));
        Assert.Empty(w.Rows());
    }

    [Fact]
    public async Task A_reset_the_database_refuses_clears_nothing_writes_no_row_and_deletes_nothing()
    {
        // The clear and its row are one save: refused, neither is there — and the picture, which only goes after the
        // commit, is still in the bucket for the account that still names it.
        using var w = new World();
        var (person, key) = w.Person();
        w.Refusal.Armed = true;

        await Assert.ThrowsAsync<DbUpdateException>(() => w.Admin().ResetReferencePhoto(person, Why()));

        w.Refusal.Armed = false;
        Assert.Equal(key, w.KeyOf(person));
        Assert.Empty(w.Rows());
        Assert.Equal(0, w.Store.Calls);
    }

    [Fact]
    public async Task A_support_session_names_the_operator_behind_the_borrowed_admin()
    {
        using var w = new World();
        var (person, _) = w.Person();
        var operatorId = Guid.NewGuid();

        await w.Admin(new Claim("imp", operatorId.ToString())).ResetReferencePhoto(person, Why());

        var (_, entry) = Assert.Single(w.Rows());
        Assert.Equal((Guid?)w.AdminId, entry.By);
        Assert.Equal((Guid?)operatorId, entry.Operator);
    }

    [Fact]
    public async Task Resetting_an_account_with_no_reference_is_recorded_as_nothing_to_clear()
    {
        using var w = new World();
        var (person, _) = w.Person(key: null);

        Assert.IsType<OkObjectResult>(await w.Admin().ResetReferencePhoto(person, Why()));

        var (_, entry) = Assert.Single(w.Rows());
        Assert.Equal((ReferencePhotoAudit.Results.NothingToClear, ReferencePhotoAudit.Photo.None, (string?)null),
            (entry.Result, entry.Photo, entry.Key));
        Assert.Equal(0, w.Store.Calls);
    }

    [Fact]
    public async Task A_reason_full_of_characters_json_escapes_is_refused_rather_than_cut()
    {
        // 300 of «<» is 1800 characters of JSON: it cannot fit the 1000-character column, and cutting it would keep a
        // reason the admin never wrote. Refused before anything is cleared.
        using var w = new World();
        var (person, key) = w.Person();

        var result = await w.Admin().ResetReferencePhoto(person, Why(new string('<', 300)));

        Assert.Equal("ReasonTooLong", Prop(result, "error"));
        Assert.Equal(key, w.KeyOf(person));
        Assert.Empty(w.Rows());
    }

    [Fact]
    public async Task An_accepted_reason_is_never_cut_however_often_the_row_is_updated()
    {
        // The longest reason the endpoint accepts — as many JSON-escaped characters as still fit — goes through a failed
        // delete, a failed retry and being given up: every update makes the row longer, and the reason stays whole.
        using var w = new World();
        var (person, _) = w.Person();
        var reason = Enumerable.Range(0, 301)
            .Select(k => new string('"', k) + new string('ə', ReferencePhotoAudit.MaxReasonLength - k))
            .Last(r => ReferencePhotoAudit.ReasonFits(r, 1000));
        Assert.Contains('"', reason);
        w.Store.Down = true;

        Assert.IsType<OkObjectResult>(await w.Admin().ResetReferencePhoto(person, Why(reason)));
        await w.RetryAsync(DateTime.UtcNow.AddDays(1));
        w.SetCreatedAt(w.Rows().Single().Row.Id, DateTime.UtcNow.AddDays(-(ReferencePhotoAudit.RetryDays + 1)));
        await w.RetryAsync(DateTime.UtcNow);

        var (row, entry) = Assert.Single(w.Rows());
        Assert.Equal((ReferencePhotoAudit.Photo.Abandoned, 2), (entry.Photo, entry.Tries));
        Assert.Equal(reason, entry.Why);
        Assert.True(row.Reason!.Length <= 1000, $"{row.Reason.Length} characters");
    }

    [Fact]
    public void A_row_that_could_not_fit_is_cut_to_the_column_as_a_last_resort()
    {
        // Never reached through the endpoints (ReasonFits refuses first); kept so a save can never fail on the column.
        var entry = new ReferencePhotoAudit.Entry(1, ReferencePhotoAudit.Actions.Reset, TenantId, Guid.NewGuid(), Guid.NewGuid(),
            null, ReferencePhotoAudit.Via.AdminReset, new string('<', 300), null, 1, ReferencePhotoAudit.Results.Cleared,
            ReferencePhotoAudit.Photo.Pending, "reference/a/b.jpg", 0, null);

        var json = ReferencePhotoAudit.Serialize(entry, 1000);

        Assert.True(json.Length <= 1000, $"{json.Length} characters");
        Assert.EndsWith("…", ReferencePhotoAudit.Parse(json)!.Why);
    }

    // ─── everyone ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_summary_says_how_many_people_a_reset_of_everyone_touches()
    {
        using var w = new World();
        w.Person(); w.Person(); w.Person(); w.Person(key: null);

        var result = await w.Admin().ReferencePhotoSummary();

        Assert.Equal(3, Prop(result, "withReference"));
    }

    [Fact]
    public async Task A_reset_of_everyone_needs_the_confirmed_count_and_a_stale_one_changes_nothing()
    {
        using var w = new World();
        var people = new[] { w.Person(), w.Person(), w.Person() };

        var noCount = await w.Admin().ResetAllReferencePhotos(new ReferenceResetAllRequest("Hamısı səhvdir", null));
        Assert.Equal("ExpectedCountRequired", Prop(noCount, "error"));

        // The admin saw 2; a third reference was seeded meanwhile.
        var stale = await w.Admin().ResetAllReferencePhotos(new ReferenceResetAllRequest("Hamısı səhvdir", 2));
        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(stale));
        Assert.Equal("CountChanged", Prop(stale, "error"));
        Assert.Equal(3, Prop(stale, "count"));

        var noReason = await w.Admin().ResetAllReferencePhotos(new ReferenceResetAllRequest(" ", 3));
        Assert.Equal("ReasonRequired", Prop(noReason, "error"));

        foreach (var (id, key) in people)
            Assert.Equal(key, w.KeyOf(id));
        Assert.Empty(w.Rows());
        Assert.Equal(0, w.Store.Calls);
    }

    [Fact]
    public async Task A_reset_of_everyone_writes_one_row_per_person_under_one_batch_and_deletes_every_picture()
    {
        using var w = new World();
        var people = new[] { w.Person(), w.Person(), w.Person() };
        w.Person(key: null);   // no reference: not touched, not counted

        var result = await w.Admin().ResetAllReferencePhotos(new ReferenceResetAllRequest("Quraşdırmada admin üzü", 3));

        Assert.Equal(3, Prop(result, "reset"));
        var rows = w.Rows();
        Assert.Equal(people.Select(p => p.Id).Order(), rows.Select(r => r.Row.EmployeeId!.Value).Order());
        var batch = Assert.Single(rows.Select(r => r.Entry.Batch).Distinct());
        Assert.NotNull(batch);
        Assert.All(rows, r =>
        {
            Assert.Equal((ReferencePhotoAudit.Actions.ResetAll, 3, "Quraşdırmada admin üzü"), (r.Entry.Action, r.Entry.Count, r.Entry.Why));
            Assert.Equal(ReferencePhotoAudit.Via.AdminResetAll, r.Entry.Via);
            Assert.Equal((ReferencePhotoAudit.Results.Cleared, ReferencePhotoAudit.Photo.Deleted), (r.Entry.Result, r.Entry.Photo));
        });
        Assert.Equal(people.Select(p => p.Key!).Order(), w.Store.Deleted.Order());
        Assert.All(people, p => Assert.Null(w.KeyOf(p.Id)));
    }

    [Fact]
    public async Task A_picture_the_bucket_refuses_is_marked_failed_and_only_that_one()
    {
        using var w = new World();
        var (a, ka) = w.Person();
        var (b, kb) = w.Person();
        var (c, kc) = w.Person();
        w.Store.Refuse.Add(kb!);

        Assert.Equal(3, Prop(await w.Admin().ResetAllReferencePhotos(new ReferenceResetAllRequest("Təmizlik", 3)), "reset"));

        var photo = w.Rows().ToDictionary(r => r.Row.EmployeeId!.Value, r => r.Entry.Photo);
        Assert.Equal(ReferencePhotoAudit.Photo.Deleted, photo[a]);
        Assert.Equal(ReferencePhotoAudit.Photo.Failed, photo[b]);
        Assert.Equal(ReferencePhotoAudit.Photo.Deleted, photo[c]);
        Assert.Equal(new[] { ka!, kc! }.Order(), w.Store.Deleted.Order());
    }

    // ─── when storage fails: the retry ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Storage_down_the_reset_stands_the_row_says_failed_and_the_nightly_retry_deletes_it()
    {
        using var w = new World();
        var (person, key) = w.Person();
        w.Store.Down = true;

        Assert.IsType<OkObjectResult>(await w.Admin().ResetReferencePhoto(person, Why()));

        Assert.Null(w.KeyOf(person));   // the reset is done whatever storage says
        var (_, failed) = Assert.Single(w.Rows());
        Assert.Equal((ReferencePhotoAudit.Photo.Failed, 1, key), (failed.Photo, failed.Tries, failed.Key));

        w.Store.Down = false;
        var outcome = await w.RetryAsync(DateTime.UtcNow.AddDays(1));

        Assert.Equal(new ReferencePhotoAudit.RetryOutcome(1, 1, 0), outcome);
        var (_, done) = Assert.Single(w.Rows());
        Assert.Equal((ReferencePhotoAudit.Photo.Deleted, 2), (done.Photo, done.Tries));
        Assert.Equal([key!], w.Store.Deleted);
        // Once gone, nothing is tried again.
        Assert.Equal(new ReferencePhotoAudit.RetryOutcome(0, 0, 0), await w.RetryAsync(DateTime.UtcNow.AddDays(2)));
    }

    [Fact]
    public async Task A_failed_one_in_a_reset_of_everyone_is_retried_on_its_own()
    {
        using var w = new World();
        w.Person();
        var (b, kb) = w.Person();
        w.Store.Refuse.Add(kb!);
        await w.Admin().ResetAllReferencePhotos(new ReferenceResetAllRequest("Təmizlik", 2));
        w.Store.Refuse.Clear();
        var deletedBefore = w.Store.Deleted.Count;

        var outcome = await w.RetryAsync(DateTime.UtcNow.AddDays(1));

        Assert.Equal(new ReferencePhotoAudit.RetryOutcome(1, 1, 0), outcome);
        Assert.Equal([kb!], w.Store.Deleted.Skip(deletedBefore));
        Assert.All(w.Rows(), r => Assert.Equal(ReferencePhotoAudit.Photo.Deleted, r.Entry.Photo));
        Assert.Equal(2, w.Rows().Single(r => r.Row.EmployeeId == b).Entry.Tries);
    }

    [Fact]
    public async Task A_row_left_pending_by_a_stopped_process_is_the_retrys_after_the_grace_not_before()
    {
        // The process stopped between the commit and the delete: the row says pending. Its own request might still be
        // deleting it, so the retry leaves it alone for a while — then deletes it.
        using var w = new World();
        var (person, key) = w.Person();
        Guid rowId;
        using (var db = w.Context())
        {
            db.Employees.Single(e => e.Id == person).ReferencePhotoKey = null;
            rowId = ReferencePhotoAudit.Add(db, w.AdminUser(), null, TenantId, person, key, hadReference: true, "Səhv üz",
                ReferencePhotoAudit.Via.AdminReset, ReferencePhotoAudit.Actions.Reset, batch: null, count: 1).Id;
            db.SaveChanges();
        }
        var created = w.Rows().Single().Row.CreatedAtUtc;

        Assert.Equal(new ReferencePhotoAudit.RetryOutcome(0, 0, 0), await w.RetryAsync(created.AddMinutes(5)));
        Assert.Equal(ReferencePhotoAudit.Photo.Pending, w.Rows().Single().Entry.Photo);

        Assert.Equal(new ReferencePhotoAudit.RetryOutcome(1, 1, 0), await w.RetryAsync(created.AddMinutes(16)));
        Assert.Equal((ReferencePhotoAudit.Photo.Deleted, 1), (w.Rows().Single().Entry.Photo, w.Rows().Single().Entry.Tries));
        Assert.Equal([key!], w.Store.Deleted);
        Assert.Equal(rowId, w.Rows().Single().Row.Id);
    }

    [Fact]
    public async Task The_retry_never_deletes_a_picture_an_account_names_again()
    {
        using var w = new World();
        var (person, key) = w.Person();
        w.Store.Down = true;
        await w.Admin().ResetReferencePhoto(person, Why());
        // However it happened — a restore, a hand edit — an account names that picture again by the night of the retry.
        using (var db = w.Context())
        {
            db.Employees.Single(e => e.Id == person).ReferencePhotoKey = key;
            db.SaveChanges();
        }
        w.Store.Down = false;

        await w.RetryAsync(DateTime.UtcNow.AddDays(1));

        Assert.Empty(w.Store.Deleted);
        Assert.Equal(ReferencePhotoAudit.Photo.Kept, w.Rows().Single().Entry.Photo);
        Assert.Equal(key, w.KeyOf(person));
    }

    [Fact]
    public async Task Only_a_reference_picture_is_ever_deleted_by_a_reset()
    {
        // Whatever a row ends up naming, a check-in selfie (the attendance record's own photo) is never deleted here.
        using var w = new World();
        var (person, _) = w.Person(key: "checkins/2026/12/07/x/y.jpg");

        Assert.IsType<OkObjectResult>(await w.Admin().ResetReferencePhoto(person, Why()));

        Assert.Empty(w.Store.Deleted);
        Assert.Equal(ReferencePhotoAudit.Photo.Kept, w.Rows().Single().Entry.Photo);
    }

    [Fact]
    public async Task After_the_retry_window_the_picture_is_given_up_and_said_so()
    {
        using var w = new World();
        var (person, _) = w.Person();
        w.Store.Down = true;
        await w.Admin().ResetReferencePhoto(person, Why());
        var row = w.Rows().Single().Row;
        w.SetCreatedAt(row.Id, DateTime.UtcNow.AddDays(-(ReferencePhotoAudit.RetryDays + 1)));
        var calls = w.Store.Calls;

        var outcome = await w.RetryAsync(DateTime.UtcNow);

        Assert.Equal(new ReferencePhotoAudit.RetryOutcome(0, 0, 1), outcome);
        Assert.Equal(calls, w.Store.Calls);
        Assert.Equal(ReferencePhotoAudit.Photo.Abandoned, w.Rows().Single().Entry.Photo);
        Assert.Equal(new ReferencePhotoAudit.RetryOutcome(0, 0, 0), await w.RetryAsync(DateTime.UtcNow.AddDays(1)));
    }

    // ─── the storage contract ────────────────────────────────────────────────────────────────────

    private sealed class CountOnlyStore(int deleted) : IPhotoStorageService
    {
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(deleted);
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_store_that_only_counts_reports_every_key_when_the_count_falls_short()
    {
        // The default can only say «all» or «not all»: retrying a key that is already gone is harmless, losing one is not.
        IPhotoStorageService full = new CountOnlyStore(2), short1 = new CountOnlyStore(1);
        Assert.Empty(await full.DeleteObjectsReportingFailuresAsync(["reference/a.jpg", "reference/b.jpg"]));
        Assert.Equal(["reference/a.jpg", "reference/b.jpg"],
            await short1.DeleteObjectsReportingFailuresAsync(["reference/a.jpg", "reference/b.jpg", "reference/a.jpg"]));
    }
}
