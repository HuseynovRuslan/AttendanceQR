using System.Security.Claims;
using AttendanceQR.Api;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using static AttendanceQR.Application.Tests.PayrollReproHarness;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The payroll audit's examples (DAT-002, DAT-003) on a real PostgreSQL with every migration applied — the schema
/// production runs, the employment-date columns of migration <c>AddEmploymentDates</c> included. The in-memory store
/// would accept a model the database does not have; this is the check that the columns exist, are dates, start empty,
/// and that the report reads the very rows the night job writes there.
/// </summary>
public class PayrollPgTests
{
    private static readonly DateOnly Mon14 = new(2026, 12, 14);
    private static readonly DateOnly Sun20 = new(2026, 12, 20);
    private static readonly DateOnly Tue22 = new(2026, 12, 22);

    private static TenantContext Tenant()
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return tenant;
    }

    [PgFact]
    public async Task The_audit_examples_hold_on_the_real_schema()
    {
        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));

        // DAT-002: Monday-to-Sunday unpaid leave — five working days, 150 ₼ (was 210 ₼).
        var unpaid = h.Person("Ödənişsiz Həftə");
        h.Days(unpaid, Dec1, Dec31);
        h.Leave(unpaid, Mon14, Sun20, LeaveType.Unpaid);
        // DAT-003: hired on the 22nd — seven working days, 210 ₼ (was 660 ₼).
        var hired = h.Person("Yeni İşçi", hire: Tue22);
        h.Days(hired, Tue22, Dec31);
        // Switched off on the 9th with no leaving date: paid as before and said, never guessed.
        var off = h.Person("Deaktiv", active: false);
        h.Days(off, Dec1, new DateOnly(2026, 12, 9));

        // A fresh context, so nothing is answered from the first one's tracked entities.
        await using var fresh = pg.Context(Tenant());
        var report = await ReadPayrollAsync(fresh, h.AdminId, Dec1, Dec31);

        var u = report.Rows.Single(r => r.EmployeeId == unpaid);
        Assert.Equal((22, 7, 5), (u.NormDays, u.UnpaidDays, u.UnpaidWorkingDays));
        Assert.Equal(150m, u.Deduction);
        Assert.Equal(510m, u.Payable);

        var n = report.Rows.Single(r => r.EmployeeId == hired);
        Assert.Equal(Tue22, n.HireDate);
        Assert.Equal(7, n.ScheduledDays);
        Assert.Equal(210m, n.Accrued);
        Assert.Equal(210m, n.Payable);

        var d = report.Rows.Single(r => r.EmployeeId == off);
        Assert.Null(d.TerminationDate);
        Assert.Equal(660m, d.Payable);
        Assert.Contains("NoTerminationDate", d.Notes!);

        Assert.Equal(report.Rows.Sum(r => r.Payable), report.TotalPayable);
    }

    [PgFact]
    public async Task The_employment_dates_are_nullable_date_columns_that_start_empty()
    {
        await using var pg = await PgDatabase.CreateAsync();

        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT column_name, data_type, is_nullable, column_default
            FROM information_schema.columns
            WHERE table_name = 'Employees' AND column_name IN ('HireDate', 'TerminationDate')
            ORDER BY column_name
            """, conn);
        var columns = new List<(string Name, string Type, string Nullable, object Default)>();
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetValue(3)));

        Assert.Equal(2, columns.Count);
        Assert.All(columns, c =>
        {
            Assert.Equal("date", c.Type);
            Assert.Equal("YES", c.Nullable);
            Assert.Equal(DBNull.Value, c.Default);   // no backfill: nobody's date is invented by the migration
        });

        // And they round-trip through the model.
        using (var h = new PayrollReproHarness(pg.Context(Tenant())))
            h.Person("Tarixli", hire: new DateOnly(2026, 12, 22), leave: new DateOnly(2027, 1, 9));
        await using var db = pg.Context(Tenant());
        var stored = await db.Employees.AsNoTracking().SingleAsync(e => e.FullName == "Tarixli");
        Assert.Equal(new DateOnly(2026, 12, 22), stored.HireDate);
        Assert.Equal(new DateOnly(2027, 1, 9), stored.TerminationDate);
    }

    // ── Round 2 (the owner's review, 2026-12) ──

    [PgFact]
    public async Task A_period_from_the_middle_of_a_month_reads_the_days_before_it_and_adds_up_to_the_month()
    {
        // 650 ₼ over 22 days, absent on the 3rd and the 17th. The second half is priced on the month's running count,
        // so it must read the first half's absence from the database in the same load: 59.09 − 29.55 = 29.54, and the
        // halves add up to the month to the qəpik (rounded on its own each half charged 29.55, together 59.10).
        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));
        var p = h.Person("Yarım Ay", salary: 650m, hire: new DateOnly(2024, 3, 1));
        h.Days(p, Dec1, Dec31, d => d == new DateOnly(2026, 12, 3) || d == new DateOnly(2026, 12, 17)
            ? DailySummaryStatus.Absent
            : Routine(d));

        await using var fresh = pg.Context(Tenant());
        var whole = (await ReadPayrollAsync(fresh, h.AdminId, Dec1, Dec31)).Rows.Single(r => r.EmployeeId == p);
        var first = (await ReadPayrollAsync(fresh, h.AdminId, Dec1, new DateOnly(2026, 12, 15))).Rows.Single(r => r.EmployeeId == p);
        var second = (await ReadPayrollAsync(fresh, h.AdminId, new DateOnly(2026, 12, 16), Dec31)).Rows.Single(r => r.EmployeeId == p);

        Assert.Equal((650m, 59.09m, 590.91m), (whole.Accrued, whole.Deduction, whole.Payable));
        Assert.Equal(29.55m, first.Deduction);
        Assert.Equal(29.54m, second.Deduction);
        Assert.Equal(whole.Accrued, first.Accrued + second.Accrued);
        Assert.Equal(whole.Payable, first.Payable + second.Payable);
    }

    [PgFact]
    public async Task A_whole_month_asked_on_the_8th_pays_the_days_so_far_and_keeps_the_forecast_apart()
    {
        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));
        var p = h.Person("Ay Ortası", hire: new DateOnly(2024, 3, 1));
        h.Days(p, Dec1, new DateOnly(2026, 12, 7));

        await using var fresh = pg.Context(Tenant());
        // 08:00 in Bakı on Tuesday 8 December: before the 09:00 shift, so today is «Gözlənilir» — paid, not charged.
        var report = await ReadPayrollAsync(fresh, h.AdminId, Dec1, Dec31, new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero));
        var line = report.Rows.Single(r => r.EmployeeId == p);

        Assert.Equal((180m, 0m, 180m), (line.Accrued, line.Deduction, line.Payable));
        Assert.Equal((16, 660m), (line.ForecastDays, line.ForecastPayable));
        Assert.Equal(new DateOnly(2026, 12, 8), report.ActualTo);
        Assert.Equal(new DateOnly(2026, 12, 9), report.ForecastFrom);
        Assert.Equal(180m, report.TotalPayable);
    }

    [PgFact]
    public async Task A_change_of_employment_dates_is_kept_on_the_real_audit_column_letters_and_all()
    {
        // The longest reason the endpoint accepts, all of it «ə» — kept as letters, not \u0259 escapes, it fits the
        // 1000-character column with both dates, the ids and the route; escaped it would not.
        await using var pg = await PgDatabase.CreateAsync();
        using var h = new PayrollReproHarness(pg.Context(Tenant()));
        var p = h.Person("Tarixi Dəyişən");
        var reason = new string('ə', EmploymentDatesAudit.MaxReasonLength);
        var admin = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", h.AdminId.ToString()) }, "test"));

        await using (var db = pg.Context(Tenant()))
        {
            var row = EmploymentDatesAudit.AddIfChanged(db, admin, "10.0.0.7", TenantId, p,
                null, null, new DateOnly(2024, 3, 1), null, reason, EmploymentDatesAudit.Via.AdminEmploymentDates);
            Assert.NotNull(row);
            Assert.True(row!.Reason!.Length <= 1000);
            await db.SaveChangesAsync();
        }

        await using var fresh = pg.Context(Tenant());
        var history = await EmploymentDatesAudit.HistoryAsync(fresh, p, default);
        var change = Assert.Single(history);
        Assert.Equal(reason, change.Reason);
        Assert.Equal("Admin", change.ByName);
        Assert.False(change.BySupport);
        Assert.Equal((null, new DateOnly(2024, 3, 1)), (change.HireFrom, change.HireTo));
    }
}
