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
/// POST /api/attendance/me/reference-photo — a person's own face-audit baseline (full audit 06.12.2026,
/// SEC-020).
///
/// The reference is what every check-in selfie is judged against, and one of the two factors of
/// self-service PIN recovery. It used to be replaceable by its owner at any time, with no face check and
/// no check that the bytes were a picture at all: one request could point it at the colleague who clocks
/// in for them, or at nothing, and the check went on passing — or went a grey «Xəta» that looks like an
/// AWS outage. The «first login only» rule lived in the client alone. Now it is the server's: set once,
/// while the account has none; changed only after an admin clears it.
/// </summary>
public class ReferencePhotoSelfServiceTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000005f2");

    private static readonly string Jpeg = "data:image/jpeg;base64," + Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 });
    private static readonly string Png = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });
    private static readonly string NotAnImage = Convert.ToBase64String(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });

    private sealed class CountingStore : IPhotoStorageService
    {
        public int ReferenceUploads { get; private set; }
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default)
        {
            ReferenceUploads++;
            return Task.FromResult($"reference/{e}.jpg");
        }
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("a");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("f");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("url");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }

    private sealed class NoQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    /// <summary>A face service that is on and answers <paramref name="faces"/> (-1 = it cannot say, an AWS error),
    /// or one that is switched off altogether.</summary>
    private sealed class Faces(bool enabled, int faces) : IFaceMatchService
    {
        public int Detections { get; private set; }
        public bool Enabled => enabled;
        public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
            => Task.FromResult(new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked));
        public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default)
        {
            Detections++;
            return Task.FromResult(enabled ? faces : -1);
        }
    }

    private sealed class Harness : IDisposable
    {
        public AppDbContext Db { get; }
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public CountingStore Store { get; } = new();
        public Faces Face { get; }

        public Harness(string? existingReference, bool faceEnabled = true, int faces = 1)
        {
            Face = new Faces(faceEnabled, faces);
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"reference-photo-{Guid.NewGuid()}").Options, tenant);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "T", Slug = "t", DisplayName = "T", IsActive = true });
            Db.Employees.Add(new Employee
            {
                Id = EmployeeId, TenantId = TenantId, FullName = "Yeni İşçi", Role = EmployeeRole.Employee,
                LocationId = Guid.NewGuid(), IsActive = true, ActivatedAtUtc = DateTime.UtcNow, PasswordHash = "x",
                ReferencePhotoKey = existingReference,
            });
            Db.SaveChanges();
        }

        public AttendanceController Controller() => new(
            Db,
            new QrTokenService(Options.Create(new QrTokenOptions { Secret = "reference-photo-tests-secret-key", TtlSeconds = 300 })),
            new AttendanceQueryService(Db), Store, new NoQueue(), new PhotoUploadQueue(), Face,
            new DeviceBindingOptions(), new AppOptions { TimeZone = "Asia/Baku" },
            new MemoryCache(new MemoryCacheOptions()), NullLogger<AttendanceController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", EmployeeId.ToString())], "test")),
                },
            },
        };

        public Task<IActionResult> Set(string photo) => Controller().SetMyReferencePhoto(new ReferencePhotoRequest(photo));

        public string? Reference() => Db.Employees.AsNoTracking().Single(e => e.Id == EmployeeId).ReferencePhotoKey;

        public void Dispose() => Db.Dispose();
    }

    private static string Error(IActionResult result)
    {
        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        return (string)obj.Value!.GetType().GetProperty("error")!.GetValue(obj.Value)!;
    }

    [Fact]
    public async Task A_reference_that_is_already_there_is_never_replaced_by_its_owner()
    {
        using var h = new Harness(existingReference: "reference/original.jpg");

        var result = await h.Set(Jpeg);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal("ReferenceAlreadySet", Error(result));
        Assert.Equal("reference/original.jpg", h.Reference());
        Assert.Equal(0, h.Store.ReferenceUploads);   // the stored picture was not overwritten either
        Assert.Equal(0, h.Face.Detections);          // and no paid detection was spent on it
    }

    [Fact]
    public async Task The_first_login_selfie_is_still_kept_when_there_is_none()
    {
        // What the endpoint is for: a temp-PIN account that never took an activation selfie.
        using var h = new Harness(existingReference: null);

        var result = await h.Set(Jpeg);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal($"reference/{h.EmployeeId}.jpg", h.Reference());
        Assert.Equal(1, h.Store.ReferenceUploads);
    }

    [Fact]
    public async Task After_an_admin_clears_it_the_next_selfie_may_set_it_again()
    {
        // The way to change a face that really changed goes through an admin («Referansı sıfırla»).
        using var h = new Harness(existingReference: "reference/old.jpg");
        h.Db.Employees.Single(e => e.Id == h.EmployeeId).ReferencePhotoKey = null;
        h.Db.SaveChanges();

        Assert.IsType<OkObjectResult>(await h.Set(Jpeg));
        Assert.NotNull(h.Reference());
    }

    [Fact]
    public async Task Bytes_that_are_not_a_picture_are_refused()
    {
        using var h = new Harness(existingReference: null, faceEnabled: false);

        var result = await h.Set(NotAnImage);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("InvalidPhoto", Error(result));
        Assert.Null(h.Reference());
    }

    [Fact]
    public async Task A_png_is_a_picture_too()
    {
        using var h = new Harness(existingReference: null, faceEnabled: false);

        Assert.IsType<OkObjectResult>(await h.Set(Png));
    }

    [Theory]
    [InlineData(0, "NoFace")]
    [InlineData(2, "MultipleFaces")]
    public async Task With_face_matching_on_only_exactly_one_face_is_kept(int faces, string error)
    {
        using var h = new Harness(existingReference: null, faceEnabled: true, faces: faces);

        var result = await h.Set(Jpeg);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(error, Error(result));
        Assert.Null(h.Reference());
    }

    [Fact]
    public async Task When_the_face_service_cannot_say_nothing_is_kept()
    {
        // An AWS error: the same rule as seeding from a check-in (PhotoUploadWorker) — not promoted now,
        // seeded from a later good check-in instead.
        using var h = new Harness(existingReference: null, faceEnabled: true, faces: -1);

        var result = await h.Set(Jpeg);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal("FaceCheckUnavailable", Error(result));
        Assert.Null(h.Reference());
    }

    [Fact]
    public async Task Paid_face_checks_are_budgeted_per_person()
    {
        // Until a reference is set, every call is a paid detection. Twenty an hour, as for me/photo-check; then a
        // «not now» the first-login screen moves on from.
        using var h = new Harness(existingReference: null, faceEnabled: true, faces: 0);
        var controller = h.Controller();   // one cache, as production's singleton

        for (var i = 0; i < 20; i++)
            Assert.Equal("NoFace", Error(await controller.SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg))));
        var over = await controller.SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg));

        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsAssignableFrom<ObjectResult>(over).StatusCode);
        Assert.Equal(20, h.Face.Detections);
    }

    [Fact]
    public async Task The_budget_is_the_one_photo_check_spends()
    {
        // One person, one hourly budget for paid detections — whichever endpoint asks.
        using var h = new Harness(existingReference: null, faceEnabled: true, faces: 1);
        var controller = h.Controller();

        for (var i = 0; i < 20; i++)
            await controller.PhotoCheck(new ReferencePhotoRequest(Jpeg));
        var result = await controller.SetMyReferencePhoto(new ReferencePhotoRequest(Jpeg));

        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Null(h.Reference());
    }

    [Fact]
    public async Task A_webp_is_refused_because_face_matching_cannot_read_it()
    {
        // Rekognition reads JPEG and PNG only: a WebP reference would make every later comparison an error.
        using var h = new Harness(existingReference: null, faceEnabled: false);
        var webp = Convert.ToBase64String("RIFF\0\0\0\0WEBPVP8 "u8.ToArray());

        Assert.Equal("InvalidPhoto", Error(await h.Set(webp)));
        Assert.Null(h.Reference());
    }

    [Fact]
    public async Task With_face_matching_switched_off_a_picture_is_kept_without_asking()
    {
        using var h = new Harness(existingReference: null, faceEnabled: false);

        Assert.IsType<OkObjectResult>(await h.Set(Jpeg));
        Assert.Equal(0, h.Face.Detections);
        Assert.NotNull(h.Reference());
    }
}
