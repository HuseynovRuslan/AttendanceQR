using ClosedXML.Excel;

namespace AttendanceQR.Api;

/// <summary>
/// One month of «Ödənişlər» as a workbook — «Excel», for whoever counts on; the page to hand over is
/// <see cref="BillingReportHtml"/>.
///
/// Pure, like <see cref="TenantListSheet"/>, so the file can be tested without a database. It prints the figures the
/// screen shows (the rows come from the same method), with the same four totals on top, and says in its second line
/// whether it is every company or only the ones the screen was narrowed to: the totals are of the rows printed, so a
/// list of debtors must not be read as the whole month.
/// </summary>
public static class BillingSheet
{
    /// <param name="Package">How the company is priced TODAY. The invoice does not keep the package it was priced
    /// on, so a month marked long ago can carry an amount this package would not give — hence the column's name.</param>
    /// <param name="Basis">Where the amount comes from: the sum, «fərdi qiymət», or a month already marked.</param>
    /// <param name="PaidOn">The day it was marked paid, on the company's calendar.</param>
    /// <param name="Exempt">Does not pay yet: listed, with a dash for the amount, and in none of the totals.</param>
    public sealed record Row(
        string Company,
        bool IsActive,
        string Package,
        int EmployeeCount,
        string Basis,
        decimal Amount,
        bool IsPaid,
        DateOnly? PaidOn,
        string? Note,
        bool Exempt = false);

    internal static readonly string[] Months =
    [
        "Yanvar", "Fevral", "Mart", "Aprel", "May", "İyun",
        "İyul", "Avqust", "Sentyabr", "Oktyabr", "Noyabr", "Dekabr",
    ];

    private static readonly string[] Headers =
    [
        "№", "Şirkət", "Hazırkı paket", "İşçi sayı", "Hesablama", "Məbləğ (₼)", "Status", "Ödəniş tarixi", "Qeyd",
    ];

    /// <summary>No «₼» in here, ever: Excel on a Russian Windows draws a manat sign inside a number format as «₽» — the
    /// right figure in the wrong currency. As plain text (a label, a header) it is drawn as it is.</summary>
    private const string Money = "#,##0.00";
    private const int AmountColumn = 6;

    public static byte[] Build(int year, int month, IReadOnlyList<Row> rows, bool isSelection, DateOnly today)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add($"{Months[month - 1]} {year}");
        var cols = Headers.Length;

        ws.Cell(1, 1).Value = $"QRLog — ödənişlər hesabatı: {Months[month - 1]} {year}";
        ws.Range(1, 1, 1, cols).Merge();
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;

        ws.Cell(2, 1).Value = (isSelection
            ? $"Seçilmiş {rows.Count} şirkət (bütün şirkətlər deyil)"
            : $"Bütün şirkətlər ({rows.Count})") + $" · Çıxarış tarixi: {today:dd.MM.yyyy}";
        ws.Range(2, 1, 2, cols).Merge();
        ws.Cell(2, 1).Style.Font.Italic = true;
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#54647A");

        var payers = rows.Where(x => !x.Exempt).ToList();
        var billed = payers.Sum(x => x.Amount);
        var collected = payers.Where(x => x.IsPaid).Sum(x => x.Amount);
        Total(4, "Gözlənilən (₼)", billed);
        Total(5, "Yığılıb (₼)", collected, "#1E7A46");
        Total(6, "Gözləyir (₼)", billed - collected, billed > collected ? "#B4532A" : null);
        ws.Cell(7, 2).Value = "Ödəyən şirkət";
        ws.Cell(7, 3).Value = $"{payers.Count(x => x.IsPaid)} / {payers.Count}";
        ws.Cell(8, 2).Value = "Hələ ödəniş etmir";
        ws.Cell(8, 3).Value = rows.Count - payers.Count;
        ws.Range(7, 3, 8, 3).Style.Font.Bold = true;
        ws.Range(4, 3, 8, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;

        const int headerRow = 10;
        for (var i = 0; i < cols; i++)
            ws.Cell(headerRow, i + 1).Value = Headers[i];

        var head = ws.Range(headerRow, 1, headerRow, cols);
        head.Style.Font.Bold = true;
        head.Style.Fill.BackgroundColor = XLColor.FromHtml("#315CEB");
        head.Style.Font.FontColor = XLColor.White;
        head.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        var r = headerRow + 1;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = r - headerRow;
            ws.Cell(r, 2).Value = x.IsActive ? x.Company : $"{x.Company} (deaktiv)";
            ws.Cell(r, 3).Value = x.Package;
            ws.Cell(r, 4).Value = x.EmployeeCount;
            ws.Cell(r, 5).Value = x.Basis;
            // A number, so the accountant can add it up; the currency is in the header.
            if (x.Exempt)
                ws.Cell(r, AmountColumn).Value = "—";
            else
                ws.Cell(r, AmountColumn).Value = x.Amount;
            ws.Cell(r, AmountColumn).Style.NumberFormat.Format = Money;
            ws.Cell(r, AmountColumn).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
            ws.Cell(r, 7).Value = x.Exempt ? "Ödəniş etmir" : x.IsPaid ? "Ödənilib" : "Gözləyir";
            ws.Cell(r, 7).Style.Font.FontColor = XLColor.FromHtml(x.Exempt ? "#68788E" : x.IsPaid ? "#1E7A46" : "#B4532A");
            ws.Cell(r, 8).Value = x.PaidOn is { } paid ? paid.ToString("dd.MM.yyyy") : string.Empty;
            ws.Cell(r, 9).Value = x.Note ?? string.Empty;
            r++;
        }

        if (rows.Count > 0)
        {
            ws.Cell(r, 2).Value = "Cəmi";
            // Written out rather than as a formula: a phone's file preview shows an uncalculated formula as blank.
            ws.Cell(r, AmountColumn).Value = billed;
            ws.Cell(r, AmountColumn).Style.NumberFormat.Format = Money;
            var sum = ws.Range(r, 1, r, cols);
            sum.Style.Font.Bold = true;
            sum.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FD");

            var table = ws.Range(headerRow, 1, r, cols);
            table.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            table.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        }
        else
        {
            ws.Cell(r, 1).Value = "Bu ay üçün faktura yoxdur.";
            ws.Range(r, 1, r, cols).Merge();
        }

        // Sized by the table, not by the title above it.
        ws.Columns().AdjustToContents(4, r);
        ws.SheetView.FreezeRows(headerRow);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);
        ws.PageSetup.SetRowsToRepeatAtTop(headerRow, headerRow);

        using var stream = new MemoryStream();
        wb.SaveAs(stream);
        return stream.ToArray();

        void Total(int row, string label, decimal value, string? color = null)
        {
            ws.Cell(row, 2).Value = label;
            var cell = ws.Cell(row, 3);
            cell.Value = value;
            cell.Style.NumberFormat.Format = Money;
            cell.Style.Font.Bold = true;
            if (color is not null)
                cell.Style.Font.FontColor = XLColor.FromHtml(color);
        }
    }
}
