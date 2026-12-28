using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AttendanceQR.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// An unhandled exception, as the phone's browser receives it (audit 03.12.2026, P1-1).
///
/// A real server on a loopback port, not a mock: the fault was in how Kestrel answers an exception nobody handled —
/// a bare 500 without the response-starting callbacks, and so without the CORS header CorsMiddleware writes in one.
/// A browser shown that cannot read the answer, and the scan screen took the server's 500 for «no network».
/// The same pipeline order as Program.cs: ServerTiming, ServerErrors, then CORS.
/// </summary>
public class ServerErrorCorsTests
{
    private const string Origin = "https://app.qrlog.az";

    [Fact]
    public async Task An_exception_answers_a_500_the_page_is_allowed_to_read()
    {
        await using var app = await StartAsync(handled: true);

        using var res = await PostAsync(app, "/api/boom");

        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        Assert.Equal(Origin, Assert.Single(res.Headers.GetValues("Access-Control-Allow-Origin")));
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ServerError", body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("traceId").GetString()));
    }

    // The control — what the phone was given before. If this ever passes with the header present, Kestrel changed and
    // the comment in ServerErrors is out of date, not the fix.
    [Fact]
    public async Task Left_to_Kestrel_the_same_500_carries_no_cors_header()
    {
        await using var app = await StartAsync(handled: false);

        using var res = await PostAsync(app, "/api/boom");

        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task An_ordinary_answer_says_how_long_the_server_took_and_lets_the_page_read_it()
    {
        await using var app = await StartAsync(handled: true);

        using var res = await PostAsync(app, "/api/ok");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var timing = Assert.Single(res.Headers.GetValues(ServerTiming.Header));
        Assert.Matches(@"^app;dur=\d+\.\d$", timing);
        Assert.Contains(ServerTiming.Header, string.Join(",", res.Headers.GetValues("Access-Control-Expose-Headers")));
    }

    [Fact]
    public async Task The_500_says_how_long_too()
    {
        await using var app = await StartAsync(handled: true);

        using var res = await PostAsync(app, "/api/boom");

        Assert.Matches(@"^app;dur=\d+\.\d$", Assert.Single(res.Headers.GetValues(ServerTiming.Header)));
    }

    // 26.12.2026 (ScanConnectionGuard): how a failed scan leaves the server. One that found no free database connection
    // is «busy», a 503 — the phone keeps the tap and sends it again. Since Mərhələ 3 a scan whose connection went before
    // it committed anything is answered «busy» by the scan itself (AttendanceController), so it reaches ServerErrors no
    // more; the guard's refusal, should one ever get here, is a 500 like any other failure. And the scan's own 503 —
    // never an exception — still carries the CORS header, or the phone would take it for «no network» as it once took
    // the bare 500, and the tap would be kept, but as an offline one.
    [Theory]
    [InlineData("pool", HttpStatusCode.ServiceUnavailable, "ScanBusy")]
    [InlineData("guard", HttpStatusCode.InternalServerError, "ServerError")]
    [InlineData("busy", HttpStatusCode.ServiceUnavailable, "ScanBusy")]
    public async Task A_failed_scan_is_answered_by_what_it_failed_on(string failedOn, HttpStatusCode status, string error)
    {
        await using var app = await StartAsync(handled: true);

        using var res = await PostAsync(app, "/api/attendance/scan?on=" + failedOn);

        Assert.Equal(status, res.StatusCode);
        Assert.Equal(Origin, Assert.Single(res.Headers.GetValues("Access-Control-Allow-Origin")));
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(error, body.GetProperty("error").GetString());
    }

    /// <summary>A scan's failure as it reaches ServerErrors: an exhausted pool wrapped as EF Core's execution strategy
    /// wraps it, or the guard's refusal.</summary>
    private static Exception ScanFailure(string? failedOn) => failedOn == "pool"
        ? new InvalidOperationException("An exception has been raised that is likely due to a transient failure.",
            new NpgsqlException(
                "The connection pool has been exhausted, either raise 'Max Pool Size' (currently 50) or 'Timeout' (currently 15 seconds) in your connection string.",
                new TimeoutException()))
        : new ScanTransactionLostException();

    private static async Task<WebApplication> StartAsync(bool handled)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddCors(o => o.AddPolicy("spa", p => p
            .SetIsOriginAllowed(origin => origin == Origin).AllowAnyHeader().AllowAnyMethod()
            .WithExposedHeaders(ServerTiming.Header)));

        var app = builder.Build();
        app.UseServerTiming();
        if (handled) app.UseJsonServerErrors();
        app.UseCors("spa");
        app.MapPost("/api/boom", (Func<IResult>)(() => throw new InvalidOperationException("a bug")));
        app.MapPost("/api/ok", () => Results.Ok(new { ok = true }));
        // on=busy: the answer the scan gives itself — AttendanceController's StatusCode(503, new { error = "ScanBusy" }).
        app.MapPost("/api/attendance/scan", (Func<HttpRequest, IResult>)(request => request.Query["on"] == "busy"
            ? Results.Json(new { error = "ScanBusy" }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : throw ScanFailure(request.Query["on"])));
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpResponseMessage> PostAsync(WebApplication app, string path)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Origin", Origin);
        return await client.SendAsync(request);
    }
}
