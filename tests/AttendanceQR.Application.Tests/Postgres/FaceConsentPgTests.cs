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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>The answer on face comparison over the real schema: the migration's columns, and the profile the app reads
/// the answer from (which the in-memory store cannot run). And the promise that a refusal leaves no reference photo, where
/// two connections really meet over one row.</summary>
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

    // ---- a refusal leaves no reference photo, whichever of the two comes last -----------------------------------------

    [PgFact]
    public async Task A_first_selfie_being_made_the_reference_when_its_owner_refuses_does_not_become_one()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var photos = new SiteVisitTests.MemoryPhotos();
        var record = await WaitingPhotoAsync(rig);
        photos.WhileStoringReference = () => AnswerAsync(rig, photos, false).GetAwaiter().GetResult();

        await UploadAsync(rig, photos);

        await NoReferenceAsync(rig, photos, FaceMatchStatus.Skipped, record);
    }

    [PgFact]
    public async Task A_reference_made_while_the_refusal_is_being_written_is_taken_away_by_the_refusal()
    {
        await using var rig = await PgScanRig.CreateAsync();
        var photos = new SiteVisitTests.MemoryPhotos();
        var record = await WaitingPhotoAsync(rig);
        // The refusal has read the person (no reference) and is about to save; the worker does all of its work now.
        var meanwhile = new BeforeFirstSave(async () =>
        {
            await UploadAsync(rig, photos);
            await using var db = rig.Db();
            Assert.NotNull((await db.Employees.AsNoTracking().SingleAsync(e => e.Id == rig.EmployeeId)).ReferencePhotoKey);
        });

        Assert.Equal("refused", PgScanRig.Field(await AnswerAsync(rig, photos, false, meanwhile), "faceConsent"));

        Assert.True(meanwhile.Ran);
        await NoReferenceAsync(rig, photos, FaceMatchStatus.NoReference, record);
    }

    private static async Task NoReferenceAsync(PgScanRig rig, SiteVisitTests.MemoryPhotos photos, FaceMatchStatus status, Guid record)
    {
        await using var db = rig.Db();
        var person = await db.Employees.AsNoTracking().SingleAsync(e => e.Id == rig.EmployeeId);
        Assert.Equal((false, null, null), (person.FaceConsentAgreed, person.ReferencePhotoKey, person.ReferencePhotoTakenAtUtc));
        Assert.DoesNotContain(photos.Keys, k => k.StartsWith("reference/"));
        var day = await db.AttendanceRecords.AsNoTracking().SingleAsync(r => r.Id == record);
        Assert.Equal(status, day.FaceMatchStatus);
        Assert.True(photos.Has(day.CheckInPhotoKey!));                          // the selfie itself is there for the manager
        Assert.False(await db.PendingPhotoUploads.AnyAsync());
    }

    private static readonly byte[] Selfie = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    private sealed class BeforeFirstSave(Func<Task> work) : SaveChangesInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!Ran)
            {
                Ran = true;
                await work();
            }
            return result;
        }
    }

    /// <summary>The person's own answer, as a request of its own.</summary>
    private static async Task<IActionResult> AnswerAsync(
        PgScanRig rig, IPhotoStorageService photos, bool agree, params IInterceptor[] interceptors)
    {
        await using var db = rig.Db(interceptors);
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

    private static async Task UploadAsync(PgScanRig rig, IPhotoStorageService photos)
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped(_ => rig.Db());
        services.AddSingleton<IFaceMatchService>(new IosAppPhotosTests.CountingFace());
        services.AddSingleton(photos);
        await using var provider = services.BuildServiceProvider();
        var worker = new PhotoUploadWorker(new PhotoUploadQueue(), new FaceMatchQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<PhotoUploadWorker>.Instance);
        await using var db = rig.Db();
        await worker.ProcessAsync(PgScanRig.TenantId, await db.PendingPhotoUploads.Select(p => p.Id).SingleAsync(), CancellationToken.None);
    }
}
