using System.Data.Common;
using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The real scan endpoint over a real PostgreSQL: one company, one branch, two employees. Every controller it hands out
/// has a DbContext — and so a connection — of its own, the way two requests in production have, which is what lets a
/// test send two scans at once and see what the database makes of them.
/// </summary>
internal sealed class PgScanRig : IAsyncDisposable
{
    public static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000f1");
    public const double Lat = 40.4093;
    public const double Lng = 49.8671;

    public PgDatabase Database { get; private set; } = null!;
    public Guid EmployeeId { get; } = Guid.NewGuid();
    public Guid OtherEmployeeId { get; } = Guid.NewGuid();
    public Guid LocationId { get; } = Guid.NewGuid();

    public IQrTokenService Qr { get; } = new QrTokenService(Options.Create(new QrTokenOptions
    {
        Secret = "pg-scan-rig-secret-0123456789abcdef",
        TtlSeconds = 300,
    }));

    private PgScanRig() { }

    public static async Task<PgScanRig> CreateAsync()
    {
        var rig = new PgScanRig { Database = await PgDatabase.CreateAsync() };
        await using var db = rig.Db();
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
        db.Locations.Add(new Location
        {
            Id = rig.LocationId, TenantId = TenantId, Name = "Mərkəz",
            Latitude = Lat, Longitude = Lng, RadiusMeters = 150,
            ShiftStart = new TimeOnly(7, 0), ShiftEnd = new TimeOnly(17, 0),
            LateThresholdMinutes = 15, QrVersion = 1, IsActive = true,
        });
        foreach (var (id, name, phone) in new[] { (rig.EmployeeId, "Birinci İşçi", "device-fp-1"), (rig.OtherEmployeeId, "İkinci İşçi", "device-fp-2") })
        {
            db.Employees.Add(new Employee
            {
                Id = id, TenantId = TenantId, FullName = name, Email = $"{id:N}@t.local",
                LocationId = rig.LocationId, Role = EmployeeRole.Employee, IsActive = true,
                ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
            });
            // Bound already, so a scan writes no «device adopted» line of its own — the audit rows a test counts are the
            // scan's.
            db.DeviceBindings.Add(new DeviceBinding
            {
                TenantId = TenantId, EmployeeId = id, DeviceFingerprint = phone,
                BoundAtUtc = DateTime.UtcNow, LastSeenAtUtc = DateTime.UtcNow, IsActive = true,
            });
        }
        // Another company on the same server, for the isolation tests.
        db.Tenants.Add(new Tenant { Id = OtherTenantId, Name = "U", Slug = "u", DisplayName = "U", IsActive = true });
        await db.SaveChangesAsync();
        return rig;
    }

    public static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-0000000000f2");

    /// <summary>A context of its own, on its own connection.</summary>
    public AppDbContext Db(params IInterceptor[] interceptors)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return Database.Context(tenant, interceptors);
    }

    /// <summary>The endpoint as <paramref name="employeeId"/> (default: the first employee) sees it at <paramref name="nowUtc"/>.
    /// <paramref name="cache"/>: share one across requests, as production's singleton is (a fresh one by default).
    /// <paramref name="logger"/>: where its log goes (nowhere by default).</summary>
    public AttendanceController Controller(AppDbContext db, DateTime nowUtc, Guid? employeeId = null, IMemoryCache? cache = null,
        AttendanceQR.Api.Notifications.NotificationOutbox? outbox = null,
        Microsoft.Extensions.Logging.ILogger<AttendanceController>? logger = null)
    {
        var identity = new ClaimsIdentity([new Claim("sub", (employeeId ?? EmployeeId).ToString())], "test");
        return new AttendanceController(
            db, Qr, new AttendanceQueryService(db), new StubPhoto(), new StubFaceQueue(), new PhotoUploadQueue(),
            new StubFace(), new DeviceBindingOptions { AutoBind = true },
            new AppOptions { TimeZone = "Asia/Baku" },
            cache ?? new MemoryCache(new MemoryCacheOptions()),
            logger ?? NullLogger<AttendanceController>.Instance,
            clock: new FixedClock(nowUtc),
            outbox: outbox)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
            },
        };
    }

    public ScanRequest Scan(
        Guid? clientScanId = null, bool offline = false, DateTime? takenUtc = null, string? token = null,
        string fingerprint = "device-fp-1", string? photoBase64 = null) =>
        new(token ?? Qr.Generate(LocationId, 1), fingerprint, Lat, Lng,
            PhotoBase64: photoBase64, ClientScanId: clientScanId, ClientTimestampUtc: takenUtc, Offline: offline);

    public ValueTask DisposeAsync() => Database.DisposeAsync();

    public static string? Error(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("error")?.GetValue(v) as string : null;

    public static string? Action(IActionResult r) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty("action")?.GetValue(v) as string : null;

    public static object? Field(IActionResult r, string name) =>
        r is ObjectResult { Value: { } v } ? v.GetType().GetProperty(name)?.GetValue(v) : null;

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class StubPhoto : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("f");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }

    private sealed class StubFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class StubFace : IFaceMatchService
    {
        public bool Enabled => false;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(-1);
    }
}

/// <summary>
/// Makes two requests meet before the chosen statement: each waits there until the other has arrived too (or until
/// <paramref name="patience"/>, 3 s, runs out), then both run it together. That is the window a race needs — both read the
/// same state before either writes — every time, not once in a thousand runs. (A plain delay is not enough: the request
/// that started a few milliseconds earlier commits inside it.) Where the code serializes the two requests, the second
/// never reaches the meeting point while the first waits there, so the first goes on alone after the patience.
/// Share ONE instance between the two requests' contexts.
/// </summary>
internal sealed class RendezvousInjector(Func<string, bool> when, int parties = 2, TimeSpan? patience = null) : DbCommandInterceptor
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _everyone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(3);
    private int _arrived;
    private int _met;

    /// <summary>How many requests ran the statement together with the others.</summary>
    public int Met => _met;

    private async Task MeetAsync(string sql)
    {
        if (!when(sql))
            return;
        lock (_gate)
        {
            if (++_arrived >= parties)
                _everyone.TrySetResult();
        }
        if (await Task.WhenAny(_everyone.Task, Task.Delay(_patience)) == _everyone.Task)
            Interlocked.Increment(ref _met);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await MeetAsync(command.CommandText);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await MeetAsync(command.CommandText);
        return await base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
}

/// <summary>
/// Makes the SERVER fail one chosen statement (Faza 1.1, review S2): the statement whose SQL matches <paramref name="when"/>
/// is sent as <c>SELECT 1/0</c>, <paramref name="times"/> times, so PostgreSQL itself raises an error (22012) — and, inside a
/// transaction, aborts that transaction exactly as a real failure at that point would. <see cref="FaultInjector"/> throws in
/// the client instead, which a transaction never notices: a test with it passes whether or not the code recovers the
/// transaction, so the savepoint paths need this one.
/// </summary>
internal sealed class ServerFaultInjector(Func<string, bool> when, int times = 1) : DbCommandInterceptor
{
    private int _left = times;

    public int Fired { get; private set; }

    private void MaybeBreak(DbCommand command)
    {
        if (_left > 0 && when(command.CommandText))
        {
            _left--;
            Fired++;
            command.CommandText = "SELECT 1/0";
            command.Parameters.Clear();
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        MaybeBreak(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        MaybeBreak(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        MaybeBreak(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}

/// <summary>
/// Runs <paramref name="before"/> once, just before the first statement whose SQL matches <paramref name="when"/> — on a
/// connection of its own, so what it writes is committed while the request's own transaction is still open (Faza 1.1:
/// «another request did this in the meantime», made to happen at exactly that point).
/// </summary>
internal sealed class BeforeStatementInjector(Func<string, bool> when, Func<Task> before) : DbCommandInterceptor
{
    private int _done;

    public bool Ran => _done == 1;

    private async Task MaybeRunAsync(DbCommand command)
    {
        if (when(command.CommandText) && Interlocked.Exchange(ref _done, 1) == 0)
            await before();
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await MaybeRunAsync(command);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await MaybeRunAsync(command);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}

/// <summary>
/// Makes the database fail one chosen statement, the way a dropped connection, a full disk or a broken constraint would:
/// the statement whose SQL matches <paramref name="when"/> throws before it reaches the server, <paramref name="times"/>
/// times. EF Core sees exactly what it would see from a real failure at that point.
/// </summary>
internal sealed class FaultInjector(Func<string, bool> when, int times = 1) : DbCommandInterceptor
{
    private int _left = times;

    public int Fired { get; private set; }

    private void MaybeFail(DbCommand command)
    {
        if (_left > 0 && when(command.CommandText))
        {
            _left--;
            Fired++;
            throw new InvalidOperationException("Injected database failure (test): " + command.CommandText[..Math.Min(80, command.CommandText.Length)]);
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        MaybeFail(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        MaybeFail(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        MaybeFail(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
