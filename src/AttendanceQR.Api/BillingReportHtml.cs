using System.Globalization;
using System.Net;
using System.Text;

namespace AttendanceQR.Api;

/// <summary>
/// One month of «Ödənişlər» as an A4 page to hand to management — «Hesabatı çıxar». The owner's design (the customers
/// report of 26.11.2026): four figures, the companies by status, then the list. Printed to PDF by
/// <see cref="DailyReport.IPdfRenderer"/>.
///
/// Pure, and built from the same <see cref="BillingSheet.Row"/>s as the workbook, so the page, the workbook and the
/// screen cannot disagree. The typefaces travel inside the page: the server has neither, and the renderer loads nothing
/// from the network.
/// </summary>
public static class BillingReportHtml
{
    private sealed record Status(string Css, string Label, Func<BillingSheet.Row, bool> Has);

    /// <summary>In the order the page lists them. Every row has exactly one.</summary>
    private static readonly Status[] Statuses =
    [
        new("st-paid", "Ödəniş olunub", r => r.IsPaid),
        new("st-wait", "Ödəniş gözlənilir", r => !r.IsPaid && !r.Exempt),
        new("st-free", "Hələ ödəniş etmir", r => !r.IsPaid && r.Exempt),
    ];

    /// <summary>More companies than this and the rows close up, so that an ordinary month stays on one page.</summary>
    private const int RoomyRows = 12;

    public static string Render(int year, int month, IReadOnlyList<BillingSheet.Row> rows, bool isSelection, DateOnly today)
    {
        var payers = rows.Where(r => !r.Exempt).ToList();
        var paid = payers.Where(r => r.IsPaid).ToList();
        var billed = payers.Sum(r => r.Amount);
        var collected = paid.Sum(r => r.Amount);
        var period = $"{BillingSheet.Months[month - 1]} {year}";
        var todayLong = $"{today.Day} {BillingSheet.Months[today.Month - 1]} {today.Year}";

        var sb = new StringBuilder(320 * 1024);
        sb.Append("<!doctype html><html lang=\"az\"><head><meta charset=\"utf-8\"><title>QRLog — ödənişlər, ").Append(period)
          .Append("</title><style>").Append(FontFaces.Value).Append(Css).Append("</style></head><body><main")
          .Append(rows.Count > RoomyRows ? " class=\"tight\"" : "").Append('>');

        sb.Append("<header><div class=\"brand\">QR<span>Log</span></div><div class=\"meta\">Ödəniş hesabatı<br>")
          .Append(todayLong).Append("</div></header>");

        sb.Append("<div><h1>Ödənişlər</h1><p class=\"lede\"><b>").Append(period).Append("</b> · ")
          .Append(isSelection ? $"seçilmiş {rows.Count} şirkət (bütün şirkətlər deyil)" : $"{rows.Count} şirkət")
          .Append(": işçi sayı, aylıq ödəniş və hər birinin vəziyyəti.</p></div>");

        sb.Append("<section class=\"figs\">")
          .Append(Fig("Müştəri", Number(rows.Count), null, $"şirkət · {Number(rows.Sum(r => r.EmployeeCount))} işçi"))
          .Append(Fig("Ödənilib", Money(collected), "AZN", $"{paid.Count} şirkət"))
          .Append(Fig("Gözlənilir", Money(billed - collected), "AZN", $"{payers.Count - paid.Count} şirkət"))
          .Append(Fig("Aylıq cəm", Money(billed), "AZN", $"{payers.Count} şirkət üzrə"))
          .Append("</section>");

        if (rows.Count == 0)
        {
            sb.Append("<p class=\"lede\">Bu ay üçün faktura yoxdur.</p>");
        }
        else
        {
            var groups = Statuses.Select(s => (Status: s, Rows: rows.Where(s.Has).ToList())).Where(g => g.Rows.Count > 0).ToList();
            AppendStatuses(sb, groups);
            AppendTable(sb, groups, rows, billed);
        }

        sb.Append("<footer><span>QRLog · Ödəniş hesabatı · ").Append(period).Append("</span><span>")
          .Append(Day(today)).Append("</span></footer></main></body></html>");
        return sb.ToString();
    }

    private static void AppendStatuses(StringBuilder sb, List<(Status Status, List<BillingSheet.Row> Rows)> groups)
    {
        sb.Append("<section><h2>Vəziyyət üzrə</h2><div class=\"bar\">");
        foreach (var (status, list) in groups)
            sb.Append("<i class=\"").Append(status.Css).Append("\" style=\"flex-grow:").Append(list.Count).Append("\">")
              .Append(list.Count).Append("</i>");
        sb.Append("</div><p class=\"hint\">Rəqəmlər şirkət sayıdır.</p><ul class=\"legend\">");
        foreach (var (status, list) in groups)
        {
            sb.Append("<li class=\"").Append(status.Css).Append("\"><i class=\"dot\"></i><div><b>").Append(status.Label)
              .Append("</b><span class=\"hint\">").Append(list.Count).Append(" şirkət · ")
              .Append(list[0].Exempt ? "cəmə daxil deyil" : $"{Money(list.Sum(r => r.Amount))} AZN/ay").Append("</span></div></li>");
        }
        sb.Append("</ul></section>");
    }

    private static void AppendTable(
        StringBuilder sb, List<(Status Status, List<BillingSheet.Row> Rows)> groups, IReadOnlyList<BillingSheet.Row> rows, decimal billed)
    {
        sb.Append("<section class=\"list\"><h2>Şirkətlərin siyahısı</h2><table><thead><tr><th>Şirkət</th><th class=\"num\">İşçi</th>")
          .Append("<th class=\"num\">Aylıq, AZN</th><th>Vəziyyət</th></tr></thead><tbody>");
        foreach (var (status, list) in groups)
        foreach (var r in list)
        {
            sb.Append("<tr><td><b>").Append(E(r.Company)).Append("</b>").Append(r.IsActive ? "" : "<span class=\"sub\">deaktiv</span>")
              .Append("</td><td class=\"num\">").Append(Number(r.EmployeeCount))
              .Append("</td><td class=\"num\">").Append(r.Exempt ? "—" : Money(r.Amount))
              .Append("</td><td><span class=\"pill ").Append(status.Css).Append("\"><i class=\"dot\"></i>").Append(status.Label).Append("</span>");
            var details = new[] { r.PaidOn is { } day ? Day(day) : null, r.Note }.Where(x => !string.IsNullOrWhiteSpace(x));
            if (string.Join(" · ", details) is { Length: > 0 } sub)
                sb.Append("<span class=\"sub\">").Append(E(sub)).Append("</span>");
            sb.Append("</td></tr>");
        }
        // In the body, not a <tfoot>: a list longer than a page would repeat the sum at the foot of every page.
        sb.Append("<tr class=\"sum\"><td><b>Cəmi</b></td><td class=\"num\">").Append(Number(rows.Sum(r => r.EmployeeCount)))
          .Append("</td><td class=\"num\">").Append(Money(billed)).Append("</td><td></td></tr></tbody></table><p class=\"note\">")
          .Append("Ödənişi qeyd olunmuş şirkətin işçi sayı və məbləği qeyd edilən günkü kimidir, qalanları bugünkü işçi sayı ilə hesablanır.");
        if (rows.Any(r => r.Exempt))
            sb.Append(" — işarəsi: şirkət hələ ödəniş etmir, cəmə daxil deyil.");
        sb.Append("</p></section>");
    }

    private static string Fig(string label, string value, string? unit, string hint) =>
        $"<div><span class=\"lbl\">{label}</span><span class=\"val\">{value}{(unit is null ? "" : $" <small>{unit}</small>")}</span><span class=\"hint\">{hint}</span></div>";

    /// <summary>«1 414.50» — a no-break space between the thousands, whatever the server's culture.</summary>
    private static readonly NumberFormatInfo Figures = new() { NumberGroupSeparator = "\u00A0", NumberDecimalSeparator = "." };

    private static string Money(decimal v) => v.ToString("#,##0.00", Figures);
    private static string Number(int v) => v.ToString("#,##0", Figures);
    private static string Day(DateOnly d) => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>The panel's own Inter and IBM Plex Mono (OFL), copied from frontend/public/fonts: the image is built from
    /// src/ alone. A letter they lack (a Cyrillic name) falls back to the server's Noto Sans.</summary>
    private static readonly Lazy<string> FontFaces = new(() =>
        Face("Inter", "400 700", "inter-latin", Latin) + Face("Inter", "400 700", "inter-latin-ext", LatinExt)
        + Face("IBM Plex Mono", "500", "plexmono-500-latin", Latin) + Face("IBM Plex Mono", "500", "plexmono-500-latin-ext", LatinExt));

    private const string Latin = "U+0000-00FF,U+0131,U+0152-0153,U+02BB-02BC,U+02C6,U+02DA,U+02DC,U+2000-206F,U+2122,U+2212";
    private const string LatinExt = "U+0100-0130,U+0132-0151,U+0154-02BA,U+1E00-1E9F,U+1EF2-1EFF,U+20A0-20C4";

    private static string Face(string family, string weight, string file, string range)
    {
        using var stream = typeof(BillingReportHtml).Assembly.GetManifestResourceStream($"Fonts.{file}.woff2")
            ?? throw new InvalidOperationException($"Font {file} is not embedded");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return $"@font-face{{font-family:'{family}';font-weight:{weight};src:url(data:font/woff2;base64,{Convert.ToBase64String(copy.ToArray())}) format('woff2');unicode-range:{range}}}";
    }

    // The bar's ends are rounded on the first and last piece, not by clipping the whole: some PDF viewers draw a
    // clipped box as nothing at all.
    private const string Css = """
@page{size:A4;margin:10mm 14mm}
*{box-sizing:border-box;margin:0;padding:0;-webkit-print-color-adjust:exact;print-color-adjust:exact}
body{background:#fff;color:#14202E;font:10pt/1.4 'Inter','Noto Sans','Segoe UI',Arial,sans-serif}
main{display:flex;flex-direction:column;gap:18px}
header{display:flex;justify-content:space-between;align-items:flex-end;padding-bottom:12px;border-bottom:2px solid #14202E}
.brand{font-weight:700;font-size:21pt;letter-spacing:-.045em;line-height:1.1}.brand span{color:#2B6CD6}
.meta,.lbl,th,footer{font-family:'IBM Plex Mono','Noto Sans Mono',Consolas,monospace;font-weight:500;letter-spacing:.06em;text-transform:uppercase;color:#596679}
.meta{font-size:8pt;text-align:right;line-height:1.6}
h1{font-size:28pt;font-weight:700;letter-spacing:-.05em;line-height:1.15}
h2{font-size:13pt;font-weight:700;letter-spacing:-.03em}
.lede{color:#596679;font-size:10.5pt}.lede b{color:#14202E;font-weight:600}
section{display:flex;flex-direction:column;gap:9px;break-inside:avoid}
section.list{display:block;break-inside:auto}.list h2{margin-bottom:9px;break-after:avoid}
.hint{font-size:8.5pt;color:#596679}
section.figs{display:grid;grid-template-columns:repeat(4,1fr);gap:0;background:#F4F7FB;border-radius:8px}
.figs>div{display:flex;flex-direction:column;gap:2px;padding:10px 13px}.figs>div+div{border-left:1px solid #DCE3EC}
.lbl{font-size:7.5pt}
.val{font-size:17pt;font-weight:700;letter-spacing:-.03em;line-height:1.2;white-space:nowrap;font-variant-numeric:tabular-nums}
.val small{font-size:8.5pt;font-weight:500;color:#596679;letter-spacing:0}
.st-paid{--c:#1E8E55;--on:#fff}.st-wait{--c:#E9A23B;--on:#14202E}.st-free{--c:#9AA6B6;--on:#14202E}
.dot{display:block;flex:none;width:8px;height:8px;border-radius:50%;background:var(--c)}
.bar{display:flex;gap:2px;height:24px}
.bar i{flex:1 1 0;min-width:22px;display:flex;align-items:center;justify-content:center;background:var(--c);color:var(--on);font-style:normal;font-weight:700;font-size:9pt}
.bar i:first-child{border-top-left-radius:5px;border-bottom-left-radius:5px}
.bar i:last-child{border-top-right-radius:5px;border-bottom-right-radius:5px}
.legend{display:grid;grid-template-columns:repeat(3,1fr);gap:8px;list-style:none}
.legend li{display:flex;gap:8px}.legend .dot{margin-top:5px}
.legend b{display:block;font-weight:600;font-size:9.5pt}
table{width:100%;border-collapse:collapse;font-variant-numeric:tabular-nums}
th{font-size:7.5pt;text-align:left;padding:5px 10px 7px;border-bottom:1px solid #14202E;white-space:nowrap}
td{padding:5px 10px;border-top:1px solid #DCE3EC;vertical-align:middle}
tr{break-inside:avoid}tbody tr:first-child td{border-top:0}
th:first-child,td:first-child{padding-left:0}th:last-child,td:last-child{padding-right:0}
td b{font-weight:600}
.num{text-align:right;white-space:nowrap}
.sub{margin-left:9px;font-size:8.5pt;color:#596679}
.pill{display:inline-flex;align-items:center;gap:6px;padding:2px 9px 2px 7px;border-radius:999px;background:#EEF2F7;font-size:8.5pt;font-weight:600;white-space:nowrap}
.pill .dot{width:7px;height:7px}
.sum td{border-top:1.5px solid #14202E;font-weight:700;break-before:avoid}.sum b{font-weight:700}
.note{margin-top:10px;font-size:8pt;color:#596679}
footer{display:flex;justify-content:space-between;padding-top:9px;border-top:1px solid #DCE3EC;font-size:7pt;letter-spacing:.05em}
.tight{gap:14px}.tight table{font-size:9pt}.tight td{padding-top:1.5px;padding-bottom:1.5px}
.tight .pill{padding-top:1px;padding-bottom:1px;font-size:8pt}.tight .sub{font-size:8pt}
""";
}
