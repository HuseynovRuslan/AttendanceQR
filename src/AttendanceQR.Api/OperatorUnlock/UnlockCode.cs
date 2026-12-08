using System.Security.Cryptography;
using System.Text;

namespace AttendanceQR.Api.OperatorUnlock;

/// <summary>
/// The «keçid kodu» itself (B1.1, part 2): how it is made, written, read back and stored.
///
/// Twelve characters from a 32-character alphabet without the look-alikes (no 0/O, no 1/I), so 60 bits drawn from the
/// operating system's CSPRNG — read out over a phone call, «XXXX-XXXX-XXXX», without anybody asking «zero or O?». What is
/// typed is forgiven its case, its dashes and its spaces (R-17), and nothing else: a character outside the alphabet makes
/// it no code at all. Only its SHA-256 is ever stored.
/// </summary>
public static class UnlockCode
{
    /// <summary>8 digits (2–9) and 24 letters (A–Z without I and O): 32 symbols, 5 bits each.</summary>
    public const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    /// <summary>Symbols in a code: 12 × 5 = 60 bits.</summary>
    public const int Length = 12;

    /// <summary>How long a code lives — fixed, not a parameter of the command (R-17).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>PIN checks one code allows.</summary>
    public const int Attempts = 3;

    /// <summary>At most this many codes for one account in any 24 hours…</summary>
    public const int MaxPerDay = 3;

    /// <summary>…in a sliding window of this length…</summary>
    public static readonly TimeSpan DayWindow = TimeSpan.FromHours(24);

    /// <summary>…and never two within this long of each other.</summary>
    public static readonly TimeSpan MinSpacing = TimeSpan.FromMinutes(10);

    /// <summary>A new code, normalised (12 symbols, no dashes) — <see cref="Format"/> it to show it.</summary>
    public static string Generate() => new(RandomNumberGenerator.GetItems<char>(Alphabet, Length));

    /// <summary>«ABCDEFGHJKLM» as «ABCD-EFGH-JKLM».</summary>
    public static string Format(string normalized) =>
        normalized.Length == Length ? $"{normalized[..4]}-{normalized[4..8]}-{normalized[8..]}" : normalized;

    /// <summary>
    /// What was typed, as a code: upper-cased, dashes and white space dropped — or false when what is left is not
    /// <see cref="Length"/> symbols of the <see cref="Alphabet"/>. Bounded before any work, whatever arrives.
    /// </summary>
    public static bool TryNormalize(string? typed, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(typed) || typed.Length > 64)
            return false;
        var sb = new StringBuilder(Length);
        foreach (var ch in typed)
        {
            if (ch == '-' || char.IsWhiteSpace(ch))
                continue;
            var up = char.ToUpperInvariant(ch);
            if (Alphabet.IndexOf(up) < 0 || sb.Length == Length)
                return false;
            sb.Append(up);
        }
        if (sb.Length != Length)
            return false;
        normalized = sb.ToString();
        return true;
    }

    /// <summary>SHA-256 of the normalised code — the only form the database ever holds.</summary>
    public static byte[] Hash(string normalized) => SHA256.HashData(Encoding.ASCII.GetBytes(normalized));

    /// <summary>Two hashes compared in constant time: how long it takes says nothing about where they differ.</summary>
    public static bool HashEquals(byte[]? a, byte[]? b) =>
        a is not null && b is not null && CryptographicOperations.FixedTimeEquals(a, b);
}
