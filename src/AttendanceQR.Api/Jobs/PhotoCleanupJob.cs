using AttendanceQR.Application.Common;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Api.Jobs;

/// <summary>
/// Daily retention job for photo audit: deletes check-in selfies older than
/// <see cref="MinioOptions.RetentionDays"/> from the <c>checkins/</c> prefix in MinIO. Reference
/// selfies (<c>reference/</c>) are never pruned by age — the only ones this touches are pictures an admin
/// cleared whose deletion failed, retried by name (ReferencePhotoAudit). Deliberately a plain <see cref="BackgroundService"/>
/// with a local-timezone timer — the same pattern as <see cref="DailySummaryJob"/>, no Hangfire.
/// Runs at 01:00 local, just after the 00:30 summary job so the two don't overlap.
/// </summary>
public sealed class PhotoCleanupJob : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MinioOptions _minioOptions;
    private readonly ILogger<PhotoCleanupJob> _logger;
    private readonly TimeZoneInfo _timeZone;

    public PhotoCleanupJob(
        IServiceScopeFactory scopeFactory,
        IOptions<MinioOptions> minioOptions,
        AppOptions appOptions,
        ILogger<PhotoCleanupJob> logger)
    {
        _scopeFactory = scopeFactory;
        _minioOptions = minioOptions.Value;
        _logger = logger;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(appOptions.TimeZone);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Nothing to prune if storage is switched off (incomplete settings, or local dev without MinIO).
        if (_minioOptions.ConfigurationProblem() is { } problem)
        {
            _logger.LogInformation("PhotoCleanupJob: photo storage is off ({Problem}) — job idle.", problem);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeUntilNextRun();
            _logger.LogInformation("PhotoCleanupJob: next run in {Delay}", delay);
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await RunOnceAsync(stoppingToken);
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-_minioOptions.RetentionDays);
            using var scope = _scopeFactory.CreateScope();
            var storage = scope.ServiceProvider.GetRequiredService<IPhotoStorageService>();
            await storage.DeleteByPrefixOlderThanAsync(MinioPhotoStorageService.CheckInPrefix, cutoff, ct);
            _logger.LogInformation("PhotoCleanupJob: pruned check-in photos older than {Cutoff:o}", cutoff);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PhotoCleanupJob: cleanup run failed");
        }

        await RetryReferenceDeletionsAsync(ct);
    }

    /// <summary>
    /// The reference pictures admins cleared whose deletion failed, or was never confirmed (ReferencePhotoAudit): tried
    /// again, company by company. Per tenant like every other job — the query filters scope each read to the resolved
    /// tenant, so this never needs IgnoreQueryFilters. One company's failure does not stop the next.
    /// </summary>
    private async Task RetryReferenceDeletionsAsync(CancellationToken ct)
    {
        List<Guid> tenantIds;
        try
        {
            using var listScope = _scopeFactory.CreateScope();
            var db = listScope.ServiceProvider.GetRequiredService<AppDbContext>();
            tenantIds = await db.Tenants.Select(t => t.Id).ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PhotoCleanupJob: could not list companies for the reference-deletion retry");
            return;
        }

        foreach (var tenantId in tenantIds)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                scope.ServiceProvider.GetRequiredService<ITenantContext>().Resolve(tenantId);
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var storage = scope.ServiceProvider.GetRequiredService<IPhotoStorageService>();
                var outcome = await ReferencePhotoAudit.RetryAsync(db, storage, _logger, DateTime.UtcNow, ct);
                if (outcome.Tried > 0 || outcome.Abandoned > 0)
                    _logger.LogInformation(
                        "PhotoCleanupJob: reference-deletion retry in {TenantId}: {Deleted}/{Tried} deleted, {Abandoned} given up",
                        tenantId, outcome.Deleted, outcome.Tried, outcome.Abandoned);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PhotoCleanupJob: reference-deletion retry failed for {TenantId}", tenantId);
            }
        }
    }

    // 01:00 local — after DailySummaryJob's 00:30.
    private TimeSpan TimeUntilNextRun()
    {
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone);
        var todayRun = nowLocal.Date.AddHours(1); // 01:00 local
        var nextLocal = nowLocal < todayRun ? todayRun : todayRun.AddDays(1);
        var nextUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(nextLocal, DateTimeKind.Unspecified), _timeZone);
        var delay = nextUtc - DateTime.UtcNow;
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }
}
