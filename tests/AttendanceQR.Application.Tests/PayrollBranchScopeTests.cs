using System.Text.Json;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using ClosedXML.Excel;
using Xunit;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Decision list Q-12 — somebody who moved branch mid-month is paid their WHOLE salary in each branch's table. A branch's
/// payroll keeps the day rows written under that branch, and PayrollCalendar pays every working day of the period and the
/// employment whether it has a row or not: the days at the other branch count as days with no row, and those are paid.
/// The company-wide «Hamısı» pays the salary once; a manager's «Hamısı» is their own branches only, so it pays it again.
///
/// The accounting rule is NOT changed here (owner, 08.12.2026: «mühasibat qaydalarını dəyişmədən»): every money figure
/// below is what PR #95 computes, to the qəpik. What is added is the warning — counted by the server in every scope,
/// marked on the line, said at the top of the sheet — so the double salary cannot be missed. The fix itself is the owner's
/// decision (Q12_FILIAL_TEKLIF.md).
///
/// The example is the task's: 600 ₼, Monday to Friday, 31 December a holiday — a norm of 22 working days. At «Mərkəz» (A)
/// up to Tuesday 15 December (11 working days), at «Novxanı» (B) from Wednesday the 16th (11 more); B is the person's
/// branch now. The harness's clock is mid-January, so all of December is read from the table.
/// </summary>
public class PayrollBranchScopeTests
{
    private static readonly DateOnly Dec3 = new(2026, 12, 3);
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly DateOnly Dec16 = new(2026, 12, 16);
    private static readonly DateOnly Dec17 = new(2026, 12, 17);
    private static readonly DateOnly LongAgo = new(2024, 3, 1);
    /// <summary>08:00 in Bakı (UTC+4) on Thursday 17 December — before the 09:00 shift, so today is «Gözlənilir».</summary>
    private static readonly DateTimeOffset Dec17Morning = new(2026, 12, 17, 4, 0, 0, TimeSpan.Zero);
    private const decimal Pay = 600m;
    private const string Marked = "FFFECACA";

    private sealed record World(PayrollReproHarness H, Guid B, Guid Moved, Guid Stays) : IDisposable
    {
        public Guid A => H.BranchId;
        public void Dispose() => H.Dispose();
    }

    /// <summary>The move, written as the nightly job writes it: each day under the branch the person was at. Somebody
    /// else stays at A the whole time.</summary>
    private static World Move(Func<DateOnly, DailySummaryStatus?>? status = null, DateOnly? until = null)
    {
        var h = InMemory();
        var b = h.Branch("Novxanı");
        var last = until ?? Dec31;
        var moved = h.Person("Köçən İşçi", salary: Pay, hire: LongAgo, branch: b);
        h.Days(moved, Dec1, last < Dec15 ? last : Dec15, status);
        if (last >= Dec16)
            h.Days(moved, Dec16, last, status, branch: b);
        var stays = h.Person("Yerində Qalan", salary: Pay, hire: LongAgo);
        h.Days(stays, Dec1, last);
        return new World(h, b, moved, stays);
    }

    private static PayrollRow Line(PayrollReport report, Guid employee) => report.Rows.Single(r => r.EmployeeId == employee);

    [Fact]
    public async Task Both_branch_tables_flag_the_moved_person_and_pay_exactly_what_they_paid_before()
    {
        using var w = Move();

        var a = await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A);
        var b = await w.H.PayrollAsync(Dec1, Dec31, locationId: w.B);
        var inA = Line(a, w.Moved);
        var inB = Line(b, w.Moved);

        // The money as PR #95 prices it, untouched: the whole salary in EACH table — 600 + 600 for a 600 ₼ month. Each
        // table pays the other branch's eleven working days as days with no row.
        foreach (var line in new[] { inA, inB })
        {
            Assert.Equal((22, 22), (line.NormDays, line.ScheduledDays));
            Assert.Equal((600m, 0m, 600m), (line.Accrued, line.Deduction, line.Payable));
            Assert.Equal(11, line.MissingDayRows);
            Assert.Equal(new[] { "MissingDayRows", "OtherBranchDays" }, line.Notes);
        }
        // The warning: every day with a row at the other branch — the weekends and the holiday are rows too.
        Assert.Equal(16, inA.OtherBranchDays);   // 16–31 December, written under B
        Assert.Equal(15, inB.OtherBranchDays);   // 1–15 December, written under A
        Assert.True(a.PartialScope);
        Assert.True(b.PartialScope);
        // The totals as before: A pays both its people in full, B the moved one again.
        Assert.Equal((1200m, 1200m), (a.TotalAccrued, a.TotalPayable));
        Assert.Equal((600m, 600m), (b.TotalAccrued, b.TotalPayable));
    }

    [Fact]
    public async Task The_company_wide_report_pays_the_salary_once_and_flags_nothing()
    {
        using var w = Move();

        var all = await w.H.PayrollAsync(Dec1, Dec31);

        Assert.False(all.PartialScope);
        var line = Line(all, w.Moved);
        Assert.Equal((600m, 0, 0), (line.Payable, line.MissingDayRows, line.OtherBranchDays));
        Assert.Null(line.Notes);
        Assert.All(all.Rows, r => Assert.Equal(0, r.OtherBranchDays));
        Assert.Equal(1200m, all.TotalPayable);
    }

    [Fact]
    public async Task A_manager_of_one_branch_is_warned_in_their_Hamisi_with_a_count_and_never_the_other_branch()
    {
        // The manager's «Hamısı» is their own branch only (LocationScope), so the moved person's whole salary sits in it —
        // and in B's table. It used to say nothing: the old banner needed a branch picked.
        using var w = Move();
        var manager = w.H.Manager("Mərkəzin Meneceri", w.A);

        var mine = await w.H.PayrollAsync(Dec1, Dec31, asWho: manager, role: EmployeeRole.Manager);

        Assert.True(mine.PartialScope);
        var line = Line(mine, w.Moved);
        Assert.Equal((600m, 16), (line.Payable, line.OtherBranchDays));
        Assert.Contains("OtherBranchDays", line.Notes!);
        Assert.Equal("Mərkəz", line.LocationName);
        Assert.Equal(0, Line(mine, w.Stays).OtherBranchDays);
        // Counts only: nothing the manager receives names or identifies the other branch.
        var json = JsonSerializer.Serialize(mine);
        Assert.DoesNotContain("Novxan", json);
        Assert.DoesNotContain(w.B.ToString(), json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Nobody_is_flagged_when_every_day_is_inside_the_scope()
    {
        using var w = Move();

        // A manager over both branches: their «Hamısı» holds every branch there is.
        var both = w.H.Manager("İki Filialın Meneceri", w.A, w.B);
        var theirs = await w.H.PayrollAsync(Dec1, Dec31, asWho: both, role: EmployeeRole.Manager);
        Assert.False(theirs.PartialScope);
        Assert.All(theirs.Rows, r => Assert.Equal(0, r.OtherBranchDays));
        Assert.Equal(600m, Line(theirs, w.Moved).Payable);

        // One branch picked: the person who never left it is not flagged.
        var stays = Line(await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A), w.Stays);
        Assert.Equal((600m, 0), (stays.Payable, stays.OtherBranchDays));
        Assert.Null(stays.Notes);
    }

    [Fact]
    public async Task A_managers_own_days_at_another_branch_stay_on_their_own_line_in_their_Hamisi()
    {
        // A manager's «Hamısı» keeps the manager's OWN days wherever they were written (LocationScope), so their line is
        // whole and nothing is paid twice by it.
        using var w = Move();
        var manager = w.H.Person("Köçən Menecer", salary: 900m, hire: LongAgo, role: EmployeeRole.Manager);
        w.H.Db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantId, EmployeeId = manager, LocationId = w.A });
        w.H.Db.SaveChanges();
        w.H.Days(manager, Dec1, Dec15, branch: w.B);   // at B before taking A over
        w.H.Days(manager, Dec16, Dec31);

        var mine = await w.H.PayrollAsync(Dec1, Dec31, asWho: manager, role: EmployeeRole.Manager);

        var own = Line(mine, manager);
        Assert.Equal((900m, 0, 0), (own.Payable, own.MissingDayRows, own.OtherBranchDays));
        Assert.Equal(16, Line(mine, w.Moved).OtherBranchDays);
        Assert.True(mine.PartialScope);
    }

    [Fact]
    public async Task An_absence_is_charged_in_one_branch_table_and_paid_in_the_other()
    {
        // Absent on Thursday 3 December, at A. A charges it (600 × 1 ÷ 22 = 27.27); B has no row for the day and pays it.
        // Together the two tables pay 1 172.73 for a month the company-wide report prices at 572.73.
        using var w = Move(d => d == Dec3 ? DailySummaryStatus.Absent : Routine(d));

        var a = Line(await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A), w.Moved);
        var b = Line(await w.H.PayrollAsync(Dec1, Dec31, locationId: w.B), w.Moved);
        var all = Line(await w.H.PayrollAsync(Dec1, Dec31), w.Moved);

        Assert.Equal((27.27m, 572.73m, 16), (a.Deduction, a.Payable, a.OtherBranchDays));
        Assert.Equal((0m, 600m, 15), (b.Deduction, b.Payable, b.OtherBranchDays));
        Assert.Equal((27.27m, 572.73m, 0), (all.Deduction, all.Payable, all.OtherBranchDays));
    }

    [Fact]
    public async Task The_warning_reads_beside_the_money_never_into_it()
    {
        // A's table with B's rows there, and with them gone: the warning comes and goes; every money figure stays to the
        // qəpik — nothing the warning reads feeds the pay.
        using var w = Move(d => d == Dec3 ? DailySummaryStatus.Absent : Routine(d));
        var flagged = await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A);
        w.H.Db.DailySummaries.RemoveRange(w.H.Db.DailySummaries.Where(s => s.LocationId == w.B).ToList());
        w.H.Db.SaveChanges();
        var plain = await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A);

        var before = Line(flagged, w.Moved);
        var after = Line(plain, w.Moved);
        Assert.Equal((16, 0), (before.OtherBranchDays, after.OtherBranchDays));
        Assert.Equal(new[] { "MissingDayRows", "OtherBranchDays" }, before.Notes);
        Assert.Equal(new[] { "MissingDayRows" }, after.Notes);
        Assert.Equal(
            (before.Accrued, before.Deduction, before.Payable, before.PerDay, before.ScheduledDays, before.NormDays, before.MissingDayRows),
            (after.Accrued, after.Deduction, after.Payable, after.PerDay, after.ScheduledDays, after.NormDays, after.MissingDayRows));
        Assert.Equal(before.Months!, after.Months!);
        Assert.Equal(
            (flagged.TotalMonthlySalary, flagged.TotalAccrued, flagged.TotalDeduction, flagged.TotalPayable),
            (plain.TotalMonthlySalary, plain.TotalAccrued, plain.TotalDeduction, plain.TotalPayable));
    }

    [Fact]
    public async Task Today_at_the_new_branch_is_a_day_at_another_branch_for_the_old_one()
    {
        // Thursday 17 December, 08:00. The 16th is stored under B; today is computed live at the branch the person is at
        // now — B. A's table has neither, B's has both and none of 1–15. Both pay the thirteen working days so far
        // (today included: «Gözlənilir», paid, not charged) — 600 × 13 ÷ 22 = 354.55 each.
        using var w = Move(until: Dec16);

        var a = await w.H.PayrollAsync(Dec1, Dec17, Dec17Morning, locationId: w.A);
        var b = await w.H.PayrollAsync(Dec1, Dec17, Dec17Morning, locationId: w.B);

        var inA = Line(a, w.Moved);
        var inB = Line(b, w.Moved);
        Assert.Equal((13, 354.55m, 2), (inA.ScheduledDays, inA.Payable, inA.OtherBranchDays));
        Assert.Equal((13, 354.55m, 15), (inB.ScheduledDays, inB.Payable, inB.OtherBranchDays));
        // The person who stayed is computed live at A, where they are.
        Assert.Equal(0, Line(a, w.Stays).OtherBranchDays);
        var all = Line(await w.H.PayrollAsync(Dec1, Dec17, Dec17Morning), w.Moved);
        Assert.Equal((354.55m, 0), (all.Payable, all.OtherBranchDays));
    }

    // ── The sheet ──

    [Fact]
    public async Task The_sheet_says_it_at_the_top_marks_the_line_and_moves_no_column()
    {
        using var w = Move();
        var report = await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A);

        using var book = new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var ws = book.Worksheet("Maaş");

        // Row 4, alone: one notice, said plainly, with what to do.
        var notice = ws.Cell(4, 1).GetString();
        Assert.StartsWith("Diqqət: 1 işçinin maaşı başqa filialın cədvəlində də hesablanır.", notice);
        Assert.Contains("Bu cədvəl şirkətin bütün filiallarını əhatə etmir.", notice);
        Assert.Contains("yalnız şirkət üzrə ümumi hesabatdan (bütün filiallar) ödəyin", notice);
        Assert.DoesNotContain('\n', notice);
        Assert.DoesNotContain("Novxan", notice);
        // Every column where it was: «Ödəniləcək» 16, «Qeyd» 25, nothing after it.
        Assert.Equal("Ödəniləcək", ws.Cell(5, 16).GetString());
        Assert.Equal("Qeyd", ws.Cell(5, 25).GetString());
        Assert.True(ws.Cell(5, 26).IsEmpty());
        // The moved person's line: paid as before, the reason in «Qeyd», the name and the amount marked.
        Assert.Equal("Köçən İşçi", ws.Cell(6, 1).GetString());
        Assert.Equal(600m, ws.Cell(6, 16).GetValue<decimal>());
        Assert.Contains("16 gün başqa filialda qeydə alınıb — maaş o filialın cədvəlində də hesablanır", ws.Cell(6, 25).GetString());
        Assert.Equal(Marked, Argb(ws.Cell(6, 1)));
        Assert.Equal(Marked, Argb(ws.Cell(6, 16)));
        // The line of the person who never left is not marked.
        Assert.Equal("Yerində Qalan", ws.Cell(7, 1).GetString());
        Assert.NotEqual(Marked, Argb(ws.Cell(7, 1)));
        Assert.NotEqual(Marked, Argb(ws.Cell(7, 16)));
        Assert.True(ws.Column(1).Width < 60, "the notice must not stretch column A");
    }

    [Fact]
    public async Task The_company_wide_sheet_carries_no_branch_notice()
    {
        using var w = Move();
        var report = await w.H.PayrollAsync(Dec1, Dec31);

        using var book = new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var ws = book.Worksheet("Maaş");

        Assert.True(ws.Cell(4, 1).IsEmpty());
        Assert.NotEqual(Marked, Argb(ws.Cell(6, 16)));
    }

    // ── Item 4 of 08.12.2026: the final pay comes only from the company-level «Hamısı» ──

    [Fact]
    public async Task Only_the_company_level_Hamisi_is_the_final_payroll_every_other_view_says_it_is_not()
    {
        using var w = Move();
        var manager = w.H.Manager("Mərkəzin Meneceri", w.A);
        var both = w.H.Manager("İki Filialın Meneceri", w.A, w.B);

        var company = await w.H.PayrollAsync(Dec1, Dec31);
        var branch = await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A);
        var mine = await w.H.PayrollAsync(Dec1, Dec31, asWho: manager, role: EmployeeRole.Manager);
        // Even a manager whose «Hamısı» reaches every branch: a branch view, not the company's payroll.
        var theirs = await w.H.PayrollAsync(Dec1, Dec31, asWho: both, role: EmployeeRole.Manager);

        Assert.True(company.FinalPayroll);
        Assert.All(new[] { branch, mine, theirs }, r => Assert.False(r.FinalPayroll));
        // A label only: the figures are exactly what they were (pinned by the tests above).
        Assert.Equal(1200m, company.TotalPayable);
        Assert.Equal((1200m, 600m), (branch.TotalPayable, Line(theirs, w.Moved).Payable));
    }

    [Fact]
    public async Task The_sheet_of_a_branch_view_says_at_the_top_it_is_not_the_final_pay_and_the_final_one_says_it_is()
    {
        using var w = Move();
        var branch = await w.H.PayrollAsync(Dec1, Dec31, locationId: w.A);
        var company = await w.H.PayrollAsync(Dec1, Dec31);

        using (var book = new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(branch))))
        {
            var ws = book.Worksheet("Maaş");
            Assert.Equal(ExcelReportExporter.BranchViewTitle, ws.Cell(1, 1).GetString());
            Assert.Contains("Yekun maaş yalnız şirkət üzrə «Hamısı» hesabatından", ws.Cell(2, 1).GetString());
            Assert.Contains("Bu cədvəl ödəniş üçün əsas deyil", ws.Cell(2, 1).GetString());
            Assert.Equal(Marked, Argb(ws.Cell(1, 1)));
            // Nothing moved: the header row and the money column where they were.
            Assert.Equal("Ödəniləcək", ws.Cell(5, 16).GetString());
            Assert.Equal(600m, ws.Cell(6, 16).GetValue<decimal>());
        }
        using (var book = new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(company))))
        {
            var ws = book.Worksheet("Maaş");
            Assert.Equal(ExcelReportExporter.FinalPayrollTitle, ws.Cell(1, 1).GetString());
            Assert.DoesNotContain("Yekun maaş yalnız", ws.Cell(2, 1).GetString());
            Assert.NotEqual(Marked, Argb(ws.Cell(1, 1)));
        }
    }

    /// <summary>Row 4 is the sheet's one line for notices: SEC-003's offline warning first, #95's employment notice under
    /// it, and this one under both — never over any of them, and moving no column (16, 26 and 27 are pinned).</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void The_branch_notice_goes_under_the_notices_already_in_row_4_never_over_them(bool offline, bool unknownEmployment)
    {
        var notes = new List<string>();
        if (unknownEmployment)
            notes.Add("EmploymentUnknown");
        notes.AddRange(["MissingDayRows", "OtherBranchDays"]);
        var row = new PayrollRow(
            Guid.NewGuid(), "Köçən İşçi", "Mərkəz", Pay, ScheduledDays: 22, WorkDays: 11, AbsentDays: 0, LeaveDays: 0,
            PermissionDays: 0, OvertimeHours: 0, PerDay: 27.27m, Deduction: 0m, Payable: Pay,
            OfflineSuspectDays: offline ? 1 : 0, OfflineDoubtfulPresenceDays: offline ? 1 : 0,
            OfflineAtStake: offline ? 27.27m : 0m, NormDays: 22, Accrued: Pay,
            HireDate: unknownEmployment ? null : LongAgo, Notes: notes, MissingDayRows: 11, OtherBranchDays: 16);
        var report = new PayrollReport(
            Dec1, Dec31, "Location A", [row], TotalMonthlySalary: Pay, TotalDeduction: 0m, TotalPayable: Pay,
            TotalOfflineSuspectDays: row.OfflineSuspectDays, TotalOfflineAtStake: row.OfflineAtStake, TotalAccrued: Pay,
            ActualTo: Dec31, PartialScope: true);

        using var book = new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var ws = book.Worksheet("Maaş");
        var lines = ws.Cell(4, 1).GetString().Split('\n');

        var expected = new List<string>();
        if (offline)
            expected.Add("⚠ Diqqət: 1 işçinin 1 günü yoxlanılmamış şübhəli oflayn");
        if (unknownEmployment)
            expected.Add("Diqqət: 1 işçinin əmək müddəti məlum deyil");
        expected.Add("Diqqət: 1 işçinin maaşı başqa filialın cədvəlində də hesablanır.");
        Assert.Equal(expected.Count, lines.Length);
        for (var i = 0; i < expected.Count; i++)
            Assert.StartsWith(expected[i], lines[i]);
        // Under another notice, row 4 is wrapped across the table and tall enough for all of them.
        if (expected.Count > 1)
        {
            Assert.True(ws.Cell(4, 1).IsMerged());
            Assert.True(ws.Cell(4, 1).Style.Alignment.WrapText);
            Assert.True(ws.Row(4).Height >= 45 + 30 * (expected.Count - 1));
        }
        // No column moved: the pay in 16, the note in 25, the offline columns (when there) in 26 and 27.
        Assert.Equal(600m, ws.Cell(6, 16).GetValue<decimal>());
        Assert.Contains("16 gün başqa filialda qeydə alınıb", ws.Cell(6, 25).GetString());
        if (offline)
        {
            Assert.Equal("Şübhəli oflayn gün (yoxlanılmayıb)", ws.Cell(5, 26).GetString());
            Assert.Equal(1, ws.Cell(6, 26).GetValue<int>());
            Assert.Equal(27.27m, ws.Cell(6, 27).GetValue<decimal>());
        }
        else
            Assert.True(ws.Cell(5, 26).IsEmpty());
        Assert.True(ws.Column(1).Width < 60, "the notices must not stretch column A");
    }

    [Fact]
    public void The_note_says_how_many_days_and_what_to_do()
    {
        var row = new PayrollRow(
            Guid.NewGuid(), "Köçən İşçi", "Mərkəz", Pay, ScheduledDays: 22, WorkDays: 11, AbsentDays: 0, LeaveDays: 0,
            PermissionDays: 0, OvertimeHours: 0, PerDay: 27.27m, Deduction: 0m, Payable: Pay, OtherBranchDays: 16);

        // The same sentences as the screen's (frontend/src/lib/payrollNotes.ts).
        Assert.Equal(
            "16 gün başqa filialda qeydə alınıb — maaş o filialın cədvəlində də hesablanır; yalnız şirkət üzrə ümumi " +
            "hesabatdan ödəyin",
            ExcelReportExporter.PayrollNoteText("OtherBranchDays", row));
        // Without a count — the general sentence.
        Assert.Equal(
            "Dövrdə başqa filialda qeydə alınmış günlər var — maaş o filialın cədvəlində də hesablanır; yalnız şirkət " +
            "üzrə ümumi hesabatdan ödəyin",
            ExcelReportExporter.PayrollNoteText("OtherBranchDays", row with { OtherBranchDays = 0 }));
        Assert.Equal(
            ExcelReportExporter.PayrollNoteText("OtherBranchDays"),
            ExcelReportExporter.PayrollNoteText("OtherBranchDays", row with { OtherBranchDays = 0 }));
    }

    /// <summary>A cell's fill as ARGB hex — or what kind of colour it is when it is not a plain one (no fill at all).</summary>
    private static string Argb(IXLCell cell)
    {
        var fill = cell.Style.Fill.BackgroundColor;
        return fill.ColorType == XLColorType.Color ? fill.Color.ToArgb().ToString("X8") : fill.ColorType.ToString();
    }
}
