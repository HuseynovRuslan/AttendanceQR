using System.Globalization;
using ClosedXML.Excel;

namespace AttendanceQR.Application.Reporting;

public interface IExcelReportExporter
{
    byte[] Build(AttendanceReport report);

    /// <summary>Renders the payroll (Maaş) report to a formatted .xlsx — AZN money columns, the
    /// accountant's hand-off.</summary>
    byte[] BuildPayroll(PayrollReport report);

    /// <summary>Renders the monthly timesheet (Tabel) — the days-across-employees grid the accountant
    /// reconciles, with the code legend on the sheet so it stands on its own once printed.</summary>
    byte[] BuildTabel(TabelReport report);
}

/// <summary>Renders an <see cref="AttendanceReport"/> to a formatted .xlsx via ClosedXML (MIT).</summary>
public sealed class ExcelReportExporter : IExcelReportExporter
{
    // No "Late Count": every employee keeps their own hours, so a location-wide shift cannot say who
    // was late. AttendanceReport still carries the figure — only the sheet omits it.
    // Azerbaijani, like every other thing a person in this product reads. This sheet was the last
    // English surface left, and it is a file that gets printed and handed to somebody.
    //
    // Leave is FIVE columns, not one. It was «Leave Days» — a single number in which «Məzuniyyət»,
    // «Xəstəlik», «Ödənişsiz» and «İstirahət» were indistinguishable, and the reader could only read
    // it as annual leave. On production that one column was hiding 495 days of annual leave, 415 of
    // rest, 31 of sick and 23 unpaid. They are four different entitlements — sick needs a medical
    // certificate and comes from a different budget; unpaid is not paid at all — and an accountant
    // cannot recover one from the other after the fact.
    private static readonly string[] Headers =
        {
            "İşçi", "Filial", "Sənəd üzrə", "İş günü", "Qayıb", "İşlənmiş saat", "Əlavə saat",
            "Məzuniyyət", "Xəstəlik", "Ödənişsiz", "İstirahət", "Ezamiyyət", "İcazə",
            "Tez çıxma (saat)", "Tez gəlmə (saat)",
            // SEC-003: which of these days rest on a phone's clock (an offline scan), and how many of those are in doubt
            // and unchecked. Last, so every column a reader already knows stays where it was.
            "Oflayn gün", "Şübhəli oflayn (yoxlanılmayıb)"
        };

    /// <summary>
    /// Hourly leave («saatlıq icazə»): columns of their own after the rest, and only when the period has some. A
    /// company without the module — or a month without a single approved hour — keeps the exact layout its accountant
    /// copies from. «İşlənmiş saat» stays presence only; the leave sits beside it, never inside it, and
    /// «Ödənişə hesablanan saat» is worked hours plus the paid leave that was not spent at work, so an hour is never
    /// counted twice.
    /// </summary>
    private static readonly string[] HourlyLeaveHeaders =
        {
            "Saatlıq icazə (saat)", "Ödənişli icazə (saat)", "Ödənişsiz icazə (saat)", "Ödənişə hesablanan saat"
        };

    /// <summary>
    /// The site-by-site line the summary sheet is made of. Same shape as the detail sheet's columns,
    /// minus the two early-hours diagnostics — a summary that repeats every column of the table under
    /// it is not a summary, and nobody decides anything from "tez gəlmə" totalled across a park.
    /// </summary>
    private static readonly string[] SummaryHeaders =
        {
            "Ərazi", "İşçi sayı", "Sənəd üzrə kənar", "İş günü", "Qayıb", "İşlənmiş saat", "Əlavə saat",
            "Məzuniyyət", "Xəstəlik", "Ödənişsiz", "İstirahət", "Ezamiyyət", "İcazə"
        };

    // The daily board's workbook (DayBoardSheet) already prints a summary in these colours, and this
    // report is read by the same people on the same morning. Two summary sheets of the same company
    // that look like they came from different products is how a reader starts checking one against
    // the other instead of reading either.
    private static readonly XLColor HeaderBlue = XLColor.FromHtml("#1E70C8");
    private static readonly XLColor TotalBand = XLColor.FromHtml("#FFF4CE");
    // The tabel's «Gözlənilir» code (ReportQueryService.CodePending) and its neutral fill.
    private const string PendingCode = "G";
    private static readonly XLColor PendingFill = XLColor.FromHtml("#E9EDF2");
    // SEC-003: a day whose offline (phone) time is in doubt and nobody has checked yet — amber, and «!» beside the code.
    private static readonly XLColor OfflineSuspectFill = XLColor.FromHtml("#FDE68A");
    private const string OfflineSuspectMark = "!";

    /// <summary>Azerbaijani collation, so «Ə» and «İ» sort where a reader expects rather than after Z.</summary>
    private static readonly StringComparer Az = BuildAz();

    private static StringComparer BuildAz()
    {
        try
        {
            return StringComparer.Create(CultureInfo.GetCultureInfo("az"), ignoreCase: true);
        }
        catch (CultureNotFoundException)
        {
            // A container without the Azerbaijani locale data still has to produce a file.
            return StringComparer.OrdinalIgnoreCase;
        }
    }

    public byte[] Build(AttendanceReport report)
    {
        using var workbook = new XLWorkbook();

        // The summary goes FIRST, because it is what the file is opened for. Until now this export
        // was one flat list of every employee in the company, and the reader's first act on receiving
        // it was to rebuild it into exactly this table by hand — the same complaint that produced the
        // daily board's two-sheet workbook. The period figures are per SITE here: "how did Fəvvarələr
        // do this month" is answerable on one screen instead of by filtering four hundred rows.
        BuildRangeSummary(workbook, report);

        var ws = workbook.Worksheets.Add("Davamiyyət");
        var hourly = report.Rows.Any(x => x.HourlyLeaveHours > 0);
        var lastCol = Headers.Length + (hourly ? HourlyLeaveHeaders.Length : 0);

        // Title block.
        var title = ws.Range(1, 1, 1, Headers.Length).Merge();
        title.Value = $"Davamiyyət hesabatı — {PeriodLabel(report.From, report.To)}";
        title.Style.Font.Bold = true;
        title.Style.Font.FontSize = 14;

        ws.Cell(2, 1).Value = $"Əhatə: {report.ScopeLabel}";
        ws.Cell(3, 1).Value = $"Dövr: {report.From:dd.MM.yyyy} — {report.To:dd.MM.yyyy}";

        // Header row.
        const int headerRow = 5;
        var heads = hourly ? Headers.Concat(HourlyLeaveHeaders).ToArray() : Headers;
        for (var c = 0; c < heads.Length; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.Value = heads[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.LightGray;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }

        // Data rows.
        var r = headerRow + 1;
        foreach (var row in report.Rows)
        {
            ws.Cell(r, 1).Value = row.EmployeeName;
            ws.Cell(r, 2).Value = row.LocationName;
            // Blank for almost everybody, and that is the point: the few filled cells are the people
            // whose paperwork names another company, which is the question this column exists to
            // answer without anybody having to ask a branch manager.
            ws.Cell(r, 3).Value = PaperLabel(row);
            ws.Cell(r, 4).Value = row.WorkDays;
            ws.Cell(r, 5).Value = row.AbsentDays;
            ws.Cell(r, 6).Value = row.TotalWorkedHours;
            ws.Cell(r, 7).Value = row.OvertimeHours;
            ws.Cell(r, 8).Value = row.VacationDays;
            ws.Cell(r, 9).Value = row.SickDays;
            ws.Cell(r, 10).Value = row.UnpaidDays;
            ws.Cell(r, 11).Value = row.RestDays;
            ws.Cell(r, 12).Value = row.TripDays;
            ws.Cell(r, 13).Value = row.PermissionDays;
            ws.Cell(r, 14).Value = row.EarlyLeaveHours;
            ws.Cell(r, 15).Value = row.EarlyArriveHours;
            ws.Cell(r, 16).Value = row.OfflineDays;
            ws.Cell(r, 17).Value = row.OfflineSuspectDays;
            if (row.OfflineSuspectDays > 0)
                ws.Cell(r, 17).Style.Fill.BackgroundColor = OfflineSuspectFill;
            if (hourly)
            {
                // After every fixed column (Headers, the offline pair included), in HourlyLeaveHeaders' order.
                ws.Cell(r, Headers.Length + 1).Value = row.HourlyLeaveHours;
                ws.Cell(r, Headers.Length + 2).Value = row.PaidLeaveHours;
                ws.Cell(r, Headers.Length + 3).Value = row.UnpaidLeaveHours;
                ws.Cell(r, Headers.Length + 4).Value = row.PayableHours;
            }
            for (var c = 1; c <= lastCol; c++)
                ws.Cell(r, c).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            r++;
        }

        // Totals row.
        ws.Cell(r, 1).Value = "CƏMİ";
        ws.Cell(r, 4).Value = report.Totals.WorkDays;
        ws.Cell(r, 5).Value = report.Totals.AbsentDays;
        ws.Cell(r, 6).Value = report.Totals.TotalWorkedHours;
        ws.Cell(r, 7).Value = report.Totals.OvertimeHours;
        ws.Cell(r, 8).Value = report.Totals.VacationDays;
        ws.Cell(r, 9).Value = report.Totals.SickDays;
        ws.Cell(r, 10).Value = report.Totals.UnpaidDays;
        ws.Cell(r, 11).Value = report.Totals.RestDays;
        ws.Cell(r, 12).Value = report.Totals.TripDays;
        ws.Cell(r, 13).Value = report.Totals.PermissionDays;
        ws.Cell(r, 14).Value = report.Totals.EarlyLeaveHours;
        ws.Cell(r, 15).Value = report.Totals.EarlyArriveHours;
        ws.Cell(r, 16).Value = report.Rows.Sum(x => x.OfflineDays);
        ws.Cell(r, 17).Value = report.Rows.Sum(x => x.OfflineSuspectDays);
        if (hourly)
        {
            ws.Cell(r, Headers.Length + 1).Value = report.Totals.HourlyLeaveHours;
            ws.Cell(r, Headers.Length + 2).Value = report.Totals.PaidLeaveHours;
            ws.Cell(r, Headers.Length + 3).Value = report.Totals.UnpaidLeaveHours;
            ws.Cell(r, Headers.Length + 4).Value = report.Totals.PayableHours;
        }
        var totalRange = ws.Range(r, 1, r, lastCol);
        totalRange.Style.Font.Bold = true;
        totalRange.Style.Fill.BackgroundColor = XLColor.LightYellow;
        totalRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

        ws.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    // Azerbaijani + AZN — this sheet goes straight to the accountant, so it speaks their language.
    /// <summary>
    /// One line per site for the whole period, and a CƏMİ line under them.
    ///
    /// Every figure is summed from the SAME rows the detail sheet prints — never from a second query.
    /// A summary that can disagree with the table behind it is worse than no summary, because the
    /// reader has no way to tell which of the two is lying.
    /// </summary>
    private static void BuildRangeSummary(XLWorkbook wb, AttendanceReport report)
    {
        var ws = wb.Worksheets.Add("Xülasə");
        var cols = SummaryHeaders.Length;

        ws.Cell(1, 1).Value = $"Davamiyyət hesabatı — {PeriodLabel(report.From, report.To)}";
        ws.Range(1, 1, 1, cols).Merge();
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        ws.Cell(2, 1).Value = $"Əhatə: {report.ScopeLabel}";
        ws.Range(2, 1, 2, cols).Merge();
        ws.Cell(2, 1).Style.Font.Italic = true;
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#555555");
        ws.Cell(2, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        const int headerRow = 4;
        for (var i = 0; i < cols; i++)
            ws.Cell(headerRow, i + 1).Value = SummaryHeaders[i];

        var head = ws.Range(headerRow, 1, headerRow, cols);
        head.Style.Font.Bold = true;
        head.Style.Fill.BackgroundColor = HeaderBlue;
        head.Style.Font.FontColor = XLColor.White;
        head.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        head.Style.Alignment.WrapText = true;

        var groups = report.Rows
            .GroupBy(x => string.IsNullOrWhiteSpace(x.LocationName) ? "—" : x.LocationName)
            .OrderBy(g => g.Key, Az)
            .ToList();

        var r = headerRow + 1;
        foreach (var g in groups)
        {
            Write(r, g.Key, g.ToList());
            r++;
        }

        // Summed from the lines above, not from report.Totals: this sheet's own table has to add up.
        ws.Cell(r, 1).Value = "CƏMİ";
        WriteFigures(r, report.Rows);
        var total = ws.Range(r, 1, r, cols);
        total.Style.Font.Bold = true;
        total.Style.Fill.BackgroundColor = TotalBand;

        var table = ws.Range(headerRow, 1, r, cols);
        table.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        table.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        ws.Range(headerRow + 1, 2, r, cols).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        ws.Column(1).Width = 30;
        for (var c = 2; c <= cols; c++)
            ws.Column(c).Width = 12;
        ws.SheetView.FreezeRows(headerRow);

        void Write(int row, string site, IReadOnlyCollection<EmployeeReportRow> people)
        {
            ws.Cell(row, 1).Value = site;
            WriteFigures(row, people);
        }

        void WriteFigures(int row, IReadOnlyCollection<EmployeeReportRow> people)
        {
            // Headcount counts PEOPLE, not rows — the report is one row per employee today, and a
            // distinct count keeps that true if it ever stops being.
            ws.Cell(row, 2).Value = people.Select(x => x.EmployeeId).Distinct().Count();
            // How many of them are here but on another company's books. The owner's actual question
            // — "how many borrowed people work at this site" — answered in one cell per site.
            ws.Cell(row, 3).Value = people.Count(x => !string.IsNullOrWhiteSpace(x.PaperEmployer));
            ws.Cell(row, 4).Value = people.Sum(x => x.WorkDays);
            ws.Cell(row, 5).Value = people.Sum(x => x.AbsentDays);
            ws.Cell(row, 6).Value = Math.Round(people.Sum(x => x.TotalWorkedHours), 1);
            ws.Cell(row, 7).Value = Math.Round(people.Sum(x => x.OvertimeHours), 1);
            ws.Cell(row, 8).Value = people.Sum(x => x.VacationDays);
            ws.Cell(row, 9).Value = people.Sum(x => x.SickDays);
            ws.Cell(row, 10).Value = people.Sum(x => x.UnpaidDays);
            ws.Cell(row, 11).Value = people.Sum(x => x.RestDays);
            ws.Cell(row, 12).Value = people.Sum(x => x.TripDays);
            ws.Cell(row, 13).Value = people.Sum(x => x.PermissionDays);
        }
    }

    /// <summary>«Bakı Abadlıq Xidməti / Nərimanov Ofis», or just the company when no site is named.
    /// Empty — not a dash — when there is no discrepancy, so the column stays quiet on the many and
    /// the eye lands on the few.</summary>
    private static string PaperLabel(EmployeeReportRow row) =>
        string.IsNullOrWhiteSpace(row.PaperEmployer)
            ? string.Empty
            : string.IsNullOrWhiteSpace(row.PaperSite)
                ? row.PaperEmployer
                : $"{row.PaperEmployer} / {row.PaperSite}";

    /// <summary>
    /// «1–8 sentyabr 2026» — the period as somebody says it out loud, with the month and year written
    /// once when they are shared. «2026-09-01 — 2026-09-08» is still on the sheet below for anyone
    /// reconciling; this is the line at the top of the page.
    /// </summary>
    private static string PeriodLabel(DateOnly from, DateOnly to)
    {
        var month = AzMonths.Select(m => m.ToLowerInvariant()).ToArray();

        if (from == to) return $"{from.Day} {month[from.Month - 1]} {from.Year}";
        if (from.Year != to.Year)
            return $"{from.Day} {month[from.Month - 1]} {from.Year} – {to.Day} {month[to.Month - 1]} {to.Year}";
        if (from.Month != to.Month)
            return $"{from.Day} {month[from.Month - 1]} – {to.Day} {month[to.Month - 1]} {to.Year}";
        return $"{from.Day}–{to.Day} {month[from.Month - 1]} {from.Year}";
    }

    private static readonly string[] PayrollHeaders =
        {
            "İşçi", "Filial", "Aylıq maaş", "İş günü", "Gəlib", "Qayıb",
            // «Məzuniyyət/İcazə» was one column holding four entitlements plus permission hours.
            // This sheet goes to an accountant, who has to treat sick and unpaid differently from
            // annual leave and cannot un-add them once they are summed.
            "Məzuniyyət", "Xəstəlik", "Ödənişsiz", "İstirahət", "Ezamiyyət", "İcazə",
            "Əlavə saat", "Günlük", "Çıxılan", "Ödəniləcək", "Tez çıxma (saat)", "Tez gəlmə (saat)",
            // DAT-002 / DAT-003 (2026-12): what «Ödəniləcək» is now counted from. Appended, so every column an
            // accountant already copies from stays where it was. «İş günü» above is the person's working days INSIDE
            // the period and the employment; «Norma» the whole month's, the divisor of «Günlük».
            // «Qayıb (çıxılan gün)» and «Ödənişsiz (tutulan iş günü)» are the days «Çıxılan» was charged for, so the
            // sheet multiplies out on its own: «Qayıb» above counts every absence, «Ödənişsiz» every calendar day.
            "Norma (iş günü)", "Hesablanan", "Qayıb (çıxılan gün)", "Ödənişsiz (tutulan iş günü)",
            "İşə qəbul", "İşdən çıxma", "Qeyd"
        };
    private const string Money = "#,##0.00";

    /// <summary>
    /// The words for <see cref="PayrollRow.Notes"/> on paper — the same sentences the screen shows (PayrollPage), so the
    /// accountant who reads the file and the one who reads the screen are told the same thing.
    /// </summary>
    public static string PayrollNoteText(string code) => code switch
    {
        "Prorated" => "Maaş əmək müddətinə düşən iş günlərinə mütənasib hesablanıb (işə qəbul / işdən çıxma tarixi)",
        "NoHireDate" => "İşə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən işləmiş sayılır, halbuki hesab dövrün " +
                        "ortasında aktivləşib və ya ilk davamiyyət dövrün ortasındadır (yeni işçi ola bilər); maaş dövrün " +
                        "əvvəlindən hesablanıb — yoxlayın, tarixi işçi profilində daxil edin",
        "NoTerminationDate" => "Hesab deaktivdir, işdən çıxma tarixi yazılmayıb — maaş dövrün sonuna qədər hesablanıb",
        "WorkedOutsideEmployment" => "İşə qəbul tarixindən əvvəl və ya çıxma tarixindən sonra iş günü var — ödənilməyib",
        "AbsentOutsideEmployment" => "İşə qəbul tarixindən əvvəl və ya çıxma tarixindən sonra qayıb var — çıxılmayıb",
        "CalendarNorm" => "Qrafikdə bu ay iş günü yoxdur — norma təqvim günləri ilə götürülüb",
        "AbsentOnNonWorkingDay" => "Qrafikə görə iş günü olmayan gündə «Qayıb» var — çıxılıb, yoxlayın",
        "DayOffOnWorkingDay" => "İstirahət kimi yazılmış gün hazırkı qrafikə görə iş günüdür (qrafik sonradan dəyişib?) — " +
                                "norma hazırkı qrafiklə hesablanıb, yoxlayın",
        "UnpaidLeaveWithoutDays" => "Keçmiş iş günlərində ödənişsiz məzuniyyət var, amma gün qeydi yoxdur (məs. deaktiv " +
                                    "hesab) — çıxılmayıb, yoxlayın",
        "EmploymentUnknown" => "İşə qəbul tarixi qeyd olunmayıb — əmək müddəti məlum deyil; dövrün əvvəlindən işləmiş " +
                               "sayılır, maaş belə hesablanıb (tarix təxmin edilmir) — yoxlayın",
        "MissingDayRows" => "Davamiyyət qeydi olmayan iş günləri var — maaşa daxildir, çıxılmayıb (tabeldə «Q» görünə " +
                            "bilər), yoxlayın",
        "OtherBranchDays" => "Dövrdə başqa filialda qeydə alınmış günlər var — maaş o filialın cədvəlində də hesablanır; " +
                             "yalnız şirkət üzrə ümumi hesabatdan ödəyin",
        "PendingDecisions" => "Qərar gözlənilir (saxlanılmış skan / yoxlama gözləyən qeyd) — qərar veriləndə gün yenidən " +
                              "hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın",
        _ => code,
    };

    /// <summary>The words for one line's note, with the line's own count where the note has one.</summary>
    public static string PayrollNoteText(string code, PayrollRow row) => code switch
    {
        "MissingDayRows" when row.MissingDayRows > 0 =>
            $"{row.MissingDayRows} iş günü üçün davamiyyət qeydi yoxdur — maaşa daxildir, çıxılmayıb (tabeldə «Q» " +
            "görünə bilər), yoxlayın",
        "UnpaidLeaveWithoutDays" when row.UnpaidLeaveWithoutDayRows > 0 =>
            $"{row.UnpaidLeaveWithoutDayRows} keçmiş iş günü qeydə alınmış ödənişsiz məzuniyyətə düşür, amma gün qeydi " +
            "yoxdur (məs. deaktiv hesab) — maaşa daxildir, çıxılmayıb, yoxlayın",
        "OtherBranchDays" when row.OtherBranchDays > 0 =>
            $"{row.OtherBranchDays} gün başqa filialda qeydə alınıb — maaş o filialın cədvəlində də hesablanır; yalnız " +
            "şirkət üzrə ümumi hesabatdan ödəyin",
        "PendingDecisions" when row.PendingDecisions > 0 =>
            $"{row.PendingDecisions} qərar gözlənilir ({PendingDecisionParts(row)}) — qərar veriləndə gün yenidən " +
            "hesablanır və məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın",
        // A period across months: with no hire date every month of it is paid from its 1st — a person who started in the
        // last month is paid the months before too (RQ-07). Said on the line, never guessed into a date.
        "NoHireDate" when row.Months is { Count: > 1 } months =>
            PayrollNoteText(code) + $"; dövr {months.Count} ayı əhatə edir — işə sonrakı ayda başlayıbsa, əvvəlki aylar " +
            "da ödənilir",
        _ => PayrollNoteText(code),
    };

    /// <summary>«1 saxlanılmış skan, 2 yoxlama gözləyən qeyd» — the two lists on «Problemlər» a line's decisions wait in.</summary>
    public static string PendingDecisionParts(PayrollRow row)
    {
        var parts = new List<string>(2);
        if (row.PendingKeptScans > 0) parts.Add($"{row.PendingKeptScans} saxlanılmış skan");
        if (row.PendingReviews > 0) parts.Add($"{row.PendingReviews} yoxlama gözləyən qeyd");
        return string.Join(", ", parts);
    }

    /// <summary>The notes that say no hire date is entered: the line counts the person as employed from the period's start.</summary>
    public static bool IsHireDateUnknown(string code) => code is "NoHireDate" or "EmploymentUnknown";

    /// <summary>The calendar months a period touches — 2 for 1 November – 31 December.</summary>
    public static int MonthsSpanned(DateOnly from, DateOnly to) =>
        (to.Year - from.Year) * 12 + to.Month - from.Month + 1;

    /// <summary>The notes that say the person's employment period is not known — nothing entered where it matters.</summary>
    public static bool IsEmploymentUnknown(string code) => code is "NoHireDate" or "EmploymentUnknown" or "NoTerminationDate";

    private static string Day(DateOnly d) => d.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);

    public byte[] BuildPayroll(PayrollReport report)
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("Maaş");

        var title = ws.Range(1, 1, 1, PayrollHeaders.Length).Merge();
        // Item 4 of 08.12.2026 (decision list Q-12): which sheet the final pay is read from is said where the eye starts —
        // the company-level «Hamısı» is the final payroll, every other one a branch view that is never paid from.
        title.Value = report.FinalPayroll ? FinalPayrollTitle : BranchViewTitle;
        title.Style.Font.Bold = true;
        title.Style.Font.FontSize = 14;
        if (!report.FinalPayroll)
        {
            title.Style.Font.FontColor = XLColor.DarkRed;
            title.Style.Fill.BackgroundColor = OtherBranchFill;
        }

        ws.Cell(2, 1).Value = $"Əhatə: {report.ScopeLabel}";
        ws.Cell(3, 1).Value = $"Dövr: {report.From:yyyy-MM-dd} — {report.To:yyyy-MM-dd}";

        const int headerRow = 5;
        for (var c = 0; c < PayrollHeaders.Length; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.Value = PayrollHeaders[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.LightGray;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }

        var r = headerRow + 1;
        foreach (var row in report.Rows)
        {
            ws.Cell(r, 1).Value = row.EmployeeName;
            ws.Cell(r, 2).Value = row.LocationName;
            // Salary not set → leave the money cells blank rather than print a misleading 0.
            if (row.MonthlySalary is { } salary)
            {
                ws.Cell(r, 3).Value = salary;
                // A period across months with different daily rates has no one rate that was charged — blank, rather
                // than a figure that multiplies out to nothing on the line.
                if (row.Months is not { Count: > 1 } || row.PerDay != 0m)
                    ws.Cell(r, 14).Value = row.PerDay;
                ws.Cell(r, 15).Value = row.Deduction;
                ws.Cell(r, 16).Value = row.Payable;
                ws.Cell(r, 20).Value = row.Accrued;
            }
            ws.Cell(r, 4).Value = row.ScheduledDays;
            ws.Cell(r, 5).Value = row.WorkDays;
            ws.Cell(r, 6).Value = row.AbsentDays;
            ws.Cell(r, 7).Value = row.VacationDays;
            ws.Cell(r, 8).Value = row.SickDays;
            ws.Cell(r, 9).Value = row.UnpaidDays;
            ws.Cell(r, 10).Value = row.RestDays;
            ws.Cell(r, 11).Value = row.TripDays;
            ws.Cell(r, 12).Value = row.PermissionDays;
            ws.Cell(r, 13).Value = row.OvertimeHours;
            ws.Cell(r, 17).Value = row.EarlyLeaveHours;
            ws.Cell(r, 18).Value = row.EarlyArriveHours;
            ws.Cell(r, 19).Value = row.NormDays;
            ws.Cell(r, 21).Value = row.DeductedAbsentDays;
            ws.Cell(r, 22).Value = row.UnpaidWorkingDays;
            // Dates, not text: the accountant sorts and filters by them.
            if (row.HireDate is { } hired)
            {
                ws.Cell(r, 23).Value = hired.ToDateTime(TimeOnly.MinValue);
                ws.Cell(r, 23).Style.DateFormat.Format = "dd.MM.yyyy";
            }
            // RQ-07: no hire date entered — the line counts the person from the period's start. Said in the cell the eye
            // looks in for the date, not left blank (a blank reads as «nothing to see»); the date is never guessed.
            else if (row.Notes?.Any(IsHireDateUnknown) == true)
            {
                ws.Cell(r, 23).Value = HireDateMissingCell;
                ws.Cell(r, 23).Style.Fill.BackgroundColor = XLColor.LightYellow;
                ws.Cell(r, 23).Style.Font.FontColor = XLColor.DarkRed;
            }
            if (row.TerminationDate is { } left)
            {
                ws.Cell(r, 24).Value = left.ToDateTime(TimeOnly.MinValue);
                ws.Cell(r, 24).Style.DateFormat.Format = "dd.MM.yyyy";
            }
            if (row.Notes is { Count: > 0 } notes)
            {
                ws.Cell(r, 25).Value = string.Join("; ", notes.Select(n => PayrollNoteText(n, row)));
                // The lines to read before paying: the whole salary paid with nothing entered, or attendance outside the
                // entered dates. A prorated line is the system doing what it was told, and is not coloured.
                if (notes.Any(n => n != "Prorated"))
                    ws.Cell(r, 25).Style.Fill.BackgroundColor = XLColor.LightYellow;
            }
            foreach (var col in new[] { 3, 14, 15, 16, 20 })
                ws.Cell(r, col).Style.NumberFormat.Format = Money;
            // Decision list Q-12: a salary this sheet shares with another branch's — the name and the amount are where
            // the eye goes when paying, so that is where the line is marked. The «Qeyd» column says why.
            if (row.OtherBranchDays > 0)
                foreach (var col in new[] { 1, 16 })
                    ws.Cell(r, col).Style.Fill.BackgroundColor = OtherBranchFill;
            for (var c = 1; c <= PayrollHeaders.Length; c++)
                ws.Cell(r, c).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            r++;
        }

        // Days a person corrected themselves (the single-admin rule): a column of its own, after the rest, and
        // only when there is one — every other sheet keeps the layout the accountants copy from.
        if (report.Rows.Any(x => x.SelfCorrectedDays > 0))
        {
            var col = PayrollHeaders.Length + 1;
            var head = ws.Cell(headerRow, col);
            head.Value = "Öz düzəlişi (gün)";
            head.Style.Font.Bold = true;
            head.Style.Fill.BackgroundColor = XLColor.LightGray;
            head.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            var line = headerRow + 1;
            foreach (var row in report.Rows)
            {
                if (row.SelfCorrectedDays > 0)
                {
                    ws.Cell(line, col).Value = row.SelfCorrectedDays;
                    ws.Cell(line, col).Style.Fill.BackgroundColor = XLColor.LightPink;
                }
                ws.Cell(line, col).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                line++;
            }
        }

        // SEC-003 — the warning beside the pay, never in it. Only when there is something to warn about: every other
        // sheet keeps the layout the accountants copy from. Payable above is computed exactly as without it.
        if (report.Rows.Any(x => x.OfflineSuspectDays > 0))
        {
            var people = report.Rows.Count(x => x.OfflineSuspectDays > 0);
            var warning = ws.Range(4, 1, 4, PayrollHeaders.Length).Merge();
            // Money only when voiding the doubtful days would change the pay — the line is priced again with them voided
            // (DAT-002/003's arithmetic). A doubtful departure moves hours, never pay; but a doubtful ARRIVAL can come to
            // nothing too — a flexible schedule, a day off, a day outside the employment dates, a month already charged in
            // full — so «only a departure» is said only when it is the reason.
            var stake = report.TotalOfflineAtStake > 0
                ? "Qeydlər saxta çıxsa, tutulma ən çox "
                  + $"{report.TotalOfflineAtStake.ToString("#,##0.00", System.Globalization.CultureInfo.InvariantCulture)} ₼ artardı. "
                : report.Rows.Any(x => x.OfflineDoubtfulPresenceDays > 0)
                    ? "Məbləğə təsir yoxdur: bu günlər ləğv edilsə də «Ödəniləcək» dəyişməz. "
                    : "Məbləğə təsir yoxdur: şübhə yalnız çıxış vaxtında və ya günün ikinci sessiyasındadır. ";
            warning.Value = $"⚠ Diqqət: {people} işçinin {report.TotalOfflineSuspectDays} günü yoxlanılmamış şübhəli oflayn "
                            + "qeydə əsaslanır (vaxt telefonun saatı ilədir). «Ödəniləcək» bu günləri iş günü sayır — maaş "
                            + "qaydası dəyişməyib. " + stake
                            + "Ödənişdən əvvəl yoxlayın: «Problemlər» → «Şübhəli oflayn qeydlər».";
            warning.Style.Font.Bold = true;
            warning.Style.Font.FontColor = XLColor.FromHtml("#9A3412");
            warning.Style.Fill.BackgroundColor = XLColor.FromHtml("#FDE68A");
            warning.Style.Alignment.WrapText = true;
            ws.Row(4).Height = 45;

            var first = PayrollHeaders.Length + 1 + (report.Rows.Any(x => x.SelfCorrectedDays > 0) ? 1 : 0);
            string[] heads = ["Şübhəli oflayn gün (yoxlanılmayıb)", "Təsir, ən çox (₼)"];
            for (var i = 0; i < heads.Length; i++)
            {
                var head = ws.Cell(headerRow, first + i);
                head.Value = heads[i];
                head.Style.Font.Bold = true;
                head.Style.Fill.BackgroundColor = XLColor.LightGray;
                head.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            }
            var line = headerRow + 1;
            foreach (var row in report.Rows)
            {
                if (row.OfflineSuspectDays > 0)
                {
                    ws.Cell(line, first).Value = row.OfflineSuspectDays;
                    ws.Cell(line, first).Style.Fill.BackgroundColor = XLColor.FromHtml("#FDE68A");
                    if (row.MonthlySalary is not null)
                    {
                        ws.Cell(line, first + 1).Value = row.OfflineAtStake;
                        ws.Cell(line, first + 1).Style.NumberFormat.Format = Money;
                    }
                }
                ws.Cell(line, first).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                ws.Cell(line, first + 1).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                line++;
            }
            ws.Cell(r, first).Value = report.TotalOfflineSuspectDays;
            ws.Cell(r, first + 1).Value = report.TotalOfflineAtStake;
            ws.Cell(r, first + 1).Style.NumberFormat.Format = Money;
            ws.Range(r, first, r, first + 1).Style.Font.Bold = true;
        }

        // AUD-05 — what still waits for a person's decision, beside the pay and never in it. A column of its own after the
        // rest, only when there is one, like the two above: every other sheet keeps the layout the accountants copy from.
        if (report.Rows.Any(x => x.PendingDecisions > 0))
        {
            var col = PayrollHeaders.Length + 1
                      + (report.Rows.Any(x => x.SelfCorrectedDays > 0) ? 1 : 0)
                      + (report.Rows.Any(x => x.OfflineSuspectDays > 0) ? 2 : 0);
            var head = ws.Cell(headerRow, col);
            head.Value = PendingDecisionsHeader;
            head.Style.Font.Bold = true;
            head.Style.Fill.BackgroundColor = XLColor.LightGray;
            head.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            var line = headerRow + 1;
            foreach (var row in report.Rows)
            {
                if (row.PendingDecisions > 0)
                {
                    ws.Cell(line, col).Value = row.PendingDecisions;
                    ws.Cell(line, col).Style.Fill.BackgroundColor = XLColor.FromHtml("#FDE68A");
                }
                ws.Cell(line, col).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                line++;
            }
            ws.Cell(r, col).Value = report.TotalPendingDecisions;
            ws.Cell(r, col).Style.Font.Bold = true;
        }

        // Hourly leave, after everything else and only when the period has some (see HourlyLeaveHeaders). The unpaid
        // hours are already inside «Çıxılan» — the note under the table says so, or the accountant deducts them twice.
        var hourly = report.Rows.Any(x => x.HourlyLeaveHours > 0);
        var hourlyCol = PayrollHeaders.Length + 1
                    + (report.Rows.Any(x => x.SelfCorrectedDays > 0) ? 1 : 0)
                    + (report.Rows.Any(x => x.OfflineSuspectDays > 0) ? 2 : 0)
                    + (report.Rows.Any(x => x.PendingDecisions > 0) ? 1 : 0);
        if (hourly)
        {
            string[] heads = ["Saatlıq icazə (saat)", "Ödənişsiz icazə (saat) *"];
            for (var i = 0; i < heads.Length; i++)
            {
                var head = ws.Cell(headerRow, hourlyCol + i);
                head.Value = heads[i];
                head.Style.Font.Bold = true;
                head.Style.Fill.BackgroundColor = XLColor.LightGray;
                head.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            }
            var line = headerRow + 1;
            foreach (var row in report.Rows)
            {
                ws.Cell(line, hourlyCol).Value = row.HourlyLeaveHours;
                ws.Cell(line, hourlyCol + 1).Value = row.UnpaidLeaveHours;
                ws.Cell(line, hourlyCol).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                ws.Cell(line, hourlyCol + 1).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                line++;
            }
            ws.Cell(r, hourlyCol).Value = Math.Round(report.Rows.Sum(x => x.HourlyLeaveHours), 2);
            ws.Cell(r, hourlyCol + 1).Value = Math.Round(report.Rows.Sum(x => x.UnpaidLeaveHours), 2);
        }

        ws.Cell(r, 1).Value = "CƏMİ";
        ws.Cell(r, 3).Value = report.TotalMonthlySalary;
        ws.Cell(r, 15).Value = report.TotalDeduction;
        ws.Cell(r, 16).Value = report.TotalPayable;
        ws.Cell(r, 20).Value = report.TotalAccrued;
        foreach (var col in new[] { 3, 15, 16, 20 })
            ws.Cell(r, col).Style.NumberFormat.Format = Money;
        var totalRange = ws.Range(r, 1, r, hourly ? hourlyCol + 1 : PayrollHeaders.Length);
        totalRange.Style.Font.Bold = true;
        totalRange.Style.Fill.BackgroundColor = XLColor.LightYellow;
        totalRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

        ws.Columns().AdjustToContents();

        // Item 4 of 08.12.2026 (decision list Q-12): a branch view says under its title that it is not the final pay — after
        // the columns are sized, like every notice here, so column A keeps its width.
        if (!report.FinalPayroll)
        {
            ws.Cell(2, 1).Value = $"Əhatə: {report.ScopeLabel} — {BranchViewNotice}";
            ws.Cell(2, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Style.Font.FontColor = XLColor.DarkRed;
        }

        // What the money covers, above the table. A period running past today is counted only up to today — the rest
        // is a forecast, on a sheet of its own, so nobody pays a month-to-date figure as a month or a forecast as money
        // earned. (Written after the columns are sized, like the formula below, so column A keeps its width.)
        if (report.ForecastFrom is not null)
        {
            ws.Cell(3, 1).Value = $"Dövr: {report.From:yyyy-MM-dd} — {report.To:yyyy-MM-dd}" + (report.ActualTo is { } actualTo
                ? $". Faktiki hesablama: {Day(report.From)} — {Day(actualTo)} (bu günə qədər). Qalan günlər bu cədvələ " +
                  "daxil deyil — proqnoz «Proqnoz» vərəqindədir."
                : HasForecastSheet(report)
                    ? ". Dövr hələ başlamayıb — faktiki hesablama yoxdur; proqnoz «Proqnoz» vərəqindədir."
                    : NotStartedText);
            ws.Cell(3, 1).Style.Font.Bold = true;
        }
        // Said at the top, not only in the «Qeyd» column: lines whose employment period nobody entered are paid on an
        // assumption, and the dates are never guessed.
        var unknown = report.Rows.Count(x => x.Notes?.Any(IsEmploymentUnknown) == true);
        if (unknown > 0)
        {
            var text = EmploymentNoticeText(report, unknown);
            // Row 4 is the sheet's one line for warnings, and another may already stand there (the offline-scan notice
            // of SEC-003, say): added under it, never written over it.
            var notice = ws.Cell(4, 1);
            var already = notice.GetString();
            notice.Value = already.Length == 0 ? text : already + "\n" + text;
            notice.Style.Font.Bold = true;
            notice.Style.Font.FontColor = XLColor.DarkRed;
            if (already.Length > 0)
            {
                notice.Style.Alignment.WrapText = true;
                // Room for the hire-date counts the notice now carries (RQ-07).
                ws.Row(4).Height = Math.Max(ws.Row(4).Height, 90);
            }
        }
        // Decision list Q-12: lines whose salary another branch's table counts too. Row 4 again, under whatever notice
        // already stands there — never over it.
        AddOtherBranchNotice(ws, report);
        // AUD-05: lines with decisions still waiting. Row 4, under every notice above.
        AddPendingDecisionsNotice(ws, report);

        // How «Ödəniləcək» is counted, under the table — the sheet travels without the screen that explains it. Written
        // AFTER the columns are sized, or the first column would be stretched to the length of this sentence.
        ws.Cell(r + 2, 1).Value = "Ödəniləcək = Hesablanan − Çıxılan, hər ay üçün ayrıca; Çıxılan həmin ayın Hesablananından çox " +
                                  "olmur, Ödəniləcək sıfırdan aşağı düşmür. Hesablanan = aylıq maaş × ödənilən iş günü ÷ ayın iş " +
                                  "günü norması; tam ay üçün aylıq maaşın özü. Çıxılan = aylıq maaş × (Qayıb (çıxılan gün) + " +
                                  "Ödənişsiz (tutulan iş günü)) ÷ norma. Hər məbləğ ayın 1-dən yığılan günlər üzrə bir dəfə qəpiyə " +
                                  "yuvarlaqlaşdırılır: tam işlənmiş ay maaşın özüdür. Ay hissələrlə (məs. 1–15 avans, 16–31 qalıq) " +
                                  "ayrıca hesablananda Hesablanan ayın özünə bərabər toplanır; Çıxılan və Ödəniləcək isə hissənin " +
                                  "bütün iş günləri tutulanda 1 qəpik, iş günü olmayan gündə «Qayıb» olanda daha çox fərqlənə " +
                                  "bilər — yekun ödənişi tam ay hesabatı ilə yoxlayın. Günlük = aylıq maaş ÷ norma, məlumat " +
                                  "üçündür: «Günlük × gün» yuvarlaqlaşdırmaya görə 1–2 qəpik fərqlənə bilər. Yalnız bu günə qədər " +
                                  "olan günlər hesablanır. Dövr bir neçə ayı əhatə edəndə hər ay öz norması ilə ayrıca hesablanıb " +
                                  "toplanır; belə sətirdə «Norma» və günlər ayların cəmidir, düstur isə hər aya ayrıca tətbiq olunur.";
        ws.Cell(r + 2, 1).Style.Font.Italic = true;

        // Under the formula, and AFTER the columns are sized — written before, the sentence stretched the names' column to
        // its own length (about 95 characters wide).
        if (hourly)
            ws.Cell(r + 3, 1).Value =
                "* Ödənişsiz saatlıq icazə «Çıxılan» məbləğinə artıq daxildir — hər gün öz növbəsinin uzunluğuna nisbətdə.";

        if (report.ForecastFrom is { } forecastFrom && HasForecastSheet(report))
            AddPayrollForecastSheet(workbook, report, forecastFrom);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>The fill of a line whose salary another branch's table counts too (decision list Q-12).</summary>
    private static readonly XLColor OtherBranchFill = XLColor.FromHtml("#FECACA");

    /// <summary>The «Maaş» sheet's title on the company-level «Hamısı» — the one payroll the final pay is read from.</summary>
    public const string FinalPayrollTitle = "Maaş hesabatı — YEKUN: şirkət üzrə, bütün filiallar («Hamısı»)";

    /// <summary>The title of every other payroll sheet: a branch picked, or a «Hamısı» narrower than the company's.</summary>
    public const string BranchViewTitle = "Maaş hesabatı — FİLİAL ÜZRƏ BAXIŞ, YEKUN ÖDƏNİŞ DEYİL";

    /// <summary>What a branch view says under its title, on the «Maaş» and the «Proqnoz» sheets alike.</summary>
    public const string BranchViewNotice =
        "Yekun maaş yalnız şirkət üzrə «Hamısı» hesabatından (filial seçilmədən) müəyyən edilir. Bu cədvəl ödəniş üçün " +
        "əsas deyil; filial cədvəllərini toplamayın — eyni işçinin maaşı iki dəfə sayıla bilər.";

    /// <summary>
    /// Decision list Q-12, at the top of the «Maaş» sheet: how many lines this sheet shares with another branch's, and
    /// what to do about it. Row 4 is the sheet's one line for notices — SEC-003's offline warning and #95's employment
    /// notice may stand there already — so this one goes UNDER them, never over. Alone it is one line that runs on to
    /// the right, like the employment notice; under another, row 4 is wrapped across the table's width (merged, as the
    /// offline warning merges it) and made tall enough for every notice. Written after the columns are sized, so column
    /// A keeps its width. Nothing in the table moves.
    /// </summary>
    private static void AddOtherBranchNotice(IXLWorksheet ws, PayrollReport report)
    {
        var lines = report.Rows.Count(x => x.OtherBranchDays > 0);
        if (lines == 0)
            return;
        var text = $"Diqqət: {lines} işçinin maaşı başqa filialın cədvəlində də hesablanır. " +
                   (report.PartialScope ? "Bu cədvəl şirkətin bütün filiallarını əhatə etmir. " : "") +
                   "Həmin işçilərin dövrdə başqa filialda qeydə alınmış günləri var və bu cədvəl o günləri də ödəyir. " +
                   "Onların maaşını yalnız şirkət üzrə ümumi hesabatdan (bütün filiallar) ödəyin — filial cədvəllərini " +
                   "toplasanız, maaş iki dəfə ödənilər. Belə sətirlərdə ad və «Ödəniləcək» qırmızı fonla işarələnib, " +
                   "«Qeyd» sütununda neçə günün başqa filialda olduğu yazılıb.";
        var notice = ws.Cell(4, 1);
        var already = notice.GetString();
        notice.Value = already.Length == 0 ? text : already + "\n" + text;
        notice.Style.Font.Bold = true;
        notice.Style.Font.FontColor = XLColor.DarkRed;
        if (already.Length > 0)
        {
            var row4 = notice.IsMerged() ? notice.MergedRange() : ws.Range(4, 1, 4, PayrollHeaders.Length).Merge();
            row4.Style.Alignment.WrapText = true;
            ws.Row(4).Height = Math.Max(ws.Row(4).Height, 45 + 30 * already.Split('\n').Length);
        }
    }

    /// <summary>The heading of the «Maaş» sheet's column of decisions still waiting (AUD-05).</summary>
    public const string PendingDecisionsHeader = "Gözləyən qərar (saxlanılmış skan / yoxlama)";

    /// <summary>What the «İşə qəbul» cell says when no hire date is entered (RQ-07).</summary>
    public const string HireDateMissingCell = "qeyd olunmayıb";

    /// <summary>
    /// Row 4's employment notice — one line, starting «Diqqət: N işçinin əmək müddəti məlum deyil» — with the lines whose
    /// hire date nobody entered counted on their own (RQ-07): they are counted from the period's start, and over a period
    /// of several months a person who started in the last one is paid the months before too. Words only: the dates are
    /// never guessed, the money is the table's.
    /// </summary>
    public static string EmploymentNoticeText(PayrollReport report, int unknown)
    {
        var noHire = report.Rows.Count(x => x.Notes?.Any(IsHireDateUnknown) == true);
        var startedInside = report.Rows.Count(x => x.Notes?.Contains("NoHireDate") == true);
        var noLeave = report.Rows.Count(x => x.Notes?.Contains("NoTerminationDate") == true);
        var months = MonthsSpanned(report.From, report.To);
        var text = $"Diqqət: {unknown} işçinin əmək müddəti məlum deyil.";
        if (noHire > 0)
        {
            text += $" {noHire} işçinin işə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən ({Day(report.From)}) işləmiş sayılır";
            if (startedInside > 0)
                text += $"; o cümlədən {startedInside} nəfərin hesabı dövrün ortasında aktivləşib və ya ilk davamiyyəti " +
                        "dövrün ortasındadır — yeni işçi ola bilər";
            text += ".";
            if (months > 1)
                text += $" Dövr {months} ayı əhatə edir: işə qəbul tarixi olmayan işçi sonrakı ayda işə başlayıbsa, əvvəlki " +
                        "aylar da ödənilir.";
        }
        if (noLeave > 0)
            text += $" {noLeave} deaktiv hesabın işdən çıxma tarixi yoxdur — dövrün sonuna qədər işləmiş sayılır.";
        return text + " Tarixlər avtomatik təxmin edilmir — yoxlayın: «Qeyd» sütununa baxın və tarixləri işçi profilində " +
               "daxil edin.";
    }

    /// <summary>
    /// AUD-05, at the top of the «Maaş» sheet: how many lines have decisions still waiting, and what to do before the final
    /// pay. Row 4, under whatever notice already stands there — the same way <see cref="AddOtherBranchNotice"/> goes under
    /// the others. Nothing in the table moves, and nothing is blocked: the sheet is exported and labelled as before.
    /// </summary>
    private static void AddPendingDecisionsNotice(IXLWorksheet ws, PayrollReport report)
    {
        var text = PendingDecisionsNoticeText(report);
        if (text is null)
            return;
        var notice = ws.Cell(4, 1);
        var already = notice.GetString();
        notice.Value = already.Length == 0 ? text : already + "\n" + text;
        notice.Style.Font.Bold = true;
        notice.Style.Font.FontColor = XLColor.DarkRed;
        if (already.Length > 0)
        {
            var row4 = notice.IsMerged() ? notice.MergedRange() : ws.Range(4, 1, 4, PayrollHeaders.Length).Merge();
            row4.Style.Alignment.WrapText = true;
            ws.Row(4).Height = Math.Max(ws.Row(4).Height, 45 + 30 * already.Split('\n').Length);
        }
    }

    /// <summary>The «Maaş» sheet's AUD-05 notice, one line; null when nothing waits.</summary>
    public static string? PendingDecisionsNoticeText(PayrollReport report)
    {
        var people = report.Rows.Count(x => x.PendingDecisions > 0);
        if (people == 0)
            return null;
        var total = report.Rows.Sum(x => x.PendingDecisions);
        return $"Diqqət: {people} işçi üzrə gözləyən qərar var ({total} qərar: saxlanılmış skan və ya yoxlama gözləyən " +
               "qeyd) — yekun ödənişdən əvvəl yoxlayın. Qərar veriləndə həmin gün yenidən hesablanır və «Ödəniləcək» " +
               "dəyişə bilər; maaş qaydası dəyişməyib. Qərarlar: «Problemlər» → «Saxlanılmış skanlar» və «Yoxlama " +
               "gözləyən qeydlər». Belə sətirlərin «Qeyd» sütununda neçə qərarın gözlədiyi yazılıb.";
    }

    /// <summary>
    /// A period that has not begun has no line: the payroll's lines are the people with day rows in the period, and a
    /// day after today has none. Its forecast would be an empty sheet totalling 0.00 — read as «nothing to pay» — so it
    /// is not written; the «Maaş» sheet says why instead (<see cref="NotStartedText"/>).
    /// </summary>
    private static bool HasForecastSheet(PayrollReport report) => report.ActualTo is not null || report.Rows.Count > 0;

    private const string NotStartedText =
        ". Dövr hələ başlamayıb — faktiki hesablama yoxdur. Proqnoz yalnız dövrdə davamiyyət qeydi olan işçilər üçün " +
        "qurulur, ona görə başlamamış dövr üçün proqnoz yoxdur: ayın proqnozu üçün dövrü ayın 1-dən sonuna qədər seçin.";

    /// <summary>
    /// The forecast, on a sheet of its own and titled as one: what each line comes to over the WHOLE period — the money
    /// earned so far and the remaining working days together — if every remaining working day is paid. The «Maaş»
    /// sheet never carries it — that sheet is what has been earned. Headed «bütün dövr» on every money column, so
    /// nobody adds it to the actual figures beside it (660 + 180 for a 660 ₼ month).
    /// </summary>
    private static void AddPayrollForecastSheet(XLWorkbook workbook, PayrollReport report, DateOnly forecastFrom)
    {
        string[] headers =
        {
            "İşçi", "Filial", "Aylıq maaş", "Faktiki hesablanan (bu günə qədər)", "Faktiki ödəniləcək (bu günə qədər)",
            "Qalan iş günü", "o cümlədən ödənişsiz məzuniyyət", "Proqnoz (bütün dövr): hesablanan",
            "Proqnoz (bütün dövr): çıxılan", "Proqnoz (bütün dövr): ödəniləcək", "Qeyd",
        };
        var ws = workbook.Worksheets.Add("Proqnoz");
        var title = ws.Range(1, 1, 1, headers.Length).Merge();
        title.Value = "Maaş proqnozu — faktiki hesablama deyil";
        title.Style.Font.Bold = true;
        title.Style.Font.FontSize = 14;
        ws.Cell(2, 1).Value = $"Əhatə: {report.ScopeLabel}";

        const int headerRow = 5;
        for (var c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.LightGray;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }

        var r = headerRow + 1;
        foreach (var row in report.Rows)
        {
            ws.Cell(r, 1).Value = row.EmployeeName;
            ws.Cell(r, 2).Value = row.LocationName;
            if (row.MonthlySalary is { } salary)
            {
                ws.Cell(r, 3).Value = salary;
                ws.Cell(r, 4).Value = row.Accrued;
                ws.Cell(r, 5).Value = row.Payable;
                if (row.ForecastAccrued is { } fa) ws.Cell(r, 8).Value = fa;
                if (row.ForecastDeduction is { } fd) ws.Cell(r, 9).Value = fd;
                if (row.ForecastPayable is { } fp) ws.Cell(r, 10).Value = fp;
            }
            ws.Cell(r, 6).Value = row.ForecastDays ?? 0;
            ws.Cell(r, 7).Value = row.ForecastUnpaidDays ?? 0;
            if (row.Notes is { Count: > 0 } notes)
                ws.Cell(r, 11).Value = string.Join("; ", notes.Select(n => PayrollNoteText(n, row)));
            foreach (var col in new[] { 3, 4, 5, 8, 9, 10 })
                ws.Cell(r, col).Style.NumberFormat.Format = Money;
            for (var c = 1; c <= headers.Length; c++)
                ws.Cell(r, c).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            r++;
        }

        ws.Cell(r, 1).Value = "CƏMİ";
        ws.Cell(r, 3).Value = report.TotalMonthlySalary;
        ws.Cell(r, 4).Value = report.TotalAccrued;
        ws.Cell(r, 5).Value = report.TotalPayable;
        ws.Cell(r, 8).Value = report.TotalForecastAccrued ?? 0m;
        ws.Cell(r, 9).Value = report.TotalForecastDeduction ?? 0m;
        ws.Cell(r, 10).Value = report.TotalForecastPayable ?? 0m;
        foreach (var col in new[] { 3, 4, 5, 8, 9, 10 })
            ws.Cell(r, col).Style.NumberFormat.Format = Money;
        var totalRange = ws.Range(r, 1, r, headers.Length);
        totalRange.Style.Font.Bold = true;
        totalRange.Style.Fill.BackgroundColor = XLColor.LightYellow;
        totalRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

        ws.Columns().AdjustToContents();
        // After the sizing, like the «Maaş» sheet's long lines. Item 4 of 08.12.2026: a branch view's forecast says the same
        // as its «Maaş» sheet.
        if (!report.FinalPayroll)
        {
            ws.Cell(2, 1).Value = $"Əhatə: {report.ScopeLabel} — FİLİAL ÜZRƏ BAXIŞ. {BranchViewNotice}";
            ws.Cell(2, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Style.Font.FontColor = XLColor.DarkRed;
        }
        ws.Cell(3, 1).Value = $"Dövr: {Day(report.From)} — {Day(report.To)}. " + (report.ActualTo is { } actualTo
            ? $"Faktiki: {Day(report.From)} — {Day(actualTo)}; qalan günlər: {Day(forecastFrom)} — {Day(report.To)}. " +
              "«Proqnoz (bütün dövr)» sütunları bütün dövr üçündür — faktiki məbləğ və qalan günlər birlikdə; faktiki " +
              "sütunlarla toplamayın."
            : $"Dövrün hamısı hələ qabaqdadır: {Day(forecastFrom)} — {Day(report.To)}.");
        ws.Cell(4, 1).Value = "Fərziyyə: qalan iş günlərinin hamısı işlənəcək və ödəniləcək; qeydə alınmış ödənişsiz məzuniyyət " +
                              "çıxılır. Gələcək qayıb, xəstəlik, yeni məzuniyyət və qrafik dəyişikliyi nəzərə alınmayıb. Yalnız " +
                              "dövrdə artıq davamiyyət qeydi olan işçilər daxildir — qalan günlərdə işə başlayacaq işçi bu " +
                              "vərəqdə yoxdur.";
        ws.Cell(4, 1).Style.Font.Italic = true;
    }

    private static readonly string[] AzMonths =
    {
        "Yanvar", "Fevral", "Mart", "Aprel", "May", "İyun",
        "İyul", "Avqust", "Sentyabr", "Oktyabr", "Noyabr", "Dekabr"
    };

    public byte[] BuildTabel(TabelReport report)
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("Tabel");
        var days = report.DaysInMonth;
        // Columns: name, position, then one per day, then three totals — and a fourth, «Norma», only when somebody on
        // the sheet is on a flexible shift with an hour norm (every fixed-hours sheet is exactly what it was).
        var hasNorm = report.Rows.Any(r => r.NormHours is not null || r.WeeklyNormHours is not null);
        var totalCols = 2 + days + 3 + (hasNorm ? 1 : 0);

        // Title across the whole grid.
        var monthName = AzMonths[Math.Clamp(report.Month - 1, 0, 11)];
        ws.Cell(1, 1).Value = $"Tabel — {monthName} {report.Year} · {report.ScopeLabel}";
        ws.Range(1, 1, 1, totalCols).Merge();
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;

        // Header row: day numbers, then totals.
        var hr = 2;
        ws.Cell(hr, 1).Value = "İşçi";
        ws.Cell(hr, 2).Value = "Vəzifə";
        for (var d = 1; d <= days; d++)
            ws.Cell(hr, 2 + d).Value = d;
        ws.Cell(hr, 2 + days + 1).Value = "İş günü";
        ws.Cell(hr, 2 + days + 2).Value = "Qayıb";
        ws.Cell(hr, 2 + days + 3).Value = "Saat";
        if (hasNorm)
            ws.Cell(hr, 2 + days + 4).Value = "Norma";

        var header = ws.Range(hr, 1, hr, totalCols);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E70C8");
        header.Style.Font.FontColor = XLColor.White;
        header.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        var row = hr + 1;
        foreach (var r in report.Rows)
        {
            ws.Cell(row, 1).Value = r.EmployeeName;
            ws.Cell(row, 2).Value = r.Position ?? "";
            for (var d = 0; d < days; d++)
            {
                var cell = ws.Cell(row, 3 + d);
                // A day the person corrected themselves: the code, a star, and a colour — on paper too.
                var own = r.SelfCorrectedDays?.Contains(d + 1) == true;
                // SEC-003: the day rests on a phone time in doubt that nobody has checked — the code stands, marked.
                var suspect = r.OfflineSuspectDays?.Contains(d + 1) == true;
                // «Elastik qrafik»: the hours worked instead of the code — «8», «0», «Açıq».
                var shown = r.FlexibleCells?[d] ?? r.Days[d];
                cell.Value = (own ? shown + "*" : shown) + (suspect ? OfflineSuspectMark : "");
                if (own)
                    cell.Style.Fill.BackgroundColor = XLColor.LightPink;
                else if (suspect)
                    cell.Style.Fill.BackgroundColor = OfflineSuspectFill;
                // «G» — Gözlənilir: the shift has not started yet. Neutral grey, so it never reads as the
                // first stage of an absence; the legend below says what it is.
                else if (r.Days[d] == PendingCode)
                    cell.Style.Fill.BackgroundColor = PendingFill;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }
            ws.Cell(row, 2 + days + 1).Value = r.WorkedDays;
            ws.Cell(row, 2 + days + 2).Value = r.AbsentDays;
            ws.Cell(row, 2 + days + 3).Value = r.WorkedHours;
            if (hasNorm && r.NormHours is double norm)
                ws.Cell(row, 2 + days + 4).Value = norm;
            // A weekly norm is not a month figure: it is said as what it is, and compared week by week on its own sheet.
            else if (hasNorm && r.WeeklyNormHours is double weekly)
                ws.Cell(row, 2 + days + 4).Value = $"{weekly.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}/həftə";
            row++;
        }

        if (row > hr + 1)
        {
            var table = ws.Range(hr, 1, row - 1, totalCols);
            table.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            table.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        }

        // Legend below the grid, so a printed sheet explains its own codes.
        var lr = row + 1;
        ws.Cell(lr, 1).Value = "İşarələr:";
        ws.Cell(lr, 1).Style.Font.Bold = true;
        lr++;
        if (report.Rows.Any(r => r.FlexibleCells is not null))
        {
            ws.Cell(lr, 1).Value = "8 / 0 / Açıq";
            ws.Cell(lr, 1).Style.Font.Bold = true;
            ws.Cell(lr, 2).Value = "Sərbəst iş qrafiki: işlənmiş saat / giriş yoxdur / çıxış qeyd olunmayıb";
            lr++;
        }
        foreach (var item in report.Legend)
        {
            ws.Cell(lr, 1).Value = item.Code;
            ws.Cell(lr, 1).Style.Font.Bold = true;
            if (item.Code == PendingCode)
                ws.Cell(lr, 1).Style.Fill.BackgroundColor = PendingFill;
            ws.Cell(lr, 2).Value = item.Label;
            lr++;
        }
        if (report.Rows.Any(x => x.SelfCorrectedDays is { Count: > 0 }))
        {
            ws.Cell(lr, 1).Value = "*";
            ws.Cell(lr, 1).Style.Font.Bold = true;
            ws.Cell(lr, 2).Value = "Öz düzəlişi — işçi bu günü özü düzəldib (şirkətdə başqa düzəliş edən yox idi)";
            lr++;
        }
        if (report.Rows.Any(x => x.OfflineSuspectDays is { Count: > 0 }))
        {
            ws.Cell(lr, 1).Value = OfflineSuspectMark;
            ws.Cell(lr, 1).Style.Font.Bold = true;
            ws.Cell(lr, 1).Style.Fill.BackgroundColor = OfflineSuspectFill;
            ws.Cell(lr, 2).Value = "Şübhəli oflayn qeyd — vaxt telefonun saatına görə yazılıb və yoxlanılmayıb "
                                   + "(«Problemlər» bölməsində telefonun və serverin vaxtı yan-yanadır)";
            lr++;
        }

        ws.Column(1).Width = 26;
        ws.Column(2).Width = 16;
        for (var d = 0; d < days; d++)
            ws.Column(3 + d).Width = 4;
        ws.SheetView.FreezeColumns(2);
        ws.SheetView.FreezeRows(2);

        BuildWeeklyNorm(workbook, report);

        using var s2 = new MemoryStream();
        workbook.SaveAs(s2);
        return s2.ToArray();
    }

    /// <summary>
    /// «Həftəlik norma» — only when somebody on the sheet has a weekly «Elastik» norm. One line per person and week:
    /// the week's whole total (Monday to Sunday, the edge weeks reaching into the months beside it) against the norm
    /// as set. Never divided into days; a week with leave or a holiday says so instead of being quietly reduced.
    /// </summary>
    private static void BuildWeeklyNorm(XLWorkbook workbook, TabelReport report)
    {
        var people = report.Rows.Where(r => r.NormWeeks is { Count: > 0 }).ToList();
        if (people.Count == 0)
            return;

        var ws = workbook.Worksheets.Add("Həftəlik norma");
        string[] headers = ["İşçi", "Həftə", "Faktiki saat", "Norma", "Fərq", "Qeyd"];
        for (var i = 0; i < headers.Length; i++)
            ws.Cell(1, i + 1).Value = headers[i];
        var head = ws.Range(1, 1, 1, headers.Length);
        head.Style.Font.Bold = true;
        head.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E70C8");
        head.Style.Font.FontColor = XLColor.White;

        var row = 2;
        foreach (var person in people)
            foreach (var w in person.NormWeeks!)
            {
                ws.Cell(row, 1).Value = person.EmployeeName;
                ws.Cell(row, 2).Value = $"{w.From:dd.MM} – {w.To:dd.MM}";
                ws.Cell(row, 3).Value = w.WorkedHours;
                ws.Cell(row, 4).Value = w.NormHours;
                ws.Cell(row, 5).Value = Math.Round(w.WorkedHours - w.NormHours, 1);
                var notes = new List<string>();
                if (!w.Finished) notes.Add("həftə bitməyib");
                if (w.HasLeaveOrHoliday) notes.Add("məzuniyyət/bayram var");
                ws.Cell(row, 6).Value = string.Join(", ", notes);
                row++;
            }

        var table = ws.Range(1, 1, row - 1, headers.Length);
        table.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        table.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        ws.Cell(row + 1, 1).Value = "Norma yalnız müqayisə üçündür — çatışmazlıq pozuntu sayılmır.";
        ws.Cell(row + 1, 1).Style.Font.Italic = true;
        ws.Column(1).Width = 26;
        ws.Column(2).Width = 16;
        for (var c = 3; c <= 5; c++)
            ws.Column(c).Width = 12;
        ws.Column(6).Width = 28;
        ws.SheetView.FreezeRows(1);
    }
}