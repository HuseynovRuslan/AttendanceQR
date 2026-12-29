using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using AttendanceQR.Api;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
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

namespace AttendanceQR.Application.Tests.Hr;

/// <summary>
/// The HR desk behind a real web server (Kestrel on a loopback port), as LeaveHttpHost does for the leave desks: HTTP,
/// routing, authorisation by role, the company's HR switch (RequireFeature, reading the company's row on every request),
/// MVC's JSON input formatter and model binding with the API's JSON settings (LeaveHttpHost.ProgramJson), [ApiController]'s
/// automatic 400, the action, and the response as MVC writes it. Who is calling and which company it is come from test
/// headers instead of a token and a host name. Only <see cref="AdminHrController"/> is served.
/// </summary>
internal sealed class HrHttpHost : IAsyncDisposable
{
    public const string UserHeader = "X-Test-User";
    public const string RoleHeader = "X-Test-Role";
    public const string TenantHeader = "X-Test-Tenant";

    private readonly WebApplication _app;

    private HrHttpHost(WebApplication app, HttpClient client)
    {
        _app = app;
        Client = client;
    }

    public HttpClient Client { get; }

    public static async Task<HrHttpHost> StartAsync(HrWorld world)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.AddHttpContextAccessor();
        // The company the request names — resolved, as the token's «tid» resolves it; none named, none resolved.
        builder.Services.AddScoped<ITenantContext>(sp =>
        {
            var tenant = new TenantContext();
            if (Guid.TryParse(sp.GetRequiredService<IHttpContextAccessor>().HttpContext!.Request.Headers[TenantHeader], out var id))
                tenant.Resolve(id);
            return tenant;
        });
        builder.Services.AddScoped(sp => world.Context(sp.GetRequiredService<ITenantContext>().TenantId));
        builder.Services.AddSingleton(world.Options);
        builder.Services.AddSingleton<TimeProvider>(new HrWorld.Clock(HrWorld.Now));
        builder.Services.AddAuthentication(HeaderUser.Name)
            .AddScheme<AuthenticationSchemeOptions, HeaderUser>(HeaderUser.Name, null);
        builder.Services.AddAuthorization();

        builder.Services
            .AddControllers(options => options.Filters.Add<FieldLimitFilter>())
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(AdminHrController).Assembly));
                foreach (var provider in parts.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                    parts.FeatureProviders.Remove(provider);
                parts.FeatureProviders.Add(new OnlyTheHrDesk());
            });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new HrHttpHost(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    /// <summary>A request as <paramref name="who"/> in <paramref name="tenant"/>; no <paramref name="who"/>, nobody signed
    /// in. <paramref name="json"/>, when given, is the body exactly as written.</summary>
    public async Task<Answer> SendAsync(
        HttpMethod method, string path, Guid? who, EmployeeRole role, Guid tenant, string? json = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (json is not null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (who is Guid id)
        {
            request.Headers.Add(UserHeader, id.ToString());
            request.Headers.Add(RoleHeader, role.ToString());
        }
        request.Headers.Add(TenantHeader, tenant.ToString());
        using var response = await Client.SendAsync(request);
        return new Answer((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>What came back: the status and the body as the client received it.</summary>
    internal sealed record Answer(int Status, string Body);

    private sealed class OnlyTheHrDesk : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == typeof(AdminHrController);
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
}
