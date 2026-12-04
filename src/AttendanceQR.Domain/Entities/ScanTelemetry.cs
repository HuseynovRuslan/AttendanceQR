namespace AttendanceQR.Domain.Entities;

/// <summary>
/// How one scan went on the phone that made it — or one error the app ran into — sent by the phone afterwards.
///
/// Audit 03.12.2026, P1-5: «Production-da ölçmə yoxdur». The empty scan screen of 25.08–03.12 showed in no number for a
/// hundred days, because nothing on a real phone was ever measured except by hand, on one phone, on request. The owner's
/// answer (04.12.2026): «Bəli, adsız». So a row says which phone, which build, which line and how long each step took —
/// and NOT who: no employee id, no name, no coordinates, no photo. The company is kept (every row here belongs to one),
/// so a slow branch network shows up as that company's. Kept 90 days (DataRetentionJob), then deleted.
/// </summary>
public class ScanTelemetry : ITenantScoped
{
    public ScanTelemetry()
    {
        Id = Guid.NewGuid();
        ReceivedAtUtc = DateTime.UtcNow;
    }

    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public DateTime ReceivedAtUtc { get; set; }

    /// <summary>"scan" — one scan's timings; "error" — something the app threw.</summary>
    public string Kind { get; set; } = "scan";

    /// <summary>The app build that sent it (the web bundle's build id).</summary>
    public string? Build { get; set; }

    /// <summary>"android-app" (the Capacitor app), "android", "ios", "other".</summary>
    public string? Platform { get; set; }

    /// <summary>The phone's model as the browser tells it (Chrome's client hints), when it does.</summary>
    public string? Model { get; set; }

    public string? OsVersion { get; set; }

    /// <summary>navigator.deviceMemory — rounded gigabytes, the browser's own coarse figure.</summary>
    public double? MemoryGb { get; set; }

    /// <summary>What the phone says about its line: «wifi · 4g · rtt 150».</summary>
    public string? Network { get; set; }

    /// <summary>How the scan ended: the server's action or error code, «queued», «HTTP 500» …</summary>
    public string? Outcome { get; set; }

    /// <summary>From the poster read (or the tap, without a poster) to the result on screen.</summary>
    public int? TotalMs { get; set; }

    /// <summary>The server's own time for the scan request (its Server-Timing header).</summary>
    public int? ServerMs { get; set; }

    /// <summary>The step timings as JSON — today, device, position, camera, preview, photo, send, answer.</summary>
    public string? Steps { get; set; }

    /// <summary>What shaped the scan: «earlyCamera,intro,unrefined,lite» …</summary>
    public string? Flags { get; set; }

    /// <summary>A check-in that wanted a photo and went without one: why («busy», «denied», «left» …).</summary>
    public string? NoPhotoReason { get; set; }

    /// <summary>For an error: its message, the top of its stack, and the screen it happened on (no query string).</summary>
    public string? Message { get; set; }

    public string? Stack { get; set; }

    public string? Path { get; set; }
}
