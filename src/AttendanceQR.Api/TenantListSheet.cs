using ClosedXML.Excel;

namespace AttendanceQR.Api;

/// <summary>
/// The operator console's companies list as a workbook — «İxrac et» / «Seçilənləri ixrac et».
///
/// Pure, like <see cref="PaperRosterSheet"/>, so the file can be tested without a database. It prints the
/// same columns the list shows plus the profile the list has no room for (VÖEN, sector, the responsible
/// person), and it says in its own second line whether it is the whole platform or a selection — a
/// narrowed export that hides the narrowing is the file somebody later reads as everything.
/// </summary>
public static class TenantListSheet
{
    public sealed record Row(
        string DisplayName,
        string Host,
        string? TaxId,
        string? Industry,
        string? ContactName,
        string? ContactEmail,
        string? ContactPhone,
        int EmployeeCount,
        int LocationCount,
        string? LastScanDate,
        bool IsActive,
        DateTime CreatedAtUtc,
        string? Plan);

    private static readonly string[] Headers =
    [
        "Şirkət", "Ünvan", "VÖEN", "Fəaliyyət sahəsi", "Məsul şəxs", "E-poçt", "Telefon",
        "İşçi sayı", "Filial", "Son skan", "Status", "Qeydiyyat tarixi", "Plan",
    ];

    public static byte[] Build(IReadOnlyList<Row> rows, bool isSelection, DateOnly today)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Şirkətlər");
        var cols = Headers.Length;

        ws.Cell(1, 1).Value = "QRLog — şirkətlər";
        ws.Range(1, 1, 1, cols).Merge();
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;

        ws.Cell(2, 1).Value = (isSelection
            ? $"Seçilmiş {rows.Count} şirkət"
            : $"Bütün şirkətlər ({rows.Count})") + $" · Məlumat tarixi: {today:dd.MM.yyyy}";
        ws.Range(2, 1, 2, cols).Merge();
        ws.Cell(2, 1).Style.Font.Italic = true;
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#54647A");

        const int headerRow = 4;
        for (var i = 0; i < cols; i++)
            ws.Cell(headerRow, i + 1).Value = Headers[i];

        var head = ws.Range(headerRow, 1, headerRow, cols);
        head.Style.Font.Bold = true;
        head.Style.Fill.BackgroundColor = XLColor.FromHtml("#315CEB");
        head.Style.Font.FontColor = XLColor.White;
        head.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        head.Style.Alignment.WrapText = true;

        var r = headerRow + 1;
        foreach (var t in rows)
        {
            ws.Cell(r, 1).Value = t.DisplayName;
            ws.Cell(r, 2).Value = t.Host;
            // Text, not a number: a VÖEN is an identifier, and Excel would print a ten-digit one in E-notation.
            ws.Cell(r, 3).SetValue(t.TaxId ?? string.Empty);
            ws.Cell(r, 4).Value = t.Industry ?? string.Empty;
            ws.Cell(r, 5).Value = t.ContactName ?? string.Empty;
            ws.Cell(r, 6).Value = t.ContactEmail ?? string.Empty;
            // A leading zero, the way people read it back to each other; Excel would eat it from a number.
            ws.Cell(r, 7).Value = string.IsNullOrWhiteSpace(t.ContactPhone) ? string.Empty : $"0{t.ContactPhone}";
            ws.Cell(r, 8).Value = t.EmployeeCount;
            ws.Cell(r, 9).Value = t.LocationCount;
            ws.Cell(r, 10).Value = t.LastScanDate is { } d && DateOnly.TryParse(d, out var day)
                ? day.ToString("dd.MM.yyyy")
                : "Hələ skan yoxdur";
            ws.Cell(r, 11).Value = t.IsActive ? "Aktiv" : "Passiv";
            ws.Cell(r, 12).Value = t.CreatedAtUtc.ToString("dd.MM.yyyy");
            ws.Cell(r, 13).Value = t.Plan ?? string.Empty;
            if (!t.IsActive)
                ws.Range(r, 1, r, cols).Style.Font.FontColor = XLColor.FromHtml("#68788E");
            r++;
        }

        if (rows.Count > 0)
        {
            var table = ws.Range(headerRow, 1, r - 1, cols);
            table.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            table.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        }
        else
        {
            ws.Cell(headerRow + 1, 1).Value = "Şirkət yoxdur.";
            ws.Range(headerRow + 1, 1, headerRow + 1, cols).Merge();
        }

        ws.Columns().AdjustToContents();
        ws.SheetView.FreezeRows(headerRow);

        using var stream = new MemoryStream();
        wb.SaveAs(stream);
        return stream.ToArray();
    }
}
