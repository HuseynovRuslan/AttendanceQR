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
}
