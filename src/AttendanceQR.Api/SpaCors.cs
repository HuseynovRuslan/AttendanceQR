using Microsoft.AspNetCore.Cors.Infrastructure;

namespace AttendanceQR.Api;

/// <summary>
/// The SPA's CORS policy (Program.cs, «SpaCors»), apart from which origins it allows — that stays in Program.cs, with the
/// configuration it reads. Here so a test can build the very policy the API runs and ask a real server what a
/// cross-origin page is allowed to read.
///
/// The SPA (bax./cleanfix./ecaf.qrlog.az) calls the API on another origin (api.qrlog.az), and a page on another origin
/// reads only the response headers it is told it may (Access-Control-Expose-Headers); everything outside the
/// CORS-safelisted few comes back as null to the page's JavaScript.
/// </summary>
public static class SpaCors
{
    /// <summary>The response headers a cross-origin page may read.</summary>
    public static readonly string[] ExposedHeaders =
    [
        // The phone reads this one to tell the server's time from the line's (see ServerTiming).
        ServerTiming.Header,
        // SEC-003: the server's own clock, which the phone keeps (lib/serverClock.ts) and sends with a queued scan — a
        // scan timed before a server time the phone had already seen was taken on a clock moved back.
        "Date",
        // The payroll export's file name — «…_yekun.xlsx» on the company-level «Hamısı», «…_filial-baxis-yekun-deyil.xlsx»
        // on a branch view (item 4 of 08.12.2026). The page names the download from it (api/admin.ts,
        // downloadPayrollExcel); not exposed, it read null and every file was saved as a plain «maas_{from}_{to}.xlsx»
        // (independent audit 09.12.2026, AUD-04).
        "Content-Disposition",
    ];

    /// <summary>The policy, given the rule for which origins it allows.</summary>
    public static CorsPolicyBuilder Configure(CorsPolicyBuilder policy, Func<string, bool> isAllowedOrigin) =>
        policy.SetIsOriginAllowed(isAllowedOrigin).AllowAnyHeader().AllowAnyMethod()
            .WithExposedHeaders(ExposedHeaders)
            // Before every signed-in call the browser asks whether it may (OPTIONS) — one more round trip. Told
            // nothing, it forgets the answer after five seconds and asks again, which a weak line feels on every
            // call. Chrome keeps it for two hours at most, Safari for ten minutes.
            .SetPreflightMaxAge(TimeSpan.FromHours(2));
}
