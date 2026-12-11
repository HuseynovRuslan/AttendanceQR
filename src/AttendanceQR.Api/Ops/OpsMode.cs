using AttendanceQR.Api.DailyReport;
using AttendanceQR.Application.Common;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Ops;

/// <summary>
/// <c>dotnet AttendanceQR.Api.dll ops &lt;command&gt; …</c> — server-side commands of the break-glass path (B1.1), run as
/// root inside the backend container:
///
///     docker compose -f docker-compose.prod.yml exec -T backend dotnet AttendanceQR.Api.dll ops operator-unlock …
///
/// Program.cs hands over before anything of the web host exists (B1.1 review, R-13): no WebApplication, so no HTTP
/// server, no migrations, no background jobs, no start-up seeding — one short process that reads its arguments strictly,
/// does one thing to the database the backend uses, and exits. It takes the container's own configuration (appsettings
/// and the environment compose passes: the connection string, the security bot), never configuration from the command
/// line. Normally run through ops/operator-unlock.sh, which asks for the reason and a confirmation and writes syslog.
/// </summary>
public static class OpsMode
{
    /// <summary>Is this process an ops command rather than the web app?</summary>
    public static bool Requested(string[] args) => args.Length > 0 && args[0] == "ops";

    /// <summary>The entry point Program.cs calls. Returns the process exit code (<see cref="OpsExit"/>).</summary>
    public static Task<int> RunAsync(string[] args) =>
        RunAsync(args, Configuration(), Console.In, Console.Out, Console.Error, CancellationToken.None);

    /// <summary>appsettings.json (+ the environment's file) and the environment variables — what the web host reads, minus
    /// the command line, which is the ops command's own and never configuration.</summary>
    internal static IConfiguration Configuration()
    {
        var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                          ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                          ?? "Production";
        return new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{environment}.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
    }

    internal static async Task<int> RunAsync(string[] args, IConfiguration configuration, TextReader input,
        TextWriter output, TextWriter errors, CancellationToken ct)
    {
        if (!OpsArguments.TryParse(args, out var parsed, out var error))
        {
            errors.WriteLine($"REFUSED: {error}");
            errors.WriteLine(OpsArguments.UsageText);
            return OpsExit.Usage;
        }

        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.WriteLine("FAILED: ConnectionStrings:DefaultConnection is not set — run this inside the backend container");
            return OpsExit.Failed;
        }

        var unlock = configuration.GetSection(OperatorUnlockOptions.SectionName).Get<OperatorUnlockOptions>()
                     ?? new OperatorUnlockOptions();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var env = new OpsEnvironment
        {
            CreateDb = tenant => new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, tenant),
            App = configuration.GetSection(AppOptions.SectionName).Get<AppOptions>() ?? new AppOptions(),
            Unlock = unlock,
            Sender = new TelegramUnlockSender(TelegramClient.ForBot(new OneClient(http), unlock.TelegramBotToken)),
            Input = input,
            Output = output,
            Errors = errors,
        };

        try
        {
            return await new OpsRunner(env).RunAsync(parsed!, ct);
        }
        catch (Exception ex)
        {
            // The type and the message only: no stack, and nothing this process holds that is secret is in either.
            errors.WriteLine($"FAILED: {ex.GetType().Name}: {ex.Message}");
            return OpsExit.Failed;
        }
    }

    // TelegramClient asks a factory for its HttpClient; ops mode has no DI container, and one client is all it needs.
    private sealed class OneClient(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
