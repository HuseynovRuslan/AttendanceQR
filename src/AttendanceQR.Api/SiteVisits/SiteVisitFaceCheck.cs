using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.SiteVisits;

/// <summary>
/// The face check a visit could not have while it was being recorded — sent from a phone that was offline, or while the
/// face service was slow or down. Works through one company's visits that are due, oldest first.
///
/// Every visit ends with an answer. The service answers → the verdict is stored, and anything but a match goes to a
/// manager (the person is no longer there to take another selfie, so nothing is refused after the fact). No reference
/// photo → a manager decides; that is never approved by itself. The service keeps failing, or the selfie has already
/// been deleted by the retention rule → «Unverifiable», which also goes to a manager. Nothing waits forever.
/// </summary>
public sealed class SiteVisitFaceCheck(
    AppDbContext db, IFaceMatchService? face, IPhotoStorageService? storage, int retentionDays, ILogger logger)
{
    /// <summary>One visit's downloads and comparison together. Nobody is waiting on a screen here, so it is longer
    /// than the request's budget — but a hung call still has to let the rest of the queue go.</summary>
    internal static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(20);

    /// <summary>The visits due a face check now. Returns how many it looked at.</summary>
    public async Task<int> RunAsync(DateTime nowUtc, int max, CancellationToken ct)
    {
        var due = await db.SiteVisits
            .Where(v => v.Review == SiteVisitReview.None
                        && v.FaceStatus == SiteVisitFaceStatus.Pending
                        && v.NextFaceCheckAtUtc != null
                        && v.NextFaceCheckAtUtc <= nowUtc)
            .OrderBy(v => v.NextFaceCheckAtUtc)
            .Take(max)
            .ToListAsync(ct);

        foreach (var visit in due)
        {
            await CheckAsync(visit, nowUtc, ct);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex)
            {
                // The visit went while it was being checked (its person deleted). Nothing to store; the rest go on.
                logger.LogInformation(ex, "Site visit {VisitId}: face verdict not stored", visit.Id);
                db.Entry(visit).State = EntityState.Detached;
            }
        }
        return due.Count;
    }

    internal async Task CheckAsync(SiteVisit visit, DateTime now, CancellationToken ct)
    {
        visit.FaceCheckAttempts++;

        // The selfie is past the retention period (or never stored): there is nothing left to compare.
        if (visit.PhotoKey is null || visit.ReceivedAtUtc < now.AddDays(-retentionDays))
        {
            GiveUp(visit, now);
            return;
        }
        // Refused while the visit waited (FaceConsent): nothing is sent, and a manager looks at the selfie instead.
        if (await FaceConsent.RefusedAsync(db, visit.EmployeeId, ct))
        {
            Decide(visit, SiteVisitFaceStatus.Skipped, null, now);
            return;
        }
        if (face is not { Enabled: true } || storage is null)
        {
            Retry(visit, now);
            return;
        }

        var referenceKey = await db.Employees.AsNoTracking()
            .Where(e => e.Id == visit.EmployeeId)
            .Select(e => e.ReferencePhotoKey)
            .FirstOrDefaultAsync(ct);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CallBudget);
        try
        {
            var photo = await storage.GetBytesAsync(visit.PhotoKey, budget.Token);
            if (string.IsNullOrWhiteSpace(referenceKey))
            {
                var faces = await face.DetectFaceCountAsync(photo, budget.Token);
                if (faces < 0)
                    Retry(visit, now);
                else
                    Decide(visit, faces switch
                    {
                        0 => SiteVisitFaceStatus.NoFace,
                        > 1 => SiteVisitFaceStatus.MultiFace,
                        _ => SiteVisitFaceStatus.NoReference,
                    }, null, now);
                return;
            }

            var reference = await storage.GetBytesAsync(referenceKey, budget.Token);
            var outcome = await face.CompareAsync(reference, photo, budget.Token);
            switch (outcome.Status)
            {
                case FaceMatchStatus.Ok: Decide(visit, SiteVisitFaceStatus.Verified, outcome.Score, now); break;
                case FaceMatchStatus.Mismatch: Decide(visit, SiteVisitFaceStatus.Mismatch, outcome.Score, now); break;
                case FaceMatchStatus.MultiFace: Decide(visit, SiteVisitFaceStatus.MultiFace, outcome.Score, now); break;
                case FaceMatchStatus.NoFace: Decide(visit, SiteVisitFaceStatus.NoFace, null, now); break;
                case FaceMatchStatus.NoReference: Decide(visit, SiteVisitFaceStatus.NoReference, null, now); break;
                default: Retry(visit, now); break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Site visit {VisitId}: face check failed, attempt {Attempt}", visit.Id, visit.FaceCheckAttempts);
            Retry(visit, now);
        }
    }

    private static void Decide(SiteVisit visit, SiteVisitFaceStatus status, int? score, DateTime now)
    {
        visit.FaceStatus = status;
        visit.FaceScore = score;
        visit.FaceCheckedAtUtc = now;
        visit.NextFaceCheckAtUtc = null;
    }

    private static void Retry(SiteVisit visit, DateTime now)
    {
        if (visit.FaceCheckAttempts >= SiteVisitRules.MaxFaceAttempts)
            GiveUp(visit, now);
        else
            visit.NextFaceCheckAtUtc = SiteVisitRules.NextAttempt(visit.FaceCheckAttempts, now);
    }

    private static void GiveUp(SiteVisit visit, DateTime now)
    {
        visit.FaceStatus = SiteVisitFaceStatus.Unverifiable;
        visit.FaceScore = null;
        visit.FaceCheckedAtUtc = now;
        visit.NextFaceCheckAtUtc = null;
    }
}
