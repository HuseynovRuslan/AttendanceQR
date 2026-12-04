using System.Diagnostics;
using System.Globalization;

namespace AttendanceQR.Api;

/// <summary>
/// <c>Server-Timing: app;dur=12.3</c> on every response — how long this server took, as the server saw it.
///
/// Audit 03.12.2026, P1-5: «API gecikməsi — serverdə yoxdur». A slow scan on a phone was one number, and nobody could
/// say whether the line or the server spent it. With this the phone can: the scan screen's timing report and the scan
/// telemetry subtract it from what the phone waited. The header is exposed to app.qrlog.az through the CORS policy
/// (WithExposedHeaders) — a cross-origin page cannot read a response header otherwise.
///
/// Measured until the response starts, which for this API's JSON answers is the whole of the work.
/// </summary>
public static class ServerTiming
{
    public const string Header = "Server-Timing";

    public static IApplicationBuilder UseServerTiming(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var started = Stopwatch.GetTimestamp();
            context.Response.OnStarting(() =>
            {
                var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                context.Response.Headers[Header] = string.Create(CultureInfo.InvariantCulture, $"app;dur={ms:0.0}");
                return Task.CompletedTask;
            });
            await next();
        });
}
