using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The Down() chain of the Phase 0 migrations on a real PostgreSQL, with data in the new columns and tables, then up again
/// (from the independent audit of 09.12.2026, kept as a regression test). It proves the chain works should it ever be
/// needed — and that it DROPS what the new tables and columns hold, kept scans included. That is why the rollback plan
/// never runs it: a rollback reverts the code only and leaves the schema, which the previous release reads unchanged.
/// </summary>
public class MigrationDownChainPgTests(ITestOutputHelper output)
{
    private const string MainLatest = "20261204140126_ScanLedgerResult";

    [PgFact]
    public async Task Down_to_the_previous_release_and_up_again_with_data_drops_only_what_the_new_migrations_added()
    {
        var name = "qrlog_downchain_" + Guid.NewGuid().ToString("N");
        await Admin($"CREATE DATABASE \"{name}\"");
        var cs = new NpgsqlConnectionStringBuilder(PgDatabase.Server) { Database = name }.ConnectionString;
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options, new TenantContext());
            await db.Database.MigrateAsync();
            var all = db.Database.GetMigrations().ToList();
            output.WriteLine("latest: " + all.Last());
            var migrator = db.GetService<IMigrator>();

            // Data in what the new migrations add.
            var tenant = Guid.NewGuid();
            var loc = Guid.NewGuid();
            var emp = Guid.NewGuid();
            // Minimal rows through EF so every NOT NULL column gets its default.
            var tc = new TenantContext();
            tc.Resolve(tenant);
            await using (var t = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options, tc))
            {
                t.Tenants.Add(new AttendanceQR.Domain.Entities.Tenant { Id = tenant, Name = "T", Slug = "t" + tenant.ToString("N"), DisplayName = "T", IsActive = true });
                await t.SaveChangesAsync();
                t.Locations.Add(new AttendanceQR.Domain.Entities.Location
                {
                    Id = loc, TenantId = tenant, Name = "L", Latitude = 40, Longitude = 49, RadiusMeters = 100,
                    ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), QrVersion = 1, IsActive = true,
                });
                t.Employees.Add(new AttendanceQR.Domain.Entities.Employee
                {
                    Id = emp, TenantId = tenant, FullName = "E", Email = $"{emp:N}@t", LocationId = loc, IsActive = true,
                    PasswordHash = "x", HireDate = new DateOnly(2026, 1, 1),
                });
                t.AttendanceRecords.Add(new AttendanceQR.Domain.Entities.AttendanceRecord
                {
                    TenantId = tenant, EmployeeId = emp, LocationId = loc, AttendanceDate = new DateOnly(2026, 12, 1),
                    CheckInAtUtc = new DateTime(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc),
                    ReviewReason = "CheckOutDeferred", ProposedCheckOutAtUtc = new DateTime(2026, 12, 2, 5, 0, 0, DateTimeKind.Utc),
                    CheckInOfflineFlags = AttendanceQR.Domain.Enums.OfflineScanFlags.ClockBehindServer,
                });
                t.KeptScans.Add(new AttendanceQR.Domain.Entities.KeptScan
                {
                    TenantId = tenant, EmployeeId = emp, LocationId = loc, AttendanceDate = new DateOnly(2026, 12, 1),
                    ScanAtUtc = new DateTime(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc), ReceivedAtUtc = DateTime.UtcNow,
                    Reason = "AfterDayClosed", Photo = [0xFF, 0xD8, 1, 2, 3],
                });
                await t.SaveChangesAsync();
            }

            await migrator.MigrateAsync(MainLatest);
            output.WriteLine("DOWN ok");
            var gone = await Scalar(cs, """SELECT count(*) FROM information_schema.tables WHERE table_name IN ('KeptScans','OperatorUnlockCodes')""");
            var cols = await Scalar(cs, """SELECT count(*) FROM information_schema.columns WHERE table_name='AttendanceRecords' AND column_name IN ('ReviewReason','CheckInOfflineFlags','ProposedCheckOutAtUtc')""");
            var hire = await Scalar(cs, """SELECT count(*) FROM information_schema.columns WHERE table_name='Employees' AND column_name IN ('HireDate','TerminationDate')""");
            var recs = await Scalar(cs, """SELECT count(*) FROM "AttendanceRecords" """);
            output.WriteLine($"after down: new tables={gone} new record cols={cols} hire cols={hire} records kept={recs}");
            Assert.Equal(0L, gone);
            Assert.Equal(0L, cols);
            Assert.Equal(0L, hire);
            Assert.Equal(1L, recs);

            await migrator.MigrateAsync();
            output.WriteLine("UP again ok");
            var back = await Scalar(cs, """SELECT count(*) FROM information_schema.tables WHERE table_name IN ('KeptScans','OperatorUnlockCodes')""");
            Assert.Equal(2L, back);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Admin($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static async Task Admin(string sql)
    {
        await using var conn = new NpgsqlConnection(PgDatabase.Server);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> Scalar(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}
