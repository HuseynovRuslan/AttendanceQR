using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using Xunit;
using Xunit.Abstractions;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The independent audit of 09.12.2026, its real-PostgreSQL probe kept as a regression test: the in-memory tests' world
/// (PayrollAuditRegressionTests) on a PostgreSQL with every migration applied must give the same lines, field by field,
/// for the company view and a branch view, one month and two. Among them the line with a kept scan and a deferred
/// check-out still waiting (AUD-05): its money is the auditor's (30 ₼ off), and it now says two decisions wait — the
/// count read through the real schema's KeptScans and review columns. And the line with no hire date (RQ-07): the same
/// figures as in memory, and the same notes.
/// </summary>
public class PayrollAuditPgTests(ITestOutputHelper output)
{
    private static readonly DateOnly Nov1 = new(2026, 11, 1);
    private static readonly DateOnly LongAgo = new(2024, 3, 1);
    private static readonly DateTimeOffset Dec21 = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static TenantContext Tenant()
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return tenant;
    }

    /// <summary>The world, built the same way in either store.</summary>
    private static void Build(PayrollReproHarness h, Guid branchB)
    {
        var a1 = h.Person("A Qayıblı", salary: 645.15m, hire: LongAgo);
        h.Days(a1, Nov1, Dec31, d => d.Month == 12 && d.Day is 3 or 10 or 12 ? DailySummaryStatus.Absent : Routine(d));
        var a2 = h.Person("B Ödənişsiz", salary: 777m, hire: new DateOnly(2026, 12, 9));
        h.Days(a2, Nov1, Dec31);
        h.Leave(a2, new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 27), LeaveType.Unpaid);
        var a3 = h.Person("C Köçən", salary: 600m, hire: LongAgo, branch: branchB);
        h.Days(a3, Nov1, new DateOnly(2026, 12, 15));
        h.Days(a3, new DateOnly(2026, 12, 16), Dec31, branch: branchB);
        var a4 = h.Person("D Boşluq", salary: 1000m, hire: LongAgo);
        h.Days(a4, Nov1, Dec31, d => d.Month == 12 && d.Day is 7 or 8 ? null : Routine(d));
        var a5 = h.Person("E Yeni", hire: null, activatedUtc: Utc(2026, 12, 10));
        h.Days(a5, new DateOnly(2026, 12, 10), Dec31);
        var a6 = h.Person("F Gözləyən", hire: LongAgo);
        var dec3 = new DateOnly(2026, 12, 3);
        var dec4 = new DateOnly(2026, 12, 4);
        h.Days(a6, Nov1, Dec31, d => d == dec3 ? DailySummaryStatus.Absent : d == dec4 ? DailySummaryStatus.Incomplete : Routine(d));
        h.Db.KeptScans.Add(PayrollAuditRegressionTests.Kept(h, a6, dec3));
        h.Db.AttendanceRecords.Add(PayrollAuditRegressionTests.Deferred(h, a6, dec4));
        // Decided: counted nowhere.
        h.Db.KeptScans.Add(PayrollAuditRegressionTests.Kept(h, a6, new DateOnly(2026, 12, 9), resolved: true));
        h.Db.SaveChanges();
    }

    private static string Describe(PayrollRow r) =>
        $"{r.EmployeeName}|norm={r.NormDays}|paid={r.ScheduledDays}|work={r.WorkDays}|abs={r.AbsentDays}/{r.DeductedAbsentDays}" +
        $"|unp={r.UnpaidDays}/{r.UnpaidWorkingDays}|acc={r.Accrued}|ded={r.Deduction}|pay={r.Payable}|perDay={r.PerDay}" +
        $"|fc={r.ForecastAccrued}/{r.ForecastDeduction}/{r.ForecastPayable}/{r.ForecastDays}|miss={r.MissingDayRows}" +
        $"|other={r.OtherBranchDays}|pending={r.PendingKeptScans}/{r.PendingReviews}|notes={string.Join(",", r.Notes ?? [])}" +
        $"|months={string.Join(";", (r.Months ?? []).Select(m => $"{m.Month}:{m.NormDays}/{m.PaidDays}/{m.Accrued}/{m.Deduction}"))}";

    [PgTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_same_lines_in_memory_and_on_postgres(bool branchView, bool twoMonths)
    {
        var from = twoMonths ? Nov1 : Dec1;

        using var mem = InMemory();
        var memB = mem.Branch("Novxanı");
        Build(mem, memB);
        var memReport = await mem.PayrollAsync(from, Dec31, now: Dec21, locationId: branchView ? mem.BranchId : null);

        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));
        var pgB = h.Branch("Novxanı");
        Build(h, pgB);
        await using var fresh = pg.Context(Tenant());
        var pgReport = await ReadPayrollAsync(fresh, h.AdminId, from, Dec31, Dec21, branchView ? h.BranchId : null);

        var memLines = memReport.Rows.Select(Describe).ToList();
        var pgLines = pgReport.Rows.Select(Describe).ToList();
        foreach (var l in pgLines) output.WriteLine("PG  " + l);
        foreach (var l in memLines.Except(pgLines)) output.WriteLine("MEM-ONLY " + l);
        Assert.Equal(memLines, pgLines);
        Assert.Equal(memReport.TotalPayable, pgReport.TotalPayable);
        Assert.Equal(memReport.TotalPendingDecisions, pgReport.TotalPendingDecisions);
        Assert.Equal(memReport.FinalPayroll, pgReport.FinalPayroll);
        // Q-12: the final label only on the company-level «Hamısı» — waiting decisions do not take it away.
        Assert.Equal(!branchView, pgReport.FinalPayroll);

        // AUD-05 on the real schema: the auditor's money, and the two decisions said.
        var f = pgReport.Rows.Single(r => r.EmployeeName == "F Gözləyən");
        Assert.Equal(30m, f.Months!.Single(m => m.Month == 12).Deduction);
        Assert.Equal((1, 1), (f.PendingKeptScans, f.PendingReviews));
        Assert.Contains("PendingDecisions", f.Notes!);
        Assert.Equal(2, pgReport.TotalPendingDecisions);
        Assert.Contains("2 qərar gözlənilir (1 saxlanılmış skan, 1 yoxlama gözləyən qeyd)",
            ExcelReportExporter.PayrollNoteText("PendingDecisions", f));

        // RQ-07 on the real schema: no hire date, said; the line's money the in-memory one's.
        var e = pgReport.Rows.Single(r => r.EmployeeName == "E Yeni");
        Assert.Null(e.HireDate);
        Assert.Contains("NoHireDate", e.Notes!);
    }
}
