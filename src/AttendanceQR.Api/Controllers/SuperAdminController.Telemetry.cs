using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

// How scans go on the phones that make them, across every company (audit 03.12.2026, P1-5): the percentiles the audit
// found nobody could produce, by phone model, by company and by build, plus why photos went missing and which errors
// the app ran into. Anonymous rows (ScanTelemetry) — there is nobody in them to name. Operator-only, IgnoreQueryFilters.
public partial class SuperAdminController
{
    // GET /api/super/scan-telemetry?days=7
    [HttpGet("scan-telemetry")]
    public async Task<IActionResult> ScanTelemetryReport([FromQuery] int days = 7)
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var ct = HttpContext.RequestAborted;
        days = Math.Clamp(days, 1, 90);
        var since = DateTime.UtcNow.AddDays(-days);
        var rows = await _db.ScanTelemetry.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.ReceivedAtUtc >= since)
            .Select(t => new
            {
                t.TenantId, t.Kind, t.Platform, t.Model, t.OsVersion, t.Build, t.Outcome, t.TotalMs, t.ServerMs, t.Steps,
                t.NoPhotoReason, t.Message, t.Path, t.ReceivedAtUtc,
            })
            .ToListAsync(ct);
        var names = await _db.Tenants.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.DisplayName, ct);

        var scans = rows.Where(r => r.Kind == "scan").ToList();
        var steps = scans
            .SelectMany(r => ParseSteps(r.Steps))
            .GroupBy(s => s.Key)
            .Select(g => new { step = g.Key, count = g.Count(), p50 = Percentile(g.Select(s => s.Value), 50), p95 = Percentile(g.Select(s => s.Value), 95) })
            .OrderBy(s => Array.IndexOf(StepOrder, s.step))
            .ToList();

        object Spread<T>(IEnumerable<T> group, Func<T, int?> ms)
        {
            var values = group.Select(ms).Where(v => v is not null).Select(v => v!.Value).ToList();
            return new { count = values.Count, p50 = Percentile(values, 50), p95 = Percentile(values, 95), p99 = Percentile(values, 99) };
        }

        return Ok(new
        {
            days,
            scans = scans.Count,
            errors = rows.Count - scans.Count,
            total = Spread(scans, r => r.TotalMs),
            server = Spread(scans, r => r.ServerMs),
            steps,
            byPhone = scans
                .GroupBy(r => (Platform: r.Platform ?? "?", Model: r.Model ?? "naməlum", r.OsVersion))
                .Select(g => new
                {
                    platform = g.Key.Platform, model = g.Key.Model, os = g.Key.OsVersion,
                    count = g.Count(),
                    p50 = Percentile(g.Select(r => r.TotalMs), 50),
                    p95 = Percentile(g.Select(r => r.TotalMs), 95),
                    noPhoto = g.Count(r => r.NoPhotoReason is not null),
                })
                .OrderByDescending(p => p.count).Take(25).ToList(),
            byCompany = scans
                .GroupBy(r => r.TenantId)
                .Select(g => new
                {
                    company = names.GetValueOrDefault(g.Key) ?? "—",
                    count = g.Count(),
                    p50 = Percentile(g.Select(r => r.TotalMs), 50),
                    p95 = Percentile(g.Select(r => r.TotalMs), 95),
                    serverP95 = Percentile(g.Select(r => r.ServerMs), 95),
                })
                .OrderByDescending(c => c.count).ToList(),
            byBuild = scans
                .GroupBy(r => r.Build ?? "?")
                .Select(g => new
                {
                    build = g.Key, count = g.Count(), first = g.Min(r => r.ReceivedAtUtc),
                    p50 = Percentile(g.Select(r => r.TotalMs), 50), p95 = Percentile(g.Select(r => r.TotalMs), 95),
                })
                .OrderByDescending(b => b.first).Take(8).ToList(),
            outcomes = scans
                .GroupBy(r => r.Outcome ?? "?")
                .Select(g => new { outcome = g.Key, count = g.Count() })
                .OrderByDescending(o => o.count).Take(15).ToList(),
            noPhoto = scans
                .Where(r => r.NoPhotoReason is not null)
                .GroupBy(r => r.NoPhotoReason!)
                .Select(g => new { reason = g.Key, count = g.Count() })
                .OrderByDescending(n => n.count).ToList(),
            errorList = rows
                .Where(r => r.Kind == "error")
                .GroupBy(r => r.Message ?? "?")
                .Select(g => new
                {
                    message = g.Key, count = g.Count(), last = g.Max(r => r.ReceivedAtUtc),
                    path = g.OrderByDescending(r => r.ReceivedAtUtc).First().Path,
                    build = g.OrderByDescending(r => r.ReceivedAtUtc).First().Build,
                })
                .OrderByDescending(e => e.count).Take(20).ToList(),
        });
    }

    private static readonly string[] StepOrder =
        ["today", "device", "position", "camera", "poster", "preview", "photo", "send", "answer", "card"];

    private static IEnumerable<KeyValuePair<string, int>> ParseSteps(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Nearest-rank percentile; null for no values. Small groups make a P99 noise — the count is beside it.</summary>
    internal static int? Percentile(IEnumerable<int?> values, int p) =>
        Percentile(values.Where(v => v is not null).Select(v => v!.Value), p);

    internal static int? Percentile(IEnumerable<int> values, int p)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0)
            return null;
        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }
}
