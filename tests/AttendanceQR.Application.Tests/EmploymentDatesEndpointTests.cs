using System.Security.Claims;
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
/// «İşə qəbul tarixi» / «İşdən çıxma tarixi» — the dates the payroll prorates a part month by (audit DAT-003) — and the
/// one way they are written: their own endpoint. Never <c>EmployeeUpdateRequest</c>, which null-defaults every field it
/// is not handed: every form that saves a person would have had to carry them, and the first one that did not would
/// have wiped them — silently, with the next payroll paying a leaver a whole month again.
/// </summary>
public class EmploymentDatesEndpointTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000d3");

    private sealed class World : IDisposable
    {
        public AppDbContext Db { get; }
        public AdminController Admin { get; }
        public Guid Branch { get; } = Guid.NewGuid();
        public Guid ActorId { get; } = Guid.NewGuid();
        public Guid PersonId { get; } = Guid.NewGuid();

        public World()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"employment-dates-{Guid.NewGuid()}").Options,
                tenant);
            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = Branch, TenantId = TenantId, Name = "Mərkəz", Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), IsActive = true,
            });
            Db.Employees.Add(new Employee
            {
                Id = ActorId, TenantId = TenantId, FullName = "Admin", Role = EmployeeRole.Admin, IsActive = true,
                PasswordHash = "h", LocationId = Branch, ActivatedAtUtc = DateTime.UtcNow, PhoneNumber = "+994500000001",
            });
            Db.Employees.Add(new Employee
            {
                Id = PersonId, TenantId = TenantId, FullName = "Əliyev Vəli", Role = EmployeeRole.Employee, IsActive = true,
                PasswordHash = "h", LocationId = Branch, ActivatedAtUtc = DateTime.UtcNow, PhoneNumber = "+994500000002",
                MonthlySalary = 660m,
            });
            Db.SaveChanges();

            Admin = new AdminController(
                Db,
                Options.Create(new InvitationOptions()),
                new PasswordHasher(),
                new MemoryCacheLoginLockoutStore(new MemoryCache(new MemoryCacheOptions())),
                new AppOptions { TimeZone = "Asia/Baku" },
                new NoPhotos(),
                NullLogger<AdminController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim("sub", ActorId.ToString()),
                            new Claim("role", nameof(EmployeeRole.Admin)),
                        }, "test")),
                    },
                },
            };
        }

        public Employee Stored() => Db.Employees.AsNoTracking().Single(e => e.Id == PersonId);

        public void Dispose() => Db.Dispose();
    }

    private static string? Error(IActionResult result)
    {
        var value = result switch
        {
            BadRequestObjectResult b => b.Value,
            NotFoundObjectResult n => n.Value,
            _ => null,
        };
        return value?.GetType().GetProperty("error")?.GetValue(value) as string;
    }

    [Fact]
    public async Task Sets_both_dates_and_the_profile_reads_them_back()
    {
        using var w = new World();

        var result = await w.Admin.SetEmploymentDates(w.PersonId, new EmploymentDatesRequest(new(2026, 12, 22), new(2027, 3, 31)));

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(new DateOnly(2026, 12, 22), w.Stored().HireDate);
        Assert.Equal(new DateOnly(2027, 3, 31), w.Stored().TerminationDate);

        var detail = Assert.IsType<OkObjectResult>(await w.Admin.Detail(w.PersonId)).Value!;
        Assert.Equal(new DateOnly(2026, 12, 22), detail.GetType().GetProperty("hireDate")!.GetValue(detail));
        Assert.Equal(new DateOnly(2027, 3, 31), detail.GetType().GetProperty("terminationDate")!.GetValue(detail));
    }

    [Fact]
    public async Task A_leaving_date_before_the_hire_date_is_refused_and_nothing_is_written()
    {
        using var w = new World();

        var result = await w.Admin.SetEmploymentDates(w.PersonId, new EmploymentDatesRequest(new(2026, 12, 22), new(2026, 12, 21)));

        Assert.Equal("TerminationBeforeHire", Error(result));
        Assert.Null(w.Stored().HireDate);
        Assert.Null(w.Stored().TerminationDate);
    }

    [Fact]
    public async Task An_empty_date_pickers_year_one_is_refused()
    {
        using var w = new World();

        Assert.Equal("DateOutOfRange", Error(await w.Admin.SetEmploymentDates(w.PersonId, new EmploymentDatesRequest(DateOnly.MinValue, null))));
    }

    [Fact]
    public async Task Both_can_be_cleared()
    {
        using var w = new World();
        await w.Admin.SetEmploymentDates(w.PersonId, new EmploymentDatesRequest(new(2026, 12, 22), new(2027, 1, 9)));

        Assert.IsType<OkObjectResult>(await w.Admin.SetEmploymentDates(w.PersonId, new EmploymentDatesRequest(null, null)));

        Assert.Null(w.Stored().HireDate);
        Assert.Null(w.Stored().TerminationDate);
    }

    [Fact]
    public async Task Another_companys_person_is_not_found()
    {
        using var w = new World();

        Assert.Equal("EmployeeNotFound", Error(await w.Admin.SetEmploymentDates(Guid.NewGuid(), new EmploymentDatesRequest(null, null))));
    }

    [Fact]
    public async Task An_ordinary_profile_save_does_not_blank_the_dates()
    {
        // The reason they have their own endpoint: the profile's save — and the activate/deactivate switch, which
        // re-sends the whole person — knows nothing about them.
        using var w = new World();
        await w.Admin.SetEmploymentDates(w.PersonId, new EmploymentDatesRequest(new(2026, 12, 22), null));
        var e = w.Stored();

        var result = await w.Admin.Update(w.PersonId, new EmployeeUpdateRequest(
            FullName: e.FullName, Email: e.Email, LocationId: e.LocationId, Role: e.Role, IsActive: false,
            PhoneNumber: e.PhoneNumber, MonthlySalary: e.MonthlySalary));

        Assert.IsType<OkObjectResult>(result);
        Assert.False(w.Stored().IsActive);
        Assert.Equal(new DateOnly(2026, 12, 22), w.Stored().HireDate);
        // Switching the account off wrote no leaving date: the two are never made the same thing automatically.
        Assert.Null(w.Stored().TerminationDate);
    }

    /// <summary>The controller needs one; nothing here touches a photo.</summary>
    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("k");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult(key);
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string p, DateTime o, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }
}
