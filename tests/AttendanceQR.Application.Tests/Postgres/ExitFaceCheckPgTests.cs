using System.Security.Claims;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// «Çıxış selfisi» on the real schema, where the in-memory store cannot answer. The selfie is queued inside the
/// check-out's own transaction and committed with it. A queue write the database refuses is rolled back to a savepoint
/// of its own and costs the selfie — recorded as missing — never the check-out: on PostgreSQL one failed statement
/// aborts the whole transaction unless it sat on a savepoint, and only a real server shows which. And the background
/// check's queries run as SQL.
///
/// The face service and the storage are fakes here, as everywhere in the suite: this says what QRLog does with an
/// answer, not that AWS Rekognition gives it.
/// </summary>
public class ExitFaceCheckPgTests
{
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);    // 08:00 in Baku
    private static readonly DateTime Evening = Morning.AddHours(9);                              // 17:00, the shift's end
    private static readonly byte[] Selfie = [0xFF, 0xD8, 0xFF, .. Enumerable.Repeat((byte)0x33, 3000), 0xFF, 0xD9];

    [PgFact]
    public async Task The_selfie_is_committed_with_the_check_out()
    {
        await using var rig = await CheckedInWithTheModuleOnAsync();
        var tap = rig.Scan(Guid.NewGuid(), photoBase64: Convert.ToBase64String(Selfie));

        await using (var db = rig.Db())
        {
            var answer = await rig.Controller(db, Evening).Scan(tap);
            Assert.Equal("CheckOut", Action(answer));
            Assert.Equal(true, Field(answer, "exitPhotoStored"));
        }
        // The same tap sent again, body and all (the phone lost the answer): answered from the ledger, no second selfie.
        await using (var db = rig.Db())
            Assert.Equal("AlreadyRecorded", Action(await rig.Controller(db, Evening.AddSeconds(20)).Scan(tap)));

        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
        Assert.Null(day.CheckOutPhotoMissing);
        var queued = await check.PendingCheckOutPhotos.AsNoTracking().SingleAsync();
        Assert.Equal(day.Id, queued.RecordId);
        Assert.Equal(TenantId, queued.TenantId);
        Assert.Equal(Selfie, queued.Bytes);
    }

    [PgFact]
    public async Task A_queue_write_the_database_refuses_costs_the_selfie_never_the_check_out()
    {
        await using var rig = await CheckedInWithTheModuleOnAsync();
        Guid recordId;
        await using (var db = rig.Db())
            recordId = (await db.AttendanceRecords.AsNoTracking().SingleAsync()).Id;
        // A row the scan cannot see — another company's — holding this record's id. The scan finds no row of its own,
        // adds one, and the unique index refuses it: a real failed statement inside the scan's open transaction.
        await using (var other = OtherCompany(rig))
        {
            other.PendingCheckOutPhotos.Add(new PendingCheckOutPhoto
            {
                TenantId = OtherTenantId, RecordId = recordId, EmployeeId = Guid.NewGuid(), Bytes = [1],
                NextAttemptUtc = Evening.AddDays(1),
            });
            await other.SaveChangesAsync();
        }

        await using (var db = rig.Db())
        {
            var answer = await rig.Controller(db, Evening).Scan(rig.Scan(Guid.NewGuid(), photoBase64: Convert.ToBase64String(Selfie)));
            Assert.Equal("CheckOut", Action(answer));
            Assert.Equal(false, Field(answer, "exitPhotoStored"));
        }

        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Equal(FaceMatchStatus.NotChecked, day.CheckOutFaceMatchStatus);
        Assert.Equal(ExitPhotoMissing.NotStored, day.CheckOutPhotoMissing);
        Assert.Empty(await check.PendingCheckOutPhotos.AsNoTracking().ToListAsync());
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckOutSuccess));
    }

    [PgFact]
    public async Task The_background_check_takes_it_to_a_verdict_on_the_real_schema()
    {
        await using var rig = await CheckedInWithTheModuleOnAsync();
        var photos = new SiteVisitTests.MemoryPhotos();
        await using (var db = rig.Db())
        {
            (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ReferencePhotoKey = photos.Put("reference/pg.webp");
            await db.SaveChangesAsync();
        }
        await using (var db = rig.Db())
            Assert.Equal("CheckOut",
                Action(await rig.Controller(db, Evening).Scan(rig.Scan(Guid.NewGuid(), photoBase64: Convert.ToBase64String(Selfie)))));
        var face = new SiteVisitTests.FakeFace { Compare = () => new FaceMatchOutcome(28, 1, FaceMatchStatus.Mismatch) };

        await using (var db = rig.Db())
        {
            var looked = await new CheckOutPhotoCheck(db, face, photos, exitCheckOn: true, NullLogger.Instance)
                .RunAsync(DateTime.UtcNow.AddMinutes(1), 50, CancellationToken.None);
            Assert.Equal(1, looked);
        }

        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.Equal(FaceMatchStatus.Mismatch, day.CheckOutFaceMatchStatus);
        Assert.Equal(28, day.CheckOutFaceMatchScore);
        Assert.NotNull(day.CheckOutPhotoKey);
        Assert.NotEqual(day.CheckInPhotoKey, day.CheckOutPhotoKey);
        Assert.Empty(await check.PendingCheckOutPhotos.AsNoTracking().ToListAsync());
        Assert.Equal("reference/pg.webp",
            (await check.Employees.AsNoTracking().SingleAsync(e => e.Id == rig.EmployeeId)).ReferencePhotoKey);
    }

    [PgFact]
    public async Task A_company_without_the_module_asks_for_its_switches_once_not_on_every_check_out()
    {
        // Owner's decision 4 (08.12.2026): a check-out in a company that has not switched «Çıxış selfisi» on read the
        // company's switches every time — one statement, on a savepoint of its own inside the scan's transaction. Now it
        // is asked once per half-minute per company (CompanySwitches), and the next check-out sends neither.
        await using var rig = await CreateAsync();
        var people = new[] { (Who: rig.EmployeeId, Phone: "device-fp-1"), (Who: rig.OtherEmployeeId, Phone: "device-fp-2") };
        foreach (var (who, phone) in people)
        {
            await using var db = rig.Db();
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning, who).Scan(rig.Scan(Guid.NewGuid(), fingerprint: phone))));
        }

        // The server's one cache, shared by the two requests as production's singleton is.
        var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var seen = new List<(int SwitchReads, int Savepoints)>();
        foreach (var (who, phone) in people)
        {
            var reads = new SwitchReadCounter();
            var savepoints = new SavepointCounter();
            await using var db = rig.Db(reads, savepoints);
            var answer = await rig.Controller(db, Evening, who, cache).Scan(rig.Scan(Guid.NewGuid(), fingerprint: phone));
            Assert.Equal("CheckOut", Action(answer));
            seen.Add((reads.Count, savepoints.Count));
        }

        Assert.Equal(1, seen[0].SwitchReads);
        Assert.Equal(0, seen[1].SwitchReads);
        Assert.Equal(seen[0].Savepoints - 1, seen[1].Savepoints);

        // And nothing of the module was written by either: the check-outs are what they always were.
        await using var check = rig.Db();
        Assert.All(await check.AttendanceRecords.AsNoTracking().ToListAsync(), day =>
        {
            Assert.NotNull(day.CheckOutAtUtc);
            Assert.Null(day.CheckOutFaceMatchStatus);
            Assert.Null(day.CheckOutPhotoMissing);
        });
    }

    [PgFact]
    public async Task Two_servers_a_module_switched_off_on_one_takes_no_selfie_at_the_others_next_check_out()
    {
        // Owner's decision 7 (08.12.2026): with more than one server each keeps its own copy, and the operator's switch can
        // drop only the copy of the server it ran on. Had B kept the «on» it last read, its next check-out would have
        // queued an exit selfie up to half a minute after the company switched the module off. Nothing keeps an «on».
        await using var rig = await CheckedInWithTheModuleOnAsync();
        var serverA = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var serverB = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

        // B has been answering this company's check-outs with the module on.
        await using (var db = rig.Db())
            Assert.True((await AttendanceQR.Api.Multitenancy.CompanySwitches.IsOnAsync(
                db, serverB, TenantFeatures.ExitFaceCheck, ReadNow)).On);

        // The operator switches it off on A: the list written, A's copy dropped. B's memory is out of A's reach.
        await using (var db = rig.Db())
        {
            (await db.Tenants.SingleAsync(t => t.Id == TenantId)).EnabledFeatures = null;
            await db.SaveChangesAsync();
        }
        AttendanceQR.Api.Multitenancy.CompanySwitches.Forget(serverA, TenantId);

        // B's very next check-out, with a selfie: the phone still had the module on in its own copy.
        var reads = new SwitchReadCounter();
        await using (var db = rig.Db(reads))
        {
            var answer = await rig.Controller(db, Evening, cache: serverB)
                .Scan(rig.Scan(Guid.NewGuid(), photoBase64: Convert.ToBase64String(Selfie)));
            Assert.Equal("CheckOut", Action(answer));
            Assert.Null(Field(answer, "exitPhotoStored"));
        }
        Assert.Equal(1, reads.Count);

        // The check-out is recorded as it always was; of the selfie nothing is kept, queued or compared.
        await using var check = rig.Db();
        var day = await check.AttendanceRecords.AsNoTracking().SingleAsync();
        Assert.NotNull(day.CheckOutAtUtc);
        Assert.Null(day.CheckOutFaceMatchStatus);
        Assert.Null(day.CheckOutPhotoMissing);
        Assert.Null(day.CheckOutPhotoKey);
        Assert.Empty(await check.PendingCheckOutPhotos.AsNoTracking().ToListAsync());

        static async Task<Exception?> ReadNow(Func<Task> read)
        {
            await read();
            return null;
        }
    }

    /// <summary>Counts the reads of the company's switches (Tenants.EnabledFeatures) a request sends.</summary>
    private sealed class SwitchReadCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"Tenants\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"EnabledFeatures\"", StringComparison.Ordinal))
                Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Counts the savepoints a request opens — the scan's guarded reads and writes, and EF's own in a save.</summary>
    private sealed class SavepointCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> CreatingSavepointAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.CreatingSavepointAsync(transaction, eventData, result, cancellationToken);
        }
    }

    /// <summary>The rig's company with the module switched on, and its first employee checked in at 08:00.</summary>
    [PgFact]
    public async Task Resetting_a_persons_attendance_takes_their_waiting_selfies_and_nobody_elses()
    {
        // «Davamiyyəti sıfırla» deletes in SQL (ExecuteDelete), which the in-memory store cannot run: the queue's bytes
        // sit under no foreign key, so without their own delete they would outlive the records they belonged to.
        await using var rig = await CheckedInWithTheModuleOnAsync();
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning, rig.OtherEmployeeId)
                .Scan(rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-2"))));
        foreach (var (who, phone) in new[] { (rig.EmployeeId, "device-fp-1"), (rig.OtherEmployeeId, "device-fp-2") })
        {
            await using var db = rig.Db();
            var answer = await rig.Controller(db, Evening, who)
                .Scan(rig.Scan(Guid.NewGuid(), fingerprint: phone, photoBase64: Convert.ToBase64String(Selfie)));
            Assert.Equal("CheckOut", Action(answer));
        }

        await using (var db = rig.Db())
        {
            var admin = new AdminController(
                db, Options.Create(new InvitationOptions()), new PasswordHasher(),
                new MemoryCacheLoginLockoutStore(new Microsoft.Extensions.Caching.Memory.MemoryCache(
                    new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())),
                new AppOptions { TimeZone = "Asia/Baku" }, new AttendanceQR.Application.Tests.SiteVisitTests.MemoryPhotos(),
                NullLogger<AdminController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            [new Claim("sub", Guid.NewGuid().ToString()), new Claim("role", "Admin")], "test")),
                    },
                },
            };
            Assert.IsType<OkObjectResult>(await admin.ResetAttendance(rig.EmployeeId));
        }

        await using var check = rig.Db();
        Assert.False(await check.AttendanceRecords.AnyAsync(r => r.EmployeeId == rig.EmployeeId));
        var left = await check.PendingCheckOutPhotos.AsNoTracking().SingleAsync();
        Assert.Equal(rig.OtherEmployeeId, left.EmployeeId);
    }

    private static async Task<PgScanRig> CheckedInWithTheModuleOnAsync()
    {
        var rig = await CreateAsync();
        await using (var db = rig.Db())
        {
            (await db.Tenants.SingleAsync(t => t.Id == TenantId)).EnabledFeatures = TenantFeatures.ExitFaceCheck;
            await db.SaveChangesAsync();
        }
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning).Scan(rig.Scan(Guid.NewGuid()))));
        return rig;
    }

    private static AppDbContext OtherCompany(PgScanRig rig)
    {
        var tenant = new TenantContext();
        tenant.Resolve(OtherTenantId);
        return rig.Database.Context(tenant);
    }
}
