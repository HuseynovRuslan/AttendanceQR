using System.Diagnostics;
using System.Text.RegularExpressions;
using AttendanceQR.Api.Notifications;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// Faza 1.1 — what the independent review of Faza 1 found untested (S2) or unhandled (N1, N2, N3): failures that happen
/// ON THE SERVER, inside the scan's transaction. A server-side error aborts a PostgreSQL transaction; only a savepoint
/// rolled back brings it back, and a client-side fault (FaultInjector) never shows whether the code does that. These
/// tests make PostgreSQL itself fail — a real 23505, a real lock timeout, a statement turned into a division by zero —
/// and check that the person's scan is either recorded whole or refused cleanly, never lost to a 500.
/// </summary>
public class ScanServerFaultsPgTests
{
    /// <summary>08:00 in Baku on a Tuesday, inside the rig's 07:00–17:00 shift.</summary>
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);

    /// <summary>17:30 in Baku the same day — after the shift's end, so a check-out needs no «are you leaving?».</summary>
    private static readonly DateTime Evening = new(2026, 11, 10, 13, 30, 0, DateTimeKind.Utc);

    private static readonly DateOnly Today = new(2026, 11, 10);

    private static readonly string Selfie = Convert.ToBase64String(new byte[256]);

    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode;

    private static async Task<Guid> SeedOpenDayAsync(PgScanRig rig, DateTime checkInUtc, DateTime? voidedUtc = null)
    {
        await using var db = rig.Db();
        var record = new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
            AttendanceDate = Today, CheckInAtUtc = checkInUtc, Status = AttendanceStatus.OnTime, VoidedAtUtc = voidedUtc,
        };
        db.AttendanceRecords.Add(record);
        await db.SaveChangesAsync();
        return record.Id;
    }

    // ─── N1: an optional read inside the transaction ────────────────────────────────────────────────

    [PgFact]
    public async Task A_notification_lookup_that_fails_on_the_server_never_costs_the_check_in()
    {
        await using var rig = await CreateAsync();
        var fault = new ServerFaultInjector(sql => sql.Contains("\"NotificationPreferences\"", StringComparison.Ordinal));
        await using var db = rig.Db(fault);
        var outbox = new NotificationOutbox(new MemoryCache(new MemoryCacheOptions()), NullLogger<NotificationOutbox>.Instance);

        var result = await rig.Controller(db, Morning, outbox: outbox).Scan(rig.Scan(Guid.NewGuid()));

        Assert.Equal(1, fault.Fired);
        Assert.Equal("CheckIn", Action(result));
        await using var check = rig.Db();
        Assert.Equal(1, await check.AttendanceRecords.CountAsync());
        Assert.Equal(1, await check.ProcessedScans.CountAsync());
        Assert.Equal(0, await check.NotificationEvents.CountAsync());
    }

    // ─── S2: the selfie's queue row on its savepoint ────────────────────────────────────────────────

    [PgFact]
    public async Task A_selfie_queue_row_that_fails_on_the_server_never_costs_the_check_in()
    {
        await using var rig = await CreateAsync();
        var fault = new ServerFaultInjector(sql => sql.Contains("INSERT INTO \"PendingPhotoUploads\"", StringComparison.Ordinal));
        await using var db = rig.Db(fault);

        var result = await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid(), photoBase64: Selfie));

        Assert.Equal(1, fault.Fired);
        Assert.Equal("CheckIn", Action(result));
        Assert.Equal(false, Field(result, "photoStored"));
        await using var check = rig.Db();
        Assert.Equal(1, await check.AttendanceRecords.CountAsync());
        Assert.Equal(1, await check.ProcessedScans.CountAsync());
        Assert.Equal(0, await check.PendingPhotoUploads.CountAsync());
    }

    // ─── S2: a real unique violation inside the transaction ─────────────────────────────────────────

    [PgFact]
    public async Task A_real_open_day_clash_with_a_voided_session_closes_it_and_records_the_arrival()
    {
        // «Elastik qrafik» does not count a voided session as open, so its arrival is inserted beside it — and the
        // partial unique index (one open row per person per day) refuses that with a real 23505, inside the scan's
        // transaction. The code closes the voided session and inserts again, in the same transaction.
        await using var rig = await CreateAsync();
        await using (var setup = rig.Db())
        {
            var flexible = new Schedule
            {
                Id = Guid.NewGuid(), TenantId = TenantId, LocationId = rig.LocationId, Name = "Elastik qrafik",
                ShiftStart = new TimeOnly(0, 0), ShiftEnd = new TimeOnly(23, 59), IsFlexible = true, WorkDaysMask = 127,
            };
            setup.Schedules.Add(flexible);
            (await setup.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = flexible.Id;
            await setup.SaveChangesAsync();
        }
        var voided = await SeedOpenDayAsync(rig, Morning.AddHours(-2), voidedUtc: Morning.AddHours(-1));

        await using var db = rig.Db();
        var result = await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid()));

        Assert.Equal("CheckIn", Action(result));
        await using var check = rig.Db();
        var records = await check.AttendanceRecords.OrderBy(r => r.CheckInAtUtc).ToListAsync();
        Assert.Equal(2, records.Count);
        Assert.Equal(voided, records[0].Id);
        Assert.Equal(Morning, records[0].CheckOutAtUtc);
        Assert.Null(records[1].CheckOutAtUtc);
        Assert.Contains(await check.AuditLogs.Select(a => a.Reason).ToListAsync(), r => r != null && r.StartsWith("VoidedSessionClosed|"));
        Assert.Equal(1, await check.ProcessedScans.CountAsync());
    }

    // ─── S2 and N2: real lock timeouts ──────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_scan_kept_waiting_past_the_lock_timeout_is_busy_and_writes_nothing()
    {
        // Another scan of the same person holds the person's lock for longer than the 8 s lock_timeout.
        await using var rig = await CreateAsync();
        await using var holder = rig.Db();
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", [0x5143_4E31, LockKeyOf(rig.EmployeeId)]);

        await using var db = rig.Db();
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        var watch = Stopwatch.StartNew();
        var result = await rig.Controller(db, Morning, logger: log).Scan(rig.Scan(id));
        watch.Stop();
        await held.RollbackAsync();

        Assert.Equal(503, Status(result));
        Assert.Equal("ScanBusy", Error(result));
        Assert.InRange(watch.Elapsed.TotalSeconds, 7, 30);
        // Said in the log, for the watchdog (26.12.2026) — this answer used to leave no line at all.
        var busy = Assert.Single(log.Scan);
        var said = Regex.Match(busy.Message, $"^SCAN BUSY reason=advisory-lock elapsedMs=(\\d+) scanId={id:D} offline=False traceId=\\S+$");
        Assert.True(said.Success, busy.Message);
        Assert.True(long.Parse(said.Groups[1].Value) >= 7_900);
        Assert.Equal(LogLevel.Warning, busy.Level);
        ScanCommitMarkersPgTests.AssertWellFormed(log);
        await using var check = rig.Db();
        Assert.Equal(0, await check.AttendanceRecords.CountAsync());
        Assert.Equal(0, await check.ProcessedScans.CountAsync());
    }

    [PgFact]
    public async Task A_row_lock_held_past_the_lock_timeout_is_busy_not_a_server_error()
    {
        // Review N2: the day's open row is locked elsewhere (an admin's edit stuck mid-transaction, say) past the 8 s
        // lock_timeout. The check-out's UPDATE gives up with 55P03 — which used to surface as a 500, a code the phone does
        // not keep. It is now «busy»: nothing committed, the phone keeps the tap and sends it again with the same id.
        await using var rig = await CreateAsync();
        var open = await SeedOpenDayAsync(rig, Morning);
        await using var holder = rig.Db();
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "AttendanceRecords" WHERE "Id" = {open} FOR UPDATE""");

        await using var db = rig.Db();
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        var result = await rig.Controller(db, Evening, logger: log).Scan(rig.Scan(id));
        await held.RollbackAsync();

        Assert.Equal(503, Status(result));
        Assert.Equal("ScanBusy", Error(result));
        var busy = Assert.Single(log.Scan);
        Assert.Matches($"^SCAN BUSY reason=lock-timeout elapsedMs=\\d+ scanId={id:D} offline=False traceId=\\S+$", busy.Message);
        Assert.True(AttendanceQR.Api.DbWaits.IsLockTimeout(busy.Exception));
        ScanCommitMarkersPgTests.AssertWellFormed(log);
        await using var check = rig.Db();
        Assert.Null((await check.AttendanceRecords.SingleAsync()).CheckOutAtUtc);
        Assert.Equal(0, await check.ProcessedScans.CountAsync());
    }

    [PgFact]
    public async Task A_scan_that_finds_no_free_database_connection_is_busy_not_a_server_error()
    {
        // Faza 1.1 review, F1: the crowded-08:00 case for real — a pool of one connection, held elsewhere, and a wait of at
        // most 1 s for it. The transaction cannot even begin; Npgsql gives up with «the connection pool has been exhausted».
        await using var rig = await CreateAsync();
        var tiny = new Npgsql.NpgsqlConnectionStringBuilder(rig.Database.ConnectionString)
        {
            MaxPoolSize = 1, Timeout = 1, ApplicationName = "qrlog-pool-exhaustion-test",
        }.ConnectionString;
        await using var holder = new Npgsql.NpgsqlConnection(tiny);
        await holder.OpenAsync();
        var tenant = new AttendanceQR.Infrastructure.Multitenancy.TenantContext();
        tenant.Resolve(TenantId);
        await using var db = new AttendanceQR.Infrastructure.Persistence.AppDbContext(
            new DbContextOptionsBuilder<AttendanceQR.Infrastructure.Persistence.AppDbContext>().UseNpgsql(tiny).Options, tenant);

        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        var result = await rig.Controller(db, Morning, logger: log).Scan(rig.Scan(id));
        await holder.CloseAsync();

        Assert.Equal(503, Status(result));
        Assert.Equal("ScanBusy", Error(result));
        var busy = Assert.Single(log.Scan);
        Assert.Matches($"^SCAN BUSY reason=pool elapsedMs=\\d+ scanId={id:D} offline=False traceId=\\S+$", busy.Message);
        Assert.True(AttendanceQR.Api.DbWaits.IsPoolExhausted(busy.Exception));
        ScanCommitMarkersPgTests.AssertWellFormed(log);
        await using var check = rig.Db();
        Assert.Equal(0, await check.AttendanceRecords.CountAsync());
    }

    // ─── N3: the scan id taken by another person between the ledger read and the save ───────────────

    [PgFact]
    public async Task A_check_out_whose_scan_id_another_person_recorded_meanwhile_is_a_conflict_not_a_server_error()
    {
        await using var rig = await CreateAsync();
        await SeedOpenDayAsync(rig, Morning);
        var id = Guid.NewGuid();
        var meanwhile = new BeforeStatementInjector(
            sql => sql.Contains("INSERT INTO \"ProcessedScans\"", StringComparison.Ordinal),
            async () =>
            {
                await using var other = rig.Db();
                other.ProcessedScans.Add(new ProcessedScan
                {
                    TenantId = TenantId, ClientScanId = id, EmployeeId = rig.OtherEmployeeId, ProcessedAtUtc = Evening,
                    RecordedAction = "CheckIn", RecordedAtUtc = Evening,
                });
                await other.SaveChangesAsync();
            });
        await using var db = rig.Db(meanwhile);

        var result = await rig.Controller(db, Evening).Scan(rig.Scan(id));

        Assert.True(meanwhile.Ran);
        Assert.Equal(409, Status(result));
        Assert.Equal("ClientScanIdConflict", Error(result));
        await using var check = rig.Db();
        Assert.Null((await check.AttendanceRecords.SingleAsync()).CheckOutAtUtc);
        Assert.Equal(rig.OtherEmployeeId, (await check.ProcessedScans.SingleAsync()).EmployeeId);
    }

    /// <summary>ScanUnitOfWork's key for a person: the GUID's four ints XOR-ed (its own copy, so a change there is noticed here).</summary>
    private static int LockKeyOf(Guid employeeId)
    {
        Span<byte> b = stackalloc byte[16];
        employeeId.TryWriteBytes(b);
        return BitConverter.ToInt32(b[..4]) ^ BitConverter.ToInt32(b[4..8])
             ^ BitConverter.ToInt32(b[8..12]) ^ BitConverter.ToInt32(b[12..]);
    }
}
