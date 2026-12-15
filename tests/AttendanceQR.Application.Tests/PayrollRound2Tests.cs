using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Xunit;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Round 2 of the DAT-002 / DAT-003 fix (owner's review, 2026-12), through the real report service:
/// <list type="bullet">
/// <item>the money is what has been earned up to today; a period running past it has a forecast BESIDE the figures,
/// never in them;</item>
/// <item>amounts are rounded once on the month's running count, so the halves of a month add up to the month — but for
/// the one case the independent review found, pinned below: a half whose every paid day is charged;</item>
/// <item>a working day that passed with no day row is paid, not charged — and said, because the tabel prints it «Q»;</item>
/// <item>an employment period nobody entered is said on the line and at the top of the sheet, never guessed.</item>
/// </list>
/// The «today» tests pin the clock to Tuesday 8 December 2026, 08:00 in Bakı — before the branch's 09:00 shift and its
/// grace, so today is «Gözlənilir» for everybody: a working day that is paid and not charged.
/// </summary>
public class PayrollRound2Tests
{
    private static readonly DateOnly Dec7 = new(2026, 12, 7);
    private static readonly DateOnly Dec8 = new(2026, 12, 8);
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly DateOnly Dec16 = new(2026, 12, 16);
    /// <summary>08:00 in Bakı (UTC+4) on Tuesday 8 December.</summary>
    private static readonly DateTimeOffset Dec8Morning = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly LongAgo = new(2024, 3, 1);

    [Fact]
    public async Task A_month_to_date_report_pays_the_days_so_far_and_has_no_forecast()
    {
        using var h = InMemory();
        var p = h.Person("Ay Ortası", hire: LongAgo);
        h.Days(p, Dec1, Dec7);

        var report = await h.PayrollAsync(Dec1, Dec8, Dec8Morning);
        var line = report.Rows.Single(r => r.EmployeeId == p);

        Assert.Equal(6, line.ScheduledDays);        // 1–4, 7 and today
        Assert.Equal(180m, line.Accrued);           // 660 × 6 ÷ 22
        Assert.Equal(0m, line.Deduction);           // today is «Gözlənilir», not an absence
        Assert.Equal(180m, line.Payable);
        Assert.Null(line.ForecastPayable);
        Assert.Null(line.ForecastDays);
        Assert.Equal(Dec8, report.ActualTo);
        Assert.Null(report.ForecastFrom);
        Assert.Null(report.TotalForecastPayable);
    }

    [Fact]
    public async Task A_whole_month_asked_on_the_8th_pays_the_days_so_far_and_keeps_the_forecast_apart()
    {
        // The first version paid this line 660 ₼ on the 8th: the sixteen days still to come were in «Hesablanan».
        using var h = InMemory();
        var p = h.Person("Ay Ortası", hire: LongAgo);
        h.Days(p, Dec1, Dec7);

        var report = await h.PayrollAsync(Dec1, Dec31, Dec8Morning);
        var line = report.Rows.Single(r => r.EmployeeId == p);

        Assert.Equal(180m, line.Accrued);
        Assert.Equal(180m, line.Payable);
        Assert.Equal(16, line.ForecastDays);
        Assert.Equal(0, line.ForecastUnpaidDays);
        Assert.Equal(660m, line.ForecastAccrued);
        Assert.Equal(660m, line.ForecastPayable);
        Assert.Equal(Dec8, report.ActualTo);
        Assert.Equal(new DateOnly(2026, 12, 9), report.ForecastFrom);
        Assert.Equal(180m, report.TotalPayable);
        Assert.Equal(660m, report.TotalForecastPayable);

        // On paper: the «Maaş» sheet is the money earned; the forecast is a sheet of its own.
        var sheet = Sheet(report);
        Assert.Equal(180d, sheet["Ay Ortası"]["Hesablanan"].GetNumber());
        Assert.Equal(180d, sheet["Ay Ortası"]["Ödəniləcək"].GetNumber());
        var forecast = Sheet(report, "Proqnoz");
        Assert.Equal(180d, forecast["Ay Ortası"]["Faktiki ödəniləcək (bu günə qədər)"].GetNumber());
        Assert.Equal(16d, forecast["Ay Ortası"]["Qalan iş günü"].GetNumber());
        Assert.Equal(660d, forecast["Ay Ortası"]["Proqnoz (bütün dövr): ödəniləcək"].GetNumber());
    }

    [Fact]
    public async Task The_forecast_sheet_says_its_money_is_the_whole_periods_the_actual_inside_it()
    {
        // The independent review (2026-12): the sheet read «proqnoz: 09.12 — 31.12» above 660 ₼ that is the WHOLE month
        // — 180 earned and 480 to come — so «Faktiki» + «Proqnoz» added up to 840 for a 660 ₼ month.
        using var h = InMemory();
        var p = h.Person("Ay Ortası", hire: LongAgo);
        h.Days(p, Dec1, Dec7);

        var report = await h.PayrollAsync(Dec1, Dec31, Dec8Morning);
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var ws = book.Worksheet("Proqnoz");

        Assert.Contains("Faktiki: 01.12.2026 — 08.12.2026; qalan günlər: 09.12.2026 — 31.12.2026", ws.Cell(3, 1).GetString());
        Assert.Contains("bütün dövr üçündür — faktiki məbləğ və qalan günlər birlikdə", ws.Cell(3, 1).GetString());
        Assert.Contains("qalan günlərdə işə başlayacaq işçi bu vərəqdə yoxdur", ws.Cell(4, 1).GetString());
        Assert.Equal("Proqnoz (bütün dövr): hesablanan", ws.Cell(5, 8).GetString());
        Assert.Equal("Proqnoz (bütün dövr): çıxılan", ws.Cell(5, 9).GetString());
    }

    [Fact]
    public async Task A_period_that_has_not_begun_says_so_and_writes_no_empty_forecast()
    {
        // The lines are the people with day rows in the period, and a day still to come has none: January asked on 8
        // December has no line at all. Its forecast was an empty sheet totalling 0.00 under «proqnoz var» — read as
        // «nothing to pay». Now the sheet says why there is nothing, and no «Proqnoz» sheet is written.
        using var h = InMemory();
        var p = h.Person("Gələn Ay", hire: LongAgo);
        h.Days(p, Dec1, Dec7);

        var report = await h.PayrollAsync(new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31), Dec8Morning);

        Assert.Empty(report.Rows);
        Assert.Null(report.ActualTo);
        Assert.Equal(new DateOnly(2027, 1, 1), report.ForecastFrom);
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        Assert.False(book.TryGetWorksheet("Proqnoz", out _));
        Assert.Contains("başlamamış dövr üçün proqnoz yoxdur", book.Worksheet("Maaş").Cell(3, 1).GetString());
    }

    [Fact]
    public async Task A_finished_period_has_no_forecast_sheet()
    {
        using var h = InMemory();
        var p = h.Person("Keçmiş Ay", hire: LongAgo);
        h.Days(p, Dec1, Dec31);

        var report = await h.PayrollAsync(Dec1, Dec31);

        Assert.Null(report.ForecastFrom);
        Assert.Equal(Dec31, report.ActualTo);
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        Assert.False(book.TryGetWorksheet("Proqnoz", out _));
    }

    [Fact]
    public async Task Unpaid_leave_on_record_ahead_is_forecast_as_unpaid_and_not_charged_yet()
    {
        // An unpaid leave filed for Monday 14 to Sunday 20 December, asked on the 8th: nothing is charged today — the
        // days have not come — and the forecast leaves its five working days unpaid.
        using var h = InMemory();
        var p = h.Person("Gələcək Məzuniyyət", hire: LongAgo);
        h.Days(p, Dec1, Dec7);
        h.Db.LeaveRecords.Add(new LeaveRecord
        {
            TenantId = TenantId, EmployeeId = p, FromDate = new(2026, 12, 14), ToDate = new(2026, 12, 20),
            Type = LeaveType.Unpaid, CreatedByEmployeeId = h.AdminId, CreatedAtUtc = Utc(2026, 12, 1),
        });
        h.Db.SaveChanges();

        var line = (await h.PayrollAsync(Dec1, Dec31, Dec8Morning)).Rows.Single(r => r.EmployeeId == p);

        Assert.Equal(0m, line.Deduction);
        Assert.Equal(180m, line.Payable);
        Assert.Equal(5, line.ForecastUnpaidDays);
        Assert.Equal(150m, line.ForecastDeduction);
        Assert.Equal(510m, line.ForecastPayable);
        Assert.DoesNotContain("UnpaidLeaveWithoutDays", line.Notes ?? []);
    }

    [Fact]
    public async Task The_halves_of_a_month_add_up_to_the_month_to_the_qepik()
    {
        // 650 ₼ over 22 days, one absence in each half. Each half rounded on its own docked 29.55 + 29.55 = 59.10 for a
        // month that charges 650 × 2 ÷ 22 = 59.09. On the month's running count the second half reads the first.
        using var h = InMemory();
        var p = h.Person("Yarım Ay", salary: 650m, hire: LongAgo);
        h.Days(p, Dec1, Dec31, d => d == new DateOnly(2026, 12, 3) || d == new DateOnly(2026, 12, 17)
            ? DailySummaryStatus.Absent
            : Routine(d));

        var whole = await h.LineAsync(p);
        var first = await h.LineAsync(p, Dec1, Dec15);
        var second = await h.LineAsync(p, Dec16, Dec31);

        Assert.Equal(650m, whole.Accrued);
        Assert.Equal(59.09m, whole.Deduction);
        Assert.Equal(590.91m, whole.Payable);
        Assert.Equal(whole.Accrued, first.Accrued + second.Accrued);
        Assert.Equal(whole.Deduction, first.Deduction + second.Deduction);
        Assert.Equal(whole.Payable, first.Payable + second.Payable);
        // The second half charges one absence too; the line says so.
        Assert.Equal(1, second.DeductedAbsentDays);
    }

    [Fact]
    public async Task Halves_whose_second_half_is_all_charged_can_be_a_qepik_off_the_month_and_the_month_is_what_is_paid()
    {
        // Found by the independent review (2026-12), kept as it is and pinned so it stays known: 645.15 ₼ over 22 days,
        // absent every working day from Thursday the 10th — fifteen. The month charges 645.15 × 15 ÷ 22 = 439.875 →
        // 439.88 and pays 205.27. The first half pays 205.28; the second pays exactly nothing — every one of its paid
        // days is charged, and its charge is capped at what it accrued (322.57, a qəpik under the running count's
        // 322.58). So the halves pay 205.28 for a month that pays 205.27. Without the cap the second half would pay
        // −0.01; on a «value of each day» count, two people with one absence each could be charged 29.32 and 29.33.
        // No rounding has all three — decision list Q-6. The sheet and the screen say to pay by the month's own figure.
        using var h = InMemory();
        var p = h.Person("Yarımdan Sonra Yox", salary: 645.15m, hire: LongAgo);
        h.Days(p, Dec1, Dec31, d => d >= new DateOnly(2026, 12, 10) && BranchWorkday(d) ? DailySummaryStatus.Absent : Routine(d));

        var whole = await h.LineAsync(p);
        var first = await h.LineAsync(p, Dec1, Dec15);
        var second = await h.LineAsync(p, Dec16, Dec31);

        Assert.Equal((645.15m, 439.88m, 205.27m), (whole.Accrued, whole.Deduction, whole.Payable));
        Assert.Equal((322.58m, 117.30m, 205.28m), (first.Accrued, first.Deduction, first.Payable));
        Assert.Equal((322.57m, 322.57m, 0m), (second.Accrued, second.Deduction, second.Payable));
        // What is earned adds up exactly; the charge and the pay are a qəpik apart — never more for an absence on a
        // working day.
        Assert.Equal(whole.Accrued, first.Accrued + second.Accrued);
        Assert.Equal(0.01m, Math.Abs(whole.Payable - (first.Payable + second.Payable)));
        Assert.Equal(0.01m, Math.Abs(whole.Deduction - (first.Deduction + second.Deduction)));
    }

    [Fact]
    public async Task Working_days_that_passed_with_no_row_are_paid_flagged_and_printed_Q_by_the_tabel()
    {
        // The rows stop on Friday 4 December — as for a night the job did not run, or days written under another branch.
        // The payroll pays the eighteen working days after it (nothing on record to charge) and says so; the tabel
        // prints them «Q» from the calendar — and the holiday on the 31st too, which the tabel's fallback does not know
        // (docs/maas-tabel-uygunsuzlugu.md).
        using var h = InMemory();
        var p = h.Person("Qeydsiz", hire: LongAgo);
        h.Days(p, Dec1, new DateOnly(2026, 12, 4));

        var line = await h.LineAsync(p);
        var tabel = await h.TabelAsync(p);

        Assert.Equal(18, line.MissingDayRows);
        Assert.Contains("MissingDayRows", line.Notes!);
        Assert.Equal(660m, line.Payable);
        Assert.Equal(0, line.AbsentDays);
        Assert.Equal("Q", tabel.Days[Dec7.Day - 1]);
        Assert.Equal("Q", tabel.Days[Dec31.Day - 1]);
        Assert.Equal(19, tabel.AbsentDays);
        Assert.Contains("18 iş günü", Sheet(await h.PayrollAsync(Dec1, Dec31))["Qeydsiz"]["Qeyd"].GetText());
    }

    [Fact]
    public async Task Days_with_no_row_while_the_account_was_being_set_up_are_not_flagged()
    {
        // Activated on the 3rd, first scan on the 7th: the job writes nothing for 1–6 December on purpose, and the
        // tabel prints «–». Not a missing row — but no hire date is entered and the account came alive inside the
        // period, so the line still warns about the date.
        using var h = InMemory();
        var p = h.Person("Yeni Telefon", activatedUtc: Utc(2026, 12, 3));
        h.Days(p, Dec7, Dec31);

        var line = await h.LineAsync(p);

        Assert.Equal(0, line.MissingDayRows);
        Assert.DoesNotContain("MissingDayRows", line.Notes!);
        Assert.Contains("NoHireDate", line.Notes!);
    }

    [Fact]
    public async Task The_sheet_warns_at_the_top_about_employment_periods_nobody_entered()
    {
        using var h = InMemory();
        var known = h.Person("Tarixli", hire: LongAgo);
        var unknown = h.Person("Tarixsiz");
        var off = h.Person("Deaktiv", hire: LongAgo, active: false);
        h.Days(known, Dec1, Dec31);
        h.Days(unknown, Dec1, Dec31);
        h.Days(off, Dec1, Dec31);

        var report = await h.PayrollAsync(Dec1, Dec31);

        Assert.Null(report.Rows.Single(r => r.EmployeeId == known).Notes);
        Assert.Equal(new[] { "EmploymentUnknown" }, report.Rows.Single(r => r.EmployeeId == unknown).Notes);
        Assert.Equal(new[] { "NoTerminationDate" }, report.Rows.Single(r => r.EmployeeId == off).Notes);

        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var warning = book.Worksheet("Maaş").Cell(4, 1).GetString();
        Assert.StartsWith("Diqqət: 2 işçinin əmək müddəti məlum deyil", warning);
        // …and the table is where it always was.
        Assert.Equal("İşçi", book.Worksheet("Maaş").Cell(5, 1).GetString());
    }

    [Fact]
    public async Task The_sheet_says_how_far_its_figures_run_when_the_period_runs_past_today()
    {
        using var h = InMemory();
        var p = h.Person("Ay Ortası", hire: LongAgo);
        h.Days(p, Dec1, Dec7);

        var report = await h.PayrollAsync(Dec1, Dec31, Dec8Morning);

        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var period = book.Worksheet("Maaş").Cell(3, 1).GetString();
        Assert.Contains("Faktiki hesablama: 01.12.2026 — 08.12.2026", period);
        Assert.Contains("«Proqnoz» vərəqindədir", period);
        Assert.Equal("Maaş proqnozu — faktiki hesablama deyil", book.Worksheet("Proqnoz").Cell(1, 1).GetString());
    }
}
