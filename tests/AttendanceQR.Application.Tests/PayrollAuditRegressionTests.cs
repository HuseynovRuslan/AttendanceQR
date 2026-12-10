using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using ClosedXML.Excel;
using Xunit;
using Xunit.Abstractions;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The independent audit of 09.12.2026 (payroll, tabel and Excel scope), its probes kept as regression tests:
/// <list type="bullet">
/// <item>AUD-05 — kept scans and records a scan set aside, still waiting for a person, are said on the payroll line, the
/// screen's columns and the sheet's header; the money is exactly what it was without them (660 ₼, a 22-day norm, one
/// «Qayıb» charged: 30 ₼ off, 630 ₼ to pay), and nothing is blocked.</item>
/// <item>RQ-07 — a line with no hire date (the owner's Q-10: counted from the period's start) says so where the date would
/// stand and at the top of the sheet, with the months it spans; the money is unchanged (1320 ₼ over November–December).</item>
/// <item>The auditor's other probes: two whole months, the employment bounds, a February hire, the random-month oracle,
/// Excel = the report, and the Q-12 label (final only on the company-level «Hamısı»).</item>
/// </list>
/// </summary>
public class PayrollAuditRegressionTests(ITestOutputHelper output)
{
    private static readonly DateOnly Nov1 = new(2026, 11, 1);
    private static readonly DateOnly LongAgo = new(2024, 3, 1);
    private static readonly DateOnly Dec3 = new(2026, 12, 3);
    private static readonly DateOnly Dec4 = new(2026, 12, 4);
    private static readonly DateOnly Dec7 = new(2026, 12, 7);
    private static readonly DateOnly Dec21 = new(2026, 12, 21);

    // ---------------------------------------------------------------------------------------------------------------
    // Two whole months, employed throughout — two salaries, per-month norms (Nov 21, Dec 22).
    // ---------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task Two_whole_months_pay_two_salaries_on_their_own_norms()
    {
        using var h = InMemory();
        var p = h.Person("İki Ay", hire: LongAgo);
        h.Days(p, Nov1, Dec31);

        var line = (await h.PayrollAsync(Nov1, Dec31)).Rows.Single(r => r.EmployeeId == p);

        Assert.Equal(1320m, line.Accrued);
        Assert.Equal(1320m, line.Payable);
        Assert.Equal(0m, line.PerDay);            // 31.43 vs 30.00 — no single rate
        Assert.Equal(43, line.NormDays);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // RQ-07 / Q-10 over two months: no hire date, account activated 10 December, rows from the 10th. The money stays
    // the owner's rule — November is paid too — and the line, the «İşə qəbul» cell and the sheet's header say why.
    // ---------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task Q10_no_hire_date_over_two_months_keeps_its_money_and_says_so_unmistakably()
    {
        using var h = InMemory();
        var p = h.Person("Yeni İşçi", hire: null, activatedUtc: Utc(2026, 12, 10));
        h.Days(p, new DateOnly(2026, 12, 10), Dec31);

        var twoMonthsReport = await h.PayrollAsync(Nov1, Dec31);
        var twoMonths = twoMonthsReport.Rows.Single(r => r.EmployeeId == p);
        var decemberReport = await h.PayrollAsync(Dec1, Dec31);
        var december = decemberReport.Rows.Single(r => r.EmployeeId == p);

        // The money: unchanged (the auditor's figures).
        Assert.Equal(1320m, twoMonths.Accrued);
        Assert.Equal(1320m, twoMonths.Payable);
        Assert.Equal(660m, december.Payable);
        Assert.Equal(15, december.WorkDays);
        Assert.Equal(0, twoMonths.MissingDayRows);
        Assert.Contains("NoHireDate", twoMonths.Notes!);
        Assert.Null(twoMonths.HireDate);

        // The line's own words, on the sheet: what is assumed, and — over two months — what that pays.
        var cells = Sheet(twoMonthsReport)["Yeni İşçi"];
        Assert.Equal(ExcelReportExporter.HireDateMissingCell, cells["İşə qəbul"].GetText());
        var note = cells["Qeyd"].GetText();
        output.WriteLine(note);
        Assert.Contains("İşə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən işləmiş sayılır", note);
        Assert.Contains("yoxlayın", note);
        Assert.Contains("dövr 2 ayı əhatə edir — işə sonrakı ayda başlayıbsa, əvvəlki aylar da ödənilir", note);
        // One month: the same marker, without the months sentence.
        var decemberNote = Sheet(decemberReport)["Yeni İşçi"]["Qeyd"].GetText();
        Assert.Contains("İşə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən işləmiş sayılır", decemberNote);
        Assert.DoesNotContain("ayı əhatə edir", decemberNote);

        // The header: counted, and the two months said.
        var notice = Row4(twoMonthsReport);
        output.WriteLine(notice);
        Assert.StartsWith("Diqqət: 1 işçinin əmək müddəti məlum deyil.", notice);
        Assert.Contains("1 işçinin işə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən (01.11.2026) işləmiş sayılır", notice);
        Assert.Contains("o cümlədən 1 nəfərin hesabı dövrün ortasında aktivləşib", notice);
        Assert.Contains("Dövr 2 ayı əhatə edir", notice);
        Assert.Contains("Tarixlər avtomatik təxmin edilmir", notice);
        Assert.DoesNotContain("ayı əhatə edir", Row4(decemberReport));

        // The sheet's money is the report's.
        Assert.Equal(1320m, (decimal)cells["Ödəniləcək"].GetNumber());
        Assert.Equal(1320m, (decimal)cells["Hesablanan"].GetNumber());
    }

    /// <summary>The sheet's sentences are the screen's (frontend lib/payrollNotes.ts pins the same strings).</summary>
    [Fact]
    public void The_sheet_words_the_new_notes_as_the_screen_does()
    {
        Assert.Equal(
            "İşə qəbul tarixi qeyd olunmayıb — əmək müddəti məlum deyil; dövrün əvvəlindən işləmiş sayılır, maaş belə " +
            "hesablanıb (tarix təxmin edilmir) — yoxlayın",
            ExcelReportExporter.PayrollNoteText("EmploymentUnknown"));
        Assert.Equal(
            "İşə qəbul tarixi qeyd olunmayıb — dövrün əvvəlindən işləmiş sayılır, halbuki hesab dövrün ortasında " +
            "aktivləşib və ya ilk davamiyyət dövrün ortasındadır (yeni işçi ola bilər); maaş dövrün əvvəlindən " +
            "hesablanıb — yoxlayın, tarixi işçi profilində daxil edin",
            ExcelReportExporter.PayrollNoteText("NoHireDate"));
        Assert.Equal(
            "Qərar gözlənilir (saxlanılmış skan / yoxlama gözləyən qeyd) — qərar veriləndə gün yenidən hesablanır və " +
            "məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın",
            ExcelReportExporter.PayrollNoteText("PendingDecisions"));
    }

    /// <summary>A hire date entered: nothing of the kind is said, and the date stands in its cell.</summary>
    [Fact]
    public async Task A_hire_date_entered_is_printed_and_nothing_is_said()
    {
        using var h = InMemory();
        var p = h.Person("Tarixli", hire: LongAgo);
        h.Days(p, Nov1, Dec31);

        var report = await h.PayrollAsync(Nov1, Dec31);

        Assert.Null(report.Rows.Single().Notes);
        Assert.Equal(LongAgo.ToDateTime(TimeOnly.MinValue), Sheet(report)["Tarixli"]["İşə qəbul"].GetDateTime());
        Assert.Equal("", Row4(report));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // AUD-05: a kept scan still waiting (3 Dec, «Qayıb» stands), a deferred check-out still waiting (4 Dec, the day is
    // «Incomplete», 0 hours), a parked morning still waiting (7 Dec, voided by the system). The line is priced as before
    // — 30 ₼ off, 630 ₼ to pay — and now says that three decisions wait.
    // ---------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task Waiting_kept_scan_and_reviews_are_said_on_the_payroll_and_the_money_is_unchanged()
    {
        using var h = InMemory();
        var p = h.Person("Gözləyən", hire: LongAgo);
        h.Days(p, Dec1, Dec31, d => d == Dec3 ? DailySummaryStatus.Absent : d == Dec4 ? DailySummaryStatus.Incomplete : Routine(d));
        var before = await h.PayrollAsync(Dec1, Dec31);

        AddWaitingDecisions(h, p);

        var report = await h.PayrollAsync(Dec1, Dec31);
        var line = report.Rows.Single(r => r.EmployeeId == p);
        var sheet = Sheet(report);
        output.WriteLine($"deduction={line.Deduction} payable={line.Payable} notes=[{string.Join(",", line.Notes ?? [])}] " +
                         $"qeyd='{sheet["Gözləyən"]["Qeyd"]}'");

        // The money: the auditor's figures, and exactly the line without the decisions.
        Assert.Equal(660m, line.Accrued);
        Assert.Equal(30m, line.Deduction);
        Assert.Equal(630m, line.Payable);
        Assert.Equal(1, line.AbsentDays);
        Assert.Equal(22, line.NormDays);
        var plain = before.Rows.Single(r => r.EmployeeId == p);
        Assert.Equal(plain.Accrued, line.Accrued);
        Assert.Equal(plain.Deduction, line.Deduction);
        Assert.Equal(plain.Payable, line.Payable);
        Assert.Equal(before.TotalPayable, report.TotalPayable);
        Assert.Null(plain.Notes);

        // The count and the note.
        Assert.Equal(1, line.PendingKeptScans);
        Assert.Equal(2, line.PendingReviews);
        Assert.Equal(3, line.PendingDecisions);
        Assert.Equal(3, report.TotalPendingDecisions);
        Assert.Equal(new[] { "PendingDecisions" }, line.Notes);
        Assert.Equal(
            "3 qərar gözlənilir (1 saxlanılmış skan, 2 yoxlama gözləyən qeyd) — qərar veriləndə gün yenidən hesablanır və " +
            "məbləğ dəyişə bilər; yekun ödənişdən əvvəl bu işçinin maaşını yoxlayın",
            sheet["Gözləyən"]["Qeyd"].GetText());

        // The column, the sheet's money, the header — and the label: not a block, still the final payroll.
        Assert.Equal(3, sheet["Gözləyən"][ExcelReportExporter.PendingDecisionsHeader].GetNumber());
        Assert.Equal(630m, (decimal)sheet["Gözləyən"]["Ödəniləcək"].GetNumber());
        Assert.Equal(30m, (decimal)sheet["Gözləyən"]["Çıxılan"].GetNumber());
        Assert.Equal(3, sheet["CƏMİ"][ExcelReportExporter.PendingDecisionsHeader].GetNumber());
        var notice = Row4(report);
        Assert.StartsWith("Diqqət: 1 işçi üzrə gözləyən qərar var (3 qərar: saxlanılmış skan və ya yoxlama gözləyən qeyd) " +
                          "— yekun ödənişdən əvvəl yoxlayın.", notice);
        Assert.Contains("«Problemlər» → «Saxlanılmış skanlar» və «Yoxlama gözləyən qeydlər»", notice);
        Assert.True(report.FinalPayroll);
        using var book = Book(report);
        Assert.Equal(ExcelReportExporter.FinalPayrollTitle, book.Worksheet("Maaş").Cell(1, 1).GetString());
    }

    /// <summary>Decided ones, ones outside the period and another company's are not counted.</summary>
    [Fact]
    public async Task Decided_out_of_period_and_other_company_decisions_are_not_counted()
    {
        using var h = InMemory();
        var p = h.Person("Həll edilib", hire: LongAgo);
        h.Days(p, Nov1, Dec31);
        var otherTenant = Guid.NewGuid();
        h.Db.KeptScans.AddRange(
            Kept(h, p, Dec3, resolved: true),
            Kept(h, p, new DateOnly(2026, 11, 30)),                     // before the period
            Kept(h, p, new DateOnly(2027, 1, 4)),                       // after it
            WithTenant(Kept(h, p, Dec3), otherTenant));                 // another company's row
        h.Db.AttendanceRecords.Add(Deferred(h, p, Dec4, resolved: true));
        h.Db.AttendanceRecords.Add(Deferred(h, p, new DateOnly(2026, 11, 27)));
        h.Db.SaveChanges();

        var line = (await h.PayrollAsync(Dec1, Dec31)).Rows.Single(r => r.EmployeeId == p);

        Assert.Equal(0, line.PendingDecisions);
        Assert.Null(line.Notes);
        // …while the two-month report holds the November ones.
        var twoMonths = (await h.PayrollAsync(Nov1, Dec31)).Rows.Single(r => r.EmployeeId == p);
        Assert.Equal(1, twoMonths.PendingKeptScans);
        Assert.Equal(1, twoMonths.PendingReviews);
    }

    /// <summary>
    /// The branch-view scope: a person who moved on the 16th. A branch view counts the decisions on the days its line holds
    /// there — as SEC-003's offline days are counted — and the company-wide report counts all of them. The money of every
    /// view is what it was without them.
    /// </summary>
    [Fact]
    public async Task A_branch_view_counts_the_decisions_on_its_own_days_and_the_company_view_all()
    {
        using var h = InMemory();
        var b = h.Branch("Novxanı");
        var p = h.Person("Köçən", hire: LongAgo, branch: b);
        h.Days(p, Dec1, new DateOnly(2026, 12, 15));
        h.Days(p, new DateOnly(2026, 12, 16), Dec31, branch: b);
        var beforeAll = await h.PayrollAsync(Dec1, Dec31);
        var beforeHere = await h.PayrollAsync(Dec1, Dec31, locationId: h.BranchId);
        var beforeThere = await h.PayrollAsync(Dec1, Dec31, locationId: b);

        h.Db.KeptScans.Add(Kept(h, p, Dec3));                          // a day held at the first branch
        h.Db.AttendanceRecords.Add(Deferred(h, p, Dec21, location: b)); // a day held at Novxanı
        h.Db.SaveChanges();

        var all = await h.PayrollAsync(Dec1, Dec31);
        var here = await h.PayrollAsync(Dec1, Dec31, locationId: h.BranchId);
        var there = await h.PayrollAsync(Dec1, Dec31, locationId: b);

        var allLine = all.Rows.Single(r => r.EmployeeId == p);
        Assert.Equal((1, 1), (allLine.PendingKeptScans, allLine.PendingReviews));
        var hereLine = here.Rows.Single(r => r.EmployeeId == p);
        Assert.Equal((1, 0), (hereLine.PendingKeptScans, hereLine.PendingReviews));
        var thereLine = there.Rows.Single(r => r.EmployeeId == p);
        Assert.Equal((0, 1), (thereLine.PendingKeptScans, thereLine.PendingReviews));

        foreach (var (before, after) in new[] { (beforeAll, all), (beforeHere, here), (beforeThere, there) })
        {
            var x = before.Rows.Single(r => r.EmployeeId == p);
            var y = after.Rows.Single(r => r.EmployeeId == p);
            Assert.Equal((x.Accrued, x.Deduction, x.Payable), (y.Accrued, y.Deduction, y.Payable));
            Assert.Equal(before.TotalPayable, after.TotalPayable);
            Assert.Equal(before.FinalPayroll, after.FinalPayroll);
        }
        Assert.True(all.FinalPayroll);
        Assert.False(here.FinalPayroll);
    }

    /// <summary>
    /// Every notice on row 4 at once: the employment period, the decisions still waiting — each on its own line, the
    /// waiting one last — and the column after the others, the money where it always was.
    /// </summary>
    [Fact]
    public async Task The_pending_notice_goes_under_the_employment_notice_and_moves_no_column()
    {
        using var h = InMemory();
        var p = h.Person("Tarixsiz Gözləyən");
        h.Days(p, Dec1, Dec31, d => d == Dec3 ? DailySummaryStatus.Absent : Routine(d));
        h.Db.KeptScans.Add(Kept(h, p, Dec3));
        h.Db.SaveChanges();

        var report = await h.PayrollAsync(Dec1, Dec31);
        using var book = Book(report);
        var ws = book.Worksheet("Maaş");

        var lines = ws.Cell(4, 1).GetString().Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("Diqqət: 1 işçinin əmək müddəti məlum deyil.", lines[0]);
        Assert.StartsWith("Diqqət: 1 işçi üzrə gözləyən qərar var", lines[1]);
        Assert.Equal("Ödəniləcək", ws.Cell(5, 16).GetString());
        Assert.Equal(630m, ws.Cell(6, 16).GetValue<decimal>());
        Assert.Equal("Qeyd", ws.Cell(5, 25).GetString());
        Assert.Equal(ExcelReportExporter.PendingDecisionsHeader, ws.Cell(5, 26).GetString());
        Assert.Equal(1, ws.Cell(6, 26).GetValue<int>());
        Assert.Equal(ExcelReportExporter.HireDateMissingCell, ws.Cell(6, 23).GetString());
        var note = ws.Cell(6, 25).GetString();
        Assert.Contains("İşə qəbul tarixi qeyd olunmayıb", note);
        Assert.Contains("1 qərar gözlənilir (1 saxlanılmış skan)", note);
        Assert.True(ws.Column(1).Width < 60, "the notices must not stretch column A");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Excel «Maaş» sheet vs the report the screen shows: every money/day cell and the CƏMİ line, mixed lines, a branch
    // view and a two-month period; the forecast sheet against the report's forecast fields; the Q-12 label; and, where
    // decisions wait, the «Gözləyən qərar» column.
    // ---------------------------------------------------------------------------------------------------------------
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Excel_cells_equal_report_fields(bool branchView, bool twoMonths)
    {
        using var h = InMemory();
        var b = h.Branch("Novxanı");
        var from = twoMonths ? Nov1 : Dec1;
        var a1 = h.Person("A Qayıblı", salary: 645.15m, hire: LongAgo);
        h.Days(a1, from, Dec31, d => d.Day is 3 or 10 or 12 && d.Month == 12 ? DailySummaryStatus.Absent : Routine(d));
        var a2 = h.Person("B Ödənişsiz", salary: 777m, hire: new DateOnly(2026, 12, 9));
        h.Days(a2, from, Dec31);
        h.Leave(a2, new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 27), LeaveType.Unpaid);
        var a3 = h.Person("C Köçən", salary: 600m, hire: LongAgo, branch: b);
        h.Days(a3, from, new DateOnly(2026, 12, 15));
        h.Days(a3, new DateOnly(2026, 12, 16), Dec31, branch: b);
        var a4 = h.Person("D Boşluq", salary: 1000m, hire: LongAgo);
        h.Days(a4, from, Dec31, d => d.Day is 7 or 8 && d.Month == 12 ? null : Routine(d));
        var a5 = h.Person("E Maaşsız", salary: null, hire: LongAgo);
        h.Days(a5, from, Dec31);
        var a6 = h.Person("F Gözləyən", hire: LongAgo);
        h.Days(a6, from, Dec31, d => d == Dec3 ? DailySummaryStatus.Absent : Routine(d));
        h.Db.KeptScans.Add(Kept(h, a6, Dec3));
        h.Db.SaveChanges();

        // Mid-December: the period runs past today, so there is a forecast sheet too.
        var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var report = await h.PayrollAsync(from, Dec31, now: now, locationId: branchView ? h.BranchId : null);
        var sheet = Sheet(report);
        var forecast = Sheet(report, "Proqnoz");
        var mismatches = new List<string>();
        void Eq(string who, string col, object? expected, Dictionary<string, XLCellValue> cells)
        {
            var cell = cells[col];
            var actual = cell.IsBlank ? null : cell.IsNumber ? (object)(decimal)cell.GetNumber() : cell.ToString();
            object? exp = expected switch
            {
                null => null, decimal m => m, int i => (decimal)i, double d => (decimal)d, _ => (object?)expected.ToString(),
            };
            if (!Equals(actual, exp)) mismatches.Add($"{who} «{col}»: sheet={actual ?? "blank"} report={exp ?? "null"}");
        }
        foreach (var row in report.Rows)
        {
            var cells = sheet[row.EmployeeName];
            var hasSalary = row.MonthlySalary is not null;
            Eq(row.EmployeeName, "Aylıq maaş", row.MonthlySalary, cells);
            Eq(row.EmployeeName, "İş günü", row.ScheduledDays, cells);
            Eq(row.EmployeeName, "Gəlib", row.WorkDays, cells);
            Eq(row.EmployeeName, "Qayıb", row.AbsentDays, cells);
            Eq(row.EmployeeName, "Ödənişsiz", row.UnpaidDays, cells);
            Eq(row.EmployeeName, "Çıxılan", hasSalary ? row.Deduction : null, cells);
            Eq(row.EmployeeName, "Ödəniləcək", hasSalary ? row.Payable : null, cells);
            Eq(row.EmployeeName, "Hesablanan", hasSalary ? row.Accrued : null, cells);
            Eq(row.EmployeeName, "Norma (iş günü)", row.NormDays, cells);
            Eq(row.EmployeeName, "Qayıb (çıxılan gün)", row.DeductedAbsentDays, cells);
            Eq(row.EmployeeName, "Ödənişsiz (tutulan iş günü)", row.UnpaidWorkingDays, cells);
            Eq(row.EmployeeName, ExcelReportExporter.PendingDecisionsHeader, row.PendingDecisions > 0 ? row.PendingDecisions : null, cells);
            var f = forecast[row.EmployeeName];
            Eq(row.EmployeeName, "Faktiki ödəniləcək (bu günə qədər)", hasSalary ? row.Payable : null, f);
            Eq(row.EmployeeName, "Proqnoz (bütün dövr): ödəniləcək", hasSalary ? row.ForecastPayable : null, f);
            Eq(row.EmployeeName, "Qalan iş günü", row.ForecastDays ?? 0, f);
            Assert.Equal(row.Accrued - row.Deduction, row.Payable);
        }
        var total = sheet["CƏMİ"];
        Eq("CƏMİ", "Ödəniləcək", report.TotalPayable, total);
        Eq("CƏMİ", "Çıxılan", report.TotalDeduction, total);
        Eq("CƏMİ", "Hesablanan", report.TotalAccrued, total);
        Eq("CƏMİ", ExcelReportExporter.PendingDecisionsHeader, report.TotalPendingDecisions, total);
        Eq("CƏMİ", "Proqnoz (bütün dövr): ödəniləcək", report.TotalForecastPayable, forecast["CƏMİ"]);
        Assert.Equal(report.Rows.Sum(r => r.Payable), report.TotalPayable);

        foreach (var m in mismatches) output.WriteLine("MISMATCH " + m);
        Assert.Empty(mismatches);
        // Q-12: the final label only on the company-level «Hamısı».
        Assert.Equal(!branchView, report.FinalPayroll);
        Assert.Equal(1, report.Rows.Single(r => r.EmployeeName == "F Gözləyən").PendingDecisions);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Employment boundaries: inclusive both ends, the 1st, the last working day, a holiday at the end.
    // ---------------------------------------------------------------------------------------------------------------
    [Theory]
    [InlineData("2026-12-01", null, 660)]          // hired on the 1st: whole month
    [InlineData(null, "2026-12-31", 660)]          // leaves on the last day (a holiday): whole month
    [InlineData(null, "2026-12-30", 660)]          // leaves on the last WORKING day: whole month
    [InlineData("2026-12-02", null, 630)]          // misses Tue 1st: 21/22
    [InlineData(null, "2026-12-01", 30)]           // one day: 1/22
    [InlineData("2026-12-30", null, 30)]           // last working day only
    [InlineData("2026-12-31", null, 0)]            // hired on the holiday: nothing to pay yet
    [InlineData("2026-12-14", "2026-12-18", 150)]  // one week: 5/22
    public async Task Employment_bounds_are_inclusive(string? hire, string? leave, int expected)
    {
        using var h = InMemory();
        var p = h.Person("Sərhəd", hire: hire is null ? null : DateOnly.Parse(hire), leave: leave is null ? null : DateOnly.Parse(leave));
        h.Days(p, Dec1, Dec31);
        var line = (await h.PayrollAsync(Dec1, Dec31)).Rows.Single(r => r.EmployeeId == p);
        Assert.Equal((decimal)expected, line.Payable);
    }

    [Fact]
    public async Task A_February_half_month_hire_is_paid_half_its_norm()
    {
        using var h = InMemory();
        var p = h.Person("Fevral", hire: new DateOnly(2027, 2, 15));
        var feb1 = new DateOnly(2027, 2, 1);
        var feb28 = new DateOnly(2027, 2, 28);
        h.Days(p, feb1, feb28);
        var line = (await h.PayrollAsync(feb1, feb28, now: new DateTimeOffset(2027, 3, 10, 8, 0, 0, TimeSpan.Zero)))
            .Rows.Single(r => r.EmployeeId == p);
        Assert.Equal(20, line.NormDays);
        Assert.Equal(10, line.ScheduledDays);
        Assert.Equal(330m, line.Accrued);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The random-month oracle of the pure arithmetic (PayrollCalendar.Build + PayrollMath.ComputePeriod):
    //    • the whole month's Accrued equals the two pieces' to the qəpik, and equals salary × paid ÷ norm rounded once;
    //    • no piece pays below zero or charges more than it accrued;
    //    • when no piece is charged for all its paid days and no «Qayıb» sits on a non-norm day, Deduction and Payable
    //      of the pieces add up to the month's exactly (decision Q-6 allows a qəpik only when a cap bites).
    // ---------------------------------------------------------------------------------------------------------------
    [Fact]
    public void Random_months_match_the_oracle()
    {
        var rng = new Random(20261209);
        var months = new[] { new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1), new DateOnly(2027, 2, 1), new DateOnly(2027, 3, 1) };
        int checkedStrict = 0, capDiffs = 0, cases = 0;
        var failures = new List<string>();
        for (var i = 0; i < 20000; i++)
        {
            var first = months[rng.Next(months.Length)];
            var last = first.AddMonths(1).AddDays(-1);
            var mask = rng.Next(10) == 0 ? 0 : rng.Next(1, 128);
            var holidays = Enumerable.Range(0, rng.Next(4)).Select(_ => first.AddDays(rng.Next(last.Day))).ToHashSet();
            bool IsNorm(DateOnly d) => (mask & (1 << (int)d.DayOfWeek)) != 0 && !holidays.Contains(d);
            var salary = Math.Round((decimal)(rng.NextDouble() * 2700 + 300), rng.Next(2) == 0 ? 0 : 2);
            DateOnly? hire = rng.Next(3) == 0 ? first.AddDays(rng.Next(last.Day)) : null;
            DateOnly? leave = rng.Next(3) == 0 ? first.AddDays(rng.Next(last.Day)) : null;
            if (hire is { } hh && leave is { } ll && ll < hh) (hire, leave) = (leave, hire);

            var rows = new List<PayrollCalendar.Day>();
            for (var d = first; d <= last; d = d.AddDays(1))
            {
                var roll = rng.Next(100);
                if (IsNorm(d))
                {
                    if (roll < 60) rows.Add(new(d, false, false, true));
                    else if (roll < 75) rows.Add(new(d, true, false, false));
                    else if (roll < 85) rows.Add(new(d, false, true, false));
                    // else no row: a missing day
                }
                else
                {
                    if (roll < 80) rows.Add(new(d, false, false, false, DayOff: true));
                    else if (roll < 90) rows.Add(new(d, false, false, true));
                    else if (roll < 95) rows.Add(new(d, true, false, false));
                    else rows.Add(new(d, false, true, false));
                }
            }
            var split = first.AddDays(rng.Next(1, last.Day));   // second piece starts here (day 2 .. last)

            var whole = Price(first, last);
            var p1 = Price(first, split.AddDays(-1));
            var p2 = Price(split, last);
            cases++;

            // Oracle for the whole month.
            var sched = Enumerable.Range(0, last.Day).Select(k => first.AddDays(k)).Where(IsNorm).ToHashSet();
            var normSet = sched.Count > 0 ? sched : Enumerable.Range(0, last.Day).Select(k => first.AddDays(k)).ToHashSet();
            var norm = normSet.Count;
            bool Emp(DateOnly d) => PayrollCalendar.Employed(d, hire, leave);
            var paid = normSet.Count(d => Emp(d));
            var charged = rows.Count(r => Emp(r.Date) && (r.Absent || (r.Unpaid && normSet.Contains(r.Date))));
            decimal UpTo(int k) => k == norm ? salary : Math.Round(salary * k / norm, 2, MidpointRounding.AwayFromZero);
            var oAccrued = UpTo(paid);
            var oDeduction = charged >= paid ? oAccrued : Math.Min(oAccrued, UpTo(charged));
            if (whole.Accrued != oAccrued || whole.Deduction != oDeduction)
                failures.Add($"oracle {first:yyyy-MM} mask={mask} sal={salary} hire={hire} leave={leave}: got {whole.Accrued}/{whole.Deduction}, oracle {oAccrued}/{oDeduction}");

            if (whole.Accrued != p1.Accrued + p2.Accrued)
                failures.Add($"accrued pieces {first:yyyy-MM} split={split} sal={salary}: {whole.Accrued} vs {p1.Accrued}+{p2.Accrued}");
            foreach (var x in new[] { whole, p1, p2 })
                if (x.Payable < 0 || x.Deduction > x.Accrued)
                    failures.Add($"floor {first:yyyy-MM} sal={salary}: {x.Accrued}/{x.Deduction}/{x.Payable}");

            var offNormAbsence = rows.Any(r => r.Absent && !normSet.Contains(r.Date) && Emp(r.Date));
            var pieceFullyCharged = new[] { (first, split.AddDays(-1)), (split, last) }.Any(t =>
            {
                var pd = normSet.Count(d => d >= t.Item1 && d <= t.Item2 && Emp(d));
                var cd = rows.Count(r => r.Date >= t.Item1 && r.Date <= t.Item2 && Emp(r.Date) && (r.Absent || (r.Unpaid && normSet.Contains(r.Date))));
                return cd >= pd;
            });
            if (!offNormAbsence && !pieceFullyCharged)
            {
                checkedStrict++;
                if (whole.Deduction != p1.Deduction + p2.Deduction || whole.Payable != p1.Payable + p2.Payable)
                    failures.Add($"strict pieces {first:yyyy-MM} split={split} sal={salary} hire={hire} leave={leave}: " +
                                 $"{whole.Deduction}/{whole.Payable} vs {p1.Deduction}+{p2.Deduction}/{p1.Payable}+{p2.Payable}");
            }
            else if (whole.Payable != p1.Payable + p2.Payable) capDiffs++;

            PayrollMath.PeriodResult Price(DateOnly from, DateOnly to)
            {
                var cal = PayrollCalendar.Build(from, to, hire, leave, IsNorm, rows.Where(r => r.Date <= to).ToList());
                return PayrollMath.ComputePeriod(salary, cal.Months);
            }
        }
        output.WriteLine($"cases={cases} strictChecked={checkedStrict} capDiffs(allowed by Q-6)={capDiffs} failures={failures.Count}");
        foreach (var f in failures.Take(20)) output.WriteLine(f);
        Assert.Empty(failures);
    }

    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The auditor's three waiting decisions for <paramref name="p"/>: 3, 4 and 7 December.</summary>
    internal static void AddWaitingDecisions(PayrollReproHarness h, Guid p)
    {
        // Dec 3: a real scan kept for a person (out of order), nothing on the day's attendance → «Qayıb» stands.
        h.Db.KeptScans.Add(Kept(h, p, Dec3));
        // Dec 4: a check-out deferred (> 28 h) — the stretch stays open, the day is «Incomplete», 0 hours.
        h.Db.AttendanceRecords.Add(Deferred(h, p, Dec4));
        // Dec 7: a parked morning (system void) beside the day's own record.
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = p, LocationId = h.BranchId, AttendanceDate = Dec7,
            CheckInAtUtc = new DateTime(2026, 12, 7, 3, 0, 0, DateTimeKind.Utc), CheckOutAtUtc = new DateTime(2026, 12, 7, 3, 0, 0, DateTimeKind.Utc),
            VoidedAtUtc = new DateTime(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc), VoidReason = AttendanceReview.ParkedVoidReason,
            ReviewReason = AttendanceReview.MorningParked, ReviewRaisedAtUtc = new DateTime(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc),
            ProposedCheckOutAtUtc = new DateTime(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc),
        });
        h.Db.SaveChanges();
    }

    internal static KeptScan Kept(PayrollReproHarness h, Guid p, DateOnly day, bool resolved = false) => new()
    {
        TenantId = TenantId, EmployeeId = p, LocationId = h.BranchId, AttendanceDate = day,
        ScanAtUtc = new DateTime(day.Year, day.Month, day.Day, 5, 2, 0, DateTimeKind.Utc),
        ReceivedAtUtc = new DateTime(day.Year, day.Month, day.Day, 9, 0, 0, DateTimeKind.Utc),
        Offline = true, Reason = KeptScanReason.OutOfOrder, Latitude = 40.4, Longitude = 49.8,
        ResolvedAtUtc = resolved ? new DateTime(day.Year, day.Month, day.Day, 12, 0, 0, DateTimeKind.Utc) : null,
        ResolvedByEmployeeId = resolved ? h.AdminId : null,
        Resolution = resolved ? KeptScanResolution.Dismissed : null,
    };

    internal static AttendanceRecord Deferred(
        PayrollReproHarness h, Guid p, DateOnly day, bool resolved = false, Guid? location = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = p, LocationId = location ?? h.BranchId, AttendanceDate = day,
        CheckInAtUtc = new DateTime(day.Year, day.Month, day.Day, 5, 0, 0, DateTimeKind.Utc),
        ReviewReason = AttendanceReview.CheckOutDeferred,
        ReviewRaisedAtUtc = new DateTime(day.Year, day.Month, day.Day, 14, 0, 0, DateTimeKind.Utc).AddDays(1),
        ProposedCheckOutAtUtc = new DateTime(day.Year, day.Month, day.Day, 14, 0, 0, DateTimeKind.Utc).AddDays(1),
        ReviewResolvedAtUtc = resolved ? new DateTime(day.Year, day.Month, day.Day, 16, 0, 0, DateTimeKind.Utc).AddDays(1) : null,
        ReviewResolvedByEmployeeId = resolved ? h.AdminId : null,
    };

    private static KeptScan WithTenant(KeptScan k, Guid tenant)
    {
        k.TenantId = tenant;
        return k;
    }

    private static XLWorkbook Book(PayrollReport report) =>
        new(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));

    /// <summary>Row 4 of the «Maaş» sheet — its notices.</summary>
    private static string Row4(PayrollReport report)
    {
        using var book = Book(report);
        return book.Worksheet("Maaş").Cell(4, 1).GetString();
    }
}
