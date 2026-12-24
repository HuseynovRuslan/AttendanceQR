using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using AttendanceQR.Api;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// The two leave desks behind a real web server (Kestrel on a loopback port), so a request goes the whole way a client's
/// does: HTTP, routing, authorisation by role, MVC's JSON input formatter and model binding with the API's JSON settings,
/// [ApiController]'s automatic 400, the action, and the response as MVC writes it. What is not the production pipeline is
/// around that: who is calling and which company it is come from two test headers instead of a token and a host name.
///
/// The MVC registration is Program.cs's, line for line (<see cref="ProgramJson"/>, pinned by a test against the file):
/// the field-limit filter and the enum converter on every enum. Only these two controllers are served.
/// </summary>
internal sealed class LeaveHttpHost : IAsyncDisposable
{
    public const string UserHeader = "X-Test-User";
    public const string RoleHeader = "X-Test-Role";
    public const string TenantHeader = "X-Test-Tenant";

    /// <summary>Program.cs's MVC setup, as text — what <see cref="StartAsync"/> registers, and what the pin compares.</summary>
    public const string ProgramJson =
        ".AddControllers(options => options.Filters.Add<FieldLimitFilter>())"
        + ".AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));";

    private readonly WebApplication _app;

    private LeaveHttpHost(WebApplication app, HttpClient client)
    {
        _app = app;
        Client = client;
    }

    public HttpClient Client { get; }

    /// <summary>Starts the server. <paramref name="context"/> gives the request's database for the company it names.</summary>
    public static async Task<LeaveHttpHost> StartAsync(
        Func<Guid, AppDbContext> context, IDailySummaryService summaries, AppOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped(sp =>
            context(Guid.Parse(sp.GetRequiredService<IHttpContextAccessor>().HttpContext!.Request.Headers[TenantHeader]!)));
        builder.Services.AddSingleton(summaries);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IPasswordHasher, Hasher>();
        builder.Services.AddAuthentication(HeaderUser.Name)
            .AddScheme<AuthenticationSchemeOptions, HeaderUser>(HeaderUser.Name, null);
        builder.Services.AddAuthorization();

        builder.Services
            .AddControllers(options => options.Filters.Add<FieldLimitFilter>())
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(AdminLeaveController).Assembly));
                foreach (var provider in parts.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                    parts.FeatureProviders.Remove(provider);
                parts.FeatureProviders.Add(new OnlyTheLeaveDesks());
            });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new LeaveHttpHost(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    /// <summary>A POST with <paramref name="json"/> as the body, exactly as written, as <paramref name="who"/>.</summary>
    public async Task<Answer> PostAsync(string path, string json, Guid who, EmployeeRole role, Guid tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(UserHeader, who.ToString());
        request.Headers.Add(RoleHeader, role.ToString());
        request.Headers.Add(TenantHeader, tenant.ToString());
        using var response = await Client.SendAsync(request);
        return new Answer((int)response.StatusCode, response.Content.Headers.ContentType, await response.Content.ReadAsStringAsync());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>What came back: the status, the content type and the body as the client received it.</summary>
    internal sealed record Answer(int Status, MediaTypeHeaderValue? ContentType, string Body);

    private sealed class OnlyTheLeaveDesks : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) =>
            typeInfo.AsType() == typeof(AdminLeaveController) || typeInfo.AsType() == typeof(ManagerController);
    }

    /// <summary>The caller from the test headers, with the claim names the API's tokens use ("sub", "role").</summary>
    private sealed class HeaderUser(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "test-headers";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out var user) || !Request.Headers.TryGetValue(RoleHeader, out var role))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity(
                [new Claim("sub", user.ToString()), new Claim("role", role.ToString())], Name, "sub", "role");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name)));
        }
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }
}
