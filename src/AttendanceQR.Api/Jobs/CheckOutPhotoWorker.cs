using System.Security.Cryptography;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Jobs;

/// <summary>
/// Takes exit selfies («çıxış selfisi», TenantFeatures.ExitFaceCheck) through to a verdict: into storage, then past the
/// face check. The durable queue is <see cref="PendingCheckOutPhoto"/> — the database, so a deploy or a restart loses
/// nothing — swept every half minute for every company, oldest due first.
///
/// Apart from the check-in's queue and FaceMatchWorker on purpose: those stamp the CHECK-IN photo and verdict, and the
/// exit's own columns, object and schedule keep the arrival's audit exactly as it was.
///
/// A company that switches the module off still gets the selfies it already accepted put into storage — the bytes are
/// in its database, and a queue is not history to be left half-written — but nothing more is sent to the face service
/// for it: those check-outs keep «no verdict», and a selfie is never compared for a company that said no.
/// </summary>
public sealed class CheckOutPhotoWorker(IServiceScopeFactory scopes, ILogger<CheckOutPhotoWorker> logger) : BackgroundService
{
    internal const int MaxPerTenantPerSweep = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            do
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "CheckOutPhotoWorker: sweep failed; the next one tries again");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        List<(Guid Id, bool On)> tenants;
        using (var scope = scopes.CreateScope())
        {
            // Every company, the switched-off ones too: a deactivated company's queue is finished like a company that
            // switched the module off — stored, never compared — instead of keeping its selfies' bytes in the database
            // for good. Only an active company with the module on is sent to the face service.
            var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking()
                .Select(t => new { t.Id, t.IsActive, t.EnabledFeatures })
                .ToListAsync(ct);
            tenants = rows
                .Select(t => (t.Id, t.IsActive && TenantFeatures.IsEnabled(null, t.EnabledFeatures, TenantFeatures.ExitFaceCheck)))
                .ToList();
        }

        foreach (var (tenantId, on) in tenants)
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<ITenantContext>().Resolve(tenantId);
            var check = new CheckOutPhotoCheck(
                services.GetRequiredService<AppDbContext>(),
                services.GetService<IFaceMatchService>(),
                services.GetService<IPhotoStorageService>(),
                on,
                logger);
            var looked = await check.RunAsync(DateTime.UtcNow, MaxPerTenantPerSweep, ct);
            if (looked > 0)
                logger.LogInformation("CheckOutPhotoWorker: {Count} exit selfies worked on for tenant {TenantId}", looked, tenantId);
        }
    }
}

/// <summary>
/// One company's due exit selfies. Every row ends: verdict written (row deleted); retries spent — on the upload the
/// check-out reads «photo not stored» (UploadFailed), on the face check «could not be checked» (Error), never a match;
/// or nothing left to attach it to (record deleted, check-out undone) — dropped.
/// </summary>
public sealed class CheckOutPhotoCheck(
    AppDbContext db, IFaceMatchService? face, IPhotoStorageService? storage, bool exitCheckOn, ILogger logger)
{
    /// <summary>Uploads retry as the check-in's do (PhotoUploadWorker): about five hours of a storage outage.</summary>
    public const int MaxUploadAttempts = PhotoUploadWorker.MaxAttempts;

    /// <summary>Face checks: 1, 5, 15 minutes, an hour, then four-hourly — about thirteen hours of a face-service
    /// outage before the check-out reads «could not be checked».</summary>
    public const int MaxFaceAttempts = 7;

    /// <summary>One step's network calls together; a hung call must still let the rest of the queue go.</summary>
    internal static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(20);

    public static TimeSpan FaceGap(int attemptsSoFar) => attemptsSoFar switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(5),
        3 => TimeSpan.FromMinutes(15),
        4 => TimeSpan.FromMinutes(60),
        _ => TimeSpan.FromMinutes(240),
    };

    /// <summary>
    /// The name the exit selfie is stored under in place of the record's id. The check-in selfie's object is named after
    /// the record (MinioPhotoStorageService: checkins/{date}/{employee}/{record}.jpg), so the record's own id on the same
    /// day would overwrite the arrival's photograph. Derived, not random: a retry after a lost answer writes the same
    /// object again instead of leaving an orphan.
    /// </summary>
    public static Guid ExitObjectId(Guid recordId)
    {
        Span<byte> source = stackalloc byte[20];
        recordId.TryWriteBytes(source);
        "exit"u8.CopyTo(source[16..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(source, hash);
        return new Guid(hash[..16]);
    }

    /// <summary>
    /// A check-out cleared, or replaced by a time somebody typed, is no longer the one the exit selfie was taken at. Its
    /// verdict, score and missing-reason go (null — «the check did not apply», as for any check-out made by hand), and a
    /// selfie still waiting in the queue is dropped, so the worker cannot hang a verdict on the typed time later. The
    /// stored photograph's key stays on the record: it is still under retention, and the record and employee deletes
    /// still find it to remove. Not saved here — it goes in the caller's save, with the change it follows.
    /// </summary>
    public static async Task ForgetAsync(AppDbContext db, AttendanceRecord record, CancellationToken ct = default)
    {
        record.CheckOutFaceMatchStatus = null;
        record.CheckOutFaceMatchScore = null;
        record.CheckOutPhotoMissing = null;
        var waiting = await db.PendingCheckOutPhotos.Where(p => p.RecordId == record.Id).ToListAsync(ct);
        db.PendingCheckOutPhotos.RemoveRange(waiting);
    }

    /// <summary>The rows due now, oldest first. Returns how many it looked at.</summary>
    public async Task<int> RunAsync(DateTime nowUtc, int max, CancellationToken ct)
    {
        var due = await db.PendingCheckOutPhotos
            .Where(p => p.NextAttemptUtc <= nowUtc)
            .OrderBy(p => p.NextAttemptUtc)
            .Take(max)
            .ToListAsync(ct);

        foreach (var row in due)
        {
            AttendanceRecord? record = null;
            try
            {
                record = await StepAsync(row, nowUtc, ct);
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex)
            {
                // The record went while this ran (deleted with its person). Nothing to store; the rest go on.
                logger.LogInformation(ex, "Exit selfie {PendingId}: result not stored", row.Id);
                db.Entry(row).State = EntityState.Detached;
                if (record is not null)
                    db.Entry(record).State = EntityState.Detached;
            }
        }
        return due.Count;
    }

    /// <summary>One row, as far as it can go now. Returns the record it worked on (tracked), if any.</summary>
    internal async Task<AttendanceRecord?> StepAsync(PendingCheckOutPhoto row, DateTime now, CancellationToken ct)
    {
        var record = await db.AttendanceRecords.FirstOrDefaultAsync(r => r.Id == row.RecordId, ct);
        if (record is null || record.CheckOutAtUtc is null || record.CheckOutFaceMatchStatus is null)
        {
            // Deleted, or its check-out undone while the selfie waited: a photograph of a check-out that is not there.
            // (A check-out made again brings its own selfie to this row before it is due — TryQueueCheckOutPhotoAsync.)
            db.PendingCheckOutPhotos.Remove(row);
            return record;
        }

        if (row.UploadedAtUtc is null && !await UploadAsync(row, record, now, ct))
            return record;

        // Refused while the selfie waited (FaceConsent): not compared either.
        if (await FaceConsent.RefusedAsync(db, record.EmployeeId, ct))
            record.CheckOutFaceMatchStatus = FaceMatchStatus.Skipped;
        if (record.CheckOutFaceMatchStatus == FaceMatchStatus.Skipped)
        {
            // Not agreed to: in storage for a manager's eye, and never shown to the face service.
            db.PendingCheckOutPhotos.Remove(row);
            return record;
        }

        if (!exitCheckOn || face is not { Enabled: true } || storage is null)
        {
            // Nobody to ask: the company switched the module off, or no face service is configured. The selfie stays in
            // storage for a manager's eye and the verdict stays «not checked» — which is what the board says.
            db.PendingCheckOutPhotos.Remove(row);
            return record;
        }

        await CompareAsync(row, record, face, storage, now, ct);
        return record;
    }

    private async Task<bool> UploadAsync(PendingCheckOutPhoto row, AttendanceRecord record, DateTime now, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CallBudget);
        try
        {
            if (storage is null)
                throw new InvalidOperationException("No photo storage is configured");
            record.CheckOutPhotoKey = await storage.UploadCheckInPhotoAsync(
                row.EmployeeId, ExitObjectId(record.Id), row.Bytes, budget.Token);
            record.CheckOutPhotoTakenAtUtc = now;
            record.CheckOutPhotoMissing = null;
            row.UploadedAtUtc = now;
            row.Attempts = 0;
            row.NextAttemptUtc = now;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            row.Attempts++;
            if (row.Attempts >= MaxUploadAttempts)
            {
                // The budget is spent. Said on the check-out itself — «the selfie was not stored» — and loudly here.
                record.CheckOutPhotoMissing = ExitPhotoMissing.UploadFailed;
                record.CheckOutFaceMatchStatus = FaceMatchStatus.NotChecked;
                db.PendingCheckOutPhotos.Remove(row);
                logger.LogError(ex, "Exit selfie for record {RecordId} FAILED PERMANENTLY after {Attempts} upload attempts",
                    record.Id, row.Attempts);
            }
            else
            {
                row.NextAttemptUtc = now + PhotoUploadWorker.BackoffFor(row.Attempts);
                logger.LogWarning("Exit selfie for record {RecordId}: upload failed (attempt {Attempts}), retry at {Next:o}: {Error}",
                    record.Id, row.Attempts, row.NextAttemptUtc, ex.Message);
            }
            return false;
        }
    }

    private async Task CompareAsync(
        PendingCheckOutPhoto row, AttendanceRecord record, IFaceMatchService service, IPhotoStorageService photos,
        DateTime now, CancellationToken ct)
    {
        row.Attempts++;
        var referenceKey = await db.Employees.AsNoTracking()
            .Where(e => e.Id == record.EmployeeId)
            .Select(e => e.ReferencePhotoKey)
            .FirstOrDefaultAsync(ct);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CallBudget);
        try
        {
            if (string.IsNullOrWhiteSpace(referenceKey))
            {
                // Nothing to compare with — and an exit selfie never becomes the reference. One detection still says
                // whether there is a face in it at all.
                var faces = await service.DetectFaceCountAsync(row.Bytes, budget.Token);
                if (faces < 0)
                    Retry(row, record, now);
                else
                    Decide(row, record, faces switch
                    {
                        0 => FaceMatchStatus.NoFace,
                        > 1 => FaceMatchStatus.MultiFace,
                        _ => FaceMatchStatus.NoReference,
                    }, null);
                return;
            }

            var reference = await photos.GetBytesAsync(referenceKey, budget.Token);
            var outcome = await service.CompareAsync(reference, row.Bytes, budget.Token);
            switch (outcome.Status)
            {
                case FaceMatchStatus.Ok or FaceMatchStatus.Mismatch or FaceMatchStatus.MultiFace:
                    Decide(row, record, outcome.Status, outcome.Score);
                    break;
                case FaceMatchStatus.NoFace or FaceMatchStatus.NoReference:
                    Decide(row, record, outcome.Status, null);
                    break;
                default:
                    Retry(row, record, now);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Exit selfie for record {RecordId}: face check failed, attempt {Attempt}", record.Id, row.Attempts);
            Retry(row, record, now);
        }
    }

    private void Decide(PendingCheckOutPhoto row, AttendanceRecord record, FaceMatchStatus status, int? score)
    {
        record.CheckOutFaceMatchStatus = status;
        record.CheckOutFaceMatchScore = score;
        db.PendingCheckOutPhotos.Remove(row);
    }

    private void Retry(PendingCheckOutPhoto row, AttendanceRecord record, DateTime now)
    {
        if (row.Attempts >= MaxFaceAttempts)
        {
            // Never a match by default: the check-out reads «could not be checked», and the selfie stays for a manager.
            record.CheckOutFaceMatchStatus = FaceMatchStatus.Error;
            record.CheckOutFaceMatchScore = null;
            db.PendingCheckOutPhotos.Remove(row);
            logger.LogWarning("Exit selfie for record {RecordId}: no face verdict after {Attempts} attempts", record.Id, row.Attempts);
        }
        else
        {
            row.NextAttemptUtc = now + FaceGap(row.Attempts);
        }
    }
}
