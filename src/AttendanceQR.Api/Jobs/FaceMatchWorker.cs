using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Jobs;

/// <summary>
/// Drains the face-match queue: for each enqueued check-in record, compares the selfie against the
/// employee's reference (AWS Rekognition) and stores the score + status. Fully out-of-band — nothing
/// here can affect a check-in. If Rekognition isn't configured it does nothing (records stay NotChecked).
/// </summary>
public sealed class FaceMatchWorker : BackgroundService
{
    private readonly IFaceMatchQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FaceMatchWorker> _logger;

    public FaceMatchWorker(IFaceMatchQueue queue, IServiceScopeFactory scopeFactory, ILogger<FaceMatchWorker> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    // The record being compared right now, so the recovery sweep never queues it a second time (a second paid call).
    // Written by the queue loop and read by the sweep, which run as different tasks: a Guid is 16 bytes and is not read or
    // written atomically, so it goes through a lock (Faza 1.1, review N5) — a torn read could let the sweep queue the very
    // record being compared.
    private readonly Lock _inFlightLock = new();
    private Guid _inFlightId;

    private Guid InFlight
    {
        get { lock (_inFlightLock) return _inFlightId; }
        set { lock (_inFlightLock) _inFlightId = value; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovery = RecoverLoopAsync(stoppingToken);
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                InFlight = job.RecordId;
                try
                {
                    await ProcessAsync(job, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "FaceMatchWorker: processing {RecordId} failed", job.RecordId);
                }
                finally
                {
                    InFlight = Guid.Empty;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        await recovery;
    }

    /// <summary>
    /// The queue lives in memory, and a restart — every deploy, every watchdog restart — dropped whatever was waiting:
    /// those check-ins kept NotChecked for good, and nothing looked at their faces (Faza 1, 04.12.2026, audit P2-h). The
    /// database already says which ones they are — a check-in photo uploaded, no verdict — so it is the durable queue,
    /// and this sweep reads it: a minute after start (when the drop happened) and every five minutes after. Only when the
    /// in-memory queue is EMPTY: a job still waiting there is not lost, and queueing it twice would be a second paid call.
    /// </summary>
    private async Task RecoverLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
            do
            {
                try
                {
                    await RecoverOnceAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "FaceMatch recovery: sweep failed; the next one tries again");
                }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RecoverOnceAsync(CancellationToken ct)
    {
        if (!_queue.Reader.CanCount || _queue.Reader.Count > 0)
            return;
        List<Guid> tenants;
        using (var scope = _scopeFactory.CreateScope())
        {
            if (scope.ServiceProvider.GetRequiredService<IFaceMatchService>() is not { Enabled: true })
                return;
            tenants = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants
                .Where(t => t.IsActive).Select(t => t.Id).ToListAsync(ct);
        }

        var queued = 0;
        foreach (var tenantId in tenants)
        {
            using var scope = _scopeFactory.CreateScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Resolve(tenantId);
            var lost = await FaceMatchRecovery.LostAsync(
                scope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTime.UtcNow, FaceMatchRecovery.MaxPerSweep, ct);
            var inFlight = InFlight;
            foreach (var recordId in lost.Where(id => id != inFlight))
            {
                _queue.Enqueue(tenantId, recordId);
                queued++;
            }
        }
        if (queued > 0)
            _logger.LogWarning("FaceMatch recovery: {Count} check-in photos had no face verdict and no job waiting — queued again (an in-memory queue is lost on a restart)",
                queued);
    }

    private async Task ProcessAsync(FaceMatchJob job, CancellationToken ct)
    {
        var recordId = job.RecordId;
        using var scope = _scopeFactory.CreateScope();
        var face = scope.ServiceProvider.GetRequiredService<IFaceMatchService>();
        if (!face.Enabled)
            return; // feature off — leave the record NotChecked

        // A fresh scope has no request, so nothing has resolved the tenant — scope it to the tenant
        // the check-in came from, or every lookup below runs against the wrong company's rows and
        // silently finds nothing.
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Resolve(job.TenantId);

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IPhotoStorageService>();

        var record = await db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
        if (record?.CheckInPhotoKey is null)
            return;
        // The last gate before the face service, whoever queued the job: a photo taken without an agreement to compare
        // never passes it, nor does any photo of somebody who has refused since (FaceConsent). A verdict given while they
        // agreed stays as it is.
        if (record.FaceMatchStatus == FaceMatchStatus.Skipped)
            return;
        if (await FaceConsent.RefusedAsync(db, record.EmployeeId, ct))
        {
            if (record.FaceMatchStatus is FaceMatchStatus.NotChecked or FaceMatchStatus.Error)
            {
                record.FaceMatchStatus = FaceMatchStatus.Skipped;
                record.FaceMatchScore = null;
                await db.SaveChangesAsync(ct);
            }
            return;
        }

        var refKey = await db.Employees
            .Where(e => e.Id == record.EmployeeId)
            .Select(e => e.ReferencePhotoKey)
            .FirstOrDefaultAsync(ct);

        if (string.IsNullOrEmpty(refKey))
        {
            record.FaceMatchScore = null;
            record.FaceMatchStatus = FaceMatchStatus.NoReference;
            await db.SaveChangesAsync(ct);
            return;
        }

        byte[] refBytes, chkBytes;
        try
        {
            refBytes = await storage.GetBytesAsync(refKey, ct);
            chkBytes = await storage.GetBytesAsync(record.CheckInPhotoKey, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FaceMatchWorker: could not download photos for {RecordId}", recordId);
            // A verdict already decided in the request (QR-less check-in) outranks a download blip.
            if (FaceVerdicts.IsDecided(record.FaceMatchStatus))
                return;
            record.FaceMatchStatus = FaceMatchStatus.Error;
            await db.SaveChangesAsync(ct);
            return;
        }

        var outcome = await face.CompareAsync(refBytes, chkBytes, ct);
        if (outcome.Status == FaceMatchStatus.Error && FaceVerdicts.IsDecided(record.FaceMatchStatus))
            return;
        record.FaceMatchScore = outcome.Status is FaceMatchStatus.NoFace or FaceMatchStatus.Error
            ? null
            : outcome.Score;
        record.FaceMatchStatus = outcome.Status;
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("FaceMatch {RecordId}: {Status} ({Score}%)", recordId, outcome.Status, outcome.Score);
    }
}

/// <summary>
/// Which check-ins lost their face-match job (Faza 1): the photo is uploaded and still NotChecked, though the upload is
/// more than <see cref="Quiet"/> old — the upload worker queues the match the moment it uploads, so by then a job
/// that existed has run. Within <see cref="Horizon"/>; older ones are left for an admin's «re-check».
/// </summary>
public static class FaceMatchRecovery
{
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Horizon = TimeSpan.FromDays(7);
    public const int MaxPerSweep = 500;

    public static Task<List<Guid>> LostAsync(AppDbContext db, DateTime nowUtc, int max, CancellationToken ct)
    {
        var quietSince = nowUtc - Quiet;
        var horizon = nowUtc - Horizon;
        return db.AttendanceRecords
            .Where(r => r.CheckInPhotoKey != null && r.FaceMatchStatus == FaceMatchStatus.NotChecked
                        && r.CheckInPhotoTakenAtUtc != null
                        && r.CheckInPhotoTakenAtUtc < quietSince && r.CheckInPhotoTakenAtUtc > horizon)
            .OrderBy(r => r.CheckInPhotoTakenAtUtc)
            .Select(r => r.Id)
            .Take(max)
            .ToListAsync(ct);
    }
}
