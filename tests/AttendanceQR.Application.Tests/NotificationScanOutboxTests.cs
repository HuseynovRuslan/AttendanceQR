using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Notifications;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Domain.Notifications;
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

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The producer end to end: a real scan through <see cref="AttendanceController"/> writes its outbox event in the
/// check-in's own save — and writes nothing at all in a company where nobody wants attendance notifications. The scan's
/// answer is the same either way: the notification module never changes what a check-in does.
/// </summary>
public class NotificationScanOutboxTests
{
    private const double Lat = 40.4093, Lng = 49.8671;

    private sealed class Rig : IDisposable
    {
        public AccessWorld World { get; } = new();
        public AppDbContext Db { get; }
        public FakeHint Hint { get; } = new();
        public AttendanceController Controller { get; }
        private readonly QrTokenService _qr = new(Options.Create(new QrTokenOptions { Secret = "notification-outbox-scan-tests", TtlSeconds = 300 }));

        public Rig(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
        {
            using (var setup = World.Context(AccessWorld.TenantA))
            {
                var b1 = setup.Locations.Single(l => l.Id == World.B1);
                (b1.Latitude, b1.Longitude, b1.RadiusMeters) = (Lat, Lng, 150);
                (b1.ShiftStart, b1.ShiftEnd, b1.LateThresholdMinutes) = (new TimeOnly(9, 0), new TimeOnly(18, 0), 15);
                setup.SaveChanges();
            }
            Db = World.Context(AccessWorld.TenantA, interceptor: interceptor);
            var cache = new MemoryCache(new MemoryCacheOptions());
            Controller = new AttendanceController(
                Db, _qr, new StubQuery(), new StubPhoto(), new StubQueue(), new PhotoUploadQueue(), new StubFace(),
                new DeviceBindingOptions { AutoBind = true }, new AppOptions { TimeZone = "Asia/Baku" },
                cache, NullLogger<AttendanceController>.Instance,
                outbox: new NotificationOutbox(cache, NullLogger<NotificationOutbox>.Instance, Hint))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            [new Claim("sub", World.E1.ToString()), new Claim("role", nameof(EmployeeRole.Employee))], "test")),
                    },
                },
            };
        }

        public ScanRequest Scan(string? photo = null) => new(_qr.Generate(World.B1, 1), "device-fp-notif", Lat, Lng, PhotoBase64: photo);

        public void Dispose() => World.Dispose();
    }

    [Fact]
    public async Task Where_nobody_wants_notifications_a_check_in_writes_no_event()
    {
        using var r = new Rig();

        var result = await r.Controller.Scan(r.Scan());

        Assert.IsType<OkObjectResult>(result);
        Assert.Single(r.World.Context(AccessWorld.TenantA).AttendanceRecords);
        Assert.Empty(r.World.Context(AccessWorld.TenantA).NotificationEvents);
        Assert.Empty(r.Hint.Tenants);
    }

    [Fact]
    public async Task Where_somebody_does_the_check_in_and_its_event_commit_together_and_the_worker_is_woken()
    {
        using var r = new Rig();
        using (var db = r.World.Context(AccessWorld.TenantA))
        {
            db.NotificationPreferences.Add(new NotificationPreference { EmployeeId = r.World.Admin1, EnabledTypes = NotificationTypes.CheckIn });
            db.SaveChanges();
        }

        Assert.IsType<OkObjectResult>(await r.Controller.Scan(r.Scan()));

        var db2 = r.World.Context(AccessWorld.TenantA);
        var record = Assert.Single(db2.AttendanceRecords.AsNoTracking());
        var e = Assert.Single(db2.NotificationEvents.AsNoTracking());
        Assert.Equal(NotificationEventKinds.CheckIn, e.Kind);
        Assert.Equal(record.Id, e.AttendanceRecordId);
        Assert.Equal(record.CheckInAtUtc, e.OccurredAtUtc);
        Assert.Equal(r.World.E1, e.SubjectEmployeeId);
        Assert.Equal(NotificationEventStatus.Pending, e.Status);
        Assert.Equal([AccessWorld.TenantA], r.Hint.Tenants);
    }

    [Fact]
    public async Task A_database_that_refuses_the_event_still_records_the_check_in_and_the_check_out()
    {
        using var r = new Rig(new RefuseEvents());
        using (var db = r.World.Context(AccessWorld.TenantA))
        {
            db.NotificationPreferences.Add(new NotificationPreference
            {
                EmployeeId = r.World.Admin1,
                EnabledTypes = NotificationTypes.ToCsv([NotificationTypes.CheckIn, NotificationTypes.CheckOut]),
            });
            db.SaveChanges();
        }

        var arrival = Assert.IsType<OkObjectResult>(await r.Controller.Scan(r.Scan()));
        Assert.Equal("CheckIn", JsonAction(arrival));
        var record = Assert.Single(r.World.Context(AccessWorld.TenantA).AttendanceRecords.AsNoTracking());
        Assert.Empty(r.World.Context(AccessWorld.TenantA).NotificationEvents);

        // Three hours later the same person leaves: the check-out is saved too, the event again is not.
        r.Db.ChangeTracker.Clear();
        using (var db = r.World.Context(AccessWorld.TenantA))
        {
            db.AttendanceRecords.Single(x => x.Id == record.Id).CheckInAtUtc = DateTime.UtcNow.AddHours(-3);
            db.SaveChanges();
        }
        var departure = Assert.IsType<OkObjectResult>(await r.Controller.Scan(r.Scan()));
        Assert.Equal("CheckOut", JsonAction(departure));
        Assert.NotNull(r.World.Context(AccessWorld.TenantA).AttendanceRecords.AsNoTracking().Single().CheckOutAtUtc);
        Assert.Empty(r.World.Context(AccessWorld.TenantA).NotificationEvents);
        Assert.Empty(r.Hint.Tenants);
    }

    // --- a save that fails is not a duplicate ------------------------------------------------------------------
    //
    // «DuplicateCheckIn» is a code the phone acts on: an offline scan being replayed is filed as "already recorded"
    // and dropped from its queue (offlineSync.ts). So it may be said only when the day's slot really is taken. A
    // database that simply failed used to get the same answer, and that is how a tap could vanish.

    [Fact]
    public async Task A_database_failure_while_saving_a_check_in_is_thrown_not_called_a_duplicate()
    {
        using var r = new Rig(new FailWhenAdded<AttendanceRecord>(() => new DbUpdateException("simulated: the connection dropped")));

        await Assert.ThrowsAsync<DbUpdateException>(() => r.Controller.Scan(r.Scan()));

        Assert.Empty(r.World.Context(AccessWorld.TenantA).AttendanceRecords);
    }

    [Fact]
    public async Task A_slot_that_really_is_taken_is_still_answered_as_a_duplicate()
    {
        using var r = new Rig(new FailWhenAdded<AttendanceRecord>(
            () => PostgresStandIns.UniqueViolation("IX_AttendanceRecords_OneOpenPerDay")));

        var refused = Assert.IsType<ConflictObjectResult>(await r.Controller.Scan(r.Scan()));

        Assert.Equal("DuplicateCheckIn",
            System.Text.Json.JsonSerializer.SerializeToElement(refused.Value).GetProperty("error").GetString());
        Assert.Empty(r.World.Context(AccessWorld.TenantA).AttendanceRecords);
    }

    [Fact]
    public async Task A_photo_that_cannot_be_queued_does_not_fail_the_check_in_it_came_with()
    {
        // The photo row is refused. The check-in is already committed by then, and the saves that follow it — the
        // audit line — must not trip over the row that would not go in.
        using var r = new Rig(new FailWhenAdded<PendingPhotoUpload>(() => new DbUpdateException("simulated: the photo queue refused the row")));

        var arrival = Assert.IsType<OkObjectResult>(await r.Controller.Scan(r.Scan(Convert.ToBase64String(new byte[64]))));

        Assert.Equal("CheckIn", JsonAction(arrival));
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(arrival.Value).GetProperty("photoStored").GetBoolean());
        Assert.Single(r.World.Context(AccessWorld.TenantA).AttendanceRecords);
        Assert.Empty(r.World.Context(AccessWorld.TenantA).PendingPhotoUploads);
    }

    private static string? JsonAction(OkObjectResult ok) =>
        System.Text.Json.JsonSerializer.SerializeToElement(ok.Value).GetProperty("action").GetString();

    /// <summary>A database that fails every save carrying a new row of one kind, with the exception it is given.</summary>
    private sealed class FailWhenAdded<T>(Func<DbUpdateException> failure) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
        where T : class
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<T>().Any(e => e.State == EntityState.Added))
                throw failure();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>A database that fails every save carrying an outbox row — whatever the reason might one day be.</summary>
    private sealed class RefuseEvents : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<NotificationEvent>().Any(e => e.State == EntityState.Added))
                throw new DbUpdateException("simulated: the outbox table refused the row");
            return ValueTask.FromResult(result);
        }
    }

    // --- stubs: the scan path touches none of them without a photo ----------------------------------------------

    internal sealed class FakeHint : INotificationHint
    {
        public List<Guid> Tenants { get; } = [];
        public void Ready(Guid tenantId) => Tenants.Add(tenantId);
        public ChannelReader<Guid> Reader => Channel.CreateUnbounded<Guid>().Reader;
    }

    private sealed class StubPhoto : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }

    private sealed class StubQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class StubFace : IFaceMatchService
    {
        public bool Enabled => false;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(-1);
    }

    private sealed class StubQuery : IAttendanceQueryService
    {
        public Task<IReadOnlyList<AttendanceRecordDto>> GetOwnRecordsAsync(Guid e, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AttendanceRecordDto>>(new List<AttendanceRecordDto>());
        public Task<AttendanceRecordDto?> GetTodayAsync(Guid e, DateOnly date, CancellationToken ct = default)
            => Task.FromResult<AttendanceRecordDto?>(null);
        public Task<(AttendanceAccess Access, IReadOnlyList<AttendanceRecordDto> Records)> GetForEmployeeAsync(
            Guid t, Guid r, EmployeeRole role, CancellationToken ct = default)
            => Task.FromResult((AttendanceAccess.Forbidden, (IReadOnlyList<AttendanceRecordDto>)new List<AttendanceRecordDto>()));
    }
}
