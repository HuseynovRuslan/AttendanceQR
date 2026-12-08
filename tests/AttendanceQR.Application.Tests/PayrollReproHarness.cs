using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// A small company for the payroll audit's repros (DAT-002, DAT-003).
///
/// The audit named three files — <c>PayrollReproHarness.cs</c>, <c>Dat002UnpaidLeaveWeekendReproTests.cs</c> and
/// <c>Dat003PayrollProrationReproTests.cs</c> — that were not in the repository (on no branch either). These are written
/// from the audit's own examples instead: a 660 ₼ salary, «Ayda 22 iş günü», a daily rate of 30 ₼.
///
/// December 2026 at one branch on a Monday-to-Friday week has 23 working days; with 31 December — Dünya
/// Azərbaycanlılarının Həmrəyliyi Günü — as the company's holiday it has exactly the audit's 22. Rows are written to
/// DailySummaries the way the nightly job writes them (an approved leave over a weekend is OnLeave, a rest day is
/// DayOff), and the real report service reads them. Its clock is pinned to January, so every December day is a finished
/// one read from the table, never computed live against the machine's clock.
///
/// The store is whatever context it is handed: the in-memory one for the fast tests, a migrated PostgreSQL for the
/// ones that must see the real schema (<see cref="Postgres.PayrollPgTests"/>).
/// </summary>
internal sealed class PayrollReproHarness : IDisposable
{
    public static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000d2");

    public static readonly DateOnly Dec1 = new(2026, 12, 1);
    public static readonly DateOnly Dec31 = new(2026, 12, 31);
    /// <summary>The company's holiday: a Thursday, so it takes the 23rd working day away.</summary>
    public static readonly DateOnly Holiday = new(2026, 12, 31);

    public const decimal Salary = 660m;
    /// <summary>Monday to Friday. The mask is indexed by DayOfWeek: Sunday is bit 0, Saturday bit 6.</summary>
    public const int MonToFri = 0b0111110;

    public AppDbContext Db { get; }
    public Guid BranchId { get; } = Guid.NewGuid();
    public Guid AdminId { get; } = Guid.NewGuid();

    public static PayrollReproHarness InMemory()
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return new PayrollReproHarness(new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"payroll-repro-{Guid.NewGuid()}").Options,
            tenant));
    }

    public PayrollReproHarness(AppDbContext db)
    {
        Db = db;
        Db.Tenants.Add(new Tenant { Id = TenantId, Name = "Repro", Slug = "repro", DisplayName = "Repro", IsActive = true });
        Db.Locations.Add(new Location
        {
            Id = BranchId, TenantId = TenantId, Name = "Mərkəz",
            Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
            ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, QrVersion = 1, IsActive = true, WorkDaysMask = MonToFri,
        });
        Db.NonWorkingDays.Add(new NonWorkingDay
        {
            TenantId = TenantId, Date = Holiday, Description = "Dünya Azərbaycanlılarının Həmrəyliyi Günü",
        });
        // Who asks for the report. No day rows, so no line of their own.
        Db.Employees.Add(new Employee
        {
            Id = AdminId, TenantId = TenantId, FullName = "Admin", Email = $"{AdminId:N}@repro.local",
            Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "h", LocationId = BranchId,
            ActivatedAtUtc = Utc(2026, 1, 1), CreatedAtUtc = Utc(2026, 1, 1),
        });
        Db.SaveChanges();
    }

    public static DateTime Utc(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The branch's working day: Monday to Friday, not the holiday.</summary>
    public static bool BranchWorkday(DateOnly d) =>
        d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && d != Holiday;

    /// <param name="branch">The person's branch NOW (Employee.LocationId) — the harness's own when not given.</param>
    public Guid Person(
        string name, decimal? salary = Salary, DateOnly? hire = null, DateOnly? leave = null, bool active = true,
        DateTime? activatedUtc = null, Guid? scheduleId = null,
        int? cycleDays = null, int cycleOnDays = 0, DateOnly? cycleAnchor = null,
        Guid? branch = null, EmployeeRole role = EmployeeRole.Employee)
    {
        var id = Guid.NewGuid();
        Db.Employees.Add(new Employee
        {
            Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@repro.local",
            Role = role, IsActive = active, PasswordHash = "h", LocationId = branch ?? BranchId,
            MonthlySalary = salary, HireDate = hire, TerminationDate = leave,
            ScheduleId = scheduleId, WorkCycleDays = cycleDays, WorkCycleOnDays = cycleOnDays, WorkCycleAnchor = cycleAnchor,
            ActivatedAtUtc = activatedUtc ?? Utc(2026, 1, 1), CreatedAtUtc = Utc(2026, 1, 1),
        });
        Db.SaveChanges();
        return id;
    }

    /// <summary>Another branch of the same company, on the same Monday-to-Friday week and hours (decision list Q-12).</summary>
    public Guid Branch(string name)
    {
        var id = Guid.NewGuid();
        Db.Locations.Add(new Location
        {
            Id = id, TenantId = TenantId, Name = name,
            Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
            ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, QrVersion = 1, IsActive = true, WorkDaysMask = MonToFri,
        });
        Db.SaveChanges();
        return id;
    }

    /// <summary>A branch manager over <paramref name="branches"/> (ManagedLocations), who does not clock in.</summary>
    public Guid Manager(string name, params Guid[] branches)
    {
        var id = Person(name, salary: null, branch: branches[0], role: EmployeeRole.Manager);
        foreach (var branch in branches)
            Db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantId, EmployeeId = id, LocationId = branch });
        Db.SaveChanges();
        return id;
    }

    public Guid Shift(string name, int workDaysMask)
    {
        var id = Guid.NewGuid();
        Db.Schedules.Add(new Schedule
        {
            Id = id, TenantId = TenantId, Name = name,
            ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, WorkDaysMask = workDaysMask,
        });
        Db.SaveChanges();
        return id;
    }

    /// <summary>
    /// Writes [from, to] as the nightly job would have: <paramref name="status"/> for each date, nothing where it
    /// answers null. <see cref="Routine"/> is the default — worked on the branch's working days, a day off on the rest.
    /// </summary>
    /// <param name="branch">The branch the rows are written under — the job stamps a day with the person's branch at
    /// the time it (re)builds it. The harness's own when not given.</param>
    public void Days(
        Guid employee, DateOnly from, DateOnly to, Func<DateOnly, DailySummaryStatus?>? status = null, Guid? branch = null)
    {
        status ??= Routine;
        var at = branch ?? BranchId;
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (status(d) is not { } s)
                continue;
            var worked = s is DailySummaryStatus.OnTime or DailySummaryStatus.Late;
            // The scan behind a worked day — the job derives the status from it, and the reports ask for a person's
            // first scan to know they have started at all (before it, nothing they did or did not do is judged).
            var scan = Db.AttendanceRecords.Local.FirstOrDefault(x => x.EmployeeId == employee && x.AttendanceDate == d);
            if (worked && scan is null)
                Db.AttendanceRecords.Add(new AttendanceRecord
                {
                    Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = employee, LocationId = at,
                    AttendanceDate = d,
                    CheckInAtUtc = new DateTime(d.Year, d.Month, d.Day, 5, 0, 0, DateTimeKind.Utc),    // 09:00 Bakı
                    CheckOutAtUtc = new DateTime(d.Year, d.Month, d.Day, 14, 0, 0, DateTimeKind.Utc),  // 18:00 Bakı
                });
            else if (!worked && scan is not null)
                Db.AttendanceRecords.Remove(scan);

            // One row per person and day, as the job keeps it: a later write (a leave filed over worked days)
            // replaces the day in place.
            if (Db.DailySummaries.Local.FirstOrDefault(x => x.EmployeeId == employee && x.SummaryDate == d) is { } existing)
            {
                existing.Status = s;
                existing.WorkedMinutes = worked ? 480 : 0;
                if (branch is not null)
                    existing.LocationId = at;
                continue;
            }
            Db.DailySummaries.Add(new DailySummary
            {
                TenantId = TenantId, EmployeeId = employee, LocationId = at, SummaryDate = d, Status = s,
                WorkedMinutes = worked ? 480 : 0,
            });
        }
        Db.SaveChanges();
    }

    public static DailySummaryStatus? Routine(DateOnly d) =>
        BranchWorkday(d) ? DailySummaryStatus.OnTime : DailySummaryStatus.DayOff;

    /// <summary>
    /// A granted leave, and its days as the job writes them: every day of it OnLeave — an approved leave beats the
    /// day-off rule, so a Saturday inside it reads «Məzuniyyət»/«Ödənişsiz» too — except «İstirahət», which is a day off.
    /// </summary>
    public void Leave(Guid employee, DateOnly from, DateOnly to, LeaveType type)
    {
        Db.LeaveRecords.Add(new LeaveRecord
        {
            TenantId = TenantId, EmployeeId = employee, FromDate = from, ToDate = to, Type = type,
            CreatedByEmployeeId = AdminId, CreatedAtUtc = Utc(2026, 11, 20),
        });
        Db.SaveChanges();
        Days(employee, from, to, _ => type == LeaveType.Rest ? DailySummaryStatus.DayOff : DailySummaryStatus.OnLeave);
    }

    public ReportQueryService Reports(DateTimeOffset? now = null) => ReportsOn(Db, now);

    /// <summary>The clock the reports read unless a test says otherwise: mid-January, so all of December is over.</summary>
    public static readonly DateTimeOffset January15 = new(2027, 1, 15, 8, 0, 0, TimeSpan.Zero);

    /// <summary>The report service over any context — a fresh one reads what another request would.</summary>
    public static ReportQueryService ReportsOn(AppDbContext db, DateTimeOffset? now = null) =>
        new(db, new AppOptions(), new FixedClock(now ?? January15));

    /// <param name="locationId">A branch picked in «Filial»; null for «Hamısı».</param>
    /// <param name="asWho">Who asks — the harness's admin unless given, with <paramref name="role"/>.</param>
    public Task<PayrollReport> PayrollAsync(
        DateOnly from, DateOnly to, DateTimeOffset? now = null, Guid? locationId = null, Guid? asWho = null,
        EmployeeRole role = EmployeeRole.Admin)
        => ReadPayrollAsync(Db, asWho ?? AdminId, from, to, now, locationId, role);

    public static async Task<PayrollReport> ReadPayrollAsync(
        AppDbContext db, Guid adminId, DateOnly from, DateOnly to, DateTimeOffset? now = null, Guid? locationId = null,
        EmployeeRole role = EmployeeRole.Admin)
    {
        var (access, report) = await ReportsOn(db, now).GetPayrollAsync(from, to, locationId, adminId, role);
        Assert.Equal(ReportAccess.Allowed, access);
        return report!;
    }

    public async Task<PayrollRow> LineAsync(Guid employee, DateOnly? from = null, DateOnly? to = null)
        => (await PayrollAsync(from ?? Dec1, to ?? Dec31)).Rows.Single(r => r.EmployeeId == employee);

    public async Task<TabelRow> TabelAsync(Guid employee, DateTimeOffset? now = null)
    {
        var (access, report) = await Reports(now).GetTabelAsync(2026, 12, null, AdminId, EmployeeRole.Admin);
        Assert.Equal(ReportAccess.Allowed, access);
        return report!.Rows.Single(r => r.EmployeeId == employee);
    }

    /// <summary>The payroll as the accountant receives it: the sheet's cells under each heading, by employee name.</summary>
    public static Dictionary<string, Dictionary<string, XLCellValue>> Sheet(PayrollReport report, string sheet = "Maaş")
    {
        using var book = new XLWorkbook(new MemoryStream(new ExcelReportExporter().BuildPayroll(report)));
        var ws = book.Worksheet(sheet);
        const int headerRow = 5;
        var headers = ws.Row(headerRow).CellsUsed().ToDictionary(c => c.GetString(), c => c.Address.ColumnNumber);
        var lines = new Dictionary<string, Dictionary<string, XLCellValue>>();
        for (var r = headerRow + 1; !ws.Cell(r, 1).IsEmpty(); r++)
            lines[ws.Cell(r, 1).GetString()] = headers.ToDictionary(h => h.Key, h => ws.Cell(r, h.Value).Value);
        return lines;
    }

    public void Dispose() => Db.Dispose();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
