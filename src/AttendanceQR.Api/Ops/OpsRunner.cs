using AttendanceQR.Api.DailyReport;
using AttendanceQR.Api.OperatorUnlock;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Ops;

/// <summary>Delivers a «keçid kodu» message. Production: the security bot (<see cref="TelegramUnlockSender"/>).</summary>
public interface IUnlockCodeSender
{
    Task<TelegramResult> SendAsync(long chatId, string html, CancellationToken ct);
}

/// <summary>The security bot of B1.1 (OperatorUnlock:TelegramBotToken), never the daily report's.</summary>
public sealed class TelegramUnlockSender(TelegramClient client) : IUnlockCodeSender
{
    public Task<TelegramResult> SendAsync(long chatId, string html, CancellationToken ct) =>
        client.SendProtectedMessageAsync(chatId, html, ct);
}

/// <summary>Everything ops mode works with — built from the container's configuration by <see cref="OpsMode"/>, and by
/// hand in the tests.</summary>
internal sealed class OpsEnvironment
{
    /// <summary>A database context over the given tenant context; ops mode resolves the tenant itself.</summary>
    public required Func<TenantContext, AppDbContext> CreateDb { get; init; }

    public required AppOptions App { get; init; }
    public required OperatorUnlockOptions Unlock { get; init; }
    public required IUnlockCodeSender Sender { get; init; }
    public required TextReader Input { get; init; }
    public required TextWriter Output { get; init; }
    public required TextWriter Errors { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>
/// The commands of ops mode (B1.1). Each is one short-lived process inside the backend container — no HTTP server, no
/// migrations, no background work (<see cref="OpsMode"/>) — that reads and writes the database the backend uses.
///
/// None of them ever prints a code, a phone number or an e-mail address. The code exists in this process only between
/// being drawn and being handed to Telegram; the database keeps its hash.
/// </summary>
internal sealed class OpsRunner(OpsEnvironment env)
{
    public async Task<int> RunAsync(OpsArguments args, CancellationToken ct) => args.Command switch
    {
        OpsCommand.OperatorShow => await ShowAsync(args, ct),
        OpsCommand.OperatorUnlock => await UnlockAsync(args, ct),
        OpsCommand.OperatorRevokeSessions => await RevokeSessionsAsync(args, ct),
        _ => OpsExit.Usage,
    };

    // ─── operator-show ──────────────────────────────────────────────────────────────────────────────

    private async Task<int> ShowAsync(OpsArguments args, CancellationToken ct)
    {
        if (!IsOperator(args.EmployeeId))
            return Refuse("this id is not an operator (App__SuperAdminEmployeeIds)");

        var tenant = new TenantContext();
        await using var db = env.CreateDb(tenant);
        var person = await FindAsync(db, tenant, args.EmployeeId, track: false, ct);
        if (person is null)
            return Refuse("no employee has this id");

        env.Output.WriteLine($"name={OpsText.Printable(person.FullName)}");
        env.Output.WriteLine($"role={UnlockMessage.RoleLabel(await RoleAsync(db, args.EmployeeId, ct))}");
        env.Output.WriteLine($"confirm={OpsText.ConfirmToken(person.FullName, args.EmployeeId)}");
        return OpsExit.Ok;
    }

    // ─── operator-unlock ────────────────────────────────────────────────────────────────────────────

    private async Task<int> UnlockAsync(OpsArguments args, CancellationToken ct)
    {
        // Switched off: nothing is read and nothing is written — not even a refusal row.
        if (!env.Unlock.Enabled)
            return Refuse("the break-glass code is switched off (OperatorUnlock__Enabled is not \"true\"). " +
                          "It is turned on only by a release, after the owner's preconditions (B1.1 plan §17).");
        if (!env.Unlock.TelegramConfigured || env.Unlock.PrivateChatId() is not long chatId)
            return Refuse("OperatorUnlock__TelegramBotToken and OperatorUnlock__TelegramChatId (one private chat: a positive id) must be set");

        var reason = await ReasonAsync(ct);
        if (reason is null)
            return OpsExit.Usage;

        var now = env.Clock.GetUtcNow().UtcDateTime;
        var actor = OperatorUnlockAudit.ServerActor(args.By, args.From);
        var tenant = new TenantContext();
        await using var db = env.CreateDb(tenant);

        if (!IsOperator(args.EmployeeId))
            return await RefuseAuditedAsync(db, args, actor, "not an operator (App__SuperAdminEmployeeIds)", reason, ct);
        var person = await FindAsync(db, tenant, args.EmployeeId, track: false, ct);
        if (person is null || !person.IsActive || person.ActivatedAtUtc is null || string.IsNullOrEmpty(person.PasswordHash))
            return await RefuseAuditedAsync(db, args, actor, "the account cannot sign in (missing, switched off or never activated)", reason, ct);

        var name = OpsText.Printable(person.FullName);
        var role = UnlockMessage.RoleLabel(await RoleAsync(db, args.EmployeeId, ct));
        var outcome = await OperatorUnlockCodes.IssueAsync(db, args.EmployeeId, $"root: {args.By}, {args.From}", reason, now,
            row => new SuperAdminAuditLog
            {
                ActorEmployeeId = Guid.Empty,
                ActorName = actor,
                Action = OperatorUnlockAudit.Issued,
                Details = $"Keçid kodu {row.Id:N} — {name} ({role}, {args.EmployeeId}); bitir {row.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC; " +
                          $"{UnlockCode.Attempts} cəhd. Səbəb: {reason}. İcraçı skriptin bildirdiyidir.",
                IpAddress = args.From,
                CreatedAtUtc = now,
            }, ct);
        if (outcome.Refusal is not null)
            return await RefuseAuditedAsync(db, args, actor, outcome.Refusal, reason, ct);

        var row = outcome.Row!;
        var code = outcome.Code!;
        var html = UnlockMessage.Html(code, person.FullName, role, row.ExpiresAtUtc, Zone(), reason, args.By, args.From);
        TelegramResult sent;
        try
        {
            sent = await env.Sender.SendAsync(chatId, html, ct);
        }
        catch (Exception ex)
        {
            sent = new TelegramResult(false, ex.GetType().Name);
        }

        if (!sent.Ok)
        {
            var why = WithoutCode(sent.Error ?? "unknown error", code);
            await OperatorUnlockCodes.RevokeAsync(db, row.Id, env.Clock.GetUtcNow().UtcDateTime, new SuperAdminAuditLog
            {
                ActorEmployeeId = Guid.Empty,
                ActorName = actor,
                Action = OperatorUnlockAudit.NotSent,
                Details = $"Keçid kodu {row.Id:N} göndərilmədi və ləğv edildi — {name} ({args.EmployeeId}). Telegram: {why}",
                IpAddress = args.From,
            }, ct);
            env.Errors.WriteLine($"NOT SENT — the code could not be delivered to Telegram and has been revoked. Telegram: {why}");
            env.Errors.WriteLine("Nothing to type in: no code was shown anywhere. It still counts toward the limits " +
                                 $"({UnlockCode.MaxPerDay} a day, {(int)UnlockCode.MinSpacing.TotalMinutes} minutes apart).");
            return OpsExit.NotSent;
        }

        env.Output.WriteLine($"Operator: {name} ({role})");
        env.Output.WriteLine("Kod Telegram-a göndərildi (sahibin şəxsi chat-ına). Kod bu ekrana çıxmır.");
        env.Output.WriteLine($"Bitmə vaxtı: {Local(row.ExpiresAtUtc):dd.MM.yyyy HH:mm} (Bakı) — {(int)UnlockCode.Lifetime.TotalMinutes} dəqiqə, " +
                             $"PIN ilə {UnlockCode.Attempts} cəhd, bir giriş.");
        return OpsExit.Ok;
    }

    // ─── operator-revoke-sessions ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every session of the operator ends on its next request — the console's and their ordinary sign-ins alike: the
    /// app's one invalidation, a TokenVersion bump (Program.cs OnTokenValidated). Their unused break-glass code is taken
    /// back in the same transaction. Not behind OperatorUnlock:Enabled: it opens nothing, it only closes.
    /// </summary>
    private async Task<int> RevokeSessionsAsync(OpsArguments args, CancellationToken ct)
    {
        var reason = await ReasonAsync(ct);
        if (reason is null)
            return OpsExit.Usage;

        var now = env.Clock.GetUtcNow().UtcDateTime;
        var actor = OperatorUnlockAudit.ServerActor(args.By, args.From);
        var tenant = new TenantContext();
        await using var db = env.CreateDb(tenant);

        if (!IsOperator(args.EmployeeId))
            return await RefuseAuditedAsync(db, args, actor, "not an operator (App__SuperAdminEmployeeIds)", reason, ct);
        var person = await FindAsync(db, tenant, args.EmployeeId, track: false, ct);
        if (person is null)
            return await RefuseAuditedAsync(db, args, actor, "no employee has this id", reason, ct);

        var name = OpsText.Printable(person.FullName);
        int codes;
        int version;
        if (db.Database.IsRelational())
        {
            // One transaction; the version goes up in the database itself (TokenVersion + 1), so a PIN change landing at
            // the same moment cannot leave a fresh session on the number this would have written.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            codes = await db.OperatorUnlockCodes
                .Where(c => c.EmployeeId == person.Id && c.UsedAtUtc == null && c.RevokedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAtUtc, (DateTime?)now), ct);
            await db.Employees.Where(e => e.Id == person.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.TokenVersion, e => e.TokenVersion + 1), ct);
            version = await db.Employees.Where(e => e.Id == person.Id).Select(e => e.TokenVersion).SingleAsync(ct);
            db.SuperAdminAuditLogs.Add(SessionsRevokedRow(args, actor, name, version, codes, reason, now));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            // The in-memory store of the unit tests: one save carries all of it.
            var open = await db.OperatorUnlockCodes
                .Where(c => c.EmployeeId == person.Id && c.UsedAtUtc == null && c.RevokedAtUtc == null)
                .ToListAsync(ct);
            foreach (var c in open)
                c.RevokedAtUtc = now;
            codes = open.Count;
            var tracked = await db.Employees.SingleAsync(e => e.Id == person.Id, ct);
            version = ++tracked.TokenVersion;
            db.SuperAdminAuditLogs.Add(SessionsRevokedRow(args, actor, name, version, codes, reason, now));
            await db.SaveChangesAsync(ct);
        }

        env.Output.WriteLine($"Operator: {name}");
        env.Output.WriteLine($"Bütün sessiyalar bitirildi (konsol və adi girişlər). Ləğv edilən keçid kodu: {codes}.");
        return OpsExit.Ok;
    }

    private static SuperAdminAuditLog SessionsRevokedRow(OpsArguments args, string actor, string name, int version, int codes,
        string reason, DateTime now) => new()
    {
        ActorEmployeeId = Guid.Empty,
        ActorName = actor,
        Action = OperatorUnlockAudit.SessionsRevoked,
        Details = $"{name} ({args.EmployeeId}): bütün sessiyalar bitirildi (TokenVersion {version}); " +
                  $"ləğv edilən keçid kodu: {codes}. Səbəb: {reason}. İcraçı skriptin bildirdiyidir.",
        IpAddress = args.From,
        CreatedAtUtc = now,
    };

    // ─── shared ─────────────────────────────────────────────────────────────────────────────────────

    private bool IsOperator(Guid id) => env.App.SuperAdminIdList().Contains(id);

    private int Refuse(string why)
    {
        env.Errors.WriteLine($"REFUSED: {why}");
        return OpsExit.Refused;
    }

    // A refusal the database can see — after the switch, the configuration and the reason passed, somebody asked for a
    // code or a revocation and did not get it. Worth a row: it is what an attempt to get round the limits looks like.
    private async Task<int> RefuseAuditedAsync(AppDbContext db, OpsArguments args, string actor, string why, string reason,
        CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        db.SuperAdminAuditLogs.Add(new SuperAdminAuditLog
        {
            ActorEmployeeId = Guid.Empty,
            ActorName = actor,
            Action = OperatorUnlockAudit.Refused,
            Details = $"{CommandName(args.Command)} {args.EmployeeId} rədd edildi: {why}. Səbəb: {reason}",
            IpAddress = args.From,
            CreatedAtUtc = env.Clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);
        return Refuse(why);
    }

    private static string CommandName(OpsCommand command) => command switch
    {
        OpsCommand.OperatorUnlock => "operator-unlock",
        OpsCommand.OperatorRevokeSessions => "operator-revoke-sessions",
        _ => "operator-show",
    };

    private async Task<string?> ReasonAsync(CancellationToken ct)
    {
        var (raw, tooLong) = await OpsText.ReadBoundedAsync(env.Input, 4096, ct);
        var reason = tooLong ? null : OpsText.CleanReason(raw);
        if (reason is null)
            env.Errors.WriteLine($"REFUSED: a reason of {OpsText.MinReason}–{OpsText.MaxReason} characters is required on stdin");
        return reason;
    }

    /// <summary>
    /// The employee behind <paramref name="id"/>, read under the tenant filter like any other read: the companies are
    /// tried one by one (a handful), so this adds no IgnoreQueryFilters (CLAUDE.md). The tenant context is left resolved
    /// to the employee's company.
    /// </summary>
    private static async Task<Employee?> FindAsync(AppDbContext db, TenantContext tenant, Guid id, bool track, CancellationToken ct)
    {
        var tenantIds = await db.Tenants.AsNoTracking().OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);
        foreach (var tenantId in tenantIds)
        {
            tenant.Resolve(tenantId);
            var query = track ? db.Employees : db.Employees.AsNoTracking();
            var person = await query.FirstOrDefaultAsync(e => e.Id == id, ct);
            if (person is not null)
                return person;
        }
        return null;
    }

    private async Task<OperatorRoleType> RoleAsync(AppDbContext db, Guid id, CancellationToken ct)
    {
        var profiled = await db.OperatorProfiles.AsNoTracking()
            .Where(p => p.EmployeeId == id)
            .ToDictionaryAsync(p => p.EmployeeId, p => p.Role, ct);
        return OperatorAccess.EffectiveRole(id, profiled, env.App.FullOperatorIdList());
    }

    private TimeZoneInfo Zone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(env.App.TimeZone);
        }
        catch (Exception)
        {
            return TimeZoneInfo.Utc;
        }
    }

    private DateTime Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone());

    // Whatever Telegram answered, without the code in it — in any spelling — before it is printed or stored.
    private static string WithoutCode(string text, string code) => text
        .Replace(UnlockCode.Format(code), "***", StringComparison.OrdinalIgnoreCase)
        .Replace(code, "***", StringComparison.OrdinalIgnoreCase);
}
