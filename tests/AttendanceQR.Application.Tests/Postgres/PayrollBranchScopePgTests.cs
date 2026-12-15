using System.Data.Common;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// Decision list Q-12 on a real PostgreSQL with every migration applied: the branch-scoped payroll over day rows written
/// under two branches, the nightly job's rebuild that moves a past day from one branch to the other, and that rebuild
/// landing in the middle of a payroll's read.
///
/// The warning is counted against the (person, day) pairs the money itself was priced from — not against branch ids — so
/// whichever order a rebuild and a payroll's two reads fall in, the warning describes the same days as the money. These
/// tests make the rebuild commit at exactly the point between the two reads, every time, with the real DailySummaryService
/// on a connection of its own.
/// </summary>
public class PayrollBranchScopePgTests
{
    private static readonly DateOnly LongAgo = new(2024, 3, 1);
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly DateOnly Dec16 = new(2026, 12, 16);

    // November 2026: Monday to Friday, 21 working days, and wholly in the past for the nightly job's own clock (it reads
    // the machine's and refuses today and later), so the REAL DailySummaryService can rebuild its days. At A to Sunday the
    // 15th (10 working days), at B from Monday the 16th (11).
    private static readonly DateOnly Nov1 = new(2026, 11, 1);
    private static readonly DateOnly Nov10 = new(2026, 11, 10);
    private static readonly DateOnly Nov11 = new(2026, 11, 11);
    private static readonly DateOnly Nov15 = new(2026, 11, 15);
    private static readonly DateOnly Nov16 = new(2026, 11, 16);
    private static readonly DateOnly Nov30 = new(2026, 11, 30);

    private static TenantContext Tenant()
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return tenant;
    }

    [PgFact]
    public async Task A_branch_payroll_over_days_written_under_two_branches_flags_the_line_on_the_real_schema()
    {
        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));
        var b = h.Branch("Novxanı");
        var moved = h.Person("Köçən İşçi", salary: 600m, hire: LongAgo, branch: b);
        h.Days(moved, Dec1, Dec15);
        h.Days(moved, Dec16, Dec31, branch: b);
        var stays = h.Person("Yerində Qalan", salary: 600m, hire: LongAgo);
        h.Days(stays, Dec1, Dec31);
        var manager = h.Manager("Mərkəzin Meneceri", h.BranchId);

        // A fresh context: what another request reads from the database, nothing from the first one's tracked rows.
        await using var fresh = pg.Context(Tenant());
        var a = await ReadPayrollAsync(fresh, h.AdminId, Dec1, Dec31, locationId: h.BranchId);
        var inB = await ReadPayrollAsync(fresh, h.AdminId, Dec1, Dec31, locationId: b);
        var all = await ReadPayrollAsync(fresh, h.AdminId, Dec1, Dec31);
        var mine = await ReadPayrollAsync(fresh, manager, Dec1, Dec31, role: EmployeeRole.Manager);

        // The money as PR #95 prices it — 600 in each branch's table, 600 company-wide — and the warning beside it.
        Assert.Equal((600m, 11, 16), Of(a, moved));
        Assert.Equal((600m, 11, 15), Of(inB, moved));
        Assert.Equal((600m, 0, 0), Of(all, moved));
        Assert.Equal((600m, 11, 16), Of(mine, moved));
        Assert.Equal((600m, 0, 0), Of(a, stays));
        Assert.Equal((true, true, false, true), (a.PartialScope, inB.PartialScope, all.PartialScope, mine.PartialScope));
        Assert.Contains("OtherBranchDays", a.Rows.Single(r => r.EmployeeId == moved).Notes!);
        Assert.Null(all.Rows.Single(r => r.EmployeeId == moved).Notes);
        Assert.Equal((1200m, 600m, 1200m), (a.TotalPayable, inB.TotalPayable, all.TotalPayable));
    }

    [PgFact]
    public async Task A_rebuild_of_a_day_before_the_move_takes_it_to_the_new_branch_and_the_warning_follows_it()
    {
        // Why a day's branch is not stable: the nightly job (and every admin action that rebuilds a day) stamps a day with
        // the person's branch at the moment it builds it. Tuesday 10 November, rebuilt after the move, leaves A's table
        // for B's. The money of either table does not move — it was paid in both already — and the warning follows the day.
        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));
        var (b, moved) = NovemberMove(h);

        await using (var before = pg.Context(Tenant()))
        {
            Assert.Equal((600m, 11, 15), Of(await ReadPayrollAsync(before, h.AdminId, Nov1, Nov30, locationId: h.BranchId), moved));
            Assert.Equal((600m, 10, 15), Of(await ReadPayrollAsync(before, h.AdminId, Nov1, Nov30, locationId: b), moved));
        }

        await using (var job = pg.Context(Tenant()))
            await new DailySummaryService(job, new AppOptions()).GenerateForDateAsync(Nov10);

        await using var after = pg.Context(Tenant());
        var tenth = await after.DailySummaries.AsNoTracking().SingleAsync(s => s.EmployeeId == moved && s.SummaryDate == Nov10);
        Assert.Equal(b, tenth.LocationId);
        Assert.Equal(DailySummaryStatus.OnTime, tenth.Status);
        Assert.Equal((600m, 12, 16), Of(await ReadPayrollAsync(after, h.AdminId, Nov1, Nov30, locationId: h.BranchId), moved));
        Assert.Equal((600m, 9, 14), Of(await ReadPayrollAsync(after, h.AdminId, Nov1, Nov30, locationId: b), moved));
        Assert.Equal((600m, 0, 0), Of(await ReadPayrollAsync(after, h.AdminId, Nov1, Nov30), moved));
    }

    [PgFact]
    public async Task A_day_rebuilt_while_the_payroll_reads_is_counted_the_way_the_money_saw_it()
    {
        // The race: the payroll reads its own rows (the money), and a moment later reads where the rest of the person's
        // days are (the warning). The nightly job may commit a rebuild in between. Counted against branch ids, the warning
        // would describe a newer day than the money — one day too many as a day LEAVES the table, one too few as a day
        // ENTERS it (the second is the dangerous one: a day the money paid as «no row here» would not be warned about).
        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));
        var (b, moved) = NovemberMove(h);

        // A's table, while the 10th is rebuilt under B: the money read the 10th at A (paid from its row).
        var leaving = new RebuildAfterTheRowsAreRead(pg, Nov10);
        await using (var db = pg.Context(Tenant(), leaving))
        {
            var report = await ReadPayrollAsync(db, h.AdminId, Nov1, Nov30, locationId: h.BranchId);
            Assert.True(leaving.Ran);
            Assert.Equal((600m, 11, 15), Of(report, moved));          // not 16: the 10th was here when the money read it
        }
        await using (var db = pg.Context(Tenant()))
            Assert.Equal((600m, 12, 16), Of(await ReadPayrollAsync(db, h.AdminId, Nov1, Nov30, locationId: h.BranchId), moved));

        // B's table, while Wednesday the 11th is rebuilt under B — it ENTERS B's table between the two reads. The money
        // read it at A and paid it as a day with no row here: it is a day in A's table, and must be counted as one.
        var entering = new RebuildAfterTheRowsAreRead(pg, Nov11);
        await using (var db = pg.Context(Tenant(), entering))
        {
            var report = await ReadPayrollAsync(db, h.AdminId, Nov1, Nov30, locationId: b);
            Assert.True(entering.Ran);
            Assert.Equal((600m, 9, 14), Of(report, moved));           // not 13: the 11th was at A when the money read it
        }
        await using (var db = pg.Context(Tenant()))
            Assert.Equal((600m, 8, 13), Of(await ReadPayrollAsync(db, h.AdminId, Nov1, Nov30, locationId: b), moved));
    }

    /// <summary>(Payable, MissingDayRows, OtherBranchDays) of one person's line.</summary>
    private static (decimal Payable, int Missing, int OtherBranch) Of(PayrollReport report, Guid employee)
    {
        var line = report.Rows.Single(r => r.EmployeeId == employee);
        return (line.Payable, line.MissingDayRows, line.OtherBranchDays);
    }

    /// <summary>The November move; the moved person's branch is B now. Somebody else stays at A all month.</summary>
    private static (Guid B, Guid Moved) NovemberMove(PayrollReproHarness h)
    {
        var b = h.Branch("Novxanı");
        var moved = h.Person("Köçən İşçi", salary: 600m, hire: LongAgo, branch: b);
        h.Days(moved, Nov1, Nov15);
        h.Days(moved, Nov16, Nov30, branch: b);
        var stays = h.Person("Yerində Qalan", salary: 600m, hire: LongAgo);
        h.Days(stays, Nov1, Nov30);
        return (b, moved);
    }

    /// <summary>
    /// The nightly job's rebuild of <paramref name="day"/>, committed on a connection of its own right after the payroll's
    /// first read of the day rows has run — the one its money is priced from — and before anything else is read.
    /// PostgreSQL gives that statement the rows as they stood when it started, so the money sees the day where it was,
    /// and every later read sees it where the job put it.
    /// </summary>
    private sealed class RebuildAfterTheRowsAreRead(PgDatabase pg, DateOnly day) : DbCommandInterceptor
    {
        private int _done;

        public bool Ran => _done == 1;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FROM \"DailySummaries\"") && Interlocked.Exchange(ref _done, 1) == 0)
            {
                await using var job = pg.Context(Tenant());
                await new DailySummaryService(job, new AppOptions()).GenerateForDateAsync(day, ct);
            }
            return result;
        }
    }
}
