using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AttendanceQR.Infrastructure.Services;

/// <summary>What a picture offered as somebody's reference photo turned out to be.</summary>
public enum ReferencePhotoVerdict
{
    /// <summary>A picture fit to be the reference.</summary>
    Fit,

    /// <summary>Not a JPEG or PNG — nothing face matching could read.</summary>
    NotAnImage,

    NoFace,
    MultipleFaces,

    /// <summary>Face matching is on but could not answer (an AWS error, the circuit open).</summary>
    CannotSay,
}

/// <summary>
/// The rules for the reference photo — the face every check-in selfie is judged against, and one of the two
/// factors of self-service PIN recovery (full audit 06.12.2026, SEC-020).
///
/// Set ONCE, while the account has none; changed only after an admin clears it («Referansı sıfırla»). Three
/// places write one: the first-login selfie (me/reference-photo), the activation selfie, and the first good
/// check-in selfie (PhotoUploadWorker). They used to check «is there one?» and then write, so two of them at
/// once — two taps, or a tap and the worker — could both pass the check and the later write won. Now the write
/// itself is the check: one UPDATE … WHERE the account still has no reference, so PostgreSQL lets exactly one
/// writer through however many arrive together.
///
/// And every upload goes to an object of its own (MinioPhotoStorageService): uploading happens before the claim,
/// so with one fixed object per person the loser's bytes could land on top of the winner's after the winner had
/// claimed the slot — the database would name one face and the bucket hold another. A loser's object is deleted
/// again; an object is never overwritten.
///
/// Nor is one ever set for somebody who refused to have their photos compared (Employee.FaceConsentAgreed): a reference
/// exists only for that. It is part of the same UPDATE, so a refusal given while a photo is on its way here wins.
/// </summary>
public static class ReferencePhoto
{
    /// <summary>JPEG or PNG by their leading bytes — the two formats face matching (Rekognition) reads. Not a decoder:
    /// only enough to refuse something that could never be compared, which as a reference would turn every later
    /// check-in into a grey «Xəta» that looks like an AWS outage. Every capture screen sends JPEG.</summary>
    public static bool LooksLikeImage(ReadOnlySpan<byte> b) =>
        (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)                                          // JPEG
        || (b.Length >= 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })); // PNG

    /// <summary>
    /// Is this picture fit to be a reference? With face matching on: exactly one face, and when the service cannot
    /// say, nothing is accepted — the same bar PhotoUploadWorker holds a seed to. With face matching switched off
    /// there is nothing to ask, and a real image is all that is required.
    /// </summary>
    public static async Task<ReferencePhotoVerdict> JudgeAsync(byte[] bytes, IFaceMatchService face, CancellationToken ct)
    {
        if (!LooksLikeImage(bytes))
            return ReferencePhotoVerdict.NotAnImage;
        if (!face.Enabled)
            return ReferencePhotoVerdict.Fit;
        return await face.DetectFaceCountAsync(bytes, ct) switch
        {
            1 => ReferencePhotoVerdict.Fit,
            0 => ReferencePhotoVerdict.NoFace,
            > 1 => ReferencePhotoVerdict.MultipleFaces,
            _ => ReferencePhotoVerdict.CannotSay,
        };
    }

    /// <summary>
    /// Stores <paramref name="bytes"/> as <paramref name="employee"/>'s reference if, and only if, they have none and have
    /// not refused comparison at the moment of writing. True when this call set it; false when somebody else's reference,
    /// or a refusal, got there first — then the copy uploaded here is removed again and nothing about the account changes.
    ///
    /// On PostgreSQL the claim is one conditional UPDATE and does not touch anything else pending on
    /// <paramref name="db"/>. The in-memory store used by unit tests has no statements; there the row is read as
    /// stored and written — the order is the same, only the atomicity is not (that is proved on PostgreSQL).
    /// </summary>
    public static async Task<bool> StoreIfNoneAsync(
        AppDbContext db, IPhotoStorageService storage, Employee employee, byte[] bytes, DateTime takenAtUtc,
        CancellationToken ct, ILogger? logger = null)
    {
        var key = await storage.UploadReferencePhotoAsync(employee.Id, bytes, ct);
        bool won;
        try
        {
            // Not cancellable once sent: a request that gives up must not leave this unsure whether the UPDATE
            // committed (the same reasoning as ScanUnitOfWork.CommitAsync).
            won = await ClaimAsync(db, employee, key, takenAtUtc, CancellationToken.None);
        }
        catch (Exception claimError)
        {
            // The UPDATE may have committed although its answer never arrived — a connection dropped right after
            // the commit — or may still commit after this gives up (a statement left running on the server). The
            // object is therefore NEVER deleted here: an orphan in the bucket is harmless, a row naming a picture
            // that no longer exists is not (every later check-in an «Xəta», recovery refused, no re-seed, until an
            // admin resets it). The row is read once, only to answer the caller truthfully.
            try
            {
                var holdsKey = await db.Employees.AsNoTracking()
                    .Where(e => e.Id == employee.Id)
                    .Select(e => e.ReferencePhotoKey)
                    .FirstOrDefaultAsync(CancellationToken.None) == key;
                if (holdsKey)
                {
                    logger?.LogWarning(claimError,
                        "Reference photo: the claim for {EmployeeId} committed although its answer was lost", employee.Id);
                    return true;
                }
            }
            catch (Exception readError)
            {
                logger?.LogWarning(readError,
                    "Reference photo: cannot tell whether the claim for {EmployeeId} committed", employee.Id);
            }

            logger?.LogWarning(claimError,
                "Reference photo: the claim for {EmployeeId} failed; {Key} is kept in the bucket rather than risk deleting a picture the row may name",
                employee.Id, key);
            throw;
        }

        if (!won)
            await ForgetAsync(storage, key, logger);
        return won;
    }

    private static async Task<bool> ClaimAsync(
        AppDbContext db, Employee employee, string key, DateTime takenAtUtc, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            // The tracked entity is left as it was: nothing marks its reference fields modified, so a later
            // SaveChanges on the same context never writes them back over the claim.
            //
            // One statement, sent once. This relies on no retrying execution strategy (EnableRetryOnFailure) being
            // configured — none is: a retry of an UPDATE that committed but lost its answer would match 0 rows and
            // report «lost», and the caller would then delete the picture the row names.
            var claimed = await db.Employees
                .Where(e => e.Id == employee.Id && (e.ReferencePhotoKey == null || e.ReferencePhotoKey == "")
                            && e.FaceConsentAgreed != false)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.ReferencePhotoKey, key)
                    .SetProperty(e => e.ReferencePhotoTakenAtUtc, (DateTime?)takenAtUtc), ct);
            return claimed == 1;
        }

        var current = await db.Employees.AsNoTracking()
            .Where(e => e.Id == employee.Id)
            .Select(e => new { e.ReferencePhotoKey, e.FaceConsentAgreed })
            .FirstOrDefaultAsync(ct);
        if (!string.IsNullOrEmpty(current?.ReferencePhotoKey) || current?.FaceConsentAgreed == false)
            return false;
        employee.ReferencePhotoKey = key;
        employee.ReferencePhotoTakenAtUtc = takenAtUtc;
        await db.SaveChangesAsync(CancellationToken.None);
        return true;
    }

    private static async Task ForgetAsync(IPhotoStorageService storage, string key, ILogger? logger)
    {
        try
        {
            await storage.DeleteObjectsAsync(new[] { key }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Reference photo: could not remove a copy that was not kept ({Key})", key);
        }
    }
}
