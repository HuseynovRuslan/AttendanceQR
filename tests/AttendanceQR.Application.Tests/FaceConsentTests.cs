using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using static AttendanceQR.Application.Tests.IosAppPhotosTests;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Üz müqayisəsinə razıyam / Razı deyiləm» (owner's decision, 25.12.2026). Agreed: the iPhone app's photos are compared
/// exactly as the web's are. Refused: nothing is sent to the face service again — from any app, from any queue the photo
/// was already waiting in, by any later re-check — and the reference photo is gone. The check-in stands either way.
///
/// Over the same rig as <see cref="IosAppPhotosTests"/>, which is the third answer: none.
/// </summary>
public class FaceConsentTests
{
    private const int Now = FaceConsent.CurrentText;

    // ---- the answer ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true, "agreed")]
    [InlineData(false, "refused")]
    public async Task An_answer_is_kept_with_its_time_and_text_and_written_in_the_audit(bool agree, string word)
    {
        using var w = new World(qrless: false, reference: true);
        Assert.Equal(word, Field(await w.AnswerAsync(IPhone, agree), "faceConsent"));

        var e = w.Person();
        Assert.Equal(agree, e.FaceConsentAgreed);
        Assert.Equal(Now, e.FaceConsentTextVersion);
        Assert.InRange(e.FaceConsentAtUtc!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        var line = Assert.Single(w.Answers());
        Assert.Equal(w.PersonId, line.EmployeeId);
        Assert.Equal($"{word}; text={Now}; app=ios", line.Reason);
    }

    [Fact]
    public async Task It_can_be_changed_either_way_and_every_change_is_written_down()
    {
        using var w = new World(qrless: false, reference: false);
        foreach (var agree in new[] { true, false, true })
            await w.AnswerAsync(Web, agree);

        Assert.True(w.Person().FaceConsentAgreed);
        Assert.Equal(3, w.Answers().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_same_answer_again_changes_nothing(bool agree)
    {
        using var w = new World(qrless: false, reference: false);
        await w.AnswerAsync(IPhone, agree);
        var first = w.Person().FaceConsentAtUtc;

        Assert.IsType<OkObjectResult>(await w.AnswerAsync(IPhone, agree));

        Assert.Equal(first, w.Person().FaceConsentAtUtc);
        Assert.Single(w.Answers());
    }

    [Fact]
    public async Task Nobody_can_agree_to_a_text_we_do_not_show_and_no_answer_is_not_an_answer()
    {
        using var w = new World(qrless: false, reference: false);
        Assert.IsType<ConflictObjectResult>(await w.AnswerAsync(IPhone, true, Now + 1));
        Assert.IsType<ConflictObjectResult>(await w.AnswerAsync(IPhone, true, Now - 1));
        Assert.IsType<BadRequestObjectResult>(await w.AnswerAsync(IPhone, null));
        Assert.Null(w.Person().FaceConsentAgreed);
        Assert.Empty(w.Answers());

        Assert.IsType<OkObjectResult>(await w.AnswerAsync(IPhone, false, Now + 1));   // a refusal needs no particular text
        Assert.False(w.Person().FaceConsentAgreed);
    }

    /// <summary>The July notice named neither the comparison nor the service: having accepted it is not this answer.</summary>
    [Fact]
    public async Task The_old_data_notice_does_not_count()
    {
        using var w = new World(qrless: false, reference: true);
        w.Change(db => db.Employees.Single().ConsentAcceptedAtUtc = DateTime.UtcNow);
        await w.ScanAsync(IPhone, Selfie);
        await w.RunAllAsync();
        Assert.Equal(0, w.Face.Asked);
    }

    // ---- agreed ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Agreed_the_iphones_check_in_is_compared_as_the_webs_is(bool qrless, bool reference)
    {
        var seen = new List<(object?, FaceMatchStatus, int?, bool, int)>();
        foreach (var (origin, agreed) in new[] { (IPhone, (bool?)true), (Web, null) })
        {
            using var w = new World(qrless, reference);
            w.Consent(agreed);
            var answer = await w.ScanAsync(origin, Selfie);
            await w.RunAllAsync();
            var day = w.Day();
            Assert.True(w.Face.Asked > 0);
            seen.Add((Field(answer, "faceMatch"), day.FaceMatchStatus, day.FaceMatchScore, w.Person().ReferencePhotoKey is not null, w.Face.Asked));
        }
        Assert.Equal(seen[1], seen[0]);
        Assert.Equal(reference ? (FaceMatchStatus.Ok, 99) : (FaceMatchStatus.NoReference, (int?)null), (seen[0].Item2, seen[0].Item3));
    }

    [Fact]
    public async Task Agreed_the_iphones_exit_selfie_and_face_question_work_too()
    {
        using var w = new World(qrless: false, reference: true, exitCheck: true);
        w.Consent(true);
        await w.AtWorkAsync();
        await w.ScanAsync(IPhone, Selfie);
        await w.SweepExitsAsync();
        await w.SweepExitsAsync();
        Assert.Equal(FaceMatchStatus.Ok, w.Day().CheckOutFaceMatchStatus);

        Assert.Equal(1, Field(await w.Scanner(IPhone).PhotoCheck(new ReferencePhotoRequest(Selfie)), "faces"));
    }

    /// <summary>The text changed: what they agreed to is not what would happen now. The iPhone asks again and compares
    /// nothing until then; the web goes on as for anybody who has not been asked.</summary>
    [Theory]
    [InlineData(IPhone, 0)]
    [InlineData(Web, 1)]
    public async Task An_agreement_to_another_text_is_no_answer(string origin, int asked)
    {
        using var w = new World(qrless: false, reference: true);
        w.Consent(true, Now - 1);

        await w.ScanAsync(origin, Selfie);
        await w.RunAllAsync();

        Assert.Equal(asked, w.Face.Asked);
        Assert.Equal("agreed", Field(await w.AnswerAsync(IPhone, true), "faceConsent"));
        Assert.Equal(Now, w.Person().FaceConsentTextVersion);
    }

    /// <summary>Agreeing to have a check-in compared is not agreeing to be let in by a face.</summary>
    [Fact]
    public async Task Agreed_or_not_a_forgotten_pin_in_the_iphone_app_goes_to_the_manager()
    {
        using var w = new World(qrless: false, reference: true);
        w.Consent(true);
        w.BindPhone();
        Assert.Equal(false, Field(await w.Auth(IPhone).ForgotPinVerify(new ForgotPinVerifyRequest(World.Phone, "device-fp-1", Selfie)), "verified"));
        Assert.Equal(0, w.Face.Asked);
    }

    [Fact]
    public async Task Agreed_or_not_the_first_pin_in_the_iphone_app_asks_for_no_reference_photo()
    {
        using var w = new World(qrless: false, reference: false);
        w.Consent(true);
        w.Change(db => db.Employees.Single().MustChangePin = true);
        Assert.Equal(false, Field(await w.Auth(IPhone).SetInitialPin(new SetInitialPinRequest("8471")), "needsReferencePhoto"));
    }

    // ---- refused ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(IPhone, false)]
    [InlineData(IPhone, true)]
    [InlineData(Web, false)]
    [InlineData(Web, true)]
    public async Task Refused_the_check_in_is_recorded_its_photo_kept_and_nothing_compared_from_any_app(string origin, bool qrless)
    {
        using var w = new World(qrless, reference: true);
        await w.AnswerAsync(origin, false);

        var answer = await w.ScanAsync(origin, Selfie);
        await w.RunAllAsync();

        Assert.Equal("CheckIn", Field(answer, "action"));
        Assert.Equal(true, Field(answer, "photoStored"));
        Assert.Equal(qrless ? "Skipped" : null, Field(answer, "faceMatch"));
        Assert.Equal(0, w.Face.Asked);
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().FaceMatchStatus);
        Assert.True(w.Photos.Has(w.Day().CheckInPhotoKey!));
        Assert.Null(w.Person().ReferencePhotoKey);
    }

    [Theory]
    [InlineData(IPhone)]
    [InlineData(Web)]
    public async Task Refused_the_exit_selfie_is_kept_and_not_compared(string origin)
    {
        using var w = new World(qrless: false, reference: true, exitCheck: true);
        w.Consent(false);
        await w.AtWorkAsync();

        Assert.Equal(true, Field(await w.ScanAsync(origin, Selfie), "exitPhotoStored"));
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().CheckOutFaceMatchStatus);   // from the first moment, not from the sweep
        await w.SweepExitsAsync();

        Assert.Equal(0, w.Face.Asked);
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().CheckOutFaceMatchStatus);
        Assert.True(w.Photos.Has(w.Day().CheckOutPhotoKey!));
    }

    [Fact]
    public async Task A_refusal_deletes_the_reference_photo_and_no_later_photo_becomes_one()
    {
        using var w = new World(qrless: false, reference: true);
        Assert.True(w.Photos.Has(World.Reference));

        await w.AnswerAsync(IPhone, false);

        Assert.Null(w.Person().ReferencePhotoKey);
        Assert.Null(w.Person().ReferencePhotoTakenAtUtc);
        Assert.False(w.Photos.Has(World.Reference));

        await w.ScanAsync(Web, Selfie);
        await w.RunAllAsync();
        Assert.IsType<OkObjectResult>(await w.Scanner(Web).SetMyReferencePhoto(new ReferencePhotoRequest(Selfie)));
        Assert.Null(w.Person().ReferencePhotoKey);
        Assert.DoesNotContain(w.Photos.Keys, k => k.StartsWith("reference/"));
    }

    [Fact]
    public async Task An_agreement_leaves_the_reference_photo_where_it_is()
    {
        using var w = new World(qrless: false, reference: true);
        await w.AnswerAsync(IPhone, true);
        Assert.Equal(World.Reference, w.Person().ReferencePhotoKey);
        Assert.True(w.Photos.Has(World.Reference));
    }

    [Fact]
    public async Task Storage_being_down_does_not_undo_a_refusal()
    {
        using var w = new World(qrless: false, reference: true);
        w.Photos.FailDeletes = true;

        Assert.Equal("refused", Field(await w.AnswerAsync(IPhone, false), "faceConsent"));

        Assert.False(w.Person().FaceConsentAgreed);
        Assert.Null(w.Person().ReferencePhotoKey);
    }

    [Fact]
    public async Task Refused_no_face_is_counted_no_pin_given_back_by_a_face_and_no_reference_asked_for_on_the_web_either()
    {
        using var w = new World(qrless: false, reference: true);
        w.Consent(false);                         // the reference is still there: the rule must hold by itself
        w.BindPhone();

        Assert.Equal(-1, Field(await w.Scanner(Web).PhotoCheck(new ReferencePhotoRequest(Selfie)), "faces"));
        Assert.Equal(false, Field(await w.Auth(Web).ForgotPinVerify(new ForgotPinVerifyRequest(World.Phone, "device-fp-1", Selfie)), "verified"));
        Assert.Equal(0, w.Face.Asked);

        w.Change(db => (db.Employees.Single().MustChangePin, db.Employees.Single().ReferencePhotoKey) = (true, null));
        Assert.Equal(false, Field(await w.Auth(Web).SetInitialPin(new SetInitialPinRequest("8471")), "needsReferencePhoto"));
    }

    [Fact]
    public async Task Agreeing_again_brings_the_comparison_back_with_a_new_reference()
    {
        using var w = new World(qrless: false, reference: true);
        await w.AnswerAsync(IPhone, false);
        await w.AnswerAsync(IPhone, true);

        await w.ScanAsync(IPhone, Selfie);
        await w.RunAllAsync();

        Assert.NotNull(w.Person().ReferencePhotoKey);
        Assert.Equal(FaceMatchStatus.NoReference, w.Day().FaceMatchStatus);   // the first one is what the next is compared with
    }

    // ---- refused while a photo was already on its way ---------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_in_photo_waiting_to_be_uploaded_is_stored_and_not_compared(bool reference)
    {
        using var w = new World(qrless: false, reference);
        await w.ScanAsync(Web, Selfie);
        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().FaceMatchStatus);

        w.Consent(false);
        await w.UploadAsync();

        Assert.False(w.Matches.Reader.TryPeek(out _));
        Assert.Equal(0, w.Face.Asked);
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().FaceMatchStatus);
        Assert.True(w.Photos.Has(w.Day().CheckInPhotoKey!));
        Assert.Equal(reference ? World.Reference : null, w.Person().ReferencePhotoKey);
    }

    /// <summary>With no poster the face is counted inside the request, and a first photo is found fit to be the reference
    /// before it is uploaded. Refused in between, it does not become one, and what was already said of it stands.</summary>
    [Fact]
    public async Task A_first_photo_already_found_fit_does_not_become_the_reference()
    {
        using var w = new World(qrless: true, reference: false);
        await w.ScanAsync(Web, Selfie);
        Assert.Equal(FaceMatchStatus.NoReference, w.Day().FaceMatchStatus);
        var asked = w.Face.Asked;
        var made = false;                       // not even for a moment: the clean-up after it is only for a race
        w.Photos.WhileStoringReference = () => made = true;

        w.Consent(false);
        await w.UploadAsync();

        Assert.False(made);
        Assert.Null(w.Person().ReferencePhotoKey);
        Assert.Equal(asked, w.Face.Asked);
        Assert.Equal(FaceMatchStatus.NoReference, w.Day().FaceMatchStatus);
    }

    /// <summary>The refusal found no reference to delete because it was being stored at that very moment.</summary>
    [Fact]
    public async Task A_reference_being_made_at_the_moment_of_the_refusal_is_taken_away_again()
    {
        using var w = new World(qrless: false, reference: false);
        await w.ScanAsync(Web, Selfie);
        w.Photos.WhileStoringReference = () => w.Consent(false);

        await w.UploadAsync();

        Assert.Null(w.Person().ReferencePhotoKey);
        Assert.DoesNotContain(w.Photos.Keys, k => k.StartsWith("reference/"));
        Assert.Empty(w.Read(db => db.PendingPhotoUploads.ToList()));
        Assert.True(w.Photos.Has(w.Day().CheckInPhotoKey!));
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().FaceMatchStatus);
    }

    /// <summary>The same for the two places where the person takes the reference photo themselves.</summary>
    [Fact]
    public async Task Nor_does_one_the_person_takes_on_the_first_login_screen_or_at_activation_stay()
    {
        using var w = new World(qrless: false, reference: false);
        w.Photos.WhileStoringReference = () => w.Consent(false);

        Assert.IsType<OkObjectResult>(await w.Scanner(Web).SetMyReferencePhoto(new ReferencePhotoRequest(Selfie)));
        Assert.Null(w.Person().ReferencePhotoKey);
        Assert.DoesNotContain(w.Photos.Keys, k => k.StartsWith("reference/"));

        w.Consent(null);
        var (token, hash) = ActivationToken.Create(w.PersonId);
        w.Change(db =>
        {
            var e = db.Employees.Single();
            (e.ActivatedAtUtc, e.InvitationTokenHash, e.InvitationExpiresUtc) = (null, hash, DateTime.UtcNow.AddDays(1));
        });
        Assert.IsType<OkObjectResult>(await w.Auth(Web).Activate(new ActivateRequest(token, "8471", "device-fp-1", null, Selfie)));
        Assert.NotNull(w.Person().ActivatedAtUtc);
        Assert.Null(w.Person().ReferencePhotoKey);
        Assert.DoesNotContain(w.Photos.Keys, k => k.StartsWith("reference/"));
    }

    /// <summary>Once the refusal stands, the photo is not stored and taken away again: it never reaches the storage at all.</summary>
    [Fact]
    public async Task After_a_refusal_no_reference_photo_is_stored_even_for_a_moment()
    {
        using var w = new World(qrless: false, reference: false);
        w.Consent(false);
        var stored = 0;
        w.Photos.WhileStoringReference = () => stored++;

        Assert.IsType<OkObjectResult>(await w.Scanner(Web).SetMyReferencePhoto(new ReferencePhotoRequest(Selfie)));
        var (token, hash) = ActivationToken.Create(w.PersonId);
        w.Change(db =>
        {
            var e = db.Employees.Single();
            (e.ActivatedAtUtc, e.InvitationTokenHash, e.InvitationExpiresUtc) = (null, hash, DateTime.UtcNow.AddDays(1));
        });
        Assert.IsType<OkObjectResult>(await w.Auth(Web).Activate(new ActivateRequest(token, "8471", "device-fp-1", null, Selfie)));
        Assert.Equal(0, stored);

        w.Consent(true);
        Assert.IsType<OkObjectResult>(await w.Scanner(IPhone).SetMyReferencePhoto(new ReferencePhotoRequest(Selfie)));
        Assert.Equal(1, stored);
        Assert.NotNull(w.Person().ReferencePhotoKey);
    }

    /// <summary>A storage that does not answer then costs neither the check-in nor the answer: the account names no photo.</summary>
    [Fact]
    public async Task A_storage_failure_while_it_is_taken_away_leaves_the_account_without_one()
    {
        using var w = new World(qrless: false, reference: false);
        await w.ScanAsync(Web, Selfie);
        w.Photos.WhileStoringReference = () => w.Consent(false);
        w.Photos.FailDeletes = true;

        await w.UploadAsync();

        Assert.Null(w.Person().ReferencePhotoKey);
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().FaceMatchStatus);
        Assert.Empty(w.Read(db => db.PendingPhotoUploads.ToList()));
    }

    [Fact]
    public async Task A_check_in_waiting_for_its_comparison_is_not_compared()
    {
        using var w = new World(qrless: false, reference: true);
        await w.ScanAsync(Web, Selfie);
        await w.UploadAsync();
        Assert.True(w.Matches.Reader.TryPeek(out _));

        w.Consent(false);
        await w.MatchQueuedAsync();

        Assert.Equal(0, w.Face.Asked);
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().FaceMatchStatus);
    }

    [Fact]
    public async Task An_exit_selfie_waiting_for_its_comparison_is_kept_and_not_compared()
    {
        using var w = new World(qrless: false, reference: true, exitCheck: true);
        await w.AtWorkAsync();
        await w.ScanAsync(Web, Selfie);
        Assert.Equal(FaceMatchStatus.NotChecked, w.Day().CheckOutFaceMatchStatus);

        w.Consent(false);
        await w.SweepExitsAsync();

        Assert.Equal(0, w.Face.Asked);
        Assert.Equal(FaceMatchStatus.Skipped, w.Day().CheckOutFaceMatchStatus);
        Assert.True(w.Photos.Has(w.Day().CheckOutPhotoKey!));
        Assert.Empty(w.Read(db => db.PendingCheckOutPhotos.ToList()));
    }

    /// <summary>The company's bulk re-check goes over old photos. Those of somebody who has refused since are not sent
    /// again, and the verdict they were given while they agreed is not rewritten.</summary>
    [Fact]
    public async Task A_later_recheck_of_older_photos_sends_none_of_theirs_and_leaves_the_old_verdict()
    {
        using var w = new World(qrless: false, reference: true);
        await w.ScanAsync(Web, Selfie);
        await w.RunAllAsync();
        Assert.Equal((FaceMatchStatus.Ok, 99), (w.Day().FaceMatchStatus, w.Day().FaceMatchScore));
        var asked = w.Face.Asked;

        w.Consent(false);
        w.Matches.Enqueue(IosAppPhotosTests.Tenant, w.Day().Id);
        await w.MatchQueuedAsync();

        Assert.Equal(asked, w.Face.Asked);
        Assert.Equal((FaceMatchStatus.Ok, 99), (w.Day().FaceMatchStatus, w.Day().FaceMatchScore));
    }

    /// <summary>The same moment from the other side: this copy of the person shows no reference, and one is written before
    /// it is saved. The refusal's save clears that one as well.</summary>
    [Fact]
    public void A_refusal_clears_a_reference_written_after_it_was_read()
    {
        using var w = new World(qrless: false, reference: false);
        w.Change(mine =>
        {
            var e = mine.Employees.Single();
            w.Change(theirs => theirs.Employees.Single().ReferencePhotoKey = "reference/just-made.jpg");
            e.FaceConsentAgreed = false;
            FaceConsent.ClearReference(mine, e);
        });
        Assert.Null(w.Person().ReferencePhotoKey);
    }

    // ---- the rule itself -------------------------------------------------------------------------------------------

    /// <summary>The number the audit log keeps. 54 to 57 belong to events of the staging branch, and one that has reached a
    /// database can never be given to another.</summary>
    [Fact]
    public void The_answers_audit_number_is_its_own() => Assert.Equal(58, (int)AuditEventType.FaceConsentAnswered);

    [Theory]
    [InlineData(null, null, "none")]
    [InlineData(true, Now, "agreed")]
    [InlineData(true, Now - 1, "none")]
    [InlineData(true, Now + 1, "none")]
    [InlineData(true, null, "none")]
    [InlineData(false, Now, "refused")]
    [InlineData(false, Now - 1, "refused")]
    [InlineData(false, null, "refused")]
    public void What_each_stored_answer_means(bool? agreed, int? text, string state) =>
        Assert.Equal(state, FaceConsent.State(agreed, text));
}
