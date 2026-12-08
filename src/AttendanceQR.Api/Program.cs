using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using Amazon.Rekognition;
using Amazon.Runtime;
using Amazon.S3;
using AttendanceQR.Api;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services.Access;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

// `dotnet AttendanceQR.Api.dll ops <command> …` — the break-glass server commands (B1.1, Ops/OpsMode.cs). Handled before
// anything of the web host exists: no HTTP server, no migrations, no background jobs. Keep this first.
if (AttendanceQR.Api.Ops.OpsMode.Requested(args))
{
    Environment.ExitCode = await AttendanceQR.Api.Ops.OpsMode.RunAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// The largest body any endpoint takes. Kestrel's own default is 30 MB, and every JSON body is read whole into memory
// before the action ever sees it — a photo endpoint checks «2 MB at most» only after the 30 MB string exists (audit
// 03.12.2026, P2-6). The two file uploads keep their own, smaller, limits (ParseXlsx, the equipment import); the scan
// has its own too. Nothing the app sends comes near this: a selfie is 40–100 KB.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 10 * 1024 * 1024);

// EF Core / PostgreSQL. Connection string comes from appsettings.json. The pool is capped BELOW
// Postgres max_connections (100 on the default image): Npgsql's own default is also 100, so one
// saturated backend would consume every server slot and leave nothing for psql, backups or a second
// instance. 50 concurrent connections is far beyond the request concurrency this app sees; excess
// requests briefly queue for a pooled connection instead of crashing into the server limit.
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (!string.IsNullOrEmpty(connectionString)
    && !connectionString.Contains("Maximum Pool Size", StringComparison.OrdinalIgnoreCase))
    connectionString += ";Maximum Pool Size=50";
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

// Options binding.
builder.Services.Configure<QrTokenOptions>(
    builder.Configuration.GetSection(QrTokenOptions.SectionName));
builder.Services.Configure<JwtOptions>(
    builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.Configure<InvitationOptions>(
    builder.Configuration.GetSection(InvitationOptions.SectionName));
builder.Services.Configure<MinioOptions>(
    builder.Configuration.GetSection(MinioOptions.SectionName));
builder.Services.Configure<RekognitionOptions>(
    builder.Configuration.GetSection(RekognitionOptions.SectionName));

// The wall clock, so a test can pin it. TimeProvider.System reads exactly what DateTime.UtcNow does,
// so nothing about how the app behaves changes — this only makes the clock an argument instead of an
// ambient read. AttendanceController takes it optionally and falls back to TimeProvider.System, but
// the registration is here so the container answers rather than the fallback: an app that resolves a
// clock explicitly cannot be left wondering which one a controller got.
builder.Services.AddSingleton(TimeProvider.System);

// Security services.
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IQrTokenService, QrTokenService>();
// No INonceStore: a single-use QR nonce was removed on purpose and must never come back. The QR
// lives on a PRINTED POSTER, so "one scan per token" would mean one person per TTL window could
// check in. The registration outlived its consumers and made the (false) README claim of replay
// protection look implemented — see CLAUDE.md.
builder.Services.AddSingleton<ILoginLockoutStore, MemoryCacheLoginLockoutStore>();
builder.Services.AddSingleton<IPasswordHasher, PasswordHasher>();
builder.Services.AddSingleton<IJwtService, JwtService>();

// Multi-tenancy: the current request's tenant, resolved from the JWT (OnTokenValidated) or the
// request Origin (middleware below). Scoped so the DbContext can read it per request for its query
// filter + insert stamping.
builder.Services.AddScoped<ITenantContext, TenantContext>();

// Business services (use the scoped DbContext, so they are scoped too).
builder.Services.AddScoped<IDeviceChangeService, DeviceChangeService>();
builder.Services.AddScoped<IAttendanceQueryService, AttendanceQueryService>();

// Photo-audit object storage (MinIO via the S3 SDK). The S3 client is a singleton pointed at the
// MinIO endpoint; path-style addressing is required for MinIO. When Storage:Minio:Endpoint is empty
// (e.g. local dev without MinIO) we still register a client so DI resolves — it simply targets a
// placeholder region and is never called (uploads are best-effort and the cleanup job stays idle).
builder.Services.AddSingleton<IAmazonS3>(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MinioOptions>>().Value;
    var config = new AmazonS3Config
    {
        ForcePathStyle = true,
        // AWS SDK v4 adds a streaming CRC "trailer" checksum by default, which S3-compatible stores
        // (Cloudflare R2, MinIO, B2) reject ("STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER not
        // implemented"). Only compute/validate checksums when the operation actually requires them.
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        // The selfie upload currently runs INSIDE the scan request, and the SDK default is 100s x
        // several retries — an R2 slowdown at shift start would hang every check-in for minutes
        // after the attendance row is already committed. 10s x 2 attempts bounds the worst case at
        // ~20s; a photo that can't make it in that time is dropped, never the scan.
        Timeout = TimeSpan.FromSeconds(10),
        MaxErrorRetry = 1,
    };
    if (!string.IsNullOrWhiteSpace(opts.Endpoint))
    {
        config.ServiceURL = $"{(opts.UseSsl ? "https" : "http")}://{opts.Endpoint}";
        // SigV4 signing region for the custom endpoint. R2 requires "auto"; MinIO ignores it.
        if (!string.IsNullOrWhiteSpace(opts.Region))
            config.AuthenticationRegion = opts.Region;
    }
    else
    {
        config.RegionEndpoint = Amazon.RegionEndpoint.USEast1; // placeholder so the client constructs; unused
    }
    return new AmazonS3Client(new BasicAWSCredentials(opts.AccessKey, opts.SecretKey), config);
});
builder.Services.AddScoped<IPhotoStorageService, MinioPhotoStorageService>();

// Face audit (AWS Rekognition). Graceful: with no AWS keys the service reports Enabled=false and the
// worker does nothing (records stay NotChecked) — so this can ship "off" and be enabled via env vars.
builder.Services.AddSingleton<IAmazonRekognition>(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RekognitionOptions>>().Value;
    var region = Amazon.RegionEndpoint.GetBySystemName(string.IsNullOrWhiteSpace(opts.Region) ? "us-east-1" : opts.Region);
    var creds = new BasicAWSCredentials(
        string.IsNullOrWhiteSpace(opts.AccessKey) ? "unset" : opts.AccessKey,
        string.IsNullOrWhiteSpace(opts.SecretKey) ? "unset" : opts.SecretKey);
    // A bounded call and one retry (Faza 1.1): face matching is advisory and must never hold a scan or a worker up.
    return new AmazonRekognitionClient(creds, new AmazonRekognitionConfig
    {
        RegionEndpoint = region,
        Timeout = TimeSpan.FromSeconds(Math.Clamp(opts.TimeoutSeconds, 1, 30)),
        MaxErrorRetry = Math.Clamp(opts.MaxErrorRetry, 0, 3),
    });
});
// What AWS has been doing, shared by every request and the worker: an outage pauses the calls (FaceMatchCircuit).
builder.Services.AddSingleton<FaceMatchCircuit>();
builder.Services.AddScoped<IFaceMatchService, RekognitionFaceMatchService>();
builder.Services.AddSingleton<IFaceMatchQueue, FaceMatchQueue>();
// Check-in selfies upload out-of-band (bounded queue + worker) — a scan response never waits on R2.
builder.Services.AddSingleton<IPhotoUploadQueue, PhotoUploadQueue>();
builder.Services.AddHostedService<PhotoUploadWorker>();
// Announcement push fan-out out-of-band + the sweep that sends SCHEDULED announcements' pushes.
builder.Services.AddSingleton<IAnnouncementPushQueue, AnnouncementPushQueue>();
builder.Services.AddHostedService<AnnouncementPushWorker>();
// Pushes a branch's managers about a person stuck at the poster, or a new-phone request — off the
// scan path, which never waits on a notification (see StaffAlerts).
builder.Services.AddSingleton<IStaffAlertQueue, StaffAlertQueue>();
builder.Services.AddHostedService<StaffAlertWorker>();

// App options (time zone for shift/UTC math). Registered as a plain singleton so the
// Application/Infrastructure layers don't need an Options package reference.
var appOptions = builder.Configuration.GetSection(AppOptions.SectionName).Get<AppOptions>() ?? new AppOptions();
builder.Services.AddSingleton(appOptions);
// The operator's break-glass code at the console sign-in (B1.1). Off unless OperatorUnlock__Enabled — compose says "false".
builder.Services.AddSingleton(builder.Configuration.GetSection(OperatorUnlockOptions.SectionName).Get<OperatorUnlockOptions>()
                              ?? new OperatorUnlockOptions());

// Same reason — DeviceChangeService (Infrastructure) needs these without an Options dependency.
var deviceBindingOptions = builder.Configuration.GetSection(DeviceBindingOptions.SectionName)
    .Get<DeviceBindingOptions>() ?? new DeviceBindingOptions();
builder.Services.AddSingleton(deviceBindingOptions);

// Reporting: summary generation + query are scoped (DbContext); the Excel writer is stateless.
builder.Services.AddScoped<IDailySummaryService, DailySummaryService>();
builder.Services.AddScoped<IReportQueryService, ReportQueryService>();
builder.Services.AddSingleton<IExcelReportExporter, ExcelReportExporter>();

// AI Köməkçi — the employee support chat. Options as a plain singleton (same reason as AppOptions);
// the LLM client gets its own HttpClient with a generous timeout, because a chat completion is slow
// by web-request standards and the default 100s is fine but explicit is better. With no API key the
// controller answers 503 and nothing else in the app notices.
var assistantOptions = builder.Configuration.GetSection(AssistantOptions.SectionName).Get<AssistantOptions>() ?? new AssistantOptions();
builder.Services.AddSingleton(assistantOptions);
builder.Services.AddHttpClient("assistant-llm", c => c.Timeout = TimeSpan.FromSeconds(90));
builder.Services.AddSingleton<IAssistantLlm>(sp => new OpenAiAssistantLlm(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("assistant-llm"), assistantOptions));
builder.Services.AddScoped(sp => new AssistantDataService(
    sp.GetRequiredService<AppDbContext>(), TimeZoneInfo.FindSystemTimeZoneById(appOptions.TimeZone)));

// Nightly summary job (~00:30 local) + startup gap-fill.
builder.Services.AddHostedService<DailySummaryJob>();
// A past day a late scan landed on gets its stored summary rebuilt — see ISummaryRebuildQueue.
builder.Services.AddSingleton<ISummaryRebuildQueue, SummaryRebuildQueue>();
builder.Services.AddHostedService<SummaryRebuildWorker>();

// Nightly photo-retention job (~01:00 local): prunes check-in selfies older than RetentionDays.
builder.Services.AddHostedService<PhotoCleanupJob>();

// Nightly ledger retention (01:30): ProcessedScans / EmployeeNotifications / AuditLogs would
// otherwise grow ~5M rows/year at 2000 employees with no reader needing more than a year back.
builder.Services.AddHostedService<DataRetentionJob>();

// Background face-match worker — drains the queue enqueued by check-ins / admin re-check.
builder.Services.AddHostedService<FaceMatchWorker>();

// Web Push (VAPID). Empty keys = push is off: the sender no-ops and the reminder job stays idle, so
// the app runs unchanged without it. Registered as a plain singleton for the same reason as the
// options above — Infrastructure takes them without an IOptions dependency.
var voteOptions = builder.Configuration.GetSection(VoteOptions.SectionName).Get<VoteOptions>() ?? new VoteOptions();
builder.Services.AddSingleton(voteOptions);
// Per-tenant ballot settings (admin-editable), falling back to the options above.

var pushOptions = builder.Configuration.GetSection(PushOptions.SectionName).Get<PushOptions>() ?? new PushOptions();
builder.Services.AddSingleton(pushOptions);
builder.Services.AddSingleton<IPushSender, WebPushSender>();

// Outgoing e-mail (SMTP) — today only the operator console's login invitation for a new company. Empty
// host/sender = off: nothing is sent, and the console shows the invitation for the operator to hand over.
var emailOptions = builder.Configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>() ?? new EmailOptions();
builder.Services.AddSingleton(emailOptions);
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();

// FCM (native app push). The service-account JSON is multi-line, so it arrives base64-encoded in the
// environment (Fcm:ServiceAccountBase64) and is decoded here; unset = FCM off, Web Push carries on.
var fcmOptions = builder.Configuration.GetSection(FcmOptions.SectionName).Get<FcmOptions>() ?? new FcmOptions();
var fcmSaB64 = builder.Configuration["Fcm:ServiceAccountBase64"];
if (!string.IsNullOrWhiteSpace(fcmSaB64) && string.IsNullOrWhiteSpace(fcmOptions.ServiceAccountJson))
{
    try { fcmOptions.ServiceAccountJson = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(fcmSaB64.Trim())); }
    catch (FormatException) { /* leave empty → FCM stays off rather than crashing the app */ }
}
builder.Services.AddSingleton(fcmOptions);
builder.Services.AddSingleton<IFcmSender, FirebaseFcmSender>();

// Scoped: fans a notification out over an employee's subscriptions (needs the DbContext).
builder.Services.AddScoped<IPushNotifier, PushNotifier>();
// Once at startup: binds subscriptions registered before they followed the session. See PushSessionBinding.
builder.Services.AddHostedService<PushSubscriptionAdoption>();
builder.Services.AddScoped<IVoteAnnouncer, VoteAnnouncer>();

// Pushes "you forgot to check out" once a shift has been over for a while — the only reminder that
// reaches someone who already left. Never auto-closes anything.
builder.Services.AddHostedService<ReminderJob>();

// Presence checks («Mövcudluq yoxlaması»): for the few people a manager switched them on for, plans up to two
// random «where are you» questions on each open day, sends them, and closes the unanswered ones. The plan is
// in the PresenceChecks table, so a restart loses nothing. See PresenceCheck.
builder.Services.AddHostedService<PresenceCheckWorker>();

// Closes the "Ayın işçisi" ballot once a month ends: decides each branch winner and announces it.
builder.Services.AddHostedService<MonthlyWinnerJob>();

// Change requests and approval areas (docs/tesdiq-sistemi-faza1.md). Off unless Approvals__Enabled is true in the
// environment, and production's compose file sets false: while it is off, nothing reads the new tables and every
// branch works as before. On, the flow still runs only in the areas switched on one by one.
var approvalOptions = builder.Configuration.GetSection(AttendanceQR.Api.Approvals.ApprovalOptions.SectionName)
    .Get<AttendanceQR.Api.Approvals.ApprovalOptions>() ?? new AttendanceQR.Api.Approvals.ApprovalOptions();
builder.Services.AddSingleton(approvalOptions);
builder.Services.AddScoped<AttendanceQR.Api.Approvals.ChangeRequestDesk>();
builder.Services.AddScoped<AttendanceQR.Api.Approvals.ApprovalAreaDesk>();
// Tells the approvers about a new request at once, and once a day about those waiting more than 24 hours. It
// works from columns on the request, so a failed push never touches the request itself.
builder.Services.AddHostedService<ApprovalNotifyWorker>();

// Daily management report on Telegram (PDF + a link to the same page). Inert without a bot token.
// The "telegram" client's logging is OFF on purpose: the bot token is in every request URL.
var dailyReportOptions = builder.Configuration.GetSection(DailyReportOptions.SectionName).Get<DailyReportOptions>() ?? new DailyReportOptions();
builder.Services.AddSingleton(dailyReportOptions);
builder.Services.AddHttpClient("telegram", c => c.Timeout = TimeSpan.FromSeconds(60)).RemoveAllLoggers();
builder.Services.AddSingleton<AttendanceQR.Api.DailyReport.ITelegramClient, AttendanceQR.Api.DailyReport.TelegramClient>();
builder.Services.AddSingleton<AttendanceQR.Api.DailyReport.IPdfRenderer, AttendanceQR.Api.DailyReport.ChromePdfRenderer>();
builder.Services.AddScoped<AttendanceQR.Api.DailyReport.DailyReportService>();
builder.Services.AddHostedService<AttendanceQR.Api.DailyReport.DailyReportJob>();
builder.Services.AddHostedService<AttendanceQR.Api.DailyReport.TelegramUpdatesWorker>();

// The notification module (Api/Notifications): a check-in writes an outbox row in its own save (NotificationOutbox);
// NotificationWorker turns it into center lines, pushes (through IPushNotifier above) and a live SignalR pop-up for the
// people who switched the type on and may see the person's branch. Off the scan path: it never delays a check-in.
builder.Services.AddSignalR();
builder.Services.AddSingleton<AttendanceQR.Api.Notifications.HubTickets>();
builder.Services.AddSingleton<AttendanceQR.Api.Notifications.LiveConnections>();
builder.Services.AddSingleton<AttendanceQR.Api.Notifications.INotificationHint, AttendanceQR.Api.Notifications.NotificationHint>();
builder.Services.AddSingleton<AttendanceQR.Api.Notifications.NotificationOutbox>();
builder.Services.AddSingleton<AttendanceQR.Api.Notifications.INotificationLive, AttendanceQR.Api.Notifications.SignalRNotificationLive>();
builder.Services.AddHostedService<NotificationWorker>();

// JWT bearer authentication (login tokens).
var jwt = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>()
          ?? throw new InvalidOperationException("Missing 'Jwt' configuration section.");

// Fail fast if the security secrets weren't supplied (env vars in production, user-secrets or
// appsettings.Development.json locally). appsettings.json ships with empty placeholders.
if (string.IsNullOrWhiteSpace(jwt.SigningKey))
    throw new InvalidOperationException(
        "Jwt:SigningKey is not configured. Set the 'Jwt__SigningKey' environment variable.");
var qrToken = builder.Configuration.GetSection(QrTokenOptions.SectionName).Get<QrTokenOptions>()
              ?? new QrTokenOptions();
if (string.IsNullOrWhiteSpace(qrToken.Secret))
    throw new InvalidOperationException(
        "QrToken:Secret is not configured. Set the 'QrToken__Secret' environment variable.");
var hasExpiryExemptHash = !string.IsNullOrWhiteSpace(qrToken.ExpiryExemptTokenSha256);
var hasExpiryExemptLocation = qrToken.ExpiryExemptLocationId is not null;
if (hasExpiryExemptHash != hasExpiryExemptLocation)
    throw new InvalidOperationException(
        "QrToken expiry exemption requires both 'ExpiryExemptTokenSha256' and 'ExpiryExemptLocationId'.");
if (hasExpiryExemptHash
    && (qrToken.ExpiryExemptTokenSha256.Length != 64
        || !qrToken.ExpiryExemptTokenSha256.All(Uri.IsHexDigit)))
    throw new InvalidOperationException(
        "QrToken:ExpiryExemptTokenSha256 must be a 64-character hexadecimal SHA-256 fingerprint.");
// Read once: the list only changes with a restart, which is also what the off switch below relies on.
var operatorIds = appOptions.SuperAdminIdList();

// The permission model (docs/strukturlar-ve-selahiyyetler.md). Until a company is switched to Enforced it
// decides nothing: in Shadow mode the observer and AuthzShadowMiddleware compare it with today's roles and
// record every disagreement in AuthzShadowEvents. In Enforced it decides (Phase 5): the observer's Decide*
// and Scope answers, and the gate below on every endpoint that names its permission.
builder.Services.AddSingleton(new OperatorAllowlist(operatorIds.ToHashSet()));
builder.Services.AddSingleton<IAuthzShadowSink, DbShadowSink>();
builder.Services.AddScoped<IAuthzObserver, AuthzObserver>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, PermissionGateHandler>();
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Keep claim names verbatim ("sub", "role") instead of remapping to legacy URIs.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "sub",
            RoleClaimType = "role"
        };

        // JWTs here are long-lived (~100 years, no refresh flow) with no revocation list, so the
        // only way to invalidate an outstanding token is to check a version embedded at issuance
        // against the current DB value on every request. change-password bumps
        // Employee.TokenVersion, which immediately fails every other previously issued token here.
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var sub = context.Principal?.FindFirstValue("sub");
                var tvClaim = context.Principal?.FindFirstValue("tv");
                if (!Guid.TryParse(sub, out var employeeId) || !int.TryParse(tvClaim, out var tokenVersion))
                {
                    context.Fail("TokenMalformed");
                    return;
                }

                // Resolve the tenant from the token FIRST, so the TokenVersion lookup (and everything
                // after) is scoped to this session's tenant. A token with no "tid" predates Phase 1,
                // and back then Bakı Abadlıq was the only tenant there was — so such a token can only
                // be theirs. These JWTs never expire, so those sessions are still out there; resolve
                // them here EXPLICITLY rather than leaning on a global default that would also catch
                // requests which simply failed to resolve. Removable once bax sessions have all turned
                // over (a TokenVersion bump for that tenant would force it).
                var tenantCtx = context.HttpContext.RequestServices.GetRequiredService<ITenantContext>();
                if (Guid.TryParse(context.Principal?.FindFirstValue("tid"), out var tenantId))
                    tenantCtx.Resolve(tenantId);
                else
                    tenantCtx.Resolve(TenantDefaults.BakiAbadligId);

                var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                var account = await db.Employees
                    .Where(e => e.Id == employeeId)
                    // Whether the COMPANY is still active, read in the same round-trip. Suspending a
                    // tenant used to change nothing for anyone already signed in: these tokens do not
                    // expire, so every existing session kept working indefinitely and the only lever
                    // behind the billing engine was decorative.
                    .Select(e => new
                    {
                        e.TokenVersion,
                        e.IsActive,
                        e.MustChangePin,
                        TenantActive = db.Tenants.Any(t => t.Id == e.TenantId && t.IsActive),
                    })
                    .FirstOrDefaultAsync();

                if (account is null || account.TokenVersion != tokenVersion)
                {
                    context.Fail("TokenVersionMismatch");
                    return;
                }

                // ⚠️ This now has teeth: suspending a tenant locks every one of that company's staff
                // out mid-session, including the scan. Never suspend during the scan peaks
                // (07:30–09:30 / 17:00–19:00) — nobody could clock in, and the clock-in is what they
                // are paid on.
                if (!account.TenantActive)
                {
                    context.Fail("TenantSuspended");
                    return;
                }

                // Deactivation must bite immediately, whatever route set the flag — the admin edit
                // bumps TokenVersion, but a bulk import or a hand-run SQL update would not, and these
                // tokens never expire. Cheap: the row is already being read for the version.
                if (!account.IsActive)
                {
                    context.Fail("AccountDeactivated");
                    return;
                }

                // A support or view session ends when its operator stops being one — the only off switch
                // it has, now that it lasts as long as a login. A 401, so the client signs the whole
                // browser out, the operator's own stashed token included. See ImpersonationAllowlist.
                if (!ImpersonationAllowlist.StillAllowed(context.Principal!, operatorIds))
                {
                    context.Fail("ImpersonatorNotAllowed");
                    return;
                }

                // Still on the temporary PIN an admin generated for them. Flagged here — from the DB,
                // not the "mcp" claim — and enforced by UseTemporaryPinGate below, which allows only
                // the endpoints that get them off it. See TemporaryPinGate for why this cannot stay a
                // client-side redirect.
                //
                // An IMPERSONATION session is exempt — see TemporaryPinGate.ShouldFlag for why, and
                // for the list of routes that keep the borrowed credential out of the operator's
                // hands. The decision lives there rather than here so it can be tested.
                if (TemporaryPinGate.ShouldFlag(account.MustChangePin, context.Principal))
                    context.HttpContext.Items[TemporaryPinGate.ItemKey] = true;
            }
        };
    })
    // The live notification channel authenticates by a short-lived ticket, never the long-lived session JWT
    // (a WebSocket carries it in the URL). See NotificationsHub / HubTickets.
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AttendanceQR.Api.Notifications.HubTicketAuthentication>(
        AttendanceQR.Api.Notifications.HubTicketAuthentication.SchemeName, _ => { });
builder.Services.AddAuthorization();

// CORS: the SPA calls the API cross-origin. Every tenant lives at its own <slug>.qrlog.az subdomain,
// so instead of a fixed list we allow any https://*.qrlog.az origin (plus the apex and whatever
// Cors:AllowedOrigins adds for local dev). No cookies are used (the JWT rides the Authorization
// header), so credentials are intentionally NOT allowed.
const string SpaCorsPolicy = "SpaCors";
var corsOrigins = (builder.Configuration["Cors:AllowedOrigins"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
bool IsAllowedOrigin(string origin)
{
    if (corsOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        return true;
    return Uri.TryCreate(origin, UriKind.Absolute, out var u)
           && u.Scheme == Uri.UriSchemeHttps
           && (u.Host.Equals("qrlog.az", StringComparison.OrdinalIgnoreCase)
               || u.Host.EndsWith(".qrlog.az", StringComparison.OrdinalIgnoreCase));
}
builder.Services.AddCors(options =>
    options.AddPolicy(SpaCorsPolicy, policy =>
        policy.SetIsOriginAllowed(IsAllowedOrigin).AllowAnyHeader().AllowAnyMethod()
            // A cross-origin page reads only the response headers it is told it may. The phone reads this one to tell
            // the server's time from the line's (see ServerTiming).
            .WithExposedHeaders(ServerTiming.Header,
                // SEC-003: the server's own clock, which the phone keeps (lib/serverClock.ts) and sends with a queued scan —
                // a scan timed before a server time the phone had already seen was taken on a clock moved back.
                "Date")
            // Before every signed-in call the browser asks whether it may (OPTIONS) — one more round trip. Told
            // nothing, it forgets the answer after five seconds and asks again, which a weak line feels on every
            // call. Chrome keeps it for two hours at most, Safari for ten minutes.
            .SetPreflightMaxAge(TimeSpan.FromHours(2))));

builder.Services
    // A value that does not fit its column answers 400 TextTooLong/NumberTooLarge with the field and its limit,
    // from every controller, instead of an empty 500 (FieldLimitFilter, FieldLimits).
    .AddControllers(options => options.Filters.Add<FieldLimitFilter>())
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

// Apply pending EF Core migrations at startup so the container is self-sufficient — no manual
// `dotnet ef database update` step on the server. Single-instance deployment, so there is no
// migration race. Retry briefly so a database still coming up on a cold start doesn't crash us.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    // There is no request here, so nothing has resolved a tenant — and the tenant context is now
    // fail-closed. The blocks below (admin bootstrap, emergency PIN reset) have always operated on
    // the original tenant; say so explicitly. TenantSeed re-resolves to the tenant it creates.
    scope.ServiceProvider.GetRequiredService<ITenantContext>().Resolve(TenantDefaults.BakiAbadligId);

    for (var attempt = 1; ; attempt++)
    {
        try
        {
            // Every migration may wait at most 5 s for a lock, then gives up whole and is retried below — so a migration
            // queued behind a long report or the nightly dump never holds the scans up behind it (StartupMigrations).
            StartupMigrations.Migrate(db);
            break;
        }
        catch (Exception ex) when (attempt < 10)
        {
            startupLogger.LogWarning(ex, "Database not ready (attempt {Attempt}/10); retrying in 3s…", attempt);
            Thread.Sleep(TimeSpan.FromSeconds(3));
        }
    }

    // SEC-032: say once, at start, who governs the operator console. Nobody is Full by default (OperatorAccess.EffectiveRole,
    // the owner's decision of 07.12.2026), so a server started without App__FullOperatorEmployeeIds has no Full operator
    // unless a role row says so — the console then only reads. Worth a warning on every start until the owner is named.
    if (operatorIds.Length > 0)
    {
        try
        {
            var profiled = await db.OperatorProfiles
                .Where(p => operatorIds.Contains(p.EmployeeId))
                .ToDictionaryAsync(p => p.EmployeeId, p => p.Role);
            var namedFull = appOptions.FullOperatorIdList();
            var fullByRow = profiled.Where(p => p.Value == OperatorRoleType.Full).Select(p => p.Key).ToList();
            if (namedFull.Length == 0 && fullByRow.Count == 0)
                startupLogger.LogWarning(
                    "Operator roles: NO operator is Full — nobody is named in App__FullOperatorEmployeeIds and no role row says Full. The {Count} operator(s) without a role row have the read-only GroupHead role; nothing in the console can be changed until the owner's employee id is named there (SEC-032).",
                    operatorIds.Count(id => !profiled.ContainsKey(id)));
            else if (namedFull.Length == 0)
                startupLogger.LogWarning(
                    "Operator roles: nobody is named in App__FullOperatorEmployeeIds; Full only through role rows: {FullByRow}. Operators without a row have the read-only GroupHead role (SEC-032).",
                    string.Join(", ", fullByRow));
            else
                startupLogger.LogInformation(
                    "Operator roles: {Operators} operator(s); named Full in configuration: {Named}; {Profiled} with a role row; the rest have the least role",
                    operatorIds.Length, string.Join(", ", namedFull), profiled.Count);
        }
        catch (Exception ex)
        {
            startupLogger.LogWarning(ex, "Operator roles: could not be read at start");
        }
    }

    // Seed two default schedule templates ("Gündüz" / "Gecə") for any tenant that has none, so the
    // location form's picker is never empty. Idempotent (per-tenant "has any"); TenantId is set
    // explicitly so the auto-stamp leaves it, and IgnoreQueryFilters lets one pass cover every tenant.
    try
    {
        var tenantIds = await db.Tenants.Select(t => t.Id).ToListAsync();
        var tenantsWithSchedules = await db.Schedules.IgnoreQueryFilters()
            .Select(s => s.TenantId).Distinct().ToListAsync();
        var needing = tenantIds.Except(tenantsWithSchedules).ToList();
        foreach (var tid in needing)
        {
            db.Schedules.Add(new Schedule
            {
                TenantId = tid, Name = "Gündüz", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15, WorkDaysMask = 126,
            });
            db.Schedules.Add(new Schedule
            {
                TenantId = tid, Name = "Gecə növbəsi", ShiftStart = new TimeOnly(22, 0), ShiftEnd = new TimeOnly(6, 0),
                LateThresholdMinutes = 15, WorkDaysMask = 126,
            });
        }
        if (needing.Count > 0)
        {
            await db.SaveChangesAsync();
            startupLogger.LogInformation("Seeded default schedules for {Count} tenant(s).", needing.Count);
        }
    }
    catch (Exception ex)
    {
        startupLogger.LogWarning(ex, "Default-schedule seeding skipped (non-fatal).");
    }

    // First-run admin bootstrap: if Bootstrap:AdminEmail/AdminPassword are configured and no
    // Admin exists yet, create one — plus a starter location, since Employee.LocationId is
    // required. Idempotent: once any Admin exists this is skipped, so it is safe to leave the
    // env vars set. Solves the production chicken-and-egg (login needs a user; users are only
    // created by an admin; seed is Development-only).
    var adminEmail = app.Configuration["Bootstrap:AdminEmail"];
    var adminPassword = app.Configuration["Bootstrap:AdminPassword"];
    if (!string.IsNullOrWhiteSpace(adminPassword) && !System.Text.RegularExpressions.Regex.IsMatch(adminPassword, @"^\d{4}$"))
    {
        startupLogger.LogError(
            "Bootstrap:AdminPassword must be exactly 4 digits (the PIN format employees log in with) — skipping admin bootstrap.");
        adminPassword = null;
    }
    if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword)
        && !await db.Employees.AnyAsync(e => e.Role == EmployeeRole.Admin))
    {
        var location = await db.Locations.FirstOrDefaultAsync();
        if (location is null)
        {
            location = new Location
            {
                Name = "Baş ofis",
                Latitude = 40.4093,
                Longitude = 49.8671,
                RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0),
                ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15
            };
            db.Locations.Add(location);
        }

        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        db.Employees.Add(new Employee
        {
            FullName = app.Configuration["Bootstrap:AdminFullName"] ?? "Administrator",
            Email = adminEmail.Trim(),
            Role = EmployeeRole.Admin,
            LocationId = location.Id,
            PasswordHash = hasher.Hash(adminPassword),
            IsActive = true,
            ActivatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        // No address in the log (Faza 1.1): logs are kept and shipped now, and an e-mail is personal data.
        startupLogger.LogInformation("Bootstrapped the first admin account");
    }

    // Emergency admin PIN reset — for when the admin PIN is lost with no other recovery path
    // (there's no "forgot password" flow, and unlike Bootstrap this fires every startup while the
    // vars are set, deliberately NOT idempotent-by-admin-existing). Set Ops:ResetAdminEmail +
    // Ops:ResetAdminPassword, redeploy, confirm the log line below, then remove both vars — leaving
    // them set means every future restart re-applies this PIN.
    var resetEmail = app.Configuration["Ops:ResetAdminEmail"];
    var resetPassword = app.Configuration["Ops:ResetAdminPassword"];
    if (!string.IsNullOrWhiteSpace(resetEmail) && !string.IsNullOrWhiteSpace(resetPassword))
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(resetPassword, @"^\d{4}$"))
        {
            startupLogger.LogError(
                "Ops:ResetAdminPassword must be exactly 4 digits — skipping admin PIN reset.");
        }
        else
        {
            var target = await db.Employees
                .FirstOrDefaultAsync(e => e.Email == resetEmail.Trim() && e.Role == EmployeeRole.Admin);
            if (target is null)
            {
                startupLogger.LogError(
                    "Ops:ResetAdminEmail {Email} does not match any existing Admin account — skipping reset.",
                    resetEmail);
            }
            else
            {
                var resetHasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
                target.PasswordHash = resetHasher.Hash(resetPassword);
                target.TokenVersion++; // also invalidates any outstanding token for this account
                await db.SaveChangesAsync();
                startupLogger.LogWarning(
                    "Ops:ResetAdminPassword applied for {Email} — REMOVE Ops:ResetAdminEmail/ResetAdminPassword now.",
                    resetEmail);
            }
        }
    }

    // One-time tenant bootstrap: stand up a brand-new tenant + a starter location + its first admin,
    // so a company can be created before there's a super-admin UI. Idempotent by slug (safe to leave
    // the vars set). Set TenantSeed:Slug, TenantSeed:Name, TenantSeed:AdminPhone, TenantSeed:AdminPin
    // (4 digits); redeploy; the log line confirms; then the vars can be removed.
    var seedSlug = app.Configuration["TenantSeed:Slug"]?.Trim().ToLowerInvariant();
    var seedName = app.Configuration["TenantSeed:Name"];
    var seedPhone = app.Configuration["TenantSeed:AdminPhone"];
    var seedPin = app.Configuration["TenantSeed:AdminPin"];
    if (!string.IsNullOrWhiteSpace(seedSlug) && !string.IsNullOrWhiteSpace(seedPhone)
        && !string.IsNullOrWhiteSpace(seedPin) && System.Text.RegularExpressions.Regex.IsMatch(seedPin, @"^\d{4}$"))
    {
        if (await db.Tenants.AnyAsync(t => t.Slug == seedSlug))
        {
            startupLogger.LogInformation("TenantSeed: tenant '{Slug}' already exists — skipping.", seedSlug);
        }
        else
        {
            var display = string.IsNullOrWhiteSpace(seedName) ? seedSlug : seedName.Trim();
            var newTenant = new Tenant { Name = display, Slug = seedSlug, DisplayName = display };
            db.Tenants.Add(newTenant);
            await db.SaveChangesAsync();

            // Everything added after this belongs to the new tenant — the auto-stamp reads the request
            // tenant, and there is no request here, so point it at the tenant we just created.
            scope.ServiceProvider.GetRequiredService<AttendanceQR.Infrastructure.Multitenancy.ITenantContext>()
                .Resolve(newTenant.Id);

            var starterLocation = new Location
            {
                Name = "Baş ofis",
                Latitude = 40.4093,
                Longitude = 49.8671,
                RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0),
                ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15
            };
            db.Locations.Add(starterLocation);
            await db.SaveChangesAsync();

            var seedHasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
            db.Employees.Add(new Employee
            {
                FullName = "Admin",
                // No synthesised address — the seed admin signs in with the phone below, same as the
                // one SuperAdminController creates. See the note there.
                Email = null,
                PhoneNumber = AttendanceQR.Api.PhoneNumbers.Normalize(seedPhone),
                Role = EmployeeRole.Admin,
                LocationId = starterLocation.Id,
                PasswordHash = seedHasher.Hash(seedPin),
                IsActive = true,
                ActivatedAtUtc = DateTime.UtcNow,
                MustChangePin = true
            });
            await db.SaveChangesAsync();

            startupLogger.LogWarning(
                "TenantSeed: created tenant '{Slug}' + starter location + admin {Phone}. REMOVE TenantSeed:* vars now.",
                seedSlug, seedPhone);
        }
    }

    // The permission model mirrors today's Admin and Manager access as system assignments, re-derived on every
    // start so drift heals itself (AccessSeeder). Non-fatal: authorization still runs on today's roles.
    try
    {
        var changed = await AccessSeeder.ReconcileAllAsync(db, startupLogger);
        if (changed > 0)
            startupLogger.LogInformation("Access reconcile: {Changed} role/assignment row(s) brought in line.", changed);
    }
    catch (Exception ex)
    {
        startupLogger.LogWarning(ex, "Access reconcile skipped (non-fatal).");
    }
}

// Ensure the photo-audit bucket exists (once, at startup). Non-fatal and skipped entirely when
// storage is unconfigured — the app still runs; photo upload/read just no-op gracefully.
var minioStartup = app.Configuration.GetSection(MinioOptions.SectionName).Get<MinioOptions>() ?? new MinioOptions();
if (!string.IsNullOrWhiteSpace(minioStartup.Endpoint))
{
    using var storageScope = app.Services.CreateScope();
    var s3 = storageScope.ServiceProvider.GetRequiredService<IAmazonS3>();
    var storageLogger = storageScope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        if (!await Amazon.S3.Util.AmazonS3Util.DoesS3BucketExistV2Async(s3, minioStartup.BucketName))
        {
            await s3.PutBucketAsync(new Amazon.S3.Model.PutBucketRequest { BucketName = minioStartup.BucketName });
            storageLogger.LogInformation("Created MinIO bucket '{Bucket}'.", minioStartup.BucketName);
        }
    }
    catch (Exception ex)
    {
        storageLogger.LogWarning(ex, "Could not ensure MinIO bucket '{Bucket}' exists — photo audit may be degraded.", minioStartup.BucketName);
    }
}

// No UseHttpsRedirection: TLS is terminated by the reverse proxy (Coolify) in production and the
// container listens on plain HTTP :8080; locally the API is served over HTTP too.

// How long each request took here, for the phone to tell the server's time from the line's — see ServerTiming.
app.UseServerTiming();

// An unhandled exception answers 500 { error: "ServerError" } that the browser is allowed to read — see ServerErrors.
// Without it the phone saw a 500 as «no network» and queued a scan the server would never take.
app.UseJsonServerErrors();

app.UseCors(SpaCorsPolicy);

app.UseAuthentication();

// Resolve the tenant for anonymous requests (login, activate, kiosk) from the request Origin's
// subdomain — authenticated requests are already resolved from the JWT in OnTokenValidated. Runs
// before authorization/controllers so the DbContext query filter is scoped by the time they query.
//
// /api/tenant is the one controller that must answer an unattributable request: it reads the
// un-scoped Tenants registry (never another tenant's rows), and each of its endpoints has a correct
// tenant-less answer — allow-tls is called by Caddy itself with no Origin, and branding/manifest
// return neutral defaults rather than guess an identity. Everything else is rejected below.
static bool TenantOptional(PathString path) =>
    path.StartsWithSegments("/api/tenant")
    // The native app has no company subdomain, so it resolves the tenant from the credentials itself.
    || path.StartsWithSegments("/api/auth/app-login")
    // The operator console (admin.qrlog.az) names no tenant either — operator-login resolves the account
    // across every company and additionally requires the super-admin allowlist. Without this the
    // fail-closed check below would 400 it before it ran.
    || path.StartsWithSegments("/api/auth/operator-login")
    // "PIN-i unutdum" (and its self-service verify) must answer the native app shell too. The caller
    // has no company subdomain AND, being locked out, no token either — there is nothing left to
    // resolve a tenant from except the identifier they type, so the endpoints resolve the account
    // across every company exactly like app-login and take the tenant FROM the matched row. Safe to
    // let through: both answer ONE constant body for every outcome (match, miss, ambiguous), so a
    // tenant-less call reveals nothing, and neither returns a credential — forgot-pin only files a
    // request into that company's admin queue, and verify additionally demands a bound device plus a
    // face match. An identifier two companies both use is never guessed at: verify, which hands back a
    // credential, refuses it as ambiguous, and forgot-pin files into each of them instead.
    || path.StartsWithSegments("/api/auth/forgot-pin")
    // The daily report's «open» link (from Telegram) lands on the API host, which names no company; the
    // link's token names it, and PublicDailyReportController resolves it (active companies only) before
    // it reads anything. An unparseable or foreign token gets the same 404 page as a wrong secret.
    || path.StartsWithSegments("/api/public/daily-report");

app.Use(async (context, next) =>
{
    var tenant = context.RequestServices.GetRequiredService<ITenantContext>();
    if (!tenant.IsResolved)
    {
        var slug = TenantSlug.FromRequest(context.Request);
        if (slug is not null)
        {
            var db = context.RequestServices.GetRequiredService<AppDbContext>();
            var id = await db.Tenants
                .Where(t => t.Slug == slug && t.IsActive)
                .Select(t => (Guid?)t.Id)
                .FirstOrDefaultAsync();
            if (id.HasValue)
                tenant.Resolve(id.Value);
        }
    }

    // Fail closed. An API request we cannot attribute to a tenant used to fall through to Bakı
    // Abadlıq's data — with several tenants live that is a login pool and a write target belonging
    // to someone else. Reject it here so it surfaces as a clear 400 instead of the wrong company's
    // rows (the tenant context would otherwise throw deeper in, as a 500).
    // The operator console is the one exception (UnattributedRequest): a request to it names no company and is attributed
    // only through its token, so unattributable there means the token is missing, expired or not good — and an operator
    // session now runs out (SEC-005). 401, so the console sends the operator back to its sign-in instead of every panel
    // saying «Məlumat yüklənmədi».
    if (!tenant.IsResolved
        && UnattributedRequest.Answer(context.Request.Path, TenantOptional(context.Request.Path)) is { } refusal)
    {
        context.Response.StatusCode = refusal.Status;
        await context.Response.WriteAsJsonAsync(new { error = refusal.Error });
        return;
    }

    await next();
});

// An account still on an admin-generated temporary PIN can reach only the endpoints that let it
// choose a real one. Sits after the tenant middleware so a rejected request has still been attributed
// to a company, and before authorization so no controller ever runs for such a caller.
app.UseTemporaryPinGate();

// A support impersonation may read, but may only write through the admin surfaces. Sits beside the
// temp-PIN gate for the same reason: before authorization, so no controller runs for a refused call.
// See ImpersonationBoundary for what a single stray check-in would do to the borrowed admin's face.
app.UseImpersonationBoundary();
// A «baxış rejimi» session reads a company and writes nothing. Placed beside the impersonation
// boundary and before authorization for the same reason: one gate, ahead of every controller.
app.UseViewOnlyBoundary();

// Shadow mode's gate comparison — decides nothing, see AuthzShadowMiddleware.
app.UseMiddleware<AuthzShadowMiddleware>();
// Enforced mode's role: what the permission model makes of the caller for this endpoint, before authorization
// and every action read it — see AuthzEnforcedMiddleware. Touches nothing in Legacy or Shadow.
app.UseMiddleware<AuthzEnforcedMiddleware>();

app.UseAuthorization();

// GET /health — is this instance actually able to serve? Deliberately outside /api so the
// fail-closed tenant check never sees it: an uptime probe arrives with no Origin and belongs to no
// company, and a monitor that reports "down" because a request could not be attributed to a tenant
// is worse than no monitor at all.
//
// It touches the database, because a process that is running while Postgres is unreachable answers
// every real request with an error and would otherwise look healthy.
// GET and HEAD both: HEAD is what uptime checkers send by default (it is the cheapest possible
// probe — no body), and MapGet alone answers it with 405, which a monitor correctly reports as an
// outage. Fixing it in one monitor's settings would leave the next one to rediscover this.
app.MapMethods("/health", new[] { "GET", "HEAD" }, async (AppDbContext db, CancellationToken ct) =>
{
    try
    {
        await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
        return Results.Ok(new { status = "ok" });
    }
    catch (Exception)
    {
        // No detail in the body: this endpoint is public, and what is broken is nobody else's business.
        return Results.Json(new { status = "degraded" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.MapControllers();
// A live connection is closed the moment its session ends (LiveConnections, swept by NotificationWorker). Besides that,
// after HubTicketAuthentication.ConnectionLifetime the server closes it anyway and the client reconnects with a fresh
// ticket — which re-runs the whole JWT check. A backstop, not the revocation.
if (int.TryParse(app.Configuration["Notifications:LiveConnectionMinutes"], out var liveMinutes) && liveMinutes is >= 1 and <= 120)
    AttendanceQR.Api.Notifications.HubTicketAuthentication.ConnectionLifetime = TimeSpan.FromMinutes(liveMinutes);
app.MapHub<AttendanceQR.Api.Notifications.NotificationsHub>(
    AttendanceQR.Api.Notifications.NotificationsHub.Path, o => o.CloseOnAuthenticationExpiration = true);

app.Run();
