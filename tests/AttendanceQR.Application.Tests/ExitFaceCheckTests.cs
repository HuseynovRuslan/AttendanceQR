using System.Globalization;
using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Access;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Çıxış selfisi» — the exit face check, a company's own switch (TenantFeatures.ExitFaceCheck).
///
/// What these pin: switched off, a check-out is exactly what it was and its photo is dropped unread; switched on, the
/// check-out carries its own selfie into its own queue — or the phone's reason for having none — and is saved whatever
/// became of the camera. The selfie goes into storage beside the arrival's, never over it, and never becomes the
/// reference; the face is judged later, and every way that can fail ends in words a manager reads, never in a match.
/// The photograph opens only for a flagged verdict, only within the caller's scope, only while the module is on.
///
/// The face service and the storage here are fakes. These tests say what QRLog does with each answer — not that AWS
/// Rekognition gives it.
/// </summary>
public class ExitFaceCheckTests
{
    /// <summary>09:00 in Baku, 16.09.2026 — the anchor the scan-place tests use.</summary>
    private static readonly DateTime Anchor = new(2026, 9, 16, 5, 0, 0, DateTimeKind.Utc);

    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    private static readonly byte[] SelfieBytes = [0xFF, 0xD8, 0xFF, .. Enumerable.Repeat((byte)0x5A, 4000), 0xFF, 0xD9];
    private static readonly string Selfie = "data:image/jpeg;base64," + Convert.ToBase64String(SelfieBytes);

    // ---- the check-out --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Switched_off_a_check_out_is_what_it_always_was_and_its_photo_is_dropped_unread()
    {
        using var h = await AtWorkAsync(exitCheck: false);

        var answer = await h.Controller.Scan(h.Scan() with { PhotoBase64 = Selfie });

        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Null(Field(answer, "exitPhotoStored"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Null(day.CheckOutFaceMatchStatus);
        Assert.Null(day.CheckOutPhotoMissing);
        Assert.Null(day.CheckOutPhotoKey);
        Assert.Empty(h.Db.PendingCheckOutPhotos);
        Assert.Empty(h.Db.PendingPhotoUploads);
    }

    [Fact]
    public async Task Switched_on_the_selfie_goes_with_the_check_out_into_its_own_queue()
    {
        using var h = await AtWorkAsync(exitCheck: true);
        var arrival = (await h.Db.AttendanceRecords.AsNoTracking().SingleAsync()).FaceMatchStatus;

        var answer = await h.Controller.Scan(h.Scan() with { PhotoBase64 = Selfie });

        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Equal(true, Field(answer, "exitPhotoStored"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
        Assert.Null(day.CheckOutPhotoMissing);
        Assert.Null(day.CheckOutPhotoKey);              // not in storage yet — the worker puts it there
        var queued = await h.Db.PendingCheckOutPhotos.SingleAsync();
        Assert.Equal(day.Id, queued.RecordId);
        Assert.Equal(h.EmployeeId, queued.EmployeeId);
        Assert.Equal(SelfieBytes, queued.Bytes);
        Assert.Null(queued.UploadedAtUtc);
        // The arrival's own photo queue and verdict are not touched by the exit.
        Assert.Empty(h.Db.PendingPhotoUploads);
        Assert.Equal(arrival, day.FaceMatchStatus);
    }

    [Theory]
    [InlineData("denied", ExitPhotoMissing.Denied)]
    [InlineData("timeout", ExitPhotoMissing.Timeout)]
    [InlineData("LEFT", ExitPhotoMissing.Left)]
    [InlineData("noframe", ExitPhotoMissing.NoFrame)]
    [InlineData(null, ExitPhotoMissing.NotSent)]
    [InlineData("", ExitPhotoMissing.NotSent)]
    [InlineData("<b>kamera</b>", ExitPhotoMissing.NotSent)]
    public async Task No_selfie_the_check_out_still_goes_and_says_why(string? reason, string recorded)
    {
        using var h = await AtWorkAsync(exitCheck: true);

        var answer = await h.Controller.Scan(h.Scan() with { PhotoMissingReason = reason });

        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Equal(false, Field(answer, "exitPhotoStored"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        // A missing selfie is a reason, never a verdict.
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
        Assert.Equal(recorded, day.CheckOutPhotoMissing);
        Assert.Empty(h.Db.PendingCheckOutPhotos);
    }

    [Fact]
    public async Task What_is_not_a_picture_of_a_sane_size_is_recorded_as_such()
    {
        using (var h = await AtWorkAsync(exitCheck: true))
        {
            Assert.Equal("CheckOut", Field(await h.Controller.Scan(h.Scan() with { PhotoBase64 = "data:image/jpeg;base64,@@@" }), "action"));
            Assert.Equal(ExitPhotoMissing.Invalid, (await h.Db.AttendanceRecords.SingleAsync()).CheckOutPhotoMissing);
            Assert.Empty(h.Db.PendingCheckOutPhotos);
        }
        using (var h = await AtWorkAsync(exitCheck: true))
        {
            var huge = Convert.ToBase64String(new byte[2 * 1024 * 1024 + 1]);
            Assert.Equal("CheckOut", Field(await h.Controller.Scan(h.Scan() with { PhotoBase64 = huge }), "action"));
            Assert.Equal(ExitPhotoMissing.Invalid, (await h.Db.AttendanceRecords.SingleAsync()).CheckOutPhotoMissing);
        }
    }

    [Theory]
    [InlineData(7)]       // a JPEG's first and last marks and nothing between — not a photo of anybody
    [InlineData(4096)]    // a photo's size, but zeros: no image header at all
    public async Task What_is_not_a_photograph_is_not_kept_and_the_check_out_stands(int size)
    {
        using var h = await AtWorkAsync(exitCheck: true);
        var bytes = size == 7 ? new byte[] { 0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9 } : new byte[size];

        var answer = await h.Controller.Scan(h.Scan() with { PhotoBase64 = Convert.ToBase64String(bytes) });

        // The check-out is the pay record: it goes. What came with it is not stored, not queued, and never judged.
        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Equal(false, Field(answer, "exitPhotoStored"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Equal(ExitPhotoMissing.Invalid, day.CheckOutPhotoMissing);
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
        Assert.Empty(h.Db.PendingCheckOutPhotos);
    }

    [Fact]
    public async Task Somebody_exempt_from_photos_is_not_asked_for_one_at_the_exit_either()
    {
        using var h = await AtWorkAsync(exitCheck: true, exempt: true);

        var answer = await h.Controller.Scan(h.Scan() with { PhotoBase64 = Selfie });

        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Null(Field(answer, "exitPhotoStored"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.Null(day.CheckOutFaceMatchStatus);
        Assert.Null(day.CheckOutPhotoMissing);
        Assert.Empty(h.Db.PendingCheckOutPhotos);
    }

    [Fact]
    public async Task The_same_check_out_sent_again_keeps_one_selfie()
    {
        using var h = await AtWorkAsync(exitCheck: true);
        var tap = h.Scan() with { PhotoBase64 = Selfie, ClientScanId = Guid.NewGuid() };

        Assert.Equal("CheckOut", Field(await h.Controller.Scan(tap), "action"));
        Assert.Equal("AlreadyRecorded", Field(await h.Controller.Scan(tap), "action"));

        Assert.Single(h.Db.PendingCheckOutPhotos);
    }

    [Fact]
    public async Task A_check_out_undone_and_made_again_brings_its_new_selfie_to_the_same_row()
    {
        using var h = await AtWorkAsync(exitCheck: true);
        Assert.Equal("CheckOut", Field(await h.Controller.Scan(h.Scan() with { PhotoBase64 = Selfie }), "action"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        day.CheckOutAtUtc = null;                       // «çıxışı geri al» — an admin's undo
        await h.Db.SaveChangesAsync();

        byte[] second = [0xFF, 0xD8, 0xFF, .. Enumerable.Repeat((byte)0x33, 2000), 0xFF, 0xD9];
        var answer = await h.Controller.Scan(h.Scan() with { PhotoBase64 = Convert.ToBase64String(second) });

        Assert.Equal("CheckOut", Field(answer, "action"));
        var queued = await h.Db.PendingCheckOutPhotos.SingleAsync();
        Assert.Equal(second, queued.Bytes);
    }

    [Fact]
    public async Task A_full_queue_refuses_the_selfie_never_the_check_out()
    {
        using var h = await AtWorkAsync(exitCheck: true);
        for (var i = 0; i < 2000; i++)
            h.Db.PendingCheckOutPhotos.Add(new PendingCheckOutPhoto
            {
                RecordId = Guid.NewGuid(), EmployeeId = h.EmployeeId, Bytes = [1], NextAttemptUtc = Anchor.AddHours(1),
            });
        await h.Db.SaveChangesAsync();

        var answer = await h.Controller.Scan(h.Scan() with { PhotoBase64 = Selfie });

        Assert.Equal("CheckOut", Field(answer, "action"));
        Assert.Equal(false, Field(answer, "exitPhotoStored"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Equal(ExitPhotoMissing.NotStored, day.CheckOutPhotoMissing);
        Assert.Equal(2000, await h.Db.PendingCheckOutPhotos.CountAsync());
    }

    [Fact]
    public async Task The_arrival_is_untouched_by_the_module_its_selfie_queues_as_it_always_did()
    {
        using var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor);
        (await h.Db.Tenants.SingleAsync()).EnabledFeatures = TenantFeatures.ExitFaceCheck;
        await h.Db.SaveChangesAsync();

        var answer = await h.Controller.Scan(h.Scan() with { PhotoBase64 = Selfie });

        Assert.Equal("CheckIn", Field(answer, "action"));
        Assert.Single(h.Db.PendingPhotoUploads);
        Assert.Empty(h.Db.PendingCheckOutPhotos);
        Assert.Null((await h.Db.AttendanceRecords.SingleAsync()).CheckOutFaceMatchStatus);
    }

    // ---- the background check -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_matching_face_is_stored_beside_the_arrival_never_over_it_and_never_as_the_reference()
    {
        using var r = new WorkerRig(reference: true);
        r.Face.Compare = () => new FaceMatchOutcome(97, 1, FaceMatchStatus.Ok);

        await r.RunAsync();

        var day = r.Record();
        Assert.Equal(FaceMatchStatus.Ok, day.CheckOutFaceMatchStatus);
        Assert.Equal(97, day.CheckOutFaceMatchScore);
        Assert.NotNull(day.CheckOutPhotoKey);
        Assert.Equal(r.Now, day.CheckOutPhotoTakenAtUtc);
        Assert.Contains(CheckOutPhotoCheck.ExitObjectId(r.RecordId).ToString("N"), day.CheckOutPhotoKey);
        Assert.NotEqual(day.CheckInPhotoKey, day.CheckOutPhotoKey);
        Assert.True(r.Photos.Has(day.CheckInPhotoKey!));          // the arrival's photograph is still there
        Assert.True(r.Photos.Has(day.CheckOutPhotoKey!));
        Assert.Null(r.Pending());
        Assert.Equal(WorkerRig.ReferencePhoto, r.ReferenceKey());   // the exit never becomes the face to compare with
        Assert.Equal(1, r.Face.Calls);
    }

    [Theory]
    [InlineData(FaceMatchStatus.Mismatch, 31)]
    [InlineData(FaceMatchStatus.MultiFace, 88)]
    [InlineData(FaceMatchStatus.NoFace, null)]
    public async Task A_face_that_does_not_match_is_written_as_it_is(FaceMatchStatus verdict, int? score)
    {
        using var r = new WorkerRig(reference: true);
        r.Face.Compare = () => new FaceMatchOutcome(score ?? 0, 1, verdict);

        await r.RunAsync();

        var day = r.Record();
        Assert.Equal(verdict, day.CheckOutFaceMatchStatus);
        Assert.Equal(score, day.CheckOutFaceMatchScore);
        Assert.Null(r.Pending());
    }

    [Theory]
    [InlineData(1, FaceMatchStatus.NoReference)]
    [InlineData(0, FaceMatchStatus.NoFace)]
    [InlineData(3, FaceMatchStatus.MultiFace)]
    public async Task No_reference_the_exit_selfie_is_looked_at_but_never_made_one(int faces, FaceMatchStatus verdict)
    {
        using var r = new WorkerRig(reference: false);
        r.Face.Faces = faces;

        await r.RunAsync();

        Assert.Equal(verdict, r.Record().CheckOutFaceMatchStatus);
        Assert.Null(r.ReferenceKey());
        Assert.Equal(0, r.Face.Calls);
        Assert.Null(r.Pending());
    }

    [Fact]
    public async Task Storage_down_the_selfie_waits_and_at_last_the_check_out_says_it_was_not_stored()
    {
        using var r = new WorkerRig(reference: true);
        r.Photos.FailUploads = true;

        await r.RunAsync();
        var waiting = r.Pending()!;
        Assert.Equal(1, waiting.Attempts);
        Assert.Equal(r.Now + PhotoUploadWorker.BackoffFor(1), waiting.NextAttemptUtc);
        Assert.Equal(FaceMatchStatus.NotChecked, r.Record().CheckOutFaceMatchStatus);
        Assert.Null(r.Record().CheckOutPhotoMissing);

        // Not before its time.
        await r.RunAsync(r.Now.AddSeconds(5));
        Assert.Equal(1, r.Pending()!.Attempts);

        var at = r.Now;
        for (var i = 1; i < CheckOutPhotoCheck.MaxUploadAttempts; i++)
        {
            at = r.Pending()!.NextAttemptUtc;
            await r.RunAsync(at);
        }

        Assert.Null(r.Pending());
        var day = r.Record();
        Assert.Equal(ExitPhotoMissing.UploadFailed, day.CheckOutPhotoMissing);
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);   // never a match by default
        Assert.Null(day.CheckOutPhotoKey);
        Assert.Equal(0, r.Face.Calls);
    }

    [Fact]
    public async Task Face_service_down_it_tries_on_widening_gaps_and_at_last_says_it_could_not_be_checked()
    {
        using var r = new WorkerRig(reference: true);
        r.Face.Throw = true;

        await r.RunAsync();
        Assert.NotNull(r.Record().CheckOutPhotoKey);              // stored first, whatever the face service does
        Assert.Equal(r.Now + TimeSpan.FromMinutes(1), r.Pending()!.NextAttemptUtc);

        var gaps = new List<TimeSpan> { TimeSpan.FromMinutes(1) };
        while (r.Pending() is { } row)
        {
            var at = row.NextAttemptUtc;
            await r.RunAsync(at);
            if (r.Pending() is { } next)
                gaps.Add(next.NextAttemptUtc - at);
        }

        Assert.Equal(new[] { 1, 5, 15, 60, 240, 240 }.Select(m => TimeSpan.FromMinutes(m)), gaps);
        var day = r.Record();
        Assert.Equal(FaceMatchStatus.Error, day.CheckOutFaceMatchStatus);
        Assert.Null(day.CheckOutFaceMatchScore);
        Assert.NotNull(day.CheckOutPhotoKey);                     // kept for a manager's eye
    }

    [Fact]
    public async Task Switched_off_meanwhile_the_selfie_is_stored_and_never_sent_to_the_face_service()
    {
        using var r = new WorkerRig(reference: true);

        await r.RunAsync(on: false);

        var day = r.Record();
        Assert.NotNull(day.CheckOutPhotoKey);
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
        Assert.Equal(0, r.Face.Calls);
        Assert.Null(r.Pending());
    }

    [Fact]
    public async Task No_face_service_configured_the_selfie_is_stored_and_left_unjudged()
    {
        using var r = new WorkerRig(reference: true);
        r.Face.Enabled = false;

        await r.RunAsync();

        Assert.NotNull(r.Record().CheckOutPhotoKey);
        Assert.Equal(FaceMatchStatus.NotChecked, r.Record().CheckOutFaceMatchStatus);
        Assert.Null(r.Pending());
    }

    [Fact]
    public async Task A_record_deleted_or_a_check_out_undone_leaves_nothing_to_attach_the_selfie_to()
    {
        using (var r = new WorkerRig(reference: true))
        {
            r.Db.AttendanceRecords.Remove(r.Db.AttendanceRecords.Single());
            await r.Db.SaveChangesAsync();
            await r.RunAsync();
            Assert.Null(r.Pending());
            var exitName = CheckOutPhotoCheck.ExitObjectId(r.RecordId).ToString("N");
            Assert.DoesNotContain(r.Photos.Keys, k => k.Contains(exitName));   // nothing was uploaded for it
        }
        using (var r = new WorkerRig(reference: true))
        {
            r.Db.AttendanceRecords.Single().CheckOutAtUtc = null;
            await r.Db.SaveChangesAsync();
            await r.RunAsync();
            Assert.Null(r.Pending());
            Assert.Null(r.Record().CheckOutPhotoKey);
        }
    }

    [Fact]
    public void The_exit_object_is_named_after_the_record_stably_and_never_as_the_record()
    {
        var record = Guid.NewGuid();
        Assert.Equal(CheckOutPhotoCheck.ExitObjectId(record), CheckOutPhotoCheck.ExitObjectId(record));
        Assert.NotEqual(record, CheckOutPhotoCheck.ExitObjectId(record));
        Assert.NotEqual(CheckOutPhotoCheck.ExitObjectId(record), CheckOutPhotoCheck.ExitObjectId(Guid.NewGuid()));
    }

    [Fact]
    public async Task The_sweep_works_each_company_under_its_own_name_and_judges_faces_only_where_it_is_on()
    {
        using var w = new AccessWorld();
        var face = new SiteVisitTests.FakeFace { Compare = () => new FaceMatchOutcome(95, 1, FaceMatchStatus.Ok) };
        var photos = new SiteVisitTests.MemoryPhotos();
        var now = DateTime.UtcNow;
        var inA = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddMinutes(-1));
        var inB = SeedExit(w, AccessWorld.TenantB, w.OtherCompanyManager, photos, now.AddMinutes(-1));
        using (var db = w.Context(AccessWorld.TenantA))
        {
            db.Tenants.Single(t => t.Id == AccessWorld.TenantA).EnabledFeatures = TenantFeatures.ExitFaceCheck;
            db.Employees.Single(e => e.Id == w.E1).ReferencePhotoKey = photos.Put("reference/e1.webp");
            await db.SaveChangesAsync();
        }
        using (var db = w.Context(AccessWorld.TenantB))
        {
            db.Employees.Single(e => e.Id == w.OtherCompanyManager).ReferencePhotoKey = photos.Put("reference/b.webp");
            await db.SaveChangesAsync();
        }

        await SweepAsync(w, face, photos);

        using (var a = w.Context(AccessWorld.TenantA))
        {
            var day = a.AttendanceRecords.AsNoTracking().Single(r => r.Id == inA);
            Assert.Equal(FaceMatchStatus.Ok, day.CheckOutFaceMatchStatus);
            Assert.Empty(a.PendingCheckOutPhotos);
        }
        using (var b = w.Context(AccessWorld.TenantB))
        {
            // Company B never switched it on: its selfie is put away, and not one face call is made for it.
            var day = b.AttendanceRecords.AsNoTracking().Single(r => r.Id == inB);
            Assert.NotNull(day.CheckOutPhotoKey);
            Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
            Assert.Empty(b.PendingCheckOutPhotos);
        }
        Assert.Equal(1, face.Calls);
    }

    [Fact]
    public async Task A_company_switched_off_entirely_has_its_queue_stored_and_never_judged()
    {
        // A suspended company keeps its switch as it was — and the sweep still empties its queue: the selfie is put
        // away under retention like any other, but no face call is paid for a company that is not running.
        using var w = new AccessWorld();
        var face = new SiteVisitTests.FakeFace { Compare = () => new FaceMatchOutcome(95, 1, FaceMatchStatus.Ok) };
        var photos = new SiteVisitTests.MemoryPhotos();
        var queued = SeedExit(w, AccessWorld.TenantA, w.E1, photos, DateTime.UtcNow.AddMinutes(-1));
        using (var db = w.Context(AccessWorld.TenantA))
        {
            var company = db.Tenants.Single(t => t.Id == AccessWorld.TenantA);
            company.EnabledFeatures = TenantFeatures.ExitFaceCheck;
            company.IsActive = false;
            db.Employees.Single(e => e.Id == w.E1).ReferencePhotoKey = photos.Put("reference/e1.webp");
            await db.SaveChangesAsync();
        }

        await SweepAsync(w, face, photos);

        using var a = w.Context(AccessWorld.TenantA);
        var day = a.AttendanceRecords.AsNoTracking().Single(r => r.Id == queued);
        Assert.NotNull(day.CheckOutPhotoKey);
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
        Assert.Empty(a.PendingCheckOutPhotos);
        Assert.Equal(0, face.Calls);
    }

    // ---- a check-out changed by hand --------------------------------------------------------------------------------

    [Theory]
    // The scenario's «now». The days are seeded a day and two days before it, each checked in eight hours before its
    // check-out — so between 04:00 and 08:00 Baku the check-in falls before the Baku midnight of the check-out's UTC date,
    // the day the seeds used to file it under (the run of 25.12.2026 at 07:58 failed; at 08:05 it passed).
    [InlineData("2026-12-25T03:58:00Z")] // 07:58 Baku
    [InlineData("2026-12-25T03:59:00Z")] // 07:59 Baku
    [InlineData("2026-12-25T04:00:00Z")] // 08:00 Baku
    [InlineData("2026-12-25T04:05:00Z")] // 08:05 Baku
    [InlineData("2026-12-24T08:00:00Z")] // 12:00 Baku
    public async Task A_check_out_typed_or_cleared_by_hand_drops_the_exit_verdict_and_the_selfie_still_waiting(string nowUtc)
    {
        // The verdict was about the moment the selfie was taken. A time somebody typed is not that moment — so the
        // verdict goes (null: «the check did not apply», as on any hand-made check-out), the photograph no longer opens
        // as evidence against it, and a selfie still in the queue cannot land on the typed time later.
        using var w = new AccessWorld();
        var photos = new SiteVisitTests.MemoryPhotos();
        var now = DateTime.Parse(nowUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var judged = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-2), stored: true,
            verdict: FaceMatchStatus.Mismatch, score: 41);
        var waiting = SeedExit(w, AccessWorld.TenantA, w.E2, photos, now.AddDays(-1));
        // Each seeded day is one a scan could have written: its check-in on its own Baku date — what clearing the
        // check-out (leaving the day open) asks of it.
        using (var seeded = w.Context(AccessWorld.TenantA))
            foreach (var r in seeded.AttendanceRecords.AsNoTracking().Where(r => r.Id == judged || r.Id == waiting).ToList())
                Assert.True(ManualTimeRules.CheckInBelongsTo(r.AttendanceDate, r.CheckInAtUtc!.Value, Baku, staysOpen: true));
        SwitchOn(w);
        var admin = Corrector(w, w.Admin1, photos);

        var typedOut = now.AddDays(-2).AddHours(-1);
        Assert.IsType<OkObjectResult>(await admin.Update(judged, new AdminAttendanceUpdateRequest(null, typedOut, "Düzəliş")));
        Assert.IsType<OkObjectResult>(await Corrector(w, w.Admin1, photos).ClearCheckOut(waiting, new AttendanceCorrectionRequest("Səhv çıxış")));

        using (var db = w.Context(AccessWorld.TenantA))
        {
            var typed = db.AttendanceRecords.AsNoTracking().Single(r => r.Id == judged);
            Assert.Equal(typedOut, typed.CheckOutAtUtc);
            Assert.Null(typed.CheckOutFaceMatchStatus);
            Assert.Null(typed.CheckOutFaceMatchScore);
            // The photograph itself is still kept under retention, and the deletes still find it by this key.
            Assert.NotNull(typed.CheckOutPhotoKey);

            var cleared = db.AttendanceRecords.AsNoTracking().Single(r => r.Id == waiting);
            Assert.Null(cleared.CheckOutAtUtc);
            Assert.Null(cleared.CheckOutFaceMatchStatus);
            Assert.Empty(db.PendingCheckOutPhotos);
        }
        // The photograph still opens — it is what was taken at the scan — but with no verdict beside it: the verdict was
        // about a check-out time that no longer stands.
        var typedOpen = Assert.IsType<OkObjectResult>(await Desk(w, w.Admin1, "Admin", photos, now).CheckOutPhotoUrl(judged));
        Assert.True(string.IsNullOrEmpty(Field(typedOpen, "faceMatchStatus") as string));
        Assert.Null(Field(typedOpen, "faceMatchScore"));
    }

    [Fact]
    public async Task A_record_deleted_by_hand_takes_its_waiting_selfie_with_it()
    {
        using var w = new AccessWorld();
        var photos = new SiteVisitTests.MemoryPhotos();
        var waiting = SeedExit(w, AccessWorld.TenantA, w.E1, photos, DateTime.UtcNow.AddDays(-1));
        var other = SeedExit(w, AccessWorld.TenantA, w.E2, photos, DateTime.UtcNow.AddDays(-1));

        Assert.IsType<OkObjectResult>(await Corrector(w, w.Admin1, photos).Delete(waiting, new AttendanceCorrectionRequest("Səhv qeyd")));

        using var db = w.Context(AccessWorld.TenantA);
        Assert.False(db.AttendanceRecords.Any(r => r.Id == waiting));
        // Its selfie, bytes in the database under no foreign key, goes with it; somebody else's stays in the queue.
        Assert.Equal(other, Assert.Single(db.PendingCheckOutPhotos).RecordId);
    }

    // ---- the photograph, for a manager ------------------------------------------------------------------------------

    [Theory]
    [InlineData(FaceMatchStatus.Ok)]
    [InlineData(FaceMatchStatus.Mismatch)]
    [InlineData(FaceMatchStatus.NoReference)]
    [InlineData(FaceMatchStatus.Error)]
    [InlineData(FaceMatchStatus.NotChecked)]
    public async Task Every_exit_photograph_opens_whatever_its_verdict_within_scope_and_nowhere_else(FaceMatchStatus verdict)
    {
        // Owner's decision, 08.12.2026: the exit selfie of every check-out, not only a flagged one, for whoever may open
        // the arrival's — the same right, the same scope, the same company. NotChecked here is a selfie in storage that
        // waits for its check, or will never have one (no face service configured): it is there, so it opens.
        using var w = new AccessWorld();
        var photos = new SiteVisitTests.MemoryPhotos();
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var id = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-1), stored: true, verdict: verdict, score: 90);
        SwitchOn(w);

        // The manager of E1's branch, and an admin: the selfie beside the reference, with its verdict.
        foreach (var (who, role) in new[] { (w.M1, "Manager"), (w.Admin1, "Admin") })
        {
            var ok = Assert.IsType<OkObjectResult>(await Desk(w, who, role, photos, now).CheckOutPhotoUrl(id));
            Assert.StartsWith("https://photos/checkins/", (string)Field(ok, "checkOutPhotoUrl")!);
            Assert.Equal(verdict.ToString(), Field(ok, "faceMatchStatus"));
        }
        // Another branch's manager, another employee: never.
        Assert.Equal(StatusCodes.Status403Forbidden, Status(await Desk(w, w.M2, "Manager", photos, now).CheckOutPhotoUrl(id)));
        Assert.Equal(StatusCodes.Status403Forbidden, Status(await Desk(w, w.E2, "Employee", photos, now).CheckOutPhotoUrl(id)));
        // Another company: the record does not exist for it.
        Assert.IsType<NotFoundObjectResult>(
            await Desk(w, w.OtherCompanyManager, "Manager", photos, now, AccessWorld.TenantB).CheckOutPhotoUrl(id));
    }

    [Fact]
    public async Task On_the_permission_model_the_exit_selfie_needs_the_photo_right_not_only_the_days()
    {
        // «attendance.photos.view» stays its own right: a timekeeper («Tabelçi») of E1's branch sees E1's days but holds
        // no photo right — so no face, the arrival's or the departure's.
        using var w = new AccessWorld();
        await w.ReconcileAndLoadAsync();
        var photos = new SiteVisitTests.MemoryPhotos();
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var id = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-1), stored: true, verdict: FaceMatchStatus.Ok, score: 97);
        SwitchOn(w);
        using (var db = w.Context(AccessWorld.TenantA))
        {
            db.RoleAssignments.Add(new RoleAssignment
            {
                TenantId = AccessWorld.TenantA, EmployeeId = w.E2,
                AccessRoleId = db.AccessRoles.Single(r => r.TemplateKey == AccessRoleTemplates.Timekeeper).Id,
                Scope = AccessScopeType.Branch, LocationId = w.B1, CreatedByEmployeeId = w.Admin1,
            });
            db.Tenants.Single(t => t.Id == AccessWorld.TenantA).AuthzMode = AuthzMode.Enforced;
            db.SaveChanges();
        }

        Assert.Equal(StatusCodes.Status403Forbidden,
            Status(await Desk(w, w.E2, "Employee", photos, now, observe: true).CheckOutPhotoUrl(id)));
        Assert.Equal(StatusCodes.Status403Forbidden,
            Status(await Desk(w, w.E2, "Employee", photos, now, observe: true).PhotoUrl(id)));
        // The branch's manager holds the right in the model as today.
        Assert.IsType<OkObjectResult>(await Desk(w, w.M1, "Manager", photos, now, observe: true).CheckOutPhotoUrl(id));
    }

    [Fact]
    public async Task An_exit_without_a_stored_selfie_says_so_and_a_kept_one_still_ages_out_or_closes_with_the_module()
    {
        using var w = new AccessWorld();
        var photos = new SiteVisitTests.MemoryPhotos();
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var verified = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-1), stored: true, verdict: FaceMatchStatus.Ok);
        var old = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-91), stored: true, verdict: FaceMatchStatus.NoFace);
        var flagged = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-2), stored: true, verdict: FaceMatchStatus.MultiFace);
        var none = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-3), missingReason: ExitPhotoMissing.Denied);
        var queued = SeedExit(w, AccessWorld.TenantA, w.E2, photos, now.AddHours(-1));
        SwitchOn(w);
        var admin = Desk(w, w.Admin1, "Admin", photos, now);

        Assert.IsType<OkObjectResult>(await admin.CheckOutPhotoUrl(verified));
        Assert.Equal(StatusCodes.Status410Gone, Status(await admin.CheckOutPhotoUrl(old)));
        Assert.IsType<OkObjectResult>(await admin.CheckOutPhotoUrl(flagged));
        // No selfie was taken, or it still waits in the queue: nothing stored to open — said as that, not «expired».
        Assert.Equal("NoExitPhoto", Error(await admin.CheckOutPhotoUrl(none)));
        Assert.Equal("NoExitPhoto", Error(await admin.CheckOutPhotoUrl(queued)));

        using (var db = w.Context(AccessWorld.TenantA))
        {
            db.Tenants.Single(t => t.Id == AccessWorld.TenantA).EnabledFeatures = null;
            await db.SaveChangesAsync();
        }
        Assert.Equal("FeatureDisabled", Error(await Desk(w, w.Admin1, "Admin", photos, now).CheckOutPhotoUrl(flagged)));
    }

    [Fact]
    public async Task The_exit_photographs_retention_is_the_setting_not_a_constant()
    {
        // 90 days is the default, not the rule. Storage kept for 30 days has deleted a 31-day-old exit selfie by now
        // (PhotoCleanupJob, same setting) — the link says «gone» instead of signing a URL to nothing — and still
        // holds a 29-day-old one.
        using var w = new AccessWorld();
        var photos = new SiteVisitTests.MemoryPhotos();
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var past = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-31), stored: true, verdict: FaceMatchStatus.Mismatch);
        var within = SeedExit(w, AccessWorld.TenantA, w.E1, photos, now.AddDays(-29), stored: true, verdict: FaceMatchStatus.Mismatch);
        SwitchOn(w);
        var thirtyDays = Options.Create(new MinioOptions { RetentionDays = 30 });

        Assert.Equal(StatusCodes.Status410Gone, Status(await Desk(w, w.Admin1, "Admin", photos, now).CheckOutPhotoUrl(past, thirtyDays)));
        Assert.IsType<OkObjectResult>(await Desk(w, w.Admin1, "Admin", photos, now).CheckOutPhotoUrl(within, thirtyDays));
        // The same 31-day-old photograph under the default is still kept, and opens.
        Assert.IsType<OkObjectResult>(await Desk(w, w.Admin1, "Admin", photos, now).CheckOutPhotoUrl(past));
    }

    // ---- the board --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_board_carries_the_exit_verdict_and_the_reason_from_the_record_itself()
    {
        using var w = new AccessWorld();
        var photos = new SiteVisitTests.MemoryPhotos();
        var baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, baku));
        var flagged = SeedExit(w, AccessWorld.TenantA, w.E1, photos, DateTime.UtcNow.AddMinutes(-30), stored: true,
            verdict: FaceMatchStatus.Mismatch, score: 41, date: today);
        var missing = SeedExit(w, AccessWorld.TenantA, w.E2, photos, DateTime.UtcNow.AddMinutes(-30), stored: false,
            verdict: FaceMatchStatus.NotChecked, missingReason: ExitPhotoMissing.Denied, date: today);

        using var db = w.Context(AccessWorld.TenantA);
        var board = await new ReportQueryService(db, w.Options).GetTodayAttendanceAsync(w.Admin1, EmployeeRole.Admin);

        var e1 = board.Single(r => r.RecordId == flagged);
        Assert.Equal("Mismatch", e1.CheckOutFaceMatchStatus);
        Assert.Equal(41, e1.CheckOutFaceMatchScore);
        Assert.True(e1.HasCheckOutPhoto);
        Assert.Null(e1.CheckOutPhotoMissing);
        var e2 = board.Single(r => r.RecordId == missing);
        Assert.Equal("NotChecked", e2.CheckOutFaceMatchStatus);
        Assert.False(e2.HasCheckOutPhoto);
        Assert.Equal(ExitPhotoMissing.Denied, e2.CheckOutPhotoMissing);
    }

    [Fact]
    public async Task The_profile_history_says_whether_the_exit_selfie_is_in_storage_as_the_board_does()
    {
        // The profile offered the exit photograph on every verdict without knowing whether it was stored; now that a
        // selfie still waiting for its check opens too, it has to know — one still in the upload queue has nothing to open.
        using var w = new AccessWorld();
        var photos = new SiteVisitTests.MemoryPhotos();
        var at = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
        var stored = SeedExit(w, AccessWorld.TenantA, w.E1, photos, at, stored: true, verdict: FaceMatchStatus.NotChecked,
            date: new DateOnly(2026, 12, 7));
        var queued = SeedExit(w, AccessWorld.TenantA, w.E1, photos, at.AddDays(-1), stored: false,
            verdict: FaceMatchStatus.NotChecked, date: new DateOnly(2026, 12, 6));
        var missing = SeedExit(w, AccessWorld.TenantA, w.E1, photos, at.AddDays(-2), stored: false,
            verdict: FaceMatchStatus.NotChecked, missingReason: ExitPhotoMissing.Denied, date: new DateOnly(2026, 12, 5));

        using var db = w.Context(AccessWorld.TenantA);
        var (access, history) = await new AttendanceQueryService(db).GetForEmployeeAsync(w.E1, w.Admin1, EmployeeRole.Admin);

        Assert.Equal(AttendanceAccess.Allowed, access);
        Assert.True(history.Single(r => r.RecordId == stored).HasCheckOutPhoto);
        Assert.False(history.Single(r => r.RecordId == queued).HasCheckOutPhoto);
        var none = history.Single(r => r.RecordId == missing);
        Assert.False(none.HasCheckOutPhoto);
        Assert.Equal(ExitPhotoMissing.Denied, none.CheckOutPhotoMissing);
    }

    // ---- rigs ------------------------------------------------------------------------------------------------------

    /// <summary>Checked in eight hours before <see cref="Anchor"/>, so the next tap is a plain check-out.</summary>
    private static async Task<SplitShiftScanTests.Harness> AtWorkAsync(bool exitCheck, bool exempt = false)
    {
        var h = new SplitShiftScanTests.Harness(secondWindow: false, nowUtc: Anchor);
        Assert.Equal("CheckIn", Field(await h.Controller.Scan(h.Scan()), "action"));
        var day = await h.Db.AttendanceRecords.SingleAsync();
        day.CheckInAtUtc = Anchor.AddHours(-8);
        (await h.Db.Tenants.SingleAsync()).EnabledFeatures = exitCheck ? TenantFeatures.ExitFaceCheck : null;
        (await h.Db.Employees.SingleAsync()).PhotoExempt = exempt;
        await h.Db.SaveChangesAsync();
        return h;
    }

    /// <summary>A closed day of <paramref name="employee"/>'s with the exit check applied — its selfie either still in
    /// the queue (<paramref name="stored"/> false) or already in storage with a verdict.</summary>
    private static Guid SeedExit(
        AccessWorld w, Guid tenant, Guid employee, SiteVisitTests.MemoryPhotos photos, DateTime outAtUtc,
        bool stored = false, FaceMatchStatus verdict = FaceMatchStatus.NotChecked, int? score = null,
        string? missingReason = null, DateOnly? date = null)
    {
        using var db = w.Context(tenant);
        var location = db.Employees.Single(e => e.Id == employee).LocationId;
        var record = new AttendanceRecord
        {
            TenantId = tenant, EmployeeId = employee, LocationId = location,
            // The day the scan files it under: the Baku date of its check-in — not the UTC date of its check-out, which
            // between 04:00 and 08:00 Baku is the day after the check-in's.
            AttendanceDate = date ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(outAtUtc.AddHours(-8), Baku)),
            CheckInAtUtc = outAtUtc.AddHours(-8), CheckOutAtUtc = outAtUtc, Status = AttendanceStatus.OnTime,
            CheckOutFaceMatchStatus = verdict, CheckOutFaceMatchScore = score, CheckOutPhotoMissing = missingReason,
        };
        if (stored)
        {
            record.CheckOutPhotoKey = photos.Put($"checkins/{employee:N}/{CheckOutPhotoCheck.ExitObjectId(record.Id):N}.jpg");
            record.CheckOutPhotoTakenAtUtc = outAtUtc;
        }
        db.AttendanceRecords.Add(record);
        if (!stored && missingReason is null)
            db.PendingCheckOutPhotos.Add(new PendingCheckOutPhoto
            {
                TenantId = tenant, RecordId = record.Id, EmployeeId = employee, Bytes = SelfieBytes, NextAttemptUtc = outAtUtc,
            });
        db.SaveChanges();
        return record.Id;
    }

    /// <summary>One pass of the background worker over every company, as the host runs it.</summary>
    private static async Task SweepAsync(AccessWorld w, IFaceMatchService face, IPhotoStorageService photos)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped(sp => w.Context(sp.GetRequiredService<ITenantContext>()));
        services.AddSingleton(face);
        services.AddSingleton(photos);
        using var provider = services.BuildServiceProvider();
        await new CheckOutPhotoWorker(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<CheckOutPhotoWorker>.Instance)
            .SweepAsync(CancellationToken.None);
    }

    /// <summary>The attendance desk of company A — the edit, clear-checkout and delete screens — as <paramref name="who"/>.</summary>
    private static AdminAttendanceController Corrector(AccessWorld w, Guid who, IPhotoStorageService photos) =>
        new(w.Context(AccessWorld.TenantA), new NoSummary(), new FaceMatchQueue(), photos,
            NullLogger<AdminAttendanceController>.Instance, new AppOptions { TimeZone = "Asia/Baku" })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", who.ToString()), new Claim("role", "Admin")], "test")),
                },
            },
        };

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private static void SwitchOn(AccessWorld w)
    {
        using var db = w.Context(AccessWorld.TenantA);
        db.Tenants.Single(t => t.Id == AccessWorld.TenantA).EnabledFeatures = TenantFeatures.ExitFaceCheck;
        db.SaveChanges();
    }

    /// <param name="observe">answer through the permission model (AuthzObserver) — for a company switched to Enforced.</param>
    private static AttendanceController Desk(
        AccessWorld w, Guid who, string role, IPhotoStorageService photos, DateTime now, Guid? tenant = null, bool observe = false)
    {
        var db = observe
            ? w.Context(tenant ?? AccessWorld.TenantA, SiteVisitTests.Observer(w))
            : w.Context(tenant ?? AccessWorld.TenantA);
        return new AttendanceController(
            db, null!, new AttendanceQueryService(db), photos, new FaceMatchQueue(), new PhotoUploadQueue(),
            new SiteVisitTests.FakeFace(), new DeviceBindingOptions(), w.Options,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance,
            clock: new FixedClock(now))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", who.ToString()), new Claim("role", role)], "test")),
                },
            },
        };
    }

    /// <summary>One company, one person with a reference photo and an arrival selfie, and one check-out whose exit
    /// selfie waits in the queue.</summary>
    private sealed class WorkerRig : IDisposable
    {
        public const string ReferencePhoto = "reference/rig.jpg";
        private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-0000000e5e17");

        public AppDbContext Db { get; }
        public SiteVisitTests.FakeFace Face { get; } = new();
        public SiteVisitTests.MemoryPhotos Photos { get; } = new();
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public Guid RecordId { get; }
        public DateTime Now { get; } = new(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);

        public WorkerRig(bool reference)
        {
            var tenant = new TenantContext();
            tenant.Resolve(Tenant);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"exit-{Guid.NewGuid()}").Options, tenant);
            var location = Guid.NewGuid();
            Db.Tenants.Add(new Tenant { Id = Tenant, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Locations.Add(new Location { Id = location, TenantId = Tenant, Name = "B", IsActive = true, QrVersion = 1, WorkDaysMask = 127 });
            Db.Employees.Add(new Employee
            {
                Id = EmployeeId, TenantId = Tenant, FullName = "Çıxan İşçi", LocationId = location,
                Role = EmployeeRole.Employee, IsActive = true, PasswordHash = "x",
                ReferencePhotoKey = reference ? Photos.Put(ReferencePhoto) : null,
            });
            var record = new AttendanceRecord
            {
                TenantId = Tenant, EmployeeId = EmployeeId, LocationId = location,
                AttendanceDate = DateOnly.FromDateTime(Now), CheckInAtUtc = Now.AddHours(-8), CheckOutAtUtc = Now.AddMinutes(-1),
                Status = AttendanceStatus.OnTime, CheckOutFaceMatchStatus = FaceMatchStatus.NotChecked,
            };
            // The arrival's selfie, where the check-in queue put it: named after the record itself.
            record.CheckInPhotoKey = Photos.Put($"checkins/{EmployeeId:N}/{record.Id:N}.jpg");
            RecordId = record.Id;
            Db.AttendanceRecords.Add(record);
            Db.PendingCheckOutPhotos.Add(new PendingCheckOutPhoto
            {
                TenantId = Tenant, RecordId = record.Id, EmployeeId = EmployeeId, Bytes = SelfieBytes, NextAttemptUtc = Now.AddMinutes(-1),
            });
            Db.SaveChanges();
        }

        public Task<int> RunAsync(DateTime? at = null, bool on = true) =>
            new CheckOutPhotoCheck(Db, Face, Photos, on, NullLogger.Instance).RunAsync(at ?? Now, 50, CancellationToken.None);

        public AttendanceRecord Record() => Db.AttendanceRecords.AsNoTracking().Single(r => r.Id == RecordId);

        public PendingCheckOutPhoto? Pending() => Db.PendingCheckOutPhotos.AsNoTracking().SingleOrDefault();

        public string? ReferenceKey() => Db.Employees.AsNoTracking().Single(e => e.Id == EmployeeId).ReferencePhotoKey;

        public void Dispose() => Db.Dispose();
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private static object? Field(IActionResult result, string name) =>
        result is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;

    private static string? Error(IActionResult result) => Field(result, "error") as string;

    private static int? Status(IActionResult result) => (result as ObjectResult)?.StatusCode;
}
