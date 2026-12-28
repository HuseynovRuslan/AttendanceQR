using System.Diagnostics;

namespace AttendanceQR.Api;

/// <summary>
/// What an unhandled exception becomes on the wire: 500 with <c>{ error: "ServerError" }</c> — and, the reason this
/// exists, WITH the CORS headers.
///
/// Audit 03.12.2026, P1-1. With no handler of its own the app left the exception to Kestrel, which answers a bare 500
/// and skips the response-starting callbacks — the very ones CorsMiddleware writes Access-Control-Allow-Origin in. The
/// browser then will not let app.qrlog.az see the answer at all, and fetch rejects exactly as it does with no network:
/// the scan screen kept the tap «on the phone», and the queue retried, every minute and ahead of everybody else's, a
/// scan the server could never take. Answered here, the response goes out the ordinary way: CorsMiddleware's callback
/// runs, the phone sees a 500, and it can say what happened.
///
/// The exception itself is logged by the handler middleware («An unhandled exception has occurred while executing the
/// request»). The trace id goes back in the body so a phone's report can be matched to that line.
/// </summary>
public static class ServerErrors
{
    public const string Code = "ServerError";

    /// <summary>Outermost, before UseCors: an exception from any middleware after it — the tenant check, the PIN gate
    /// — gets the same readable answer as one from a controller.</summary>
    public static IApplicationBuilder UseJsonServerErrors(this IApplicationBuilder app) =>
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandler = async context =>
            {
                // A scan that found no free database connection before it reached its controller — the sign-in check
                // reads the account on every request — is «busy», as the scan itself answers it (Faza 1.1, DbWaits): the
                // phone keeps the tap and sends it again with the same id, where a 500 would have set it aside.
                var error = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
                if (DbWaits.IsPoolExhausted(error) && HttpMethods.IsPost(context.Request.Method)
                    && context.Request.Path.StartsWithSegments("/api/attendance/scan"))
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await context.Response.WriteAsJsonAsync(new { error = "ScanBusy" });
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = Code,
                    traceId = TraceId(context),
                });
            },
        });

    /// <summary>The request's trace id, as a 500 answer carries it — and the scan's SCAN … log lines (ScanUnitOfWork),
    /// so a phone's report can be matched to them.</summary>
    public static string TraceId(HttpContext context) => Activity.Current?.Id ?? context.TraceIdentifier;
}
