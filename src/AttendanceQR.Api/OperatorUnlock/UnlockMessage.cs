using System.Globalization;
using System.Net;
using System.Text;
using AttendanceQR.Domain.Entities;

namespace AttendanceQR.Api.OperatorUnlock;

/// <summary>
/// The one message that carries a «keçid kodu»: to the owner's private chat, through the security bot, protected from
/// forwarding (B1.1 review, R-06). Every value in it is HTML-escaped (R-09) — the operator's name is typed by a customer's
/// administrator, the reason by whoever ran the command — and sits inside <c>&lt;code&gt;</c>, where Telegram turns
/// nothing into a link: a name that reads like an address stays text. The code is in a spoiler, so a glance over a
/// shoulder or a notification preview does not show it. The console is named, not linked. No phone, no e-mail.
/// </summary>
public static class UnlockMessage
{
    public static string Html(string code, string operatorName, string roleLabel, DateTime expiresUtc, TimeZoneInfo zone,
        string reason, string by, string from)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(expiresUtc, DateTimeKind.Utc), zone);
        var sb = new StringBuilder();
        sb.Append("🔐 <b>QRLog: operator keçid kodu</b>\n")
          .Append("Hesab: ").Append(Code(operatorName)).Append(" (").Append(Code(roleLabel)).Append(")\n")
          .Append("Kod: <tg-spoiler>").Append(E(UnlockCode.Format(code))).Append("</tg-spoiler>\n")
          .Append("Etibarlıdır: ").Append(local.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture))
          .Append(" (Bakı vaxtı) qədər — ").Append((int)UnlockCode.Lifetime.TotalMinutes).Append(" dəqiqə, PIN ilə ")
          .Append(UnlockCode.Attempts).Append(" cəhd, bir giriş.\n")
          .Append("Yalnız operator konsolunun girişində və yalnız bu hesab üçün işləyir; PIN yenə lazımdır.\n")
          .Append("Kodu heç kimə yazılı göndərməyin. Qrup rəhbərinə yalnız səsli zənglə, özünüz zəng edərək deyin.\n")
          .Append("Səbəb: ").Append(Code(reason)).Append('\n')
          .Append("Əmri işlədən (serverin bildirdiyi): ").Append(Code($"{by}, {MaskAddress(from)}"));
        return sb.ToString();
    }

    /// <summary>
    /// An address as a message may carry it (B1.1 plan §4: no full IP in a message): «203.0.113.5» is «203.0.x.x», an IPv6
    /// address keeps its first group. The audit row and syslog keep it whole.
    /// </summary>
    public static string MaskAddress(string from)
    {
        if (System.Net.IPAddress.TryParse(from, out var ip))
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                return $"{b[0]}.{b[1]}.x.x";
            }
            var first = from.Split(':', 2)[0];
            return $"{(first.Length == 0 ? "" : first)}:…";
        }
        return from == "local" ? "local" : "?";
    }

    /// <summary>The console's own names for the operator roles (OperatorLayout ROLE_LABEL).</summary>
    public static string RoleLabel(OperatorRoleType role) => role switch
    {
        OperatorRoleType.Full => "Tam səlahiyyət",
        OperatorRoleType.Support => "Dəstək",
        OperatorRoleType.Billing => "Faktura",
        OperatorRoleType.GroupHead => "Qrup rəhbəri",
        _ => role.ToString(),
    };

    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string Code(string? value) => $"<code>{E(value)}</code>";
}
