using System.Globalization;
using System.Text;

namespace AttendanceQR.Api.Ops;

/// <summary>
/// Text that crosses the ops-mode boundary: what is printed to the administrator's terminal, what the script compares,
/// and the reason read from stdin.
/// </summary>
internal static class OpsText
{
    /// <summary>The longest reason the audit row and the code row keep (OperatorUnlockCode.Reason is varchar(300)).</summary>
    public const int MaxReason = 300;

    /// <summary>The shortest reason accepted.</summary>
    public const int MinReason = 10;

    /// <summary>
    /// <paramref name="text"/> made safe for a terminal: control and format characters (escape sequences, bidi overrides,
    /// line breaks) become spaces, runs of space collapse, and it is cut at <paramref name="max"/>. An operator's name is
    /// typed by a customer's administrator; printed raw it could rewrite what root sees on the screen.
    /// </summary>
    public static string Printable(string? text, int max = 120)
    {
        var sb = new StringBuilder();
        foreach (var ch in (text ?? string.Empty).Normalize(NormalizationForm.FormC))
        {
            var category = char.GetUnicodeCategory(ch);
            var unsafeChar = char.IsControl(ch) || category is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;
            sb.Append(unsafeChar || char.IsWhiteSpace(ch) ? ' ' : ch);
        }
        var collapsed = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= max ? collapsed : collapsed[..max];
    }

    /// <summary>
    /// What the administrator types back to confirm the account (the script compares it): the name in plain Latin letters,
    /// lower case, single spaces — «Gülnarə Əliyeva» is «gulnare eliyeva» — so it can be typed on any server keyboard. A
    /// name with no Latin letter left falls back to the first eight characters of the id.
    /// </summary>
    public static string ConfirmToken(string? name, Guid employeeId)
    {
        var sb = new StringBuilder();
        foreach (var ch in (name ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            var c = ch switch
            {
                'ə' or 'Ə' => 'e',
                'ı' => 'i',
                _ => char.ToLowerInvariant(ch),
            };
            if (char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : ' ');
        }
        var token = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (token.Length > 60)
            token = token[..60].TrimEnd();
        return token.Any(char.IsLetter) ? token : employeeId.ToString("N")[..8];
    }

    /// <summary>
    /// The reason as it was piped in: line breaks and other control characters become spaces, runs of space collapse.
    /// Null when, so cleaned, it is shorter than <see cref="MinReason"/> or longer than <see cref="MaxReason"/>.
    /// </summary>
    public static string? CleanReason(string? raw)
    {
        var cleaned = Printable(raw, int.MaxValue);
        return cleaned.Length is >= MinReason and <= MaxReason ? cleaned : null;
    }

    /// <summary>At most <paramref name="limit"/> characters from <paramref name="input"/>, and whether there was more.</summary>
    public static async Task<(string Text, bool TooLong)> ReadBoundedAsync(TextReader input, int limit, CancellationToken ct)
    {
        var buffer = new char[limit + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await input.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
            if (n == 0)
                break;
            read += n;
        }
        return read > limit ? (new string(buffer, 0, limit), true) : (new string(buffer, 0, read), false);
    }
}
