using System.Globalization;

namespace AttendanceQR.Application.Common;

/// <summary>
/// The break-glass «keçid kodu» of a locked-out operator (B1.1, part 2) — bound from the "OperatorUnlock" section
/// (env: OperatorUnlock__Enabled, OperatorUnlock__TelegramBotToken, OperatorUnlock__TelegramChatId; each must also be
/// named in the compose files' <c>environment:</c>, a value only in .env reaches nothing).
///
/// OFF unless <see cref="Enabled"/>. The production and staging compose files write <c>"false"</c> as a literal, so turning
/// it on is a reviewed change and a release — and the owner's decision is that it stays off until his preconditions are
/// met (the B1.1 plan, kept outside the repository). Off, the operator console's sign-in ignores a code entirely and the
/// server command refuses to issue one.
/// </summary>
public sealed class OperatorUnlockOptions
{
    public const string SectionName = "OperatorUnlock";

    public bool Enabled { get; set; }

    /// <summary>
    /// A bot of its OWN — never the daily report's (DailyReport__TelegramBotToken), which reports to customers and whose
    /// token more people and processes hold (B1.1 review, R-06). A secret: never logged, never printed.
    /// </summary>
    public string TelegramBotToken { get; set; } = string.Empty;

    /// <summary>
    /// The ONE chat the code goes to: the owner's private chat with that bot. A private chat's id is a positive number; a
    /// group's or a channel's is negative, and is refused — a code is never posted where several people read.
    /// </summary>
    public string TelegramChatId { get; set; } = string.Empty;

    /// <summary>The chat id when it names one private chat; null otherwise.</summary>
    public long? PrivateChatId() =>
        long.TryParse(TelegramChatId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;

    public bool TelegramConfigured => !string.IsNullOrWhiteSpace(TelegramBotToken) && PrivateChatId() is not null;
}
