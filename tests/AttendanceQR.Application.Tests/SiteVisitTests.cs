using AttendanceQR.Api;
using System.Reflection;
using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Api.SiteVisits;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Sahə ziyarəti» — a visit is a moment, a position and a face, and nothing else changes because of it.
///
/// What these pin: the face is checked while the person is still there (somebody else, or nobody → take another selfie);
/// a visit that cannot be checked then is kept and checked later, never lost and never approved by itself; a fake GPS
/// is refused; a visit made offline keeps its own time beside the server's and the face check's; the management side
/// sees only its own branches, looks at a selfie only where there is a reason to, and decides once.
///
/// The face service here is a fake. These tests say what QRLog does with each answer — not that AWS Rekognition gives it.
/// </summary>
public class SiteVisitTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    // ---- recording a visit --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_matching_face_records_a_verified_visit_and_touches_nothing_else()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        r.Face.Compare = () => new FaceMatchOutcome(97, 1, FaceMatchStatus.Ok);

        var result = Assert.IsType<ObjectResult>(await r.RecordAsync(r.W.E1, accuracy: 12));
        Assert.Equal(StatusCodes.Status201Created, result.StatusCode);
        var view = Assert.IsType<SiteVisitViews.View>(result.Value);
        Assert.Equal("Verified", view.Status);
        Assert.Equal(97, view.FaceScore);
        Assert.Equal("B1", view.LocationName);
        Assert.Equal(r.Now, view.VisitedAtUtc);
        Assert.Equal(r.Now, view.ReceivedAtUtc);
        Assert.False(view.LowAccuracy);
        Assert.False(view.WasOffline);
        // A verified visit's selfie is never offered to anybody.
        Assert.False(view.PhotoAvailable);

        var row = Assert.Single(r.Visits());
        Assert.NotNull(row.PhotoKey);
        Assert.True(r.Photos.Has(row.PhotoKey!));
        Assert.Null(row.NextFaceCheckAtUtc);
        Assert.Equal(r.Now, row.FaceCheckedAtUtc);
        // Not a check-in, not a check-out, not a day's figure.
        using var db = r.W.Context(AccessWorld.TenantA);
        Assert.Empty(db.AttendanceRecords);
        Assert.Empty(db.DailySummaries);
    }

    [Theory]
    [InlineData(FaceMatchStatus.Mismatch, SiteVisitRules.FaceMismatch)]
    [InlineData(FaceMatchStatus.NoFace, SiteVisitRules.NoFace)]
    [InlineData(FaceMatchStatus.MultiFace, SiteVisitRules.MultiFace)]
    public async Task Somebody_else_or_nobody_in_the_selfie_is_refused_while_they_can_take_another(FaceMatchStatus answer, string error)
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        r.Face.Compare = () => new FaceMatchOutcome(20, 1, answer);

        var refused = Assert.IsType<UnprocessableEntityObjectResult>(await r.RecordAsync(r.W.E1));
        Assert.Equal(error, Error(refused));
        Assert.Empty(r.Visits());
        Assert.Equal(new[] { r.ReferenceKey(r.W.E1) }, r.Photos.Keys);   // the refused selfie is not kept
        var audit = Assert.Single(r.Audit(AuditEventType.SiteVisitRefused));
        Assert.Equal(r.W.E1, audit.EmployeeId);
        Assert.StartsWith("Ziyarət qəbul olunmadı", audit.Reason);
    }

    [Fact]
    public async Task A_fake_gps_is_refused_and_the_attempt_is_on_record()
    {
        using var r = new Rig();
        var refused = Assert.IsType<UnprocessableEntityObjectResult>(await r.RecordAsync(r.W.E1, mock: true));
        Assert.Equal(SiteVisitRules.MockLocation, Error(refused));
        Assert.Empty(r.Visits());
        Assert.Single(r.Audit(AuditEventType.SiteVisitRefused));
        Assert.Equal(0, r.Face.Calls);
    }

    [Fact]
    public async Task What_is_not_a_visit_is_refused()
    {
        using var r = new Rig();
        Assert.Equal(SiteVisitRules.ClientVisitIdRequired, Error(await r.RecordAsync(r.W.E1, clientId: Guid.Empty)));
        Assert.Equal(SiteVisitRules.LocationInvalid, Error(await r.RecordAsync(r.W.E1, lat: 0, lon: 0)));
        Assert.Equal(SiteVisitRules.LocationInvalid, Error(await r.RecordAsync(r.W.E1, lat: double.NaN)));
        Assert.Equal(SiteVisitRules.NoteTooLong, Error(await r.RecordAsync(r.W.E1, note: new string('a', SiteVisitRules.NoteMax + 1))));
        Assert.Equal(SiteVisitRules.PhotoRequired, Error(await r.RecordAsync(r.W.E1, photo: "")));
        Assert.Equal(SiteVisitRules.PhotoInvalid, Error(await r.RecordAsync(r.W.E1, photo: Convert.ToBase64String(new byte[4000]))));
        Assert.Equal(SiteVisitRules.PhotoInvalid, Error(await r.RecordAsync(r.W.E1, photo: Convert.ToBase64String(Jpeg(200)))));
        Assert.Equal(SiteVisitRules.PhotoTooLarge, Error(await r.RecordAsync(r.W.E1, photo: Convert.ToBase64String(Jpeg(SiteVisitRules.PhotoMaxBytes + 1)))));
        Assert.Empty(r.Visits());
    }

    [Fact]
    public async Task Somebody_excused_from_photos_cannot_give_the_proof_a_visit_needs()
    {
        using var r = new Rig();
        r.Seed(db => db.Employees.Single(e => e.Id == r.W.E1).PhotoExempt = true);
        var refused = Assert.IsType<ObjectResult>(await r.RecordAsync(r.W.E1));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal(SiteVisitRules.PhotoExempt, Error(refused));
        Assert.Empty(r.Visits());
    }

    [Fact]
    public async Task Sent_twice_is_one_visit()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var id = Guid.NewGuid();
        var first = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1, clientId: id)).Value!;
        var again = Assert.IsType<OkObjectResult>(await r.RecordAsync(r.W.E1, clientId: id));
        Assert.Equal(first.Id, ((SiteVisitViews.View)again.Value!).Id);
        Assert.Single(r.Visits());
        Assert.Equal(1, r.Face.Calls);   // the second send asked nobody anything
    }

    [Fact]
    public async Task Without_a_reference_photo_a_manager_decides_never_the_system()
    {
        using var r = new Rig();
        r.Face.Faces = 1;
        var view = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1)).Value!;
        Assert.Equal("NeedsReview", view.Status);
        Assert.Equal("NoReference", view.FaceStatus);
        var row = Assert.Single(r.Visits());
        Assert.Null(row.NextFaceCheckAtUtc);

        // No face at all is still worth a retake while they stand there.
        r.Face.Faces = 0;
        Assert.Equal(SiteVisitRules.NoFace, Error(await r.RecordAsync(r.W.E1)));
        r.Face.Faces = 2;
        Assert.Equal(SiteVisitRules.MultiFace, Error(await r.RecordAsync(r.W.E1)));
        Assert.Single(r.Visits());
    }

    /// <summary>Without the person's agreement a visit's selfie does not go to the face service (FaceConsent) — not
    /// answered yet in the iPhone app, or refused, in any app: the visit waits for a manager. The fake here would refuse
    /// it — somebody else's face, or none — so a recorded visit says it was never asked.</summary>
    [Theory]
    [InlineData("capacitor://localhost", null, true, false)]
    [InlineData("capacitor://localhost", null, true, true)]
    [InlineData("capacitor://localhost", null, false, false)]
    [InlineData("capacitor://localhost", null, false, true)]
    [InlineData("capacitor://localhost", false, true, false)]
    [InlineData("https://app.qrlog.az", false, true, false)]
    [InlineData("https://app.qrlog.az", false, true, true)]
    public async Task A_visit_not_agreed_to_be_compared_goes_to_a_manager_and_its_selfie_never_is(
        string origin, bool? agreed, bool reference, bool offline)
    {
        using var r = new Rig();
        if (reference) r.GiveReference(r.W.E1);
        r.Consent(r.W.E1, agreed);
        r.Face.Compare = () => new FaceMatchOutcome(12, 1, FaceMatchStatus.Mismatch);
        r.Face.Faces = 0;
        var phone = r.Employee(r.W.E1);
        phone.HttpContext.Request.Headers.Origin = origin;

        var answer = (ObjectResult)await phone.Record(new SiteVisitRequest(
            Guid.NewGuid(), 40.41, 49.87, 15, r.Now, offline, null, null, "data:image/jpeg;base64," + Convert.ToBase64String(Jpeg(4096))));

        Assert.Equal(StatusCodes.Status201Created, answer.StatusCode);
        var view = (SiteVisitViews.View)answer.Value!;
        Assert.Equal("NeedsReview", view.Status);
        Assert.Equal("Skipped", view.FaceStatus);
        Assert.Equal(0, await r.CheckAsync(r.Now.AddDays(1)));       // the background check does not pick it up
        Assert.Equal(0, r.Face.Calls);
        var visit = Assert.Single(r.Visits());
        Assert.Equal(SiteVisitFaceStatus.Skipped, visit.FaceStatus);
        Assert.Null(visit.NextFaceCheckAtUtc);
        Assert.True(r.Photos.Has(visit.PhotoKey!));
        Assert.True(visit.NeedsReview);

        Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).ReviewVisit(visit.Id, new SiteVisitReviewRequest(true)));
        Assert.Equal(SiteVisitReview.Approved, r.Visit(visit.Id).Review);
    }

    [Fact]
    public async Task A_visit_from_the_iphone_app_of_somebody_who_agreed_is_compared_like_any_other()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        r.Consent(r.W.E1, true);
        var phone = r.Employee(r.W.E1);
        phone.HttpContext.Request.Headers.Origin = "capacitor://localhost";

        var answer = (ObjectResult)await phone.Record(new SiteVisitRequest(
            Guid.NewGuid(), 40.41, 49.87, 15, r.Now, false, null, null, "data:image/jpeg;base64," + Convert.ToBase64String(Jpeg(4096))));

        Assert.Equal("Verified", ((SiteVisitViews.View)answer.Value!).Status);
        Assert.Equal(1, r.Face.Calls);
    }

    [Fact]
    public async Task A_visit_refused_to_be_compared_while_it_waits_goes_to_a_manager_unasked()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        r.Face.Throw = true;
        Assert.Equal("Pending", ((SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1)).Value!).Status);
        r.Face.Throw = false;
        var asked = r.Face.Calls;

        r.Consent(r.W.E1, false);
        await r.CheckAsync(r.Now.AddDays(1));

        Assert.Equal(asked, r.Face.Calls);
        var visit = Assert.Single(r.Visits());
        Assert.Equal(SiteVisitFaceStatus.Skipped, visit.FaceStatus);
        Assert.Null(visit.NextFaceCheckAtUtc);
        Assert.True(visit.NeedsReview);
    }

    [Fact]
    public async Task A_face_service_that_is_down_or_slow_keeps_the_visit_waiting_for_a_later_check()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        r.Face.Throw = true;
        var down = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1)).Value!;
        Assert.Equal("Pending", down.Status);

        r.Face.Throw = false;
        r.Face.Enabled = false;
        var off = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1)).Value!;
        Assert.Equal("Pending", off.Status);

        Assert.All(r.Visits(), v =>
        {
            Assert.Equal(SiteVisitFaceStatus.Pending, v.FaceStatus);
            Assert.Equal(r.Now, v.NextFaceCheckAtUtc);
            Assert.Null(v.FaceCheckedAtUtc);
        });
    }

    [Fact]
    public async Task An_offline_visit_keeps_its_own_time_beside_the_servers_and_waits_for_the_face_check()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var threeHoursAgo = r.Now.AddHours(-3);
        var view = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1, offline: true, capturedAt: threeHoursAgo)).Value!;
        Assert.Equal(threeHoursAgo, view.VisitedAtUtc);
        Assert.Equal(r.Now, view.ReceivedAtUtc);
        Assert.Null(view.FaceCheckedAtUtc);
        Assert.True(view.WasOffline);
        Assert.False(view.ClockAdjusted);
        Assert.Equal("Pending", view.Status);
        Assert.Equal(0, r.Face.Calls);   // nobody is there to take another selfie: checked in the background

        // A phone clock nobody can believe: the server's time, and the visit says so.
        var wild = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1, offline: true, capturedAt: r.Now.AddDays(-5))).Value!;
        Assert.Equal(r.Now, wild.VisitedAtUtc);
        Assert.True(wild.ClockAdjusted);
    }

    [Fact]
    public async Task An_offline_visit_sent_more_than_a_day_late_waits_for_a_manager_even_with_a_matching_face()
    {
        // Owner's decision, 08.12.2026: the selfie and the GPS prove the person and the place, but a visit that reaches
        // the server more than 24 hours after the phone says it was made rests on the phone's clock alone.
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var late = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1, offline: true, capturedAt: r.Now.AddHours(-30))).Value!;
        var inTime = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1, offline: true, capturedAt: r.Now.AddHours(-20))).Value!;
        Assert.True(late.SyncedLate);
        Assert.False(inTime.SyncedLate);
        Assert.Equal(r.Now.AddHours(-30), late.VisitedAtUtc);   // the phone's time is still the one recorded — only looked at
        Assert.False(late.ClockAdjusted);

        // The face matches both.
        r.Face.Compare = () => new FaceMatchOutcome(97, 1, FaceMatchStatus.Ok);
        Assert.Equal(2, await r.CheckAsync(r.Now.AddMinutes(1)));
        Assert.All(r.Visits(), v => Assert.Equal(SiteVisitFaceStatus.Verified, v.FaceStatus));

        var views = (await r.ListAsync(r.W.M1, "Manager", from: r.Today.AddDays(-3))).ToDictionary(v => v.Id);
        Assert.Equal("NeedsReview", views[late.Id].Status);
        Assert.Equal("Verified", views[inTime.Id].Status);
        Assert.Equal(1, Count(await r.Admin(r.W.M1).ReviewCount()));
        Assert.Equal(new[] { late.Id }, Items(await r.Admin(r.W.M1).List(r.Today.AddDays(-3), null, null, null, null, "review")).Select(v => v.Id));
        Assert.Equal(new[] { inTime.Id }, Items(await r.Admin(r.W.M1).List(r.Today.AddDays(-3), null, null, null, null, "verified")).Select(v => v.Id));
        Assert.True(r.Visit(late.Id).NeedsReview);
        Assert.False(r.Visit(inTime.Id).NeedsReview);

        // Whoever decides it may look at the selfie; the one that arrived in time is nobody's to open.
        Assert.True(views[late.Id].PhotoAvailable);
        Assert.False(views[inTime.Id].PhotoAvailable);
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).Photo(late.Id));
        Assert.Equal("NotFlagged", Error(await r.Admin(r.W.M1).Photo(inTime.Id)));

        // A manager decides the late one; the one in time needs nobody.
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).ReviewVisit(late.Id, new(true)));
        Assert.Equal("NothingToReview", Error(await r.Admin(r.W.M1).ReviewVisit(inTime.Id, new(true))));
        Assert.Equal("Approved", r.Visit(late.Id).Review.ToString());
        Assert.Contains("serverə 24 saatdan gec çatıb", Assert.Single(r.Audit(AuditEventType.SiteVisitReviewed)).Reason);
        Assert.Equal(0, Count(await r.Admin(r.W.M1).ReviewCount()));
    }

    [Fact]
    public async Task A_visit_sent_late_with_a_doubtful_face_is_one_decision_not_two()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var late = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1, offline: true, capturedAt: r.Now.AddHours(-40))).Value!;
        // Still being checked: not anybody's job yet, late or not.
        Assert.Equal("Pending", late.Status);
        Assert.Equal(0, Count(await r.Admin(r.W.M1).ReviewCount()));

        r.Face.Compare = () => new FaceMatchOutcome(20, 1, FaceMatchStatus.Mismatch);
        await r.CheckAsync(r.Now.AddMinutes(1));
        Assert.Equal("NeedsReview", Assert.Single(await r.ListAsync(r.W.M1, "Manager", from: r.Today.AddDays(-3))).Status);
        Assert.Equal(1, Count(await r.Admin(r.W.M1).ReviewCount()));
    }

    [Theory]
    [InlineData(30.0, false)]
    [InlineData(100.0, false)]
    [InlineData(250.0, true)]
    [InlineData(null, true)]
    public async Task A_poor_or_unknown_position_is_recorded_and_flagged_not_refused(double? accuracy, bool flagged)
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var view = (SiteVisitViews.View)((ObjectResult)await r.RecordAsync(r.W.E1, accuracy: accuracy)).Value!;
        Assert.Equal(flagged, view.LowAccuracy);
        Assert.Equal(accuracy, view.AccuracyMeters);
    }

    [Fact]
    public async Task When_the_selfie_cannot_be_stored_nothing_is_recorded_and_the_app_sends_it_again()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        r.Photos.FailUploads = true;
        var failed = Assert.IsType<ObjectResult>(await r.RecordAsync(r.W.E1));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, failed.StatusCode);
        Assert.Equal(SiteVisitRules.PhotoStoreFailed, Error(failed));
        Assert.Empty(r.Visits());
    }

    [Fact]
    public async Task Mine_is_the_callers_own_visits_only()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        r.GiveReference(r.W.E2);
        await r.RecordAsync(r.W.E1);
        await r.RecordAsync(r.W.E2);
        var mine = (List<SiteVisitViews.View>)((OkObjectResult)await r.Employee(r.W.E1).Mine(null)).Value!;
        var one = Assert.Single(mine);
        Assert.Equal(r.W.E1, one.EmployeeId);
        Assert.True(one.Own);
    }

    // ---- the management side ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_manager_sees_their_branches_an_admin_the_company_and_nobody_another_company()
    {
        using var r = new Rig();
        r.Store(r.W.E1, r.W.B1);
        r.Store(r.W.E2, r.W.B2);
        r.Store(r.W.E3, r.W.B3);
        using (var b = r.W.Context(AccessWorld.TenantB))
        {
            b.SiteVisits.Add(new SiteVisit
            {
                TenantId = AccessWorld.TenantB, EmployeeId = r.W.OtherCompanyManager, LocationId = r.W.OtherBranch,
                VisitedAtUtc = r.Now, ClientReportedAtUtc = r.Now, ReceivedAtUtc = r.Now, Latitude = 40.4, Longitude = 49.8,
                FaceStatus = SiteVisitFaceStatus.Verified, ClientVisitId = Guid.NewGuid(),
            });
            b.SaveChanges();
        }

        Assert.Equal(new[] { r.W.E2 }, (await r.ListAsync(r.W.M2, "Manager")).Select(v => v.EmployeeId));
        Assert.Equal(new[] { r.W.E1, r.W.E2 }.OrderBy(x => x), (await r.ListAsync(r.W.M1, "Manager")).Select(v => v.EmployeeId).OrderBy(x => x));
        var admin = await r.ListAsync(r.W.Admin1, "Admin");
        Assert.Equal(3, admin.Count);
        Assert.DoesNotContain(admin, v => v.EmployeeId == r.W.OtherCompanyManager);

        // Plain staff reach nowhere.
        var staff = Assert.IsType<ObjectResult>(await r.Admin(r.W.E1, "Employee").List(null, null, null, null, null, null));
        Assert.Equal(StatusCodes.Status403Forbidden, staff.StatusCode);
    }

    [Fact]
    public async Task The_list_filters_by_person_branch_date_and_state()
    {
        using var r = new Rig();
        r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Verified);
        r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.NoReference);
        r.Store(r.W.E2, r.W.B2, SiteVisitFaceStatus.Pending);
        r.Store(r.W.E2, r.W.B2, SiteVisitFaceStatus.Verified, at: r.Now.AddDays(-10));

        var admin = r.Admin(r.W.Admin1, "Admin");
        Assert.Equal(3, Items(await admin.List(null, null, null, null, null, null)).Count);                      // last 7 days
        Assert.Equal(4, Items(await admin.List(r.Today.AddDays(-14), r.Today, null, null, null, null)).Count);
        Assert.Equal(2, Items(await admin.List(null, null, r.W.E1, null, null, null)).Count);
        Assert.Single(Items(await admin.List(null, null, null, null, r.W.B2, null)));
        Assert.Equal("NoReference", Assert.Single(Items(await admin.List(null, null, null, null, null, "review"))).FaceStatus);
        Assert.Equal(r.W.E2, Assert.Single(Items(await admin.List(null, null, null, null, null, "pending"))).EmployeeId);

        Assert.IsType<BadRequestObjectResult>(await admin.List(r.Today, r.Today.AddDays(-1), null, null, null, null));
        Assert.IsType<BadRequestObjectResult>(await admin.List(r.Today.AddDays(-100), r.Today, null, null, null, null));
        Assert.IsType<BadRequestObjectResult>(await admin.List(null, null, null, null, null, "everything"));
    }

    [Fact]
    public async Task A_manager_decides_once_for_somebody_in_reach_never_for_themselves()
    {
        using var r = new Rig();
        var flagged = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.NoReference);
        var verified = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Verified);
        var own = r.Store(r.W.M1, r.W.B1, SiteVisitFaceStatus.Mismatch);

        // M2 runs B2 only.
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M2).ReviewVisit(flagged, new(true)));
        Assert.Equal("NoteRequired", Error(await r.Admin(r.W.M1).ReviewVisit(flagged, new(false, "x"))));

        var ok = Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).ReviewVisit(flagged, new(true, "Müştəri təsdiqlədi")));
        var view = (SiteVisitViews.View)ok.Value!;
        Assert.Equal("Approved", view.Status);
        Assert.Equal("NoReference", view.FaceStatus);   // the decision does not pretend the face was checked
        var row = r.Visit(flagged);
        Assert.Equal(r.W.M1, row.ReviewedByEmployeeId);
        Assert.Equal(r.Now, row.ReviewedAtUtc);
        Assert.Single(r.Audit(AuditEventType.SiteVisitReviewed));

        Assert.Equal("AlreadyReviewed", Error(await r.Admin(r.W.M4).ReviewVisit(flagged, new(false, "Gec qaldı"))));
        Assert.Equal("NothingToReview", Error(await r.Admin(r.W.M1).ReviewVisit(verified, new(true))));
        Assert.Equal("OwnVisit", Error(await r.Admin(r.W.M1).ReviewVisit(own, new(true))));
        // Not a fellow manager, though M4 runs that branch too: a manager's visit is a Structure Manager's or an
        // Admin's to decide (the owner's hierarchy, LocationScopeRules.FieldVisitReach). The Admin may.
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M4).ReviewVisit(own, new(false, "Üz uyğun deyil")));
        Assert.Equal(SiteVisitReview.None, r.Visit(own).Review);
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.Admin1, "Admin").ReviewVisit(own, new(false, "Üz uyğun deyil")));
        Assert.Equal(SiteVisitReview.Rejected, r.Visit(own).Review);
    }

    [Fact]
    public async Task A_manager_reads_the_staff_at_their_branches_never_an_admins_or_a_fellow_managers_visits()
    {
        using var r = new Rig();
        var staff = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Mismatch);
        var admin = r.Store(r.W.Admin1, r.W.B1, SiteVisitFaceStatus.Mismatch);   // an Admin whose home is M1's branch
        var fellow = r.Store(r.W.M2, r.W.B2, SiteVisitFaceStatus.Mismatch);      // a manager at a branch M1 runs too
        var own = r.Store(r.W.M1, r.W.B1, SiteVisitFaceStatus.Verified);

        Assert.Equal(new HashSet<Guid> { staff, own }, (await r.ListAsync(r.W.M1, "Manager")).Select(v => v.Id).ToHashSet());
        // Nor the face, nor a decision, nor a place in the badge — the branch alone used to open all three.
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M1).Photo(admin));
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M1).Photo(fellow));
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M1).ReviewVisit(admin, new(false, "Rədd")));
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M1).ReviewVisit(fellow, new(false, "Rədd")));
        Assert.Equal(1, Count(await r.Admin(r.W.M1).ReviewCount()));
        Assert.Equal(SiteVisitReview.None, r.Visit(admin).Review);
        Assert.Equal(SiteVisitReview.None, r.Visit(fellow).Review);

        // The company's administrator reads everybody.
        Assert.Equal(4, (await r.ListAsync(r.W.Admin1, "Admin")).Count);

        // A Structure Manager over B2 reads the branch manager there — and still never an Admin.
        GrantStructureManager(r, r.W.M1, r.W.B2);
        var asStructureManager = (await r.ListAsync(r.W.M1, "Manager")).Select(v => v.Id).ToHashSet();
        Assert.Contains(fellow, asStructureManager);
        Assert.DoesNotContain(admin, asStructureManager);
    }

    [Fact]
    public async Task A_support_session_reads_the_visits_but_decides_none()
    {
        using var r = new Rig();
        var flagged = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.NoReference);

        Assert.Single(Items(await r.Admin(r.W.Admin1, "Admin", support: true).List(null, null, null, null, null, null)));
        Assert.Equal("NotDuringImpersonation",
            Error(await r.Admin(r.W.Admin1, "Admin", support: true).ReviewVisit(flagged, new(true))));
        Assert.Equal(SiteVisitReview.None, r.Visit(flagged).Review);
        Assert.Empty(r.Audit(AuditEventType.SiteVisitReviewed));
    }

    [Fact]
    public async Task A_loop_on_one_account_is_stopped_before_it_costs_anything_and_a_resend_is_free()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var attempts = new MemoryCache(new MemoryCacheOptions());
        var first = Guid.NewGuid();
        Assert.Equal(StatusCodes.Status201Created, Status(await r.RecordAsync(r.W.E1, clientId: first, attempts: attempts)));
        // Refusals spend the budget too — each one is an audit line.
        for (var i = 1; i < SiteVisitRules.MaxAttemptsPerWindow; i++)
            Assert.Equal(StatusCodes.Status422UnprocessableEntity, Status(await r.RecordAsync(r.W.E1, mock: true, attempts: attempts)));
        var comparisons = r.Face.Calls;
        var refusals = r.Audit(AuditEventType.SiteVisitRefused).Count;

        var over = await r.RecordAsync(r.W.E1, attempts: attempts);
        Assert.Equal(StatusCodes.Status429TooManyRequests, Status(over));   // the phone's queue keeps it and retries
        Assert.Equal(SiteVisitRules.TooManyVisits, Error(over));
        Assert.Equal(comparisons, r.Face.Calls);
        Assert.Equal(refusals, r.Audit(AuditEventType.SiteVisitRefused).Count);
        Assert.Single(r.Visits());

        // A visit the server already has is answered as before: a lost response is not a new attempt.
        Assert.IsType<OkObjectResult>(await r.RecordAsync(r.W.E1, clientId: first, attempts: attempts));
        // And the budget is one person's, not the company's.
        Assert.Equal(StatusCodes.Status201Created, Status(await r.RecordAsync(r.W.E2, attempts: attempts)));
    }

    [Fact]
    public void A_visit_request_is_held_to_the_scans_size_not_the_servers_ten_megabytes()
    {
        var limit = typeof(SiteVisitsController).GetMethod(nameof(SiteVisitsController.Record))!
            .GetCustomAttributes(inherit: false).OfType<IRequestSizeLimitMetadata>().Single();
        Assert.Equal(SiteVisitRules.RequestMaxBytes, limit.MaxRequestBodySize);
        Assert.Equal(4 * 1024 * 1024, SiteVisitRules.RequestMaxBytes);
    }

    [Theory]
    [InlineData(100_000d)]
    [InlineData(1e300)]
    public async Task An_accuracy_no_phone_could_mean_is_kept_as_unknown_and_flagged(double reported)
    {
        using var r = new Rig();
        Assert.Equal(StatusCodes.Status201Created, Status(await r.RecordAsync(r.W.E1, accuracy: reported)));
        var visit = Assert.Single(r.Visits());
        Assert.Null(visit.AccuracyMeters);
        Assert.True(visit.LowAccuracy);
    }

    [Fact]
    public async Task Without_a_reference_a_face_service_that_cannot_tell_leaves_the_visit_waiting_not_decided()
    {
        using var r = new Rig();   // E1 has no reference photo
        r.Face.Faces = -1;         // the service's «cannot tell»: an error, an open circuit

        Assert.Equal(StatusCodes.Status201Created, Status(await r.RecordAsync(r.W.E1)));

        var visit = Assert.Single(r.Visits());
        Assert.Equal(SiteVisitFaceStatus.Pending, visit.FaceStatus);   // not NoReference — nothing was checked
        Assert.Null(visit.FaceCheckedAtUtc);
        Assert.Equal(r.Now, visit.NextFaceCheckAtUtc);
    }

    private static int? Status(IActionResult result) => (result as ObjectResult)?.StatusCode;

    /// <summary>A Structure Manager: the structure_operator role, with «fieldvisits.view», over <paramref name="branches"/>.</summary>
    private static void GrantStructureManager(Rig r, Guid who, params Guid[] branches) => r.Seed(db =>
    {
        var role = new AccessRole
        {
            Id = Guid.NewGuid(), TenantId = AccessWorld.TenantA, Name = "Struktur operatoru",
            TemplateKey = AccessRoleTemplates.StructureOperator,
            Permissions = [AccessPermissions.FieldVisitsView, AccessPermissions.EmployeesView],
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.AccessRoles.Add(role);
        foreach (var branch in branches)
            db.RoleAssignments.Add(new RoleAssignment
            {
                Id = Guid.NewGuid(), TenantId = AccessWorld.TenantA, EmployeeId = who, AccessRoleId = role.Id,
                Scope = AccessScopeType.Branch, LocationId = branch, CreatedAtUtc = DateTime.UtcNow,
            });
    });

    [Fact]
    public async Task A_decision_ends_the_background_check_of_a_waiting_visit()
    {
        using var r = new Rig();
        var waiting = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).ReviewVisit(waiting, new(true)));
        Assert.Null(r.Visit(waiting).NextFaceCheckAtUtc);
        Assert.Equal(0, await r.CheckAsync(r.Now.AddHours(1)));
    }

    [Fact]
    public async Task A_selfie_is_shown_only_for_a_visit_with_a_reason_to_look_and_only_while_it_is_kept()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var verified = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Verified);
        var flagged = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Mismatch);
        var expired = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Mismatch, received: r.Now.AddDays(-91));

        var admin = r.Admin(r.W.M1);
        Assert.Equal("NotFlagged", Error(await admin.Photo(verified)));
        var shown = Assert.IsType<OkObjectResult>(await admin.Photo(flagged));
        Assert.StartsWith("https://photos/checkins/", Prop<string>(shown.Value!, "visitPhotoUrl"));
        Assert.Equal("https://photos/" + r.ReferenceKey(r.W.E1), Prop<string>(shown.Value!, "referencePhotoUrl"));
        var gone = Assert.IsType<ObjectResult>(await admin.Photo(expired));
        Assert.Equal(StatusCodes.Status410Gone, gone.StatusCode);
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M2).Photo(flagged));   // not their branch

        // The list says the same without a request per row.
        var views = (await r.ListAsync(r.W.M1, "Manager", from: r.Today.AddDays(-92))).ToDictionary(v => v.Id);
        Assert.False(views[verified].PhotoAvailable);
        Assert.True(views[flagged].PhotoAvailable);
        Assert.False(views[expired].PhotoAvailable);
        Assert.True(views[expired].PhotoExpired);
    }

    [Fact]
    public async Task A_visit_still_waiting_for_its_face_check_shows_its_selfie_only_to_the_photo_right_within_reach()
    {
        // Owner's decision, 08.12.2026: a visit whose face check has not finished is not «confirmed», so a manager who
        // may decide it may look at it — within their own reach, with the photo right, inside their own company.
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var waiting = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);

        var shown = Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).Photo(waiting));        // E1's branch manager
        Assert.StartsWith("https://photos/checkins/", Prop<string>(shown.Value!, "visitPhotoUrl"));
        Assert.Equal("https://photos/" + r.ReferenceKey(r.W.E1), Prop<string>(shown.Value!, "referencePhotoUrl"));
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.Admin1, "Admin").Photo(waiting));       // the company's admin
        Assert.True(Assert.Single(await r.ListAsync(r.W.M1, "Manager")).PhotoAvailable);

        // Another branch's manager, plain staff, another company's administrator: none of theirs.
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.M2).Photo(waiting));
        Assert.IsType<NotFoundObjectResult>(await r.Admin(r.W.E2, "Employee").Photo(waiting));
        Assert.IsType<NotFoundObjectResult>(
            await r.Admin(r.W.OtherCompanyManager, "Admin", tenant: AccessWorld.TenantB).Photo(waiting));
    }

    [Fact]
    public async Task On_the_permission_model_a_timekeeper_reads_the_visit_but_never_its_selfie()
    {
        // «attendance.photos.view» is its own right: a timekeeper («Tabelçi») sees their branch's visits and days, not
        // faces. Asked as «Manager» — what the middleware makes of somebody holding the list's right — so the
        // controller's own check is what refuses, not the role.
        using var r = new Rig();
        await r.W.ReconcileAndLoadAsync();
        r.GiveReference(r.W.E1);
        var waiting = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);
        r.Seed(db =>
        {
            db.RoleAssignments.Add(new RoleAssignment
            {
                TenantId = AccessWorld.TenantA, EmployeeId = r.W.E2,
                AccessRoleId = db.AccessRoles.Single(x => x.TemplateKey == AccessRoleTemplates.Timekeeper).Id,
                Scope = AccessScopeType.Branch, LocationId = r.W.B1, CreatedByEmployeeId = r.W.Admin1,
            });
            db.Tenants.Single(t => t.Id == AccessWorld.TenantA).AuthzMode = AuthzMode.Enforced;
        });

        Assert.Contains(waiting, Items(await r.Enforced(r.W.E2, "Manager").List(null, null, null, null, null, null)).Select(v => v.Id));
        Assert.IsType<NotFoundObjectResult>(await r.Enforced(r.W.E2, "Manager").Photo(waiting));
        // The branch's manager holds the photo right in the model as well.
        Assert.IsType<OkObjectResult>(await r.Enforced(r.W.M1, "Manager").Photo(waiting));
    }

    [Fact]
    public async Task The_retention_period_is_a_setting_not_a_constant()
    {
        using var r = new Rig(retentionDays: 30);
        var flagged = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Mismatch, received: r.Now.AddDays(-31));
        Assert.Equal(StatusCodes.Status410Gone, ((ObjectResult)await r.Admin(r.W.M1).Photo(flagged)).StatusCode);
        Assert.True(Assert.Single(await r.ListAsync(r.W.M1, "Manager", from: r.Today.AddDays(-40))).PhotoExpired);
    }

    [Fact]
    public async Task The_badge_counts_what_waits_for_this_caller_not_their_own()
    {
        using var r = new Rig();
        r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.NoReference);
        r.Store(r.W.E2, r.W.B2, SiteVisitFaceStatus.Unverifiable);
        r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);       // still being checked: not yet anybody's job
        r.Store(r.W.M1, r.W.B1, SiteVisitFaceStatus.Mismatch);      // M1's own
        Assert.Equal(2, Count(await r.Admin(r.W.M1).ReviewCount()));
        Assert.Equal(1, Count(await r.Admin(r.W.M2).ReviewCount()));
        Assert.Equal(3, Count(await r.Admin(r.W.Admin1, "Admin").ReviewCount()));
        Assert.Equal(0, Count(await r.Admin(r.W.E1, "Employee").ReviewCount()));
    }

    [Fact]
    public void Both_sides_are_behind_the_companys_switch()
    {
        foreach (var type in new[] { typeof(SiteVisitsController), typeof(AdminSiteVisitsController) })
        {
            var gate = type.GetCustomAttribute<RequireFeatureAttribute>();
            Assert.NotNull(gate);
            Assert.Equal(new object[] { TenantFeatures.SiteVisits }, gate!.Arguments);
        }
    }

    // ---- the background check -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_waiting_visit_gets_its_verdict_later_and_the_three_times_stay_apart()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var visitedAt = r.Now.AddHours(-3);
        await r.RecordAsync(r.W.E1, offline: true, capturedAt: visitedAt);
        r.Face.Compare = () => new FaceMatchOutcome(93, 1, FaceMatchStatus.Ok);

        var later = r.Now.AddMinutes(2);
        Assert.Equal(1, await r.CheckAsync(later));
        var row = Assert.Single(r.Visits());
        Assert.Equal(SiteVisitFaceStatus.Verified, row.FaceStatus);
        Assert.Equal(93, row.FaceScore);
        Assert.Equal(visitedAt, row.VisitedAtUtc);
        Assert.Equal(r.Now, row.ReceivedAtUtc);
        Assert.Equal(later, row.FaceCheckedAtUtc);
        Assert.Null(row.NextFaceCheckAtUtc);
    }

    [Theory]
    [InlineData(FaceMatchStatus.Mismatch, SiteVisitFaceStatus.Mismatch)]
    [InlineData(FaceMatchStatus.NoFace, SiteVisitFaceStatus.NoFace)]
    [InlineData(FaceMatchStatus.MultiFace, SiteVisitFaceStatus.MultiFace)]
    public async Task Afterwards_nothing_is_refused_a_doubtful_face_goes_to_a_manager(FaceMatchStatus answer, SiteVisitFaceStatus stored)
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var id = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);
        r.Face.Compare = () => new FaceMatchOutcome(30, 1, answer);
        await r.CheckAsync(r.Now);
        Assert.Equal(stored, r.Visit(id).FaceStatus);
        Assert.Equal("NeedsReview", Assert.Single(await r.ListAsync(r.W.M1, "Manager")).Status);
    }

    [Fact]
    public async Task No_reference_in_the_background_is_a_managers_decision_too()
    {
        using var r = new Rig();
        var id = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);
        r.Face.Faces = 1;
        await r.CheckAsync(r.Now);
        Assert.Equal(SiteVisitFaceStatus.NoReference, r.Visit(id).FaceStatus);
        Assert.Equal(0, r.Face.Calls);   // nothing compared: there was nothing to compare with
    }

    [Fact]
    public async Task A_service_that_keeps_failing_is_retried_less_and_less_then_handed_to_a_person()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var id = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);
        r.Face.Throw = true;

        var gaps = new List<TimeSpan>();
        var now = r.Now;
        for (var i = 0; i < SiteVisitRules.MaxFaceAttempts; i++)
        {
            Assert.Equal(1, await r.CheckAsync(now));
            var next = r.Visit(id).NextFaceCheckAtUtc;
            if (next is null) break;
            gaps.Add(next.Value - now);
            Assert.Equal(0, await r.CheckAsync(next.Value.AddSeconds(-1)));   // not before it is due
            now = next.Value;
        }

        var row = r.Visit(id);
        Assert.Equal(SiteVisitFaceStatus.Unverifiable, row.FaceStatus);
        Assert.Equal(SiteVisitRules.MaxFaceAttempts, row.FaceCheckAttempts);
        Assert.Null(row.NextFaceCheckAtUtc);
        Assert.Equal(new[] { 1.0, 5, 15, 60, 240, 240, 240 }, gaps.Select(g => g.TotalMinutes));
        Assert.Equal("NeedsReview", SiteVisitRules.StatusOf(row));
    }

    [Fact]
    public async Task A_switched_off_face_service_also_ends_with_a_person_deciding()
    {
        using var r = new Rig();
        var id = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending);
        r.Face.Enabled = false;
        var now = r.Now;
        for (var i = 0; i < SiteVisitRules.MaxFaceAttempts; i++)
        {
            await r.CheckAsync(now);
            now = r.Visit(id).NextFaceCheckAtUtc ?? now;
        }
        Assert.Equal(SiteVisitFaceStatus.Unverifiable, r.Visit(id).FaceStatus);
        Assert.Equal(0, r.Face.Calls);
    }

    [Fact]
    public async Task A_selfie_already_past_retention_is_not_sent_anywhere()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var id = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending, received: r.Now.AddDays(-91));
        await r.CheckAsync(r.Now);
        Assert.Equal(SiteVisitFaceStatus.Unverifiable, r.Visit(id).FaceStatus);
        Assert.Equal(0, r.Face.Calls);
    }

    [Fact]
    public async Task The_check_leaves_decided_visits_and_other_companies_alone()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var decided = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending, review: SiteVisitReview.Approved);
        Guid other;
        using (var b = r.W.Context(AccessWorld.TenantB))
        {
            var visit = new SiteVisit
            {
                TenantId = AccessWorld.TenantB, EmployeeId = r.W.OtherCompanyManager, VisitedAtUtc = r.Now,
                ClientReportedAtUtc = r.Now, ReceivedAtUtc = r.Now, Latitude = 40.4, Longitude = 49.8, PhotoKey = "checkins/x.jpg",
                FaceStatus = SiteVisitFaceStatus.Pending, NextFaceCheckAtUtc = r.Now, ClientVisitId = Guid.NewGuid(),
            };
            b.SiteVisits.Add(visit);
            b.SaveChanges();
            other = visit.Id;
        }

        Assert.Equal(0, await r.CheckAsync(r.Now));
        Assert.Equal(SiteVisitFaceStatus.Pending, r.Visit(decided).FaceStatus);
        using var tb = r.W.Context(AccessWorld.TenantB);
        Assert.Equal(SiteVisitFaceStatus.Pending, tb.SiteVisits.AsNoTracking().Single(v => v.Id == other).FaceStatus);
    }

    [Fact]
    public async Task The_worker_checks_only_companies_with_the_module_switched_on()
    {
        using var r = new Rig();
        r.GiveReference(r.W.E1);
        var due = DateTime.UtcNow.AddMinutes(-1);
        var a = r.Store(r.W.E1, r.W.B1, SiteVisitFaceStatus.Pending, received: DateTime.UtcNow, next: due);
        Guid b;
        using (var tb = r.W.Context(AccessWorld.TenantB))
        {
            var visit = new SiteVisit
            {
                TenantId = AccessWorld.TenantB, EmployeeId = r.W.OtherCompanyManager, VisitedAtUtc = due,
                ClientReportedAtUtc = due, ReceivedAtUtc = DateTime.UtcNow, Latitude = 40.4, Longitude = 49.8,
                PhotoKey = r.Photos.Put("checkins/b.jpg"), FaceStatus = SiteVisitFaceStatus.Pending, NextFaceCheckAtUtc = due,
                ClientVisitId = Guid.NewGuid(),
            };
            tb.SiteVisits.Add(visit);
            tb.SaveChanges();
            b = visit.Id;
        }
        // A has the module, B does not.
        r.Seed(db => db.Tenants.Single(t => t.Id == AccessWorld.TenantA).EnabledFeatures = TenantFeatures.SiteVisits);
        r.Face.Compare = () => new FaceMatchOutcome(95, 1, FaceMatchStatus.Ok);

        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped(sp => r.W.Context(sp.GetRequiredService<ITenantContext>()));
        services.AddSingleton<IFaceMatchService>(r.Face);
        services.AddSingleton<IPhotoStorageService>(r.Photos);
        services.AddSingleton(Options.Create(new MinioOptions { RetentionDays = 90 }));
        using var provider = services.BuildServiceProvider();
        var worker = new SiteVisitFaceWorker(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<SiteVisitFaceWorker>.Instance);
        await worker.SweepAsync(CancellationToken.None);

        Assert.Equal(SiteVisitFaceStatus.Verified, r.Visit(a).FaceStatus);
        using var check = r.W.Context(AccessWorld.TenantB);
        Assert.Equal(SiteVisitFaceStatus.Pending, check.SiteVisits.AsNoTracking().Single(v => v.Id == b).FaceStatus);
    }

    // ---- the rules on their own ---------------------------------------------------------------------------------

    [Fact]
    public void Which_clock_is_believed()
    {
        var now = new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc);
        Assert.Equal((now, false), SiteVisitRules.VisitTime(false, now.AddHours(-2), now));          // online: the server's
        Assert.Equal((now.AddHours(-2), false), SiteVisitRules.VisitTime(true, now.AddHours(-2), now));
        Assert.Equal((now, false), SiteVisitRules.VisitTime(true, now.AddMinutes(5), now));           // a little ahead
        Assert.Equal((now, true), SiteVisitRules.VisitTime(true, now.AddMinutes(30), now));           // far ahead
        Assert.Equal((now, true), SiteVisitRules.VisitTime(true, now.AddHours(-73), now));            // too far back
        Assert.Equal((now, true), SiteVisitRules.VisitTime(true, null, now));
    }

    [Fact]
    public void Which_visit_reached_the_server_too_late_to_trust_its_time()
    {
        var now = new DateTime(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
        Assert.False(SiteVisitRules.SyncedLate(false, now.AddDays(-3), now));                    // online: it is now
        Assert.False(SiteVisitRules.SyncedLate(true, now.AddHours(-23), now));
        Assert.False(SiteVisitRules.SyncedLate(true, now.AddHours(-24), now));                   // a day exactly: in time
        Assert.True(SiteVisitRules.SyncedLate(true, now.AddHours(-24).AddMinutes(-1), now));
        Assert.True(SiteVisitRules.SyncedLate(true, now.AddHours(-73), now));                    // past belief as well
        Assert.True(SiteVisitRules.SyncedLate(true, null, now));                                 // no time at all
        Assert.False(SiteVisitRules.SyncedLate(true, now.AddMinutes(30), now));                  // a clock ahead is not late
        Assert.True(SiteVisitRules.SyncedLate(true, DateTime.SpecifyKind(now.AddDays(-2), DateTimeKind.Unspecified), now));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static string? Error(IActionResult result) =>
        (result as ObjectResult)?.Value?.GetType().GetProperty("error")?.GetValue(((ObjectResult)result).Value) as string;

    private static T Prop<T>(object value, string name) => (T)value.GetType().GetProperty(name)!.GetValue(value)!;

    private static List<SiteVisitViews.View> Items(IActionResult result) =>
        Prop<List<SiteVisitViews.View>>(Assert.IsType<OkObjectResult>(result).Value!, "items");

    private static int Count(IActionResult result) => Prop<int>(Assert.IsType<OkObjectResult>(result).Value!, "count");

    /// <summary>A JPEG by its first bytes, <paramref name="size"/> long.</summary>
    private static byte[] Jpeg(int size)
    {
        var bytes = new byte[size];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
        return bytes;
    }

    private static DateTime At(DateOnly day, int hour) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(hour, 0)), DateTimeKind.Unspecified), Baku);

    /// <summary>What a company on the permission model decides through: the roles each person holds. Its mode is
    /// read from the company (Tenant.AuthzMode) — set it before asking.</summary>
    internal static AuthzObserver Observer(AccessWorld w) =>
        new(new NoSink(), new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthzObserver>.Instance,
            new OperatorAllowlist(new HashSet<Guid> { w.Operator }));

    private sealed class NoSink : IAuthzShadowSink
    {
        public Task RecordAsync(AppDbContext db, ShadowRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Rig : IDisposable
    {
        public AccessWorld W { get; } = new();
        public AppOptions Options { get; } = new() { TimeZone = "Asia/Baku" };
        public FakeFace Face { get; } = new();
        public MemoryPhotos Photos { get; } = new();
        public DateOnly Today { get; }
        public DateTime Now { get; }
        private readonly TimeProvider _clock;
        private readonly int _retentionDays;

        public Rig(int retentionDays = 90)
        {
            _retentionDays = retentionDays;
            Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku));
            Now = At(Today, 10);
            _clock = new FixedClock(new DateTimeOffset(Now, TimeSpan.Zero));
        }

        private IOptions<MinioOptions> Storage => Microsoft.Extensions.Options.Options.Create(new MinioOptions { RetentionDays = _retentionDays });

        public void Seed(Action<AppDbContext> seed)
        {
            using var db = W.Context(AccessWorld.TenantA);
            seed(db);
            db.SaveChanges();
        }

        public string ReferenceKey(Guid who) => $"reference/{who:N}.webp";

        public void Consent(Guid who, bool? agreed) => Seed(db =>
        {
            var e = db.Employees.Single(e => e.Id == who);
            (e.FaceConsentAgreed, e.FaceConsentTextVersion) = (agreed, agreed is null ? null : FaceConsent.CurrentText);
        });

        public void GiveReference(Guid who)
        {
            var key = Photos.Put(ReferenceKey(who));
            Seed(db => db.Employees.Single(e => e.Id == who).ReferencePhotoKey = key);
        }

        public SiteVisitsController Employee(Guid who, IMemoryCache? attempts = null) =>
            new(W.Context(AccessWorld.TenantA), NullLogger<SiteVisitsController>.Instance, Face, Photos, Storage, _clock, attempts)
            { ControllerContext = Ctx(who, "Employee") };

        /// <summary><paramref name="support"/>: a support (impersonation) session borrowing <paramref name="who"/>.
        /// <paramref name="tenant"/>: the company the request is answered in (company A unless a test says otherwise).</summary>
        public AdminSiteVisitsController Admin(Guid who, string role = "Manager", bool support = false, Guid? tenant = null) =>
            new(W.Context(tenant ?? AccessWorld.TenantA), Options, Photos, Storage, _clock) { ControllerContext = Ctx(who, role, support) };

        /// <summary>The management side as <paramref name="who"/> where the company decides by the permission model
        /// (the roles held, through AuthzObserver) instead of today's two roles.</summary>
        public AdminSiteVisitsController Enforced(Guid who, string role) =>
            new(W.Context(AccessWorld.TenantA, Observer(W)), Options, Photos, Storage, _clock) { ControllerContext = Ctx(who, role) };

        public Task<IActionResult> RecordAsync(
            Guid who, double lat = 40.41, double lon = 49.87, double? accuracy = 15, bool offline = false,
            DateTime? capturedAt = null, bool? mock = false, string? note = null, string? photo = null, Guid? clientId = null,
            IMemoryCache? attempts = null) =>
            Employee(who, attempts).Record(new SiteVisitRequest(
                clientId ?? Guid.NewGuid(), lat, lon, accuracy, capturedAt ?? Now, offline, mock, note,
                photo ?? "data:image/jpeg;base64," + Convert.ToBase64String(Jpeg(4096))));

        public async Task<List<SiteVisitViews.View>> ListAsync(Guid who, string role, DateOnly? from = null) =>
            Items(await Admin(who, role).List(from, null, null, null, null, null));

        /// <summary>A visit written straight into the store, in whatever state a test needs.</summary>
        public Guid Store(
            Guid who, Guid branch, SiteVisitFaceStatus face = SiteVisitFaceStatus.Verified, DateTime? at = null,
            DateTime? received = null, SiteVisitReview review = SiteVisitReview.None, DateTime? next = null)
        {
            var visit = new SiteVisit
            {
                TenantId = AccessWorld.TenantA, EmployeeId = who, LocationId = branch,
                VisitedAtUtc = at ?? received ?? Now, ClientReportedAtUtc = at ?? Now, ReceivedAtUtc = received ?? at ?? Now,
                Latitude = 40.41, Longitude = 49.87, AccuracyMeters = 10,
                PhotoKey = Photos.Put($"checkins/{who:N}/{Guid.NewGuid():N}.jpg"),
                FaceStatus = face, FaceScore = face == SiteVisitFaceStatus.Verified ? 95 : null,
                NextFaceCheckAtUtc = face == SiteVisitFaceStatus.Pending && review == SiteVisitReview.None ? next ?? Now : null,
                Review = review, ClientVisitId = Guid.NewGuid(),
            };
            Seed(db => db.SiteVisits.Add(visit));
            return visit.Id;
        }

        /// <summary>One pass of the background check over company A, at <paramref name="now"/>.</summary>
        public Task<int> CheckAsync(DateTime now) =>
            new SiteVisitFaceCheck(W.Context(AccessWorld.TenantA), Face, Photos, _retentionDays, NullLogger.Instance)
                .RunAsync(now, 50, CancellationToken.None);

        public List<SiteVisit> Visits()
        {
            using var db = W.Context(AccessWorld.TenantA);
            return db.SiteVisits.AsNoTracking().ToList();
        }

        public SiteVisit Visit(Guid id) => Visits().Single(v => v.Id == id);

        public List<AuditLog> Audit(AuditEventType type)
        {
            using var db = W.Context(AccessWorld.TenantA);
            return db.AuditLogs.AsNoTracking().Where(a => a.EventType == type).ToList();
        }

        private static ControllerContext Ctx(Guid who, string role, bool support = false) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    support
                        ? [new Claim("sub", who.ToString()), new Claim("role", role), new Claim("imp", Guid.NewGuid().ToString())]
                        : [new Claim("sub", who.ToString()), new Claim("role", role)],
                    "test")),
            },
        };

        public void Dispose() => W.Dispose();
    }

    internal sealed class FakeFace : IFaceMatchService
    {
        public bool Enabled { get; set; } = true;
        public Func<FaceMatchOutcome> Compare { get; set; } = () => new FaceMatchOutcome(96, 1, FaceMatchStatus.Ok);
        public int Faces { get; set; } = 1;
        public bool Throw { get; set; }
        /// <summary>Comparisons asked for (face counts are not comparisons).</summary>
        public int Calls { get; private set; }

        public Task<FaceMatchOutcome> CompareAsync(byte[] referenceBytes, byte[] checkInBytes, CancellationToken ct = default)
        {
            Calls++;
            if (Throw) throw new HttpRequestException("face service down");
            return Task.FromResult(Compare());
        }

        public Task<int> DetectFaceCountAsync(byte[] photoBytes, CancellationToken ct = default)
        {
            if (Throw) throw new HttpRequestException("face service down");
            return Task.FromResult(Faces);
        }
    }

    internal sealed class MemoryPhotos : IPhotoStorageService
    {
        private readonly Dictionary<string, byte[]> _objects = new();
        public bool FailUploads { get; set; }
        public bool FailDeletes { get; set; }
        /// <summary>Runs while a reference photo is being stored — whatever else may happen in that moment.</summary>
        public Action? WhileStoringReference { get; set; }
        public IReadOnlyCollection<string> Keys => _objects.Keys;
        public bool Has(string key) => _objects.ContainsKey(key);

        public string Put(string key)
        {
            _objects[key] = Jpeg(2048);
            return key;
        }

        public Task<string> UploadCheckInPhotoAsync(Guid employeeId, Guid recordId, byte[] webpBytes, CancellationToken ct = default)
        {
            if (FailUploads) throw new IOException("bucket unreachable");
            var key = $"checkins/{employeeId:N}/{recordId:N}.jpg";
            _objects[key] = webpBytes;
            return Task.FromResult(key);
        }

        public Task<string> UploadReferencePhotoAsync(Guid employeeId, byte[] webpBytes, CancellationToken ct = default)
        {
            WhileStoringReference?.Invoke();
            return Task.FromResult(Put(MinioPhotoStorageService.ReferenceKey(employeeId)));
        }
        public Task<string> UploadAvatarAsync(Guid employeeId, byte[] jpegBytes, CancellationToken ct = default) =>
            Task.FromResult(Put($"avatars/{employeeId:N}.jpg"));
        public Task<string> UploadFieldWorkPhotoAsync(Guid tenantId, Guid visitId, byte[] jpegBytes, CancellationToken ct = default) =>
            Task.FromResult(Put($"field/{visitId:N}.jpg"));
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("https://photos/" + key);

        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) =>
            _objects.TryGetValue(key, out var bytes) ? Task.FromResult(bytes) : throw new FileNotFoundException(key);

        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;

        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
        {
            if (FailDeletes) throw new IOException("bucket unreachable");
            var n = keys.Count(_objects.Remove);
            return Task.FromResult(n);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
