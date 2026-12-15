using System.Diagnostics;
using System.Text.RegularExpressions;
using AttendanceQR.Api;
using AttendanceQR.Api.DailyReport;
using AttendanceQR.Api.OperatorUnlock;
using AttendanceQR.Api.Ops;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Ops mode (B1.1): <c>dotnet AttendanceQR.Api.dll ops …</c> inside the backend container. What is pinned here: it starts
/// nothing of the web app; its arguments are read strictly and the reason comes from stdin (R-13); switched off it
/// refuses before it reads or writes anything; a code goes to the one configured private chat and nowhere else — not to
/// the screen, not to a log, not to the audit row; an undelivered code is revoked and said to be (R-10, no --show-code);
/// and the session revocation (R-11) ends every session of the operator.
/// </summary>
public class OperatorUnlockOpsTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000b1201");
    private const string Phone = "+994507771201";
    private const string Email = "owner@b11-ops.local";
    private const string Reason = "Operator hesabı hücumla kilidlənib, sahib zəng etdi";

    internal sealed class FakeSender : IUnlockCodeSender
    {
        private readonly List<(long Chat, string Html)> _sent = [];
        public IReadOnlyList<(long Chat, string Html)> Sent { get { lock (_sent) return _sent.ToList(); } }
        public TelegramResult Answer { get; set; } = new(true);
        public Exception? Throws { get; set; }

        public Task<TelegramResult> SendAsync(long chatId, string html, CancellationToken ct)
        {
            lock (_sent) _sent.Add((chatId, html));
            if (Throws is not null)
                throw Throws;
            return Task.FromResult(Answer);
        }
    }

    /// <summary>A reader that fails the test if anything reads it — for the refusals that must come before stdin.</summary>
    private sealed class UntouchableReader : TextReader
    {
        public override int Read() => throw new InvalidOperationException("stdin was read");
        public override int Read(char[] buffer, int index, int count) => throw new InvalidOperationException("stdin was read");
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken ct = default) =>
            throw new InvalidOperationException("stdin was read");
    }

    internal sealed class Rig : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"b11-ops-{Guid.NewGuid()}";
        private readonly List<AppDbContext> _contexts = [];

        public Guid OperatorId { get; } = Guid.NewGuid();
        public Guid PersonId { get; } = Guid.NewGuid();
        public FakeSender Sender { get; } = new();
        public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 8, 6, 0, 0, TimeSpan.Zero));
        public OperatorUnlockOptions Unlock { get; } = new() { Enabled = true, TelegramBotToken = "123:security-bot", TelegramChatId = "777000111" };
        public AppOptions App { get; set; } = null!;
        public bool DatabaseTouched { get; private set; }
        public bool ForbidDatabase { get; set; }

        public Rig(string operatorName = "Ruslan Əliyev")
        {
            App = new AppOptions { SuperAdminEmployeeIds = OperatorId.ToString(), FullOperatorEmployeeIds = OperatorId.ToString() };
            using var db = Db(new TenantContext());
            db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "b11ops", DisplayName = "T", IsActive = true });
            db.Employees.Add(new Employee
            {
                Id = OperatorId, TenantId = TenantId, FullName = operatorName, Role = EmployeeRole.Admin, Email = Email,
                PhoneNumber = PhoneNumbers.Normalize(Phone), IsActive = true, ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1),
                PasswordHash = "hashed:1234", TokenVersion = 4,
            });
            db.Employees.Add(new Employee
            {
                Id = PersonId, TenantId = TenantId, FullName = "Adi İşçi", Role = EmployeeRole.Employee,
                PhoneNumber = PhoneNumbers.Normalize("+994507771202"), IsActive = true, ActivatedAtUtc = DateTime.UtcNow.AddMonths(-1),
                PasswordHash = "hashed:1234",
            });
            db.SaveChanges();
            DatabaseTouched = false;
        }

        public AppDbContext Db(TenantContext tenant)
        {
            if (ForbidDatabase)
                throw new InvalidOperationException("the database was opened");
            DatabaseTouched = true;
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root).Options, tenant);
            lock (_contexts) _contexts.Add(db);
            return db;
        }

        public AppDbContext Read()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            return Db(tenant);
        }

        public async Task<(int Exit, string Out, string Err)> RunAsync(string stdin, params string[] args) =>
            await RunAsync(new StringReader(stdin), args);

        public async Task<(int Exit, string Out, string Err)> RunAsync(TextReader stdin, params string[] args)
        {
            var output = new StringWriter();
            var errors = new StringWriter();
            if (!OpsArguments.TryParse(args, out var parsed, out var error))
            {
                errors.WriteLine(error);
                return (OpsExit.Usage, output.ToString(), errors.ToString());
            }
            var exit = await new OpsRunner(new OpsEnvironment
            {
                CreateDb = Db, App = App, Unlock = Unlock, Sender = Sender, Input = stdin, Output = output, Errors = errors, Clock = Clock,
            }).RunAsync(parsed!, CancellationToken.None);
            return (exit, output.ToString(), errors.ToString());
        }

        public string[] Unlock_(Guid? who = null) =>
            ["ops", "operator-unlock", "--employee", (who ?? OperatorId).ToString(), "--by", "deploy", "--from", "203.0.113.5"];

        public string[] Revoke(Guid? who = null) =>
            ["ops", "operator-revoke-sessions", "--employee", (who ?? OperatorId).ToString(), "--by", "deploy", "--from", "203.0.113.5"];

        public List<SuperAdminAuditLog> Audit() => Read().SuperAdminAuditLogs.AsNoTracking().ToList();
        public List<OperatorUnlockCode> Codes() => Read().OperatorUnlockCodes.AsNoTracking().ToList();

        public void Dispose()
        {
            foreach (var c in _contexts) c.Dispose();
        }
    }

    private static readonly Regex CodeInHtml = new("<tg-spoiler>([2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4})</tg-spoiler>");

    private static string SentCode(Rig rig) => CodeInHtml.Match(rig.Sender.Sent.Single().Html).Groups[1].Value;

    // ─── the arguments (R-13) ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_three_commands_parse_exactly()
    {
        var id = Guid.NewGuid();
        Assert.True(OpsArguments.TryParse(["ops", "operator-show", "--employee", id.ToString()], out var show, out _));
        Assert.Equal((OpsCommand.OperatorShow, id), (show!.Command, show.EmployeeId));

        Assert.True(OpsArguments.TryParse(["ops", "operator-unlock", "--from", "2001:db8::7", "--employee", id.ToString(), "--by", "ruslan"],
            out var unlock, out _));
        Assert.Equal((OpsCommand.OperatorUnlock, id, "ruslan", "2001:db8::7"), (unlock!.Command, unlock.EmployeeId, unlock.By, unlock.From));

        Assert.True(OpsArguments.TryParse(["ops", "operator-revoke-sessions", "--employee", id.ToString(), "--by", "deploy", "--from", "local"],
            out var revoke, out _));
        Assert.Equal(OpsCommand.OperatorRevokeSessions, revoke!.Command);
    }

    public static TheoryData<string[]> Refused()
    {
        var id = Guid.NewGuid().ToString();
        return new TheoryData<string[]>
        {
            new[] { "ops" },
            new[] { "ops", "operator-reset-pin", "--employee", id },
            new[] { "ops", "OPERATOR-UNLOCK", "--employee", id, "--by", "deploy", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy" },
            new[] { "ops", "operator-unlock", "--employee", id, "--from", "local" },
            new[] { "ops", "operator-unlock", "--by", "deploy", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy", "--from", "local", "--minutes", "120" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy", "--from", "local", "--show-code" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy", "--from", "local", "--reason", "x" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy", "--from", "local", "extra" },
            new[] { "ops", "operator-unlock", "--employee", id, "--employee", id, "--by", "deploy", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", "not-a-guid", "--by", "deploy", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", Guid.Empty.ToString(), "--by", "deploy", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", "{" + id + "}", "--by", "deploy", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "--from", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy;id", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy\u001b[2J", "--from", "local" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy", "--from", "somewhere" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy", "--from", "fe80::1%eth0" },
            new[] { "ops", "operator-unlock", "--employee", id, "--by", "deploy", "--from", "203.0.113.5:22" },
            new[] { "ops", "operator-show", "--employee", id, "--by", "deploy" },
            new[] { "ops", "operator-revoke-sessions", "--employee", id },
            new[] { "ops", "operator-unlock", "--employee=" + id, "--by", "deploy", "--from", "local" },
        };
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Anything_else_is_refused_before_stdin_and_the_database(string[] args)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=never;Username=never;Password=never;Timeout=1",
            ["OperatorUnlock:Enabled"] = "true",
        }).Build();
        var output = new StringWriter();
        var errors = new StringWriter();

        var exit = await OpsMode.RunAsync(args, configuration, new UntouchableReader(), output, errors, CancellationToken.None);

        Assert.Equal(OpsExit.Usage, exit);
        Assert.StartsWith("REFUSED:", errors.ToString());
        Assert.Contains("usage:", errors.ToString());
        Assert.Equal(string.Empty, output.ToString());
        // Nothing typed is echoed back to the terminal. (Ordinal: to a culture-aware search a control character is «ignorable»
        // and found everywhere.)
        Assert.DoesNotContain("\u001b", errors.ToString(), StringComparison.Ordinal);
    }

    // ─── switched off ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Switched_off_the_unlock_command_refuses_before_it_reads_or_writes_anything()
    {
        using var rig = new Rig();
        rig.Unlock.Enabled = false;
        rig.ForbidDatabase = true;

        var (exit, output, errors) = await rig.RunAsync(new UntouchableReader(), rig.Unlock_());

        Assert.Equal(OpsExit.Refused, exit);
        Assert.Contains("OperatorUnlock__Enabled", errors);
        Assert.Equal(string.Empty, output);
        Assert.Empty(rig.Sender.Sent);
    }

    [Theory]
    [InlineData("", "777000111")]                 // no bot
    [InlineData("123:security-bot", "")]          // no chat
    [InlineData("123:security-bot", "-1001234")]  // a group: several people read it
    [InlineData("123:security-bot", "abc")]
    public async Task Without_its_own_bot_and_one_private_chat_it_refuses(string token, string chat)
    {
        using var rig = new Rig();
        rig.Unlock.TelegramBotToken = token;
        rig.Unlock.TelegramChatId = chat;
        rig.ForbidDatabase = true;

        var (exit, _, errors) = await rig.RunAsync(new UntouchableReader(), rig.Unlock_());

        Assert.Equal(OpsExit.Refused, exit);
        Assert.Contains("OperatorUnlock__TelegramChatId", errors);
        Assert.Empty(rig.Sender.Sent);
    }

    // ─── the reason ─────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("qısa")]
    [InlineData("    \n\t  123456789   \n")]     // nine characters once cleaned
    public async Task A_reason_of_ten_characters_is_required(string reason)
    {
        using var rig = new Rig();

        var (exit, _, errors) = await rig.RunAsync(reason, rig.Unlock_());

        Assert.Equal(OpsExit.Usage, exit);
        Assert.Contains("reason", errors);
        Assert.Empty(rig.Codes());
        Assert.Empty(rig.Sender.Sent);
    }

    [Fact]
    public async Task A_reason_longer_than_its_column_is_refused_and_a_long_paste_is_not_read_to_the_end()
    {
        using var rig = new Rig();
        Assert.Equal(OpsExit.Usage, (await rig.RunAsync(new string('a', 301), rig.Unlock_())).Exit);
        Assert.Equal(OpsExit.Usage, (await rig.RunAsync(new string('a', 1_000_000), rig.Unlock_())).Exit);
        Assert.Empty(rig.Codes());
    }

    // ─── who may have a code ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Only_an_operator_and_only_one_who_can_still_sign_in()
    {
        using var rig = new Rig();

        var notOperator = await rig.RunAsync(Reason, rig.Unlock_(rig.PersonId));
        var nobody = await rig.RunAsync(Reason, rig.Unlock_(Guid.NewGuid()));
        using (var db = rig.Read())
        {
            db.Employees.Single(e => e.Id == rig.OperatorId).IsActive = false;
            db.SaveChanges();
        }
        var switchedOff = await rig.RunAsync(Reason, rig.Unlock_());

        Assert.Equal(OpsExit.Refused, notOperator.Exit);
        Assert.Equal(OpsExit.Refused, nobody.Exit);
        Assert.Equal(OpsExit.Refused, switchedOff.Exit);
        Assert.Empty(rig.Codes());
        Assert.Empty(rig.Sender.Sent);
        Assert.Equal(3, rig.Audit().Count(a => a.Action == OperatorUnlockAudit.Refused));
    }

    [Fact]
    public async Task Three_codes_a_day_at_most_and_ten_minutes_apart()
    {
        using var rig = new Rig();

        Assert.Equal(OpsExit.Ok, (await rig.RunAsync(Reason, rig.Unlock_())).Exit);
        rig.Clock.Advance(TimeSpan.FromMinutes(9));
        var tooSoon = await rig.RunAsync(Reason, rig.Unlock_());
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(OpsExit.Ok, (await rig.RunAsync(Reason, rig.Unlock_())).Exit);
        rig.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(OpsExit.Ok, (await rig.RunAsync(Reason, rig.Unlock_())).Exit);
        rig.Clock.Advance(TimeSpan.FromHours(3));
        var fourth = await rig.RunAsync(Reason, rig.Unlock_());

        Assert.Equal(OpsExit.Refused, tooSoon.Exit);
        Assert.Contains("10 minutes", tooSoon.Err);
        Assert.Equal(OpsExit.Refused, fourth.Exit);
        Assert.Contains("24 hours", fourth.Err);
        Assert.Equal(3, rig.Codes().Count);
        Assert.Equal(2, rig.Codes().Count(c => c.RevokedAtUtc is not null));   // each new code revoked the one before
        Assert.Equal(3, rig.Sender.Sent.Count);
        Assert.Equal(2, rig.Audit().Count(a => a.Action == OperatorUnlockAudit.Refused));
    }

    // ─── a code, and where it goes ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_code_goes_to_the_one_chat_and_nowhere_else()
    {
        using var rig = new Rig();

        var (exit, output, errors) = await rig.RunAsync(Reason + "\n", rig.Unlock_());

        Assert.Equal(OpsExit.Ok, exit);
        var sent = Assert.Single(rig.Sender.Sent);
        Assert.Equal(777000111, sent.Chat);
        var code = SentCode(rig);
        Assert.Matches("^[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}$", code);

        // Stored: the hash, and nothing that could be turned back into it.
        var row = Assert.Single(rig.Codes());
        Assert.True(UnlockCode.TryNormalize(code, out var normalized));
        Assert.Equal(UnlockCode.Hash(normalized), row.CodeHash);
        Assert.Equal((rig.OperatorId, 3), (row.EmployeeId, row.AttemptsLeft));
        Assert.Equal(row.CreatedAtUtc.AddMinutes(30), row.ExpiresAtUtc);
        Assert.Equal("root: deploy, 203.0.113.5", row.IssuedBy);
        Assert.Equal(Reason, row.Reason);

        // One audit row, by «the server», in the words the review asked for.
        var audit = Assert.Single(rig.Audit());
        Assert.Equal(OperatorUnlockAudit.Issued, audit.Action);
        Assert.Equal(Guid.Empty, audit.ActorEmployeeId);
        Assert.Equal("Server (root: deploy, 203.0.113.5)", audit.ActorName);
        Assert.Contains(row.Id.ToString("N"), audit.Details);

        // The screen says it went, and to whom — and nothing that is a code, a phone or an e-mail.
        Assert.Contains("Ruslan Əliyev", output);
        Assert.Contains("Tam səlahiyyət", output);
        Assert.Contains("göndərildi", output);
        var screen = output + errors + audit.Details + audit.ActorName + row.IssuedBy + row.Reason;
        foreach (var spelling in OperatorUnlockTestKit.Spellings(normalized))
            Assert.DoesNotContain(spelling, screen, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("507771201", screen + sent.Html);
        Assert.DoesNotContain(Email, screen + sent.Html);
        // The message names who ran it, with the address masked (no full IP in a message); the audit row keeps it whole.
        Assert.Contains("deploy, 203.0.x.x", sent.Html);
        Assert.DoesNotContain("203.0.113.5", sent.Html);
        Assert.Equal("203.0.113.5", audit.IpAddress);
    }

    [Theory]
    [InlineData("203.0.113.5", "203.0.x.x")]
    [InlineData("2001:db8::7", "2001:…")]
    [InlineData("local", "local")]
    [InlineData("nonsense", "?")]
    public void Addresses_are_masked_in_messages(string from, string masked) =>
        Assert.Equal(masked, UnlockMessage.MaskAddress(from));

    [Fact]
    public async Task The_message_escapes_everything_put_into_it()
    {
        // R-09: a customer's administrator can rename the operator, and the reason is free text.
        using var rig = new Rig(operatorName: "<a href=\"https://evil.example\">Ruslan</a> & <b>Co</b>");

        Assert.Equal(OpsExit.Ok, (await rig.RunAsync("Səbəb <i>test</i> & </tg-spoiler> sınaq", rig.Unlock_())).Exit);

        var html = rig.Sender.Sent.Single().Html;
        Assert.DoesNotContain("<a ", html);
        Assert.DoesNotContain("<b>Co", html);
        Assert.DoesNotContain("<i>", html);
        Assert.Contains("<code>&lt;a href=&quot;https://evil.example&quot;&gt;Ruslan&lt;/a&gt; &amp; &lt;b&gt;Co&lt;/b&gt;</code>", html);
        Assert.Contains("&lt;/tg-spoiler&gt;", html);
        // Exactly one spoiler, around the code; the only tags are the message's own; and whatever a person typed sits inside
        // <code>, where Telegram makes no link of an address.
        Assert.Single(CodeInHtml.Matches(html));
        Assert.Equal(["</b>", "</code>", "</tg-spoiler>", "<b>", "<code>", "<tg-spoiler>"],
            Regex.Matches(html, "</?[a-z-]+>").Select(m => m.Value).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToArray());
        var outsideCode = Regex.Replace(html, "<code>.*?</code>", "", RegexOptions.Singleline);
        Assert.DoesNotContain("evil.example", outsideCode);
        Assert.DoesNotContain("http", outsideCode);
    }

    [Fact]
    public async Task An_undelivered_code_is_revoked_and_said_to_be()
    {
        using var rig = new Rig();
        rig.Sender.Answer = new TelegramResult(false, "403: Forbidden: bot was blocked by the user", Permanent: true);

        var (exit, output, errors) = await rig.RunAsync(Reason, rig.Unlock_());

        Assert.Equal(OpsExit.NotSent, exit);
        Assert.Contains("NOT SENT", errors);
        Assert.Contains("bot was blocked", errors);
        var row = Assert.Single(rig.Codes());
        Assert.NotNull(row.RevokedAtUtc);
        var actions = rig.Audit().Select(a => a.Action).OrderBy(a => a).ToArray();
        Assert.Equal([OperatorUnlockAudit.Issued, OperatorUnlockAudit.NotSent], actions);
        var code = SentCode(rig);
        Assert.DoesNotContain(code, output + errors + string.Join("|", rig.Audit().Select(a => a.Details)));
    }

    [Fact]
    public async Task A_send_that_throws_is_not_sent_either()
    {
        using var rig = new Rig();
        rig.Sender.Throws = new HttpRequestException("network is unreachable");

        var (exit, _, errors) = await rig.RunAsync(Reason, rig.Unlock_());

        Assert.Equal(OpsExit.NotSent, exit);
        Assert.Contains("NOT SENT", errors);
        Assert.NotNull(Assert.Single(rig.Codes()).RevokedAtUtc);
    }

    [Fact]
    public void A_Telegram_answer_that_quotes_the_code_is_cleaned_before_it_is_shown()
    {
        var method = typeof(OpsRunner).GetMethod("WithoutCode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var cleaned = (string)method.Invoke(null, ["400: can't parse entities near ABCD-EFGH-JKLM / abcdefghjklm", "ABCDEFGHJKLM"])!;
        Assert.DoesNotContain("ABCD", cleaned, StringComparison.OrdinalIgnoreCase);
    }

    // ─── the security bot (R-06) ────────────────────────────────────────────────────────────────────

    private sealed class Capture : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.ToString();
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":{}}") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task The_code_goes_through_the_security_bot_protected_from_forwarding()
    {
        var capture = new Capture();
        var sender = new TelegramUnlockSender(TelegramClient.ForBot(new Factory(capture), "999:security-bot-token"));

        var result = await sender.SendAsync(777000111, "Kod: <tg-spoiler>ABCD-EFGH-JKLM</tg-spoiler>", CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("https://api.telegram.org/bot999:security-bot-token/sendMessage", capture.Url);
        using var body = System.Text.Json.JsonDocument.Parse(capture.Body!);
        Assert.Equal(777000111, body.RootElement.GetProperty("chat_id").GetInt64());
        Assert.True(body.RootElement.GetProperty("protect_content").GetBoolean());
        Assert.True(body.RootElement.GetProperty("disable_web_page_preview").GetBoolean());
        Assert.Equal("HTML", body.RootElement.GetProperty("parse_mode").GetString());
        // The daily report's client is unchanged: its token, and no protect_content.
        var reportCapture = new Capture();
        await new TelegramClient(new Factory(reportCapture), new DailyReportOptions { TelegramBotToken = "111:report" })
            .SendMessageAsync(5, "x", CancellationToken.None);
        Assert.StartsWith("https://api.telegram.org/bot111:report/", reportCapture.Url);
        Assert.DoesNotContain("protect_content", reportCapture.Body);
    }

    // ─── operator-show ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Show_gives_the_name_the_role_and_what_to_type_back()
    {
        using var rig = new Rig(operatorName: "Gülnarə \u001b[31mƏliyeva‮");

        var (exit, output, _) = await rig.RunAsync("", "ops", "operator-show", "--employee", rig.OperatorId.ToString());

        Assert.Equal(OpsExit.Ok, exit);
        Assert.Equal(["name=Gülnarə [31mƏliyeva", "role=Tam səlahiyyət", "confirm=gulnare 31meliyeva"],
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.DoesNotContain("\u001b", output, StringComparison.Ordinal);
        Assert.DoesNotContain("‮", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Email, output);
        Assert.DoesNotContain("507771201", output);
    }

    [Fact]
    public async Task Show_knows_operators_only()
    {
        using var rig = new Rig();
        var (exit, output, _) = await rig.RunAsync("", "ops", "operator-show", "--employee", rig.PersonId.ToString());
        Assert.Equal(OpsExit.Refused, exit);
        Assert.Equal(string.Empty, output);
    }

    [Theory]
    [InlineData("Gülnarə Əliyeva", "gulnare eliyeva")]
    [InlineData("İlkin  Şıxıyev-Çələbi", "ilkin sixiyev celebi")]
    [InlineData("Ağa Öztürk", "aga ozturk")]
    [InlineData("  Ruslan\tƏliyev  ", "ruslan eliyev")]
    public void The_confirmation_is_the_name_in_plain_latin_letters(string name, string token) =>
        Assert.Equal(token, OpsText.ConfirmToken(name, Guid.NewGuid()));

    [Fact]
    public void A_name_with_no_latin_letter_is_confirmed_by_the_id()
    {
        var id = Guid.Parse("0b11c0de-0000-0000-0000-000000000001");
        Assert.Equal("0b11c0de", OpsText.ConfirmToken("Иван Петров", id));
    }

    // ─── operator-revoke-sessions (R-11) ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Revoking_ends_every_session_and_takes_the_open_code_back()
    {
        using var rig = new Rig();
        Assert.Equal(OpsExit.Ok, (await rig.RunAsync(Reason, rig.Unlock_())).Exit);
        rig.Unlock.Enabled = false;   // a revocation opens nothing; it works whatever the switch says

        var (exit, output, _) = await rig.RunAsync("Kod şübhəli istifadə olunub", rig.Revoke());

        Assert.Equal(OpsExit.Ok, exit);
        Assert.Contains("bitirildi", output);
        Assert.Equal(5, rig.Read().Employees.Single(e => e.Id == rig.OperatorId).TokenVersion);
        Assert.NotNull(Assert.Single(rig.Codes()).RevokedAtUtc);
        var row = Assert.Single(rig.Audit(), a => a.Action == OperatorUnlockAudit.SessionsRevoked);
        Assert.Equal((Guid.Empty, "Server (root: deploy, 203.0.113.5)"), (row.ActorEmployeeId, row.ActorName));
        Assert.Contains("Kod şübhəli istifadə olunub", row.Details);
    }

    [Fact]
    public async Task Revoking_needs_an_operator_and_a_reason()
    {
        using var rig = new Rig();

        Assert.Equal(OpsExit.Refused, (await rig.RunAsync(Reason, rig.Revoke(rig.PersonId))).Exit);
        Assert.Equal(OpsExit.Usage, (await rig.RunAsync("yox", rig.Revoke())).Exit);

        Assert.Equal(0, rig.Read().Employees.Single(e => e.Id == rig.PersonId).TokenVersion);
        Assert.Equal(4, rig.Read().Employees.Single(e => e.Id == rig.OperatorId).TokenVersion);
        Assert.DoesNotContain(rig.Audit(), a => a.Action == OperatorUnlockAudit.SessionsRevoked);
    }

    // ─── it is not the web app ──────────────────────────────────────────────────────────────────────

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AttendanceQR.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }

    [Fact]
    public void Program_hands_over_to_ops_mode_before_the_web_host_exists()
    {
        var program = RepoFile("src", "AttendanceQR.Api", "Program.cs");
        var hook = program.IndexOf("OpsMode.Requested(args)", StringComparison.Ordinal);
        var builder = program.IndexOf("WebApplication.CreateBuilder(args)", StringComparison.Ordinal);
        Assert.True(hook > 0 && builder > 0 && hook < builder, "the ops hook must come before WebApplication.CreateBuilder");
        // Nothing but using directives and comments before it.
        var before = program[..program.LastIndexOf('\n', hook)];
        Assert.All(before.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0),
            l => Assert.True(l.StartsWith("using ", StringComparison.Ordinal) || l.StartsWith("//", StringComparison.Ordinal), l));
        var block = program[hook..builder];
        Assert.Contains("return;", block);
    }

    [Fact]
    public void Ops_mode_reads_no_configuration_from_its_command_line()
    {
        // `ops … --ConnectionStrings:DefaultConnection=…` must be a refused argument, not a configuration override.
        var configuration = OpsMode.Configuration();
        Assert.DoesNotContain(((IConfigurationRoot)configuration).Providers,
            p => p.GetType().Name.Contains("CommandLine", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("docker-compose.prod.yml", "backend")]
    [InlineData("docker-compose.staging.yml", "stg-backend")]
    public void Compose_switches_it_off_as_a_literal(string file, string service)
    {
        var compose = RepoFile(file).Replace("\r\n", "\n");
        var start = compose.IndexOf($"\n  {service}:\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{service} not found in {file}");
        var next = Regex.Match(compose[(start + 1)..], "\n  [a-z-]+:\n");
        var section = next.Success ? compose.Substring(start, next.Index + 1) : compose[start..];
        Assert.Contains("      OperatorUnlock__Enabled: \"false\"\n", section, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(compose, "OperatorUnlock__Enabled"));   // said once, and nowhere as ${…}
        Assert.Contains("OperatorUnlock__TelegramBotToken: ${OperatorUnlock__TelegramBotToken:-}", section, StringComparison.Ordinal);
        Assert.Contains("OperatorUnlock__TelegramChatId: ${OperatorUnlock__TelegramChatId:-}", section, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_settings_have_it_off()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AttendanceQR.slnx")))
            dir = dir.Parent;
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(dir!.FullName, "src", "AttendanceQR.Api", "appsettings.json")).Build();
        var options = settings.GetSection(OperatorUnlockOptions.SectionName).Get<OperatorUnlockOptions>()!;
        Assert.False(options.Enabled);
        Assert.False(options.TelegramConfigured);
        Assert.False(new OperatorUnlockOptions().Enabled);
    }

    // The real thing: `dotnet AttendanceQR.Api.dll ops …` as a process of its own, with none of the web app's settings.
    // Were the web host built first, it would stop at the missing Jwt:SigningKey (or start listening) — instead ops mode
    // answers, and the process ends.
    internal static async Task<(int Exit, string Out, string Err)> RunProcessAsync(IDictionary<string, string?> environment, params string[] args)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "AttendanceQR.Api.dll");
        Assert.True(File.Exists(dll), dll);
        var start = new ProcessStartInfo(DotnetHost())
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(dll);
        foreach (var a in args)
            start.ArgumentList.Add(a);
        foreach (var key in start.Environment.Keys.ToList())
            if (key.StartsWith("ConnectionStrings", StringComparison.OrdinalIgnoreCase) || key.StartsWith("OperatorUnlock", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("Jwt", StringComparison.OrdinalIgnoreCase) || key.StartsWith("App__", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("QrToken", StringComparison.OrdinalIgnoreCase))
                start.Environment.Remove(key);
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:59999";
        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("ops mode did not exit — something kept it running (a web host?)");
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    private static string DotnetHost()
    {
        var fromSdk = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(fromSdk) && File.Exists(fromSdk))
            return fromSdk;
        // …\dotnet\shared\Microsoft.NETCore.App\<version>\ → …\dotnet\dotnet(.exe)
        var root = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    }

    [Fact]
    public async Task The_real_process_answers_a_bad_command_line_without_ever_building_the_web_host()
    {
        var (exit, output, errors) = await RunProcessAsync(new Dictionary<string, string?>(), "ops", "operator-unlock", "--minutes", "120");

        Assert.Equal(OpsExit.Usage, exit);
        Assert.Contains("REFUSED", errors);
        Assert.DoesNotContain("Jwt:SigningKey", errors + output);
        Assert.DoesNotContain("Now listening", errors + output);
    }

    [Fact]
    public async Task The_real_process_refuses_while_switched_off_without_touching_the_database()
    {
        // A connection string to nowhere: switched off, the command must not even try it.
        var (exit, output, errors) = await RunProcessAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings__DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=never;Username=never;Password=never;Timeout=1",
        }, "ops", "operator-unlock", "--employee", Guid.NewGuid().ToString(), "--by", "deploy", "--from", "local");

        Assert.Equal(OpsExit.Refused, exit);
        Assert.Contains("OperatorUnlock__Enabled", errors);
        Assert.DoesNotContain("Jwt:SigningKey", errors + output);
        Assert.DoesNotContain("Now listening", errors + output);
    }
}
