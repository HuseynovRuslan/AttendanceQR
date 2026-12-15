using AttendanceQR.Application.Reporting;
using ClosedXML.Excel;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Hourly leave in the two files that leave the building: the attendance report and the payroll sheet.
///
/// The columns appear only for a period that has some — every company without the module, and every month without a
/// single approved hour, keeps the exact layout its accountant copies from. Where they do appear, worked hours stay
/// presence only, the leave sits beside them, and the payroll sheet says that the unpaid hours are already inside
/// «Çıxılan», so nobody deducts them a second time.
/// </summary>
public class HourlyLeaveExportTests
{
    private const int HeaderRow = 5;

    // The fixed layouts the hourly columns come after, as Phase 0 left them when main met it (11.12.2026): the
    // attendance sheet ends with the two offline columns (SEC-003), the payroll sheet with DAT-002/003's seven.
    private const int AttendanceColumns = 17;
    private const int PayrollColumns = 25;

    private static EmployeeReportRow Row(string name, double worked, double leave = 0, double paid = 0, double unpaid = 0)
        => new(
            Guid.NewGuid(), name, "Ofis", WorkDays: 20, LateCount: 0, AbsentDays: 0, IncompleteDays: 0,
            TotalWorkedHours: worked, OvertimeHours: 0, LeaveDays: 0, TripDays: 0, PermissionDays: 0,
            HourlyLeaveHours: leave, PaidLeaveHours: paid, UnpaidLeaveHours: unpaid);

    private static XLWorkbook Attendance(params EmployeeReportRow[] rows)
    {
        var totals = new ReportTotals(
            rows.Sum(r => r.WorkDays), 0, 0, 0, rows.Sum(r => r.TotalWorkedHours), 0, 0, 0, 0,
            HourlyLeaveHours: rows.Sum(r => r.HourlyLeaveHours),
            PaidLeaveHours: rows.Sum(r => r.PaidLeaveHours),
            UnpaidLeaveHours: rows.Sum(r => r.UnpaidLeaveHours));
        var report = new AttendanceReport(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "Bütün filiallar", rows, totals);
        return new XLWorkbook(new MemoryStream(new ExcelReportExporter().Build(report)));
    }

    private static PayrollRow Pay(string name, double leave = 0, double unpaid = 0, int selfCorrected = 0)
        => new(
            Guid.NewGuid(), name, "Ofis", MonthlySalary: 1000m, ScheduledDays: 22, WorkDays: 22, AbsentDays: 0,
            LeaveDays: 0, PermissionDays: 0, OvertimeHours: 0, PerDay: 45.45m, Deduction: 0m, Payable: 1000m,
            SelfCorrectedDays: selfCorrected, HourlyLeaveHours: leave, UnpaidLeaveHours: unpaid);

    private static XLWorkbook Payroll(params PayrollRow[] rows)
    {
        var report = new PayrollReport(
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "Bütün filiallar", rows,
            rows.Sum(r => r.MonthlySalary ?? 0m), rows.Sum(r => r.Deduction), rows.Sum(r => r.Payable));
        return new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
    }

    private static string[] HeadersOf(IXLWorksheet ws) =>
        ws.Row(HeaderRow).CellsUsed().Select(c => c.GetString()).ToArray();

    private static int RowOf(IXLWorksheet ws, string name)
    {
        for (var r = HeaderRow + 1; r <= 60; r++)
            if (ws.Cell(r, 1).GetString() == name) return r;
        throw new Xunit.Sdk.XunitException($"«{name}» sətri tapılmadı.");
    }

    private static int ColOf(IXLWorksheet ws, string header)
    {
        var headers = HeadersOf(ws);
        var i = Array.IndexOf(headers, header);
        if (i < 0) throw new Xunit.Sdk.XunitException($"«{header}» sütunu tapılmadı.");
        return i + 1;
    }

    [Fact]
    public void A_period_without_hourly_leave_keeps_the_attendance_layout_exactly()
    {
        using var wb = Attendance(Row("Aysel", 160), Row("Zaur", 150));
        var headers = HeadersOf(wb.Worksheet("Davamiyyət"));
        Assert.Equal(AttendanceColumns, headers.Length);
        Assert.Equal("Şübhəli oflayn (yoxlanılmayıb)", headers[^1]);
        Assert.DoesNotContain(headers, h => h.Contains("icazə (saat)") || h.Contains("Ödənişə"));
    }

    [Fact]
    public void Hourly_leave_gets_its_own_columns_beside_the_worked_hours_never_inside_them()
    {
        using var wb = Attendance(Row("Aysel", 158, leave: 4, paid: 2, unpaid: 1.5), Row("Zaur", 150));
        var ws = wb.Worksheet("Davamiyyət");
        var headers = HeadersOf(ws);
        Assert.Equal(AttendanceColumns + 4, headers.Length);
        Assert.Equal(
            new[] { "Saatlıq icazə (saat)", "Ödənişli icazə (saat)", "Ödənişsiz icazə (saat)", "Ödənişə hesablanan saat" },
            headers[AttendanceColumns..]);

        var aysel = RowOf(ws, "Aysel");
        Assert.Equal(158, ws.Cell(aysel, ColOf(ws, "İşlənmiş saat")).GetDouble());
        Assert.Equal(4, ws.Cell(aysel, ColOf(ws, "Saatlıq icazə (saat)")).GetDouble());
        Assert.Equal(2, ws.Cell(aysel, ColOf(ws, "Ödənişli icazə (saat)")).GetDouble());
        Assert.Equal(1.5, ws.Cell(aysel, ColOf(ws, "Ödənişsiz icazə (saat)")).GetDouble());
        Assert.Equal(160, ws.Cell(aysel, ColOf(ws, "Ödənişə hesablanan saat")).GetDouble());

        // Somebody with no leave reads their worked hours as payable — no blank, no zero.
        var zaur = RowOf(ws, "Zaur");
        Assert.Equal(0, ws.Cell(zaur, ColOf(ws, "Saatlıq icazə (saat)")).GetDouble());
        Assert.Equal(150, ws.Cell(zaur, ColOf(ws, "Ödənişə hesablanan saat")).GetDouble());

        var total = RowOf(ws, "CƏMİ");
        Assert.Equal(4, ws.Cell(total, ColOf(ws, "Saatlıq icazə (saat)")).GetDouble());
        Assert.Equal(310, ws.Cell(total, ColOf(ws, "Ödənişə hesablanan saat")).GetDouble());
    }

    [Fact]
    public void A_payroll_without_hourly_leave_keeps_its_layout_and_carries_no_note()
    {
        using var wb = Payroll(Pay("Aysel"), Pay("Zaur"));
        var ws = wb.Worksheet("Maaş");
        Assert.Equal(PayrollColumns, HeadersOf(ws).Length);
        Assert.DoesNotContain(ws.CellsUsed(), c => c.GetString().Contains("Ödənişsiz saatlıq icazə"));
    }

    [Fact]
    public void The_payroll_shows_hourly_leave_and_says_the_unpaid_part_is_already_deducted()
    {
        using var wb = Payroll(Pay("Aysel", leave: 3, unpaid: 1), Pay("Zaur"));
        var ws = wb.Worksheet("Maaş");
        var headers = HeadersOf(ws);
        Assert.Equal(new[] { "Saatlıq icazə (saat)", "Ödənişsiz icazə (saat) *" }, headers[PayrollColumns..]);
        var aysel = RowOf(ws, "Aysel");
        Assert.Equal(3, ws.Cell(aysel, PayrollColumns + 1).GetDouble());
        Assert.Equal(1, ws.Cell(aysel, PayrollColumns + 2).GetDouble());
        var total = RowOf(ws, "CƏMİ");
        Assert.Equal(3, ws.Cell(total, PayrollColumns + 1).GetDouble());
        // Somewhere under the table — another note may stand there first — and never overwritten by one.
        Assert.Contains(Enumerable.Range(total + 1, 5), line =>
            ws.Cell(line, 1).GetString().Contains("«Çıxılan» məbləğinə artıq daxildir"));
        // Written after the columns are sized: the sentence must not stretch the names' column to its own length.
        Assert.True(ws.Column(1).Width < 60, $"«İşçi» sütunu {ws.Column(1).Width} enindədir");
    }

    [Fact]
    public void Beside_a_self_correction_column_the_hourly_columns_move_one_along_and_overwrite_nothing()
    {
        using var wb = Payroll(Pay("Aysel", leave: 2, unpaid: 2, selfCorrected: 1), Pay("Zaur"));
        var ws = wb.Worksheet("Maaş");
        var headers = HeadersOf(ws);
        Assert.Equal(new[] { "Öz düzəlişi (gün)", "Saatlıq icazə (saat)", "Ödənişsiz icazə (saat) *" }, headers[PayrollColumns..]);
        var aysel = RowOf(ws, "Aysel");
        Assert.Equal(1, ws.Cell(aysel, PayrollColumns + 1).GetDouble());
        Assert.Equal(2, ws.Cell(aysel, PayrollColumns + 2).GetDouble());
        Assert.Equal(2, ws.Cell(aysel, PayrollColumns + 3).GetDouble());
    }
    [Fact]
    public void Beside_the_offline_and_pending_columns_the_hourly_columns_come_last_and_overwrite_nothing()
    {
        // 11.12.2026, main met Phase 0: both appended optional columns after the fixed ones (MRG-03). The offline pair
        // (SEC-003) and the pending decisions (AUD-05) come first, the hourly pair after them.
        var aysel = Pay("Aysel", leave: 3, unpaid: 1) with { OfflineSuspectDays = 2, OfflineAtStake = 90m, PendingKeptScans = 1 };
        var report = new PayrollReport(
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "Bütün filiallar", [aysel, Pay("Zaur")],
            2000m, 0m, 2000m, TotalOfflineSuspectDays: 2, TotalOfflineAtStake: 90m, TotalPendingDecisions: 1);
        using var wb = new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var ws = wb.Worksheet("Maaş");
        Assert.Equal(
            new[]
            {
                "Şübhəli oflayn gün (yoxlanılmayıb)", "Təsir, ən çox (₼)", ExcelReportExporter.PendingDecisionsHeader,
                "Saatlıq icazə (saat)", "Ödənişsiz icazə (saat) *",
            },
            HeadersOf(ws)[PayrollColumns..]);
        var line = RowOf(ws, "Aysel");
        Assert.Equal(2, ws.Cell(line, PayrollColumns + 1).GetDouble());
        Assert.Equal(90, ws.Cell(line, PayrollColumns + 2).GetDouble());
        Assert.Equal(1, ws.Cell(line, PayrollColumns + 3).GetDouble());
        Assert.Equal(3, ws.Cell(line, PayrollColumns + 4).GetDouble());
        Assert.Equal(1, ws.Cell(line, PayrollColumns + 5).GetDouble());
        var total = RowOf(ws, "CƏMİ");
        Assert.Equal(1, ws.Cell(total, PayrollColumns + 3).GetDouble());
        Assert.Equal(3, ws.Cell(total, PayrollColumns + 4).GetDouble());
    }

    [Fact]
    public void Beside_the_offline_columns_the_attendance_hourly_columns_come_last()
    {
        var aysel = Row("Aysel", 158, leave: 4, paid: 2, unpaid: 1.5) with { OfflineDays = 3, OfflineSuspectDays = 1 };
        using var wb = Attendance(aysel, Row("Zaur", 150));
        var ws = wb.Worksheet("Davamiyyət");
        var line = RowOf(ws, "Aysel");
        Assert.Equal(3, ws.Cell(line, ColOf(ws, "Oflayn gün")).GetDouble());
        Assert.Equal(1, ws.Cell(line, ColOf(ws, "Şübhəli oflayn (yoxlanılmayıb)")).GetDouble());
        Assert.Equal(AttendanceColumns + 1, ColOf(ws, "Saatlıq icazə (saat)"));
        Assert.Equal(4, ws.Cell(line, AttendanceColumns + 1).GetDouble());
        Assert.Equal(160, ws.Cell(line, ColOf(ws, "Ödənişə hesablanan saat")).GetDouble());
    }
}
