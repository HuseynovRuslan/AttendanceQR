using System.Net;
using AttendanceQR.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The payroll export's file name — «…_yekun.xlsx» / «…_filial-baxis-yekun-deyil.xlsx» (ReportsController.PayrollExport,
/// item 4 of 08.12.2026) — must reach the page that downloads it (independent audit 09.12.2026, AUD-04).
///
/// The SPA (bax./cleanfix./ecaf.qrlog.az) calls the API on another origin (api.qrlog.az), so the page reads a response
/// header only if the CORS answer lists it in Access-Control-Expose-Headers; Content-Disposition is not a CORS-safelisted
/// response header. The audit found the policy exposing Server-Timing and Date only: frontend/src/api/admin.ts read null
/// and saved every file as «maas_{from}_{to}.xlsx». A real server on a loopback port with the policy Program.cs runs
/// (SpaCors.Configure — only which origins it allows is Program.cs's own) and a payroll-shaped file answer.
/// </summary>
public class PayrollExportCorsTests
{
    private const string Origin = "https://bax.qrlog.az";
    private const string BranchName = "maas_2026-12-01_2026-12-31_filial-baxis-yekun-deyil.xlsx";

    [Fact]
    public async Task A_cross_origin_page_may_read_the_payroll_file_name()
    {
        await using var app = await StartAsync();

        using var res = await GetAsync(app, "/api/reports/payroll/export");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(Origin, Assert.Single(res.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal(BranchName, res.Content.Headers.ContentDisposition?.FileNameStar);
        var exposed = Exposed(res);
        Assert.Contains("Content-Disposition", exposed, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_headers_exposed_before_are_still_exposed()
    {
        await using var app = await StartAsync();

        using var res = await GetAsync(app, "/api/reports/payroll/export");

        var exposed = Exposed(res);
        Assert.Contains(ServerTiming.Header, exposed, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Date", exposed, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { ServerTiming.Header, "Date", "Content-Disposition" }, SpaCors.ExposedHeaders);
    }

    [Fact]
    public async Task An_origin_the_policy_does_not_allow_is_told_nothing()
    {
        await using var app = await StartAsync();

        using var res = await GetAsync(app, "/api/reports/payroll/export", origin: "https://evil.example");

        Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(res.Headers.Contains("Access-Control-Expose-Headers"));
    }

    private static string[] Exposed(HttpResponseMessage res) =>
        res.Headers.TryGetValues("Access-Control-Expose-Headers", out var values)
            ? values.SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToArray()
            : [];

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        // Program.cs's origin rule for production, without the configured extra origins.
        static bool IsAllowedOrigin(string origin) =>
            Uri.TryCreate(origin, UriKind.Absolute, out var u)
            && u.Scheme == Uri.UriSchemeHttps
            && (u.Host.Equals("qrlog.az", StringComparison.OrdinalIgnoreCase)
                || u.Host.EndsWith(".qrlog.az", StringComparison.OrdinalIgnoreCase));
        builder.Services.AddCors(options => options.AddPolicy("SpaCors", policy => SpaCors.Configure(policy, IsAllowedOrigin)));

        var app = builder.Build();
        app.UseServerTiming();
        app.UseCors("SpaCors");
        // What ReportsController.PayrollExport returns: File(bytes, xlsx, fileName).
        app.MapGet("/api/reports/payroll/export", () => Results.File(
            new byte[] { 1, 2, 3 }, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", BranchName));
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpResponseMessage> GetAsync(WebApplication app, string path, string origin = Origin)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Origin", origin);
        return await client.SendAsync(request);
    }
}
