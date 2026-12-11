using AttendanceQR.Infrastructure.Services;

namespace AttendanceQR.Api.Jobs;

/// <summary>
/// Says in the log whether photo storage is on. Switched off (incomplete or malformed Storage:Minio settings),
/// it logs an ERROR carrying <see cref="PhotoStorageStatus.DisabledMarker"/> at startup and again every
/// <see cref="RemindEvery"/>, so the watchdog's 15-minute log window always holds one while the fault lasts —
/// a single line at startup would scroll out of every window after the first.
/// </summary>
public sealed class PhotoStorageStatusReporter(PhotoStorageStatus status, ILogger<PhotoStorageStatusReporter> logger) : BackgroundService
{
    public static readonly TimeSpan RemindEvery = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (status.Enabled)
        {
            logger.LogInformation("Photo storage: configured");
            return;
        }

        using var timer = new PeriodicTimer(RemindEvery);
        do
        {
            logger.LogError(
                PhotoStorageStatus.DisabledMarker + ": {Reason} — selfies are NOT stored; check-ins are still recorded",
                status.Reason);
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
