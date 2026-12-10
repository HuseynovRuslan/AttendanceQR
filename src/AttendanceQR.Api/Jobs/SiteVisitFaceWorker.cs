using AttendanceQR.Api.SiteVisits;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Api.Jobs;

/// <summary>
/// Runs <see cref="SiteVisitFaceCheck"/> once a minute for every company with «Sahə ziyarəti» switched on. The database
/// is the queue (a visit's <c>NextFaceCheckAtUtc</c>), so a restart loses nothing.
///
/// A company that switches the module off keeps its waiting visits exactly as they are — no change to earlier data,
/// and no paid face calls for a module it no longer uses — and they go on from where they stopped if it comes back.
/// </summary>
public sealed class SiteVisitFaceWorker(IServiceScopeFactory scopes, ILogger<SiteVisitFaceWorker> logger) : BackgroundService
{
    internal const int MaxPerTenantPerSweep = 25;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "SiteVisitFaceWorker: sweep failed; the next one tries again");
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
        List<Guid> tenants;
        using (var scope = scopes.CreateScope())
        {
            var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking()
                .Where(t => t.IsActive)
                .Select(t => new { t.Id, t.DisabledFeatures, t.EnabledFeatures })
                .ToListAsync(ct);
            tenants = rows
                .Where(t => TenantFeatures.IsEnabled(t.DisabledFeatures, t.EnabledFeatures, TenantFeatures.SiteVisits))
                .Select(t => t.Id)
                .ToList();
        }

        foreach (var tenantId in tenants)
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<ITenantContext>().Resolve(tenantId);
            var check = new SiteVisitFaceCheck(
                services.GetRequiredService<AppDbContext>(),
                services.GetService<IFaceMatchService>(),
                services.GetService<IPhotoStorageService>(),
                services.GetService<IOptions<MinioOptions>>()?.Value.RetentionDays ?? 90,
                logger);
            var looked = await check.RunAsync(DateTime.UtcNow, MaxPerTenantPerSweep, ct);
            if (looked > 0)
                logger.LogInformation("SiteVisitFaceWorker: {Count} visit face checks for tenant {TenantId}", looked, tenantId);
        }
    }
}
