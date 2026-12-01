using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace AttendanceQR.Infrastructure.Services;

/// <summary>
/// Outgoing e-mail over SMTP, bound from the "Email" section (env: Email__Host, Email__Port, Email__Username,
/// Email__Password, Email__From, Email__FromName, Email__Security — every one also named in the compose files'
/// <c>environment:</c>, because a value only in .env reaches nothing).
///
/// Empty host or sender = mail is off, and that is a supported state: nothing is attempted, the caller is told
/// <see cref="EmailSendResult.NotConfigured"/>, and the operator console hands the same text over by hand.
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>SMTP server, e.g. smtp.gmail.com, smtp.zoho.eu, smtp.yandex.com.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>587 for STARTTLS (the usual), 465 for implicit TLS.</summary>
    public int Port { get; set; } = 587;

    public string Username { get; set; } = string.Empty;

    /// <summary>SECRET. For Gmail this is an app password, not the account password.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>The sender address the mail is From — usually the same mailbox as <see cref="Username"/>.</summary>
    public string From { get; set; } = string.Empty;

    public string FromName { get; set; } = "QRLog";

    /// <summary>"auto" (465 → TLS, otherwise STARTTLS when offered), "ssl", "starttls" or "none".</summary>
    public string Security { get; set; } = "auto";

    /// <summary>Where the invitation tells the customer to sign in.</summary>
    public string LoginUrl { get; set; } = "https://app.qrlog.az";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From);
}

/// <summary>What became of one message.</summary>
public enum EmailSendResult
{
    /// <summary>The SMTP server accepted it.</summary>
    Sent,

    /// <summary>Mail is not set up on this server — nothing was attempted.</summary>
    NotConfigured,

    /// <summary>The server refused it, or could not be reached. Logged; never thrown at the caller.</summary>
    Failed,
}

/// <summary>Sends one message. Never throws for a failed send — the result says what happened.</summary>
public interface IEmailSender
{
    bool IsConfigured { get; }

    /// <summary>Where an invitation tells its reader to sign in (<see cref="EmailOptions.LoginUrl"/>).</summary>
    string LoginUrl { get; }

    Task<EmailSendResult> SendAsync(string to, string subject, string htmlBody, string textBody, CancellationToken ct = default);
}

public sealed class SmtpEmailSender : IEmailSender
{
    private readonly EmailOptions _options;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(EmailOptions options, ILogger<SmtpEmailSender> logger)
    {
        _options = options;
        _logger = logger;
    }

    public bool IsConfigured => _options.IsConfigured;

    public string LoginUrl => string.IsNullOrWhiteSpace(_options.LoginUrl) ? "https://app.qrlog.az" : _options.LoginUrl;

    public async Task<EmailSendResult> SendAsync(
        string to, string subject, string htmlBody, string textBody, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return EmailSendResult.NotConfigured;

        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(_options.FromName, _options.From));
            message.To.Add(MailboxAddress.Parse(to));
            message.Subject = subject;
            message.Body = new BodyBuilder { HtmlBody = htmlBody, TextBody = textBody }.ToMessageBody();

            using var client = new SmtpClient { Timeout = 20_000 };
            await client.ConnectAsync(_options.Host, _options.Port, SocketOptions(), ct);
            if (!string.IsNullOrWhiteSpace(_options.Username))
                await client.AuthenticateAsync(_options.Username, _options.Password, ct);
            // MailKit 5 sends a request rather than a bare message (the request can carry its own envelope).
            await client.SendAsync(new SendRequest(message), ct);
            await client.DisconnectAsync(true, ct);
            return EmailSendResult.Sent;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The recipient is somebody's address — the log names the server and the failure, not them.
            _logger.LogWarning(ex, "E-mail via {Host}:{Port} was not sent", _options.Host, _options.Port);
            return EmailSendResult.Failed;
        }
    }

    private SecureSocketOptions SocketOptions() => (_options.Security ?? "auto").Trim().ToLowerInvariant() switch
    {
        "ssl" or "tls" => SecureSocketOptions.SslOnConnect,
        "starttls" => SecureSocketOptions.StartTls,
        "none" => SecureSocketOptions.None,
        _ => _options.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable,
    };
}
