using AttendanceQR.Application.Common;
using AttendanceQR.Application.Tests.Leaves;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// HR Faza 0D, G3, G3b and G3c end to end on the real schema: a leave request over HTTP (<see cref="LeaveHttpHost"/>) into
/// PostgreSQL, on both desks. A comma list of names, an undefined number and a request with no type are refused with
/// nothing in the leave table, the audit or the rebuild notes and no lock left held; one name, in any case, is filed once
/// with one audit row.
/// </summary>
public class LeaveTypeHttpPgTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000001ea0d3");

    private sealed record World(Guid Admin, Guid Manager, Guid Staff);

    private static AppDbContext Context(PgDatabase pg)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return pg.Context(tenant);
    }

    private static async Task<World> SeedAsync(PgDatabase pg)
    {
        var w = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var branch = Guid.NewGuid();
        await using (var db = Context(pg))
        {
            db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "leave-0d-http", DisplayName = "T", IsActive = true });
            await db.SaveChangesAsync();
        }
        await using (var db = Context(pg))
        {
            db.Locations.Add(new Location
            {
                Id = branch, Name = "Ofis", ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15, WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            foreach (var (id, role, name) in new[]
                     {
                         (w.Admin, EmployeeRole.Admin, "Admin"), (w.Manager, EmployeeRole.Manager, "Menecer"),
                         (w.Staff, EmployeeRole.Employee, "Birinci İşçi"),
                     })
                db.Employees.Add(new Employee
                {
                    Id = id, FullName = name, Email = $"{id:N}@t.local", Role = role, LocationId = branch, IsActive = true,
                    PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow.AddYears(-1),
                });
            db.ManagedLocations.Add(new ManagedLocation { EmployeeId = w.Manager, LocationId = branch });
            await db.SaveChangesAsync();
        }
        return w;
    }

    private static async Task<(List<LeaveRecord> Leaves, List<AuditLog> Audit, int Notes)> StateAsync(PgDatabase pg)
    {
        await using var db = Context(pg);
        return (await db.LeaveRecords.AsNoTracking().ToListAsync(),
            await db.AuditLogs.AsNoTracking()
                .Where(a => a.EventType == AuditEventType.LeaveRecordCreated || a.EventType == AuditEventType.LeaveRecordDeleted)
                .ToListAsync(),
            await db.PendingSummaryRebuilds.CountAsync());
    }

    [PgTheory]
    [InlineData("admin")]
    [InlineData("manager")]
    public async Task Over_http_a_comma_list_an_undefined_number_and_no_type_write_nothing_and_one_name_files_once(string desk)
    {
        await using var pg = await PgDatabase.CreateAsync();
        var w = await SeedAsync(pg);
        var summaries = new RecordingSummaries();
        await using var host = await LeaveHttpHost.StartAsync(_ => Context(pg), summaries, new AppOptions { TimeZone = "Asia/Baku" });
        var day = LeaveWorld.Today.AddDays(-3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Task<LeaveHttpHost.Answer> File(string? type) => desk == "admin"
            ? host.PostAsync("/api/admin/leaves", Body(type), w.Admin, EmployeeRole.Admin, TenantId)
            : host.PostAsync("/api/manager/leaves", Body(type), w.Manager, EmployeeRole.Manager, TenantId);
        string Body(string? type) =>
            $$"""{"employeeId":"{{w.Staff}}","employeeIds":["{{w.Staff}}"],"fromDate":"{{day}}","toDate":"{{day}}"{{(type is null ? "" : $",\"type\":{type}")}},"note":null}""";

        var list = await File("\"Sick, Rest\"");
        var undefined = await File("\"99\"");
        var none = await File(null); // G3c: was filed as Vacation

        Assert.Equal((400, "application/problem+json"), (list.Status, list.ContentType?.MediaType));
        Assert.Equal((400, """{"error":"LeaveTypeInvalid"}"""), (undefined.Status, undefined.Body));
        Assert.Equal((400, "application/problem+json"), (none.Status, none.ContentType?.MediaType));
        Assert.Contains("missing required properties including: 'type'", none.Body, StringComparison.Ordinal);
        var refused = await StateAsync(pg);
        Assert.Empty(refused.Leaves);
        Assert.Empty(refused.Audit);
        Assert.Equal(0, refused.Notes);
        Assert.Empty(summaries.Rebuilt);
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));

        var filed = await File("\"sick\"");

        Assert.Equal(200, filed.Status);
        var after = await StateAsync(pg);
        var leave = Assert.Single(after.Leaves);
        Assert.Equal((w.Staff, LeaveType.Sick), (leave.EmployeeId, leave.Type));
        var row = Assert.Single(after.Audit);
        Assert.Equal(AuditEventType.LeaveRecordCreated, row.EventType);
        Assert.Equal(w.Staff, row.EmployeeId);
        Assert.Contains((desk == "admin" ? w.Admin : w.Manager).ToString(), row.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await LeaveLockProbe.HeldAsync(pg));
    }
}
