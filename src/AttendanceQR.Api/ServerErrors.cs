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
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = Code,
                    traceId = Activity.Current?.Id ?? context.TraceIdentifier,
                });
            },
        });
}
