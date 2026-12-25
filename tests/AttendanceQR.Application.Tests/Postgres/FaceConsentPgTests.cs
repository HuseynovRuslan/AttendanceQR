using System.Collections.Concurrent;
using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>The answer on face comparison over the real schema: the migration's columns, and the profile the app reads
/// the answer from (which the in-memory store cannot run). And the promise that a refusal leaves no reference photo, where
/// it is really decided: the photo is claimed by one UPDATE on a connection of its own, so the two can meet.</summary>
public class FaceConsentPgTests
{
    [PgFact]
    public async Task The_profile_tells_the_app_the_answer_and_only_that_persons()
    {
        await using var rig = await PgScanRig.CreateAsync();
        async Task<(object?, object?)> ProfileAsync(Guid who)
        {
            await using var db = rig.Db();
            var me = await rig.Controller(db, DateTime.UtcNow, who).MyProfile();
            return (PgScanRig.Field(me, "faceConsent"), PgScanRig.Field(me, "faceConsentText"));
        }

        Assert.Equal(("none", FaceConsent.CurrentText), await ProfileAsync(rig.EmployeeId));   // nobody is asked by the migration

        foreach (var (agree, word) in new[] { (true, "agreed"), (false, "refused"), (true, "agreed") })
        {
            await using var db = rig.Db();
            await rig.Controller(db, DateTime.UtcNow).AnswerFaceConsent(new FaceConsentRequest(agree, FaceConsent.CurrentText));
            Assert.Equal((word, FaceConsent.CurrentText), await ProfileAsync(rig.EmployeeId));
            Assert.Equal(("none", FaceConsent.CurrentText), await ProfileAsync(rig.OtherEmployeeId));
        }

        // Their agreement to an earlier text: the app is told to ask again.
        await using (var db = rig.Db())
            await db.Employees.Where(e => e.Id == rig.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.FaceConsentTextVersion, FaceConsent.CurrentText - 1));
        Assert.Equal(("none", FaceConsent.CurrentText), await ProfileAsync(rig.EmployeeId));

        await using var check = rig.Db();
        Assert.Equal(3, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.FaceConsentAnswered && a.EmployeeId == rig.EmployeeId));
    }

    // ---- a refusal leaves no reference photo ------------------------------------------------------------------------

    [PgFact]
    public async Task A_refusal_deletes_the_very_photo_the_account_names_and_asks_again_if_storage_was_down()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var photos = new Photos();
        var mine = await GiveReferenceAsync(rig, photos, rig.EmployeeId);
        var others = await GiveReferenceAsync(rig, photos, rig.OtherEmployeeId);

        photos.Down = true;
        Assert.Equal("refused", PgScanRig.Field(await AnswerAsync(rig, photos, false), "faceConsent"));
        Assert.Null((await PersonAsync(rig)).ReferencePhotoKey);
        Assert.Null((await PersonAsync(rig)).ReferencePhotoTakenAtUtc);
        Assert.Contains(mine, photos.Stored.Keys);

        photos.Down = false;
        await using (var db = rig.Db())
            await ReferencePhotoAudit.RetryAsync(db, photos, NullLogger.Instance, DateTime.UtcNow.AddDays(1), CancellationToken.None);
        Assert.Equal([others], photos.Stored.Keys);

        await using var check = rig.Db();
        var row = await check.AuditLogs.AsNoTracking().SingleAsync(a => a.EventType == AuditEventType.ReferencePhotoReset);
        var entry = ReferencePhotoAudit.Parse(row.Reason)!;
        Assert.Equal((rig.EmployeeId, mine, ReferencePhotoAudit.Actions.Refused, ReferencePhotoAudit.Photo.Deleted),
            (row.EmployeeId!.Value, entry.Key, entry.Action, entry.Photo));
    }

    [PgFact]
    public async Task A_first_selfie_being_made_the_reference_when_its_owner_refuses_does_not_become_one()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var photos = new Photos();
        var record = await WaitingPhotoAsync(rig);
        photos.WhileStoringReference = () => AnswerAsync(rig, photos, false);

        var matches = await UploadAsync(rig, photos);

        Assert.Null((await PersonAsync(rig)).ReferencePhotoKey);
        Assert.DoesNotContain(photos.Stored.Keys, k => k.StartsWith("reference/"));
        await using var db = rig.Db();
        var day = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == record);
        Assert.Equal(FaceMatchStatus.Skipped, day.FaceMatchStatus);
        Assert.Contains(day.CheckInPhotoKey!, photos.Stored.Keys);             // the selfie itself is there for the manager
        Assert.False(matches.Reader.TryPeek(out _));
        Assert.False(await db.PendingPhotoUploads.AnyAsync());
    }

    [PgFact]
    public async Task A_refusal_that_meets_a_reference_being_written_waits_for_it_and_takes_that_one_away()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var photos = new Photos();
        Task<IActionResult> refusal;
        await using (var db = rig.Db())
        {
            var person = await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId);
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.True(await ReferencePhoto.StoreIfNoneAsync(db, photos, person, [1], DateTime.UtcNow, CancellationToken.None));
            refusal = Task.Run(() => AnswerAsync(rig, photos, false));
            await UntilWaitingAsync(rig, refusal);
            await tx.CommitAsync();
        }

        Assert.Equal("refused", PgScanRig.Field(await refusal, "faceConsent"));
        Assert.Null((await PersonAsync(rig)).ReferencePhotoKey);
        Assert.Empty(photos.Stored);
    }

    [PgFact]
    public async Task A_reference_that_meets_a_refusal_being_written_waits_for_it_and_is_not_kept()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var photos = new Photos();
        Task<bool> claim;
        await using (var db = rig.Db())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Employees.Where(e => e.Id == rig.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.FaceConsentAgreed, (bool?)false));
            claim = Task.Run(async () =>
            {
                await using var other = rig.Db();
                var person = await other.Employees.SingleAsync(e => e.Id == rig.EmployeeId);
                return await ReferencePhoto.StoreIfNoneAsync(other, photos, person, [1], DateTime.UtcNow, CancellationToken.None);
            });
            await UntilWaitingAsync(rig, claim);
            await tx.CommitAsync();
        }

        Assert.False(await claim);
        Assert.Null((await PersonAsync(rig)).ReferencePhotoKey);
        Assert.Empty(photos.Stored);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static readonly byte[] Selfie = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    /// <summary>Storage as it is in production: every reference photo an object of its own name.</summary>
    private sealed class Photos : IPhotoStorageService
    {
        public ConcurrentDictionary<string, byte[]> Stored { get; } = new();
        public bool Down { get; set; }
        public Func<Task>? WhileStoringReference { get; set; }

        private string Put(string key, byte[] bytes)
        {
            Stored[key] = bytes;
            return key;
        }

        public async Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default)
        {
            var key = Put($"reference/{e}/{Guid.NewGuid():N}.jpg", b);
            if (WhileStoringReference is { } meanwhile)
                await meanwhile();
            return key;
        }

        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
            Down ? throw new IOException("bucket unreachable") : Task.FromResult(keys.Count(k => Stored.TryRemove(k, out _)));

        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult(Put($"checkins/{r:N}.jpg", b));
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult(Put($"avatars/{e:N}.jpg", b));
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult(Put($"fieldwork/{v:N}.jpg", b));
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Stored[key]);
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static async Task<Employee> PersonAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        return await db.Employees.AsNoTracking().SingleAsync(e => e.Id == rig.EmployeeId);
    }

    private static async Task<string> GiveReferenceAsync(PgScanRig rig, Photos photos, Guid who)
    {
        await using var db = rig.Db();
        var person = await db.Employees.SingleAsync(e => e.Id == who);
        Assert.True(await ReferencePhoto.StoreIfNoneAsync(db, photos, person, Selfie, DateTime.UtcNow, CancellationToken.None));
        return (await db.Employees.AsNoTracking().SingleAsync(e => e.Id == who)).ReferencePhotoKey!;
    }

    /// <summary>The person's own answer, as a request of its own.</summary>
    private static async Task<IActionResult> AnswerAsync(PgScanRig rig, Photos photos, bool agree)
    {
        await using var db = rig.Db();
        var endpoint = new AttendanceController(db, rig.Qr, new AttendanceQueryService(db), photos, new FaceMatchQueue(),
            new PhotoUploadQueue(), new IosAppPhotosTests.CountingFace(), new DeviceBindingOptions(), new AppOptions { TimeZone = "Asia/Baku" },
            new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", rig.EmployeeId.ToString())], "test")),
                },
            },
        };
        return await endpoint.AnswerFaceConsent(new FaceConsentRequest(agree, FaceConsent.CurrentText));
    }

    /// <summary>A check-in from the web whose selfie waits to be uploaded.</summary>
    private static async Task<Guid> WaitingPhotoAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        var day = new AttendanceRecord
        {
            TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
            AttendanceDate = DateOnly.FromDateTime(DateTime.UtcNow), CheckInAtUtc = DateTime.UtcNow, Status = AttendanceStatus.OnTime,
        };
        db.AttendanceRecords.Add(day);
        db.PendingPhotoUploads.Add(new PendingPhotoUpload
        {
            TenantId = PgScanRig.TenantId, RecordId = day.Id, EmployeeId = rig.EmployeeId, Bytes = Selfie, NextAttemptUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return day.Id;
    }

    private static async Task<FaceMatchQueue> UploadAsync(PgScanRig rig, Photos photos)
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped(_ => rig.Db());
        services.AddSingleton<IFaceMatchService>(new IosAppPhotosTests.CountingFace());
        services.AddSingleton<IPhotoStorageService>(photos);
        await using var provider = services.BuildServiceProvider();
        var matches = new FaceMatchQueue();
        var worker = new PhotoUploadWorker(new PhotoUploadQueue(), matches, provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PhotoUploadWorker>.Instance);
        await using var db = rig.Db();
        await worker.ProcessAsync(PgScanRig.TenantId, await db.PendingPhotoUploads.Select(p => p.Id).SingleAsync(), CancellationToken.None);
        return matches;
    }

    /// <summary>Until <paramref name="request"/> is waiting for a lock another connection holds — PostgreSQL's own word, not
    /// a timer. Finished without waiting is a failure: then the two never met.</summary>
    private static async Task UntilWaitingAsync(PgScanRig rig, Task request)
    {
        await using var connection = new NpgsqlConnection(rig.Database.ConnectionString);
        await connection.OpenAsync();
        await using var waiting = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        var until = DateTime.UtcNow.AddSeconds(20);
        while ((long)(await waiting.ExecuteScalarAsync())! == 0)
        {
            Assert.False(request.IsCompleted, "the second request did not wait for the first");
            Assert.True(DateTime.UtcNow < until, "the second request never got to the row");
            await Task.Delay(20);
        }
    }
}
