using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Jobs;

/// <summary>
/// Uploads check-in selfies from the DURABLE queue (PendingPhotoUploads) to object storage.
///
/// Two feeds, one processor: the in-memory hint channel starts a healthy upload milliseconds after
/// the scan; the poller sweeps the table for anything due — rows whose hint was lost to a restart,
/// and rows waiting out their retry backoff. Every row ends in exactly one of: uploaded (row
/// deleted), permanently failed after the retry budget (row deleted, ERROR log), or dropped because
/// its attendance record vanished. Nothing is ever lost silently: a deploy mid-queue just means the
/// next process's poller picks the rows back up from the database.
///
/// Twelve lanes because the 2000-employee load test measured a single consumer at ~4 uploads/s
/// against a 6.7/s arrival burst; uploads are independent I/O and each job gets its own DI scope.
/// </summary>
public sealed class PhotoUploadWorker : BackgroundService
{
    private const int Parallelism = 12;
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(20);
    private const int PollBatchPerTenant = 300;

    // ~30s → 5min exponential backoff, capped so recovery after a long outage starts within
    // minutes of R2 returning, not hours. 60 attempts ≈ 5 hours of continuous outage covered;
    // past that the photo is declared failed LOUDLY (and the age cleanup is the final backstop).
    // Public only so the schedule can be pinned by tests — nothing else may call it.
    public const int MaxAttempts = 60;
    public static TimeSpan BackoffFor(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(300, 30 * Math.Pow(2, Math.Clamp(attempts - 1, 0, 4))));

    private readonly IPhotoUploadQueue _queue;
    private readonly IFaceMatchQueue _faceQueue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PhotoUploadWorker> _logger;

    public PhotoUploadWorker(
        IPhotoUploadQueue queue, IFaceMatchQueue faceQueue, IServiceScopeFactory scopeFactory,
        ILogger<PhotoUploadWorker> logger)
    {
        _queue = queue;
        _faceQueue = faceQueue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Parallelism)
            .Select(_ => ConsumeHintsAsync(stoppingToken))
            .Append(PollAsync(stoppingToken)));

    private async Task ConsumeHintsAsync(CancellationToken ct)
    {
        await foreach (var hint in _queue.Reader.ReadAllAsync(ct))
            await ProcessSafeAsync(hint.TenantId, hint.PendingId, ct);
    }

    // The durability half: finds due rows regardless of how this process started or what the
    // channel lost, reconciles the approximate pending total the enqueue cap reads, and re-hints
    // due work into the lanes.
    private async Task PollAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                List<Guid> tenantIds;
                using (var listScope = _scopeFactory.CreateScope())
                {
                    var db = listScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    tenantIds = await db.Tenants.Where(t => t.IsActive).Select(t => t.Id).ToListAsync(ct);
                }

                long totalPending = 0;
                var nowUtc = DateTime.UtcNow;
                foreach (var tenantId in tenantIds)
                {
                    using var scope = _scopeFactory.CreateScope();
                    scope.ServiceProvider.GetRequiredService<ITenantContext>().Resolve(tenantId);
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                    totalPending += await db.PendingPhotoUploads.CountAsync(ct);

                    var due = await db.PendingPhotoUploads
                        .Where(p => p.NextAttemptUtc <= nowUtc)
                        .OrderBy(p => p.NextAttemptUtc)
                        .Select(p => p.Id)
                        .Take(PollBatchPerTenant)
                        .ToListAsync(ct);
                    foreach (var id in due)
                        _queue.HintReady(new PhotoUploadHint(tenantId, id));
                }
                _queue.PendingReconcile(totalPending);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PhotoUploadWorker: poll sweep failed");
            }

            try
            {
                await Task.Delay(PollEvery, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ProcessSafeAsync(Guid tenantId, Guid pendingId, CancellationToken ct)
    {
        // The hint path and the poller can both name the same row — first claim wins, the other
        // walks away. The claim is process-local, which is enough: only one process runs.
        if (!_queue.TryBeginInFlight(pendingId))
            return;
        try
        {
            await ProcessAsync(tenantId, pendingId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown mid-upload: the row is untouched in the DB; the next process retries it.
        }
        catch (Exception ex)
        {
            // Unexpected infrastructure failure OUTSIDE the upload try (scope/DB). The row survives;
            // the poller will come back to it.
            _logger.LogWarning(ex, "PhotoUploadWorker: processing pending {PendingId} failed", pendingId);
        }
        finally
        {
            _queue.EndInFlight(pendingId);
        }
    }

    /// <summary>
    /// A refusal takes the reference photo away (FaceConsent). One given in the moment this worker was making the reference
    /// found none to take, so it is looked for once more after the save: whichever of the two came last, none is left.
    /// Its failure is logged and leaves the upload as it is — nothing compares this person's photos either way.
    /// </summary>
    private async Task UnseedIfRefusedAsync(AppDbContext db, IPhotoStorageService storage, Employee employee, CancellationToken ct)
    {
        try
        {
            if (!await FaceConsent.RefusedAsync(db, employee.Id, ct))
                return;
            var key = employee.ReferencePhotoKey;
            FaceConsent.ClearReference(db, employee);
            await db.SaveChangesAsync(ct);
            await FaceConsent.DeleteReferenceAsync(storage, employee.Id, key, _logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "PhotoUploadWorker: {EmployeeId} refused face comparison, but the reference photo just made is still there", employee.Id);
        }
    }

    // Internal only so a test can run one row through it; nothing else may call it.
    internal async Task ProcessAsync(Guid tenantId, Guid pendingId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Resolve(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IPhotoStorageService>();

        var pending = await db.PendingPhotoUploads.FirstOrDefaultAsync(p => p.Id == pendingId, ct);
        if (pending is null)
            return; // already uploaded by an earlier claim — nothing to do
        if (pending.NextAttemptUtc > DateTime.UtcNow)
            return; // a stale hint fired early — the poller owns the schedule

        var record = await db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == pending.RecordId, ct);
        var employee = record is null ? null
            : await db.Employees.FirstOrDefaultAsync(e => e.Id == pending.EmployeeId, ct);
        if (record is null || employee is null)
        {
            // The attendance record (or its employee) was deleted while the photo waited — there is
            // nothing left to attach it to. Counted, logged, never retried.
            db.PendingPhotoUploads.Remove(pending);
            await db.SaveChangesAsync(ct);
            _queue.PendingDelta(-1);
            _queue.MarkDropped();
            _logger.LogInformation("PhotoUploadWorker: pending {PendingId} dropped — record gone", pendingId);
            return;
        }

        try
        {
            var nowUtc = DateTime.UtcNow;
            var hadReference = !string.IsNullOrEmpty(employee.ReferencePhotoKey);
            record.CheckInPhotoKey = await storage.UploadCheckInPhotoAsync(employee.Id, record.Id, pending.Bytes, ct);
            record.CheckInPhotoTakenAtUtc = nowUtc;

            // Not agreed to (FaceConsent) — said with the photo when it was sent, or refused while it waited: stored for the
            // manager and nothing more. No face counted, no reference made of it (it would be compared from then on), no
            // match queued.
            var refused = await FaceConsent.RefusedAsync(db, employee.Id, ct);
            if (refused && record.FaceMatchStatus is FaceMatchStatus.NotChecked or FaceMatchStatus.Error)
                record.FaceMatchStatus = FaceMatchStatus.Skipped;
            var compared = !refused && record.FaceMatchStatus != FaceMatchStatus.Skipped;
            var seeded = false;
            // A QR-less check-in has already looked at this photo (CompareFaceNowAsync): a frame with
            // no face, or with a crowd in it, must not become the face everything after is judged by.
            //
            // The verdict is read again HERE, right before promoting — not taken from the record loaded
            // above. The request writes it while this runs, and the copy loaded milliseconds after the
            // scan nearly always predated it: the guard compared NotChecked and seeded the reference from
            // the ceiling anyway. (The request now also holds such a photo back until its check is done;
            // this covers the poller and the retries, which can still pick a row up mid-check.)
            if (!hadReference && compared)
            {
                var verdict = await db.AttendanceRecords.AsNoTracking()
                    .Where(r => r.Id == record.Id)
                    .Select(r => r.FaceMatchStatus)
                    .FirstOrDefaultAsync(ct);

                // Nobody has looked at this photo yet. Only a QR-less request looks at a first photo (CompareFaceNowAsync);
                // a poster check-in arrives here NotChecked, and its selfie became the reference — the face every later
                // morning is compared with — whatever it showed (audit 03.12.2026, P1-4). It used to be looked at on the
                // phone before sending; since the owner's decision of 03.12.2026 that check runs only after a faceless
                // photo, and a new employee has no earlier photo. So it is looked at here, once, after the check-in has
                // long been recorded — the same one detection a QR-less first photo gets, and only until a reference is
                // seeded. A photo with no face, or a crowd, is not promoted and is flagged like the QR-less one; the
                // next good photo seeds instead. When the service cannot say (an AWS error), nothing is promoted this
                // time either. Switched off altogether (no AWS keys), there is nothing to ask: promoted as before.
                var face = scope.ServiceProvider.GetService<IFaceMatchService>();
                var promote = !FaceVerdicts.UnfitAsReference(verdict);
                if (promote && verdict != FaceMatchStatus.NoReference && face is { Enabled: true })
                {
                    var faces = await face.DetectFaceCountAsync(pending.Bytes, ct);
                    if (faces >= 0)
                    {
                        record.FaceMatchStatus = faces switch
                        {
                            0 => FaceMatchStatus.NoFace,
                            1 => FaceMatchStatus.NoReference,
                            _ => FaceMatchStatus.MultiFace,
                        };
                        promote = faces == 1;
                    }
                    else
                    {
                        promote = false;
                    }
                }
                if (promote)
                {
                    employee.ReferencePhotoKey = await storage.UploadReferencePhotoAsync(employee.Id, pending.Bytes, ct);
                    employee.ReferencePhotoTakenAtUtc = nowUtc;
                    seeded = true;
                }
            }

            db.PendingPhotoUploads.Remove(pending);
            await db.SaveChangesAsync(ct);
            _queue.PendingDelta(-1);
            _queue.MarkUploaded();
            if (seeded)
                await UnseedIfRefusedAsync(db, storage, employee, ct);

            // The worker is the retry path for a verdict not yet decided — never a second opinion on one
            // that was (see FaceVerdicts): a QR-less check-in decided its face inside the request.
            if (hadReference && compared && !FaceVerdicts.IsDecided(record.FaceMatchStatus))
                _faceQueue.Enqueue(tenantId, record.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            pending.Attempts++;
            if (pending.Attempts >= MaxAttempts)
            {
                // The retry budget (~5h of outage) is spent. Loud, counted, and the bytes released.
                // The attendance record itself stays exactly as it is — only the photo is lost. A QR-less check-in may
                // already carry a face verdict made from this photo inside the request; a «face confirmed» with no
                // stored photo behind it is a claim nobody can ever check, so it is not shown as one.
                if (record.FaceMatchStatus == FaceMatchStatus.Ok)
                {
                    record.FaceMatchStatus = FaceMatchStatus.Error;
                    record.FaceMatchScore = null;
                }
                // «Not compared» is said of a photo a manager can open; this one is lost.
                else if (record.FaceMatchStatus == FaceMatchStatus.Skipped)
                {
                    record.FaceMatchStatus = FaceMatchStatus.NotChecked;
                }
                db.PendingPhotoUploads.Remove(pending);
                await db.SaveChangesAsync(ct);
                _queue.PendingDelta(-1);
                _queue.MarkFailed();
                _logger.LogError(ex,
                    "PhotoUploadWorker: pending {PendingId} FAILED PERMANENTLY after {Attempts} attempts (record {RecordId})",
                    pendingId, pending.Attempts, pending.RecordId);
            }
            else
            {
                pending.NextAttemptUtc = DateTime.UtcNow + BackoffFor(pending.Attempts);
                await db.SaveChangesAsync(ct);
                _queue.MarkRetry();
                _logger.LogWarning(
                    "PhotoUploadWorker: upload for pending {PendingId} failed (attempt {Attempts}) — retry at {Next:o}: {Error}",
                    pendingId, pending.Attempts, pending.NextAttemptUtc, ex.Message);
            }
        }
    }
}
