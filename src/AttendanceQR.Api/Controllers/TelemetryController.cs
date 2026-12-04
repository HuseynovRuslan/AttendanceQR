using System.Text.Json;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Api.Controllers;

/// <summary>One scan as the phone measured it — see ScanTelemetry. Every field optional: an older app sends less.</summary>
public sealed record ScanTelemetryRequest(
    string? Build = null,
    string? Platform = null,
    string? Model = null,
    string? OsVersion = null,
    double? MemoryGb = null,
    string? Network = null,
    string? Outcome = null,
    int? TotalMs = null,
    int? ServerMs = null,
    Dictionary<string, int?>? Steps = null,
    string? Flags = null,
    string? NoPhotoReason = null);

/// <summary>One error the app ran into — a crash of a screen, or an exception nobody caught.</summary>
public sealed record ClientErrorRequest(
    string? Build = null,
    string? Platform = null,
    string? Model = null,
    string? OsVersion = null,
    string? Message = null,
    string? Stack = null,
    string? Path = null);

/// <summary>
/// Where phones say how their scans went, and what errors the app ran into (audit 03.12.2026, P1-5).
///
/// The owner's answer (04.12.2026) was «Bəli, adsız»: measured, but not about anybody. Signed-in only — the token is how
/// a row is put with its company, as every row in this database must be — and that is all the token is used for: no
/// employee id, name, position, position on the map or photo is written. Whatever the phone sends is cut to the
/// column's length and anything unknown is dropped; nothing here can fail a scan, which has long since been recorded
/// by the time this is called. Kept 90 days (DataRetentionJob).
/// </summary>
[ApiController]
[Authorize]
[Route("api/telemetry")]
public class TelemetryController : ControllerBase
{
    /// <summary>
    /// Rows one signed-in account may add per hour. Two scans a day and the odd error need a handful; a phone caught in
    /// a loop must not be able to fill the table. Counted in memory only — the count is about the account, the rows are
    /// not.
    /// </summary>
    internal const int PerHour = 30;

    /// <summary>The steps a scan report may name (scanTiming.ts), and the longest a step can sensibly take.</summary>
    internal static readonly HashSet<string> StepNames =
        ["today", "device", "position", "camera", "poster", "preview", "photo", "send", "answer", "card"];
    private const int MaxStepMs = 10 * 60 * 1000;

    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public TelemetryController(AppDbContext db, IMemoryCache cache)
    {
        _db = db;
        _cache = cache;
    }

    [HttpPost("scan")]
    public async Task<IActionResult> Scan([FromBody] ScanTelemetryRequest request)
    {
        if (!WithinBudget())
            return Accepted();

        _db.ScanTelemetry.Add(new ScanTelemetry
        {
            Kind = "scan",
            Build = Cut(request.Build, 32),
            Platform = Cut(request.Platform, 16),
            Model = Cut(request.Model, 64),
            OsVersion = Cut(request.OsVersion, 16),
            MemoryGb = request.MemoryGb is double gb && double.IsFinite(gb) && gb is > 0 and < 1024 ? gb : null,
            Network = Cut(request.Network, 64),
            Outcome = Cut(request.Outcome, 48),
            TotalMs = Ms(request.TotalMs),
            ServerMs = Ms(request.ServerMs),
            Steps = StepsJson(request.Steps),
            Flags = Cut(request.Flags, 200),
            NoPhotoReason = Cut(request.NoPhotoReason, 16),
        });
        await _db.SaveChangesAsync(HttpContext.RequestAborted);
        return Accepted();
    }

    [HttpPost("error")]
    public async Task<IActionResult> Error([FromBody] ClientErrorRequest request)
    {
        if (!WithinBudget() || string.IsNullOrWhiteSpace(request.Message))
            return Accepted();

        _db.ScanTelemetry.Add(new ScanTelemetry
        {
            Kind = "error",
            Build = Cut(request.Build, 32),
            Platform = Cut(request.Platform, 16),
            Model = Cut(request.Model, 64),
            OsVersion = Cut(request.OsVersion, 16),
            Message = Cut(request.Message, 300),
            Stack = Cut(request.Stack, 2000),
            // The screen, never its query string: a link can carry a token or a name.
            Path = Cut(request.Path?.Split('?', '#')[0], 100),
        });
        await _db.SaveChangesAsync(HttpContext.RequestAborted);
        return Accepted();
    }

    private bool WithinBudget()
    {
        var key = $"telemetry:{User.EmployeeId()}";
        var used = _cache.GetOrCreate(key, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
            return new int[1];
        })!;
        return Interlocked.Increment(ref used[0]) <= PerHour;
    }

    internal static string? Cut(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static int? Ms(int? value) => value is int ms && ms is >= 0 and <= MaxStepMs ? ms : null;

    /// <summary>The known steps with a sane number of milliseconds, as compact JSON; null when none are left.</summary>
    internal static string? StepsJson(Dictionary<string, int?>? steps)
    {
        if (steps is null)
            return null;
        var kept = steps
            .Where(s => StepNames.Contains(s.Key) && Ms(s.Value) is not null)
            .ToDictionary(s => s.Key, s => s.Value!.Value);
        return kept.Count == 0 ? null : JsonSerializer.Serialize(kept);
    }
}
