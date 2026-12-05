using System.Security.Claims;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Faza 1.1: a company admin's «Hamısını yenidən yoxla» queued the company's whole photo history for AWS — thousands of
/// paid calls, in the one queue the live check-ins' face checks wait in. The owner decides when a bulk re-check runs
/// (05.12.2026), so it is off unless Rekognition:BulkRecheckEnabled turns it on.
/// </summary>
public class BulkFaceRecheckGateTests
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-0000000000c3");

    private sealed class CountingQueue : IFaceMatchQueue
    {
        private readonly System.Threading.Channels.Channel<FaceMatchJob> _c =
            System.Threading.Channels.Channel.CreateUnbounded<FaceMatchJob>();
        public int Queued { get; private set; }
        public void Enqueue(Guid tenantId, Guid recordId) => Queued++;
        public System.Threading.Channels.ChannelReader<FaceMatchJob> Reader => _c.Reader;
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string p, DateTime o, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(0);
    }

    private static (AdminAttendanceController Admin, CountingQueue Queue, AppDbContext Db) Build()
    {
        var tenant = new TenantContext();
        tenant.Resolve(Tenant);
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"bulk-recheck-{Guid.NewGuid()}").Options, tenant);
        var adminId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = Tenant, Name = "C", Slug = "c", DisplayName = "C", IsActive = true });
        db.Employees.Add(new Employee
        {
            Id = adminId, TenantId = Tenant, FullName = "Admin", Role = EmployeeRole.Admin, LocationId = Guid.NewGuid(),
            IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
        });
        for (var i = 0; i < 3; i++)
        {
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = Tenant, EmployeeId = adminId, LocationId = Guid.NewGuid(),
                AttendanceDate = new DateOnly(2026, 12, 1 + i), CheckInAtUtc = new DateTime(2026, 12, 1 + i, 5, 0, 0, DateTimeKind.Utc),
                CheckInPhotoKey = $"checkin/{i}.jpg", FaceMatchStatus = FaceMatchStatus.Error,
            });
        }
        db.SaveChanges();
        var queue = new CountingQueue();
        var identity = new ClaimsIdentity([new Claim("sub", adminId.ToString()), new Claim("role", "Admin")], "test");
        var admin = new AdminAttendanceController(db, new NoSummary(), queue, new NoPhotos(),
            NullLogger<AdminAttendanceController>.Instance, new AppOptions { TimeZone = "Asia/Baku" })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
        return (admin, queue, db);
    }

    [Fact]
    public async Task Off_by_default_a_press_queues_nothing_and_says_so()
    {
        var (admin, queue, db) = Build();
        using var _ = db;

        var result = await admin.RecheckFaces(Options.Create(new RekognitionOptions()));

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("BulkRecheckOff", conflict.Value!.GetType().GetProperty("error")!.GetValue(conflict.Value));
        Assert.Equal(0, queue.Queued);
    }

    [Fact]
    public async Task Turned_on_by_the_owner_it_queues_the_history_as_before()
    {
        var (admin, queue, db) = Build();
        using var _ = db;

        var result = await admin.RecheckFaces(Options.Create(new RekognitionOptions { BulkRecheckEnabled = true }));

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(3, queue.Queued);
    }
}
