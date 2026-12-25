using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api;

/// <summary>
/// May this person's photo be shown to the face service? The one rule, asked everywhere a photo could go there
/// (owner's decision, 25.12.2026):
///
///   refused                        — never, from any app;
///   agreed to the text we show now — yes, from any app;
///   no such answer                 — not from the iPhone app (<see cref="IosApp"/>), which asks for one before it takes
///                                    a selfie; from the web and the Android app as it always was.
///
/// The answer is the employee's own (<see cref="Employee.FaceConsentAgreed"/>), given or changed in the app and kept per
/// account, not per phone. A photo that may not be compared is stored for the manager all the same and says so
/// (<see cref="FaceMatchStatus.Skipped"/>). Nothing here ever stops a check-in.
///
/// Asked twice, because two places know different things. The request knows which app sent the photo, and marks it there
/// (<see cref="MayCompare"/>). The background jobs trust that mark and look once more, right before the photo would go,
/// for a refusal given while it waited (<see cref="RefusedAsync"/>).
/// </summary>
public static class FaceConsent
{
    /// <summary>
    /// The version of the text the app shows (frontend: lib/faceConsent.ts, FACE_CONSENT_TEXT). Raise both when the text
    /// changes in what it promises — another service, longer storage: an agreement counts only for the text it was
    /// given to, so everybody is asked again. A refusal needs no text and stands.
    /// </summary>
    public const int CurrentText = 1;

    public const string Agreed = "agreed";
    public const string Refused = "refused";
    public const string None = "none";

    /// <summary>The answer as the app is told it; an agreement to an older text is no answer.</summary>
    public static string State(bool? agreed, int? textVersion) => agreed switch
    {
        false => Refused,
        true when textVersion == CurrentText => Agreed,
        _ => None,
    };

    public static bool MayCompare(HttpRequest request, bool? agreed, int? textVersion) => State(agreed, textVersion) switch
    {
        Refused => false,
        Agreed => true,
        _ => !IosApp.Sent(request),
    };

    public static bool MayCompare(HttpRequest request, Employee employee) =>
        MayCompare(request, employee.FaceConsentAgreed, employee.FaceConsentTextVersion);

    /// <summary>The refusal as the database has it now, whatever an entity loaded earlier says.</summary>
    public static Task<bool> RefusedAsync(AppDbContext db, Guid employeeId, CancellationToken ct) =>
        db.Employees.AsNoTracking().AnyAsync(e => e.Id == employeeId && e.FaceConsentAgreed == false, ct);

    /// <summary>
    /// Takes the reference photo off the person, for the caller's next save. A reference exists only to be compared with,
    /// so a refusal leaves none. Marked as changed even when this copy shows none: the upload worker may be writing one at
    /// this very moment, and the save has to clear that too.
    /// </summary>
    public static void ClearReference(AppDbContext db, Employee employee)
    {
        employee.ReferencePhotoKey = null;
        employee.ReferencePhotoTakenAtUtc = null;
        db.Entry(employee).Property(e => e.ReferencePhotoKey).IsModified = true;
        db.Entry(employee).Property(e => e.ReferencePhotoTakenAtUtc).IsModified = true;
    }

    /// <summary>Deletes the photo itself, after that save. Never throws: the answer is already kept, and no comparison
    /// can reach the photo any more — a storage failure is logged for a person to clear.</summary>
    public static async Task DeleteReferenceAsync(IPhotoStorageService storage, Guid employeeId, string? key, ILogger logger)
    {
        // The object's place is known even when the row did not name it yet (see ClearReference).
        string[] keys = [.. new[] { key, MinioPhotoStorageService.ReferenceKey(employeeId) }.OfType<string>().Distinct()];
        try
        {
            await storage.DeleteObjectsAsync(keys, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Face consent refused by {EmployeeId}: the reference photo could not be deleted from storage", employeeId);
        }
    }
}
