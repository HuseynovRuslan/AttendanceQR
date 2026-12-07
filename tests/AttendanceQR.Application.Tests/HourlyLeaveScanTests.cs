using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The scan's own word about lateness agrees with the day's figures when an hourly leave covers an edge of the shift:
/// somebody on leave until 11:00 who scans at 11:10 is not told «Gecikdiniz», and somebody whose leave starts at 16:00
/// is not told «Tez çıxdınız» for leaving at 16:05. Without the leave, both pills show exactly as before.
/// </summary>
public class HourlyLeaveScanTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000004c1");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
    private const double OfficeLat = 40.4093;
    private const double OfficeLng = 49.8671;
    private static readonly DateOnly Day = new(2026, 10, 5);

    private static DateTime At(int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Day.ToDateTime(new TimeOnly(hour, minute)), DateTimeKind.Unspecified), Baku);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Arriving_after_a_leave_that_covered_the_start_is_not_late(bool withLeave, bool expectLate)
    {
        using var h = new Harness(At(11, 10));
        if (withLeave)
            h.Leave(At(9), At(11));

        var ok = Assert.IsType<OkObjectResult>(await h.ScanAsync());
        Assert.Equal("CheckIn", Prop<string>(ok.Value!, "action"));
        Assert.Equal(expectLate, Prop<bool>(ok.Value!, "late"));
        Assert.Equal(expectLate ? AttendanceStatus.Late : AttendanceStatus.OnTime, h.Record().Status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Leaving_when_a_leave_up_to_the_end_begins_is_not_early(bool withLeave, bool expectEarly)
    {
        using var h = new Harness(At(16, 5));
        h.OpenDay(At(9));
        if (withLeave)
            h.Leave(At(16), At(18));

        var ok = Assert.IsType<OkObjectResult>(await h.ScanAsync());
        Assert.Equal("CheckOut", Prop<string>(ok.Value!, "action"));
        Assert.Equal(expectEarly, Prop<bool>(ok.Value!, "earlyDeparture"));
    }

    [Fact]
    public async Task A_pending_or_rejected_leave_changes_nothing()
    {
        using var h = new Harness(At(11, 10));
        h.Leave(At(9), At(11), HourlyLeaveStatus.Pending);
        var ok = Assert.IsType<OkObjectResult>(await h.ScanAsync());
        Assert.True(Prop<bool>(ok.Value!, "late"));
    }

    private static T Prop<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;

    private sealed class Harness : IDisposable
    {
        private readonly AppDbContext _db;
        private readonly QrTokenService _qr;
        private readonly AttendanceController _controller;
        private readonly Guid _employeeId = Guid.NewGuid();
        private readonly Guid _locationId = Guid.NewGuid();

        public Harness(DateTime nowUtc)
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"hourly-scan-{Guid.NewGuid()}")
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                .Options, tenant);
            _db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            _db.Locations.Add(new Location
            {
                Id = _locationId, TenantId = TenantId, Name = "Ofis", Latitude = OfficeLat, Longitude = OfficeLng, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15,
                WorkDaysMask = 127, QrVersion = 1, IsActive = true,
            });
            _db.Employees.Add(new Employee
            {
                Id = _employeeId, TenantId = TenantId, FullName = "İşçi", Email = "isci@t.local", LocationId = _locationId,
                Role = EmployeeRole.Employee, IsActive = true, ActivatedAtUtc = nowUtc.AddDays(-60), PasswordHash = "x",
            });
            _db.SaveChanges();

            _qr = new QrTokenService(Options.Create(new QrTokenOptions { Secret = "test-secret-key-for-hourly-leave-scan", TtlSeconds = 300 }));
            _controller = new AttendanceController(
                _db, _qr, new AttendanceQueryService(_db), new StubPhoto(), new StubQueue(), new PhotoUploadQueue(),
                new StubFace(), new DeviceBindingOptions { AutoBind = true },
                new AppOptions { TimeZone = "Asia/Baku" },
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<AttendanceController>.Instance,
                clock: new FixedClock(nowUtc))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", _employeeId.ToString())], "test")),
                    },
                },
            };
        }

        public void Leave(DateTime from, DateTime to, HourlyLeaveStatus status = HourlyLeaveStatus.Approved)
        {
            _db.HourlyLeaves.Add(new HourlyLeave
            {
                TenantId = TenantId, EmployeeId = _employeeId, Date = Day, StartsAtUtc = from, EndsAtUtc = to,
                Minutes = (int)(to - from).TotalMinutes, Reason = "Həkim", Status = status, RequestedByEmployeeId = _employeeId,
            });
            _db.SaveChanges();
        }

        public void OpenDay(DateTime checkIn)
        {
            _db.AttendanceRecords.Add(new AttendanceRecord
            {
                TenantId = TenantId, EmployeeId = _employeeId, LocationId = _locationId, AttendanceDate = Day, CheckInAtUtc = checkIn,
            });
            _db.DeviceBindings.Add(new DeviceBinding
            {
                TenantId = TenantId, EmployeeId = _employeeId, DeviceFingerprint = "phone", BoundVia = DeviceBindingOrigin.AutoBind,
                BoundAtUtc = checkIn.AddDays(-10), LastSeenAtUtc = checkIn, IsActive = true,
            });
            _db.SaveChanges();
        }

        public Task<IActionResult> ScanAsync() => _controller.Scan(new ScanRequest(
            _qr.Generate(_locationId, 1), "phone", OfficeLat, OfficeLng,
            PhotoBase64: null, ClientScanId: null, ClientTimestampUtc: null, Offline: false));

        public AttendanceRecord Record() => _db.AttendanceRecords.AsNoTracking().Single(r => r.AttendanceDate == Day);

        public void Dispose() => _db.Dispose();
    }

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

    private sealed class StubQueue : IFaceMatchQueue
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
