using System.Security.Claims;
using System.Text.Json;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Hesabatı çıxar» on «Ödənişlər»: the month as a workbook. What must hold: the file carries the screen's own
/// figures, a narrowed list says it is one, a marked month prints the amount it was marked with, and nobody without
/// the platform's business figures can download them.
/// </summary>
public class BillingExportTests
{
    private static readonly Guid Small = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid Large = Guid.Parse("00000000-0000-0000-0000-0000000000d2");

    /// <summary>Where the table starts, and its columns.</summary>
    private const int Head = 10, Company = 2, Package = 3, People = 4, Basis = 5, Amount = 6, Status = 7, PaidOn = 8;

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class Jwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid by, bool readOnly = false) => "imp";
    }

    /// <summary>«Kiçik»: 5 people, 1 branch (25 ₼). «Böyük»: 20 people, 3 branches (85 ₼).</summary>
    private static AppDbContext NewDb()
    {
        var tenant = new TenantContext();
        tenant.Resolve(Small);
        var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"billing-export-{Guid.NewGuid()}").Options,
            tenant);
        Add(Small, "kicik", "Kiçik", people: 5, branches: 1);
        Add(Large, "boyuk", "Böyük", people: 20, branches: 3);
        db.SaveChanges();
        return db;

        void Add(Guid id, string slug, string name, int people, int branches)
        {
            db.Tenants.Add(new Tenant { Id = id, Name = name, Slug = slug, DisplayName = name, IsActive = true });
            for (var i = 0; i < people; i++)
                db.Employees.Add(new Employee
                {
                    Id = Guid.NewGuid(), TenantId = id, FullName = $"İşçi {i}", Role = EmployeeRole.Employee,
                    IsActive = true, PasswordHash = "h", LocationId = Guid.NewGuid(),
                });
            for (var i = 0; i < branches; i++)
                db.Locations.Add(new Location { Id = Guid.NewGuid(), TenantId = id, Name = $"Filial {i}", IsActive = true });
        }
    }

    private static SuperAdminController Console(AppDbContext db, bool allowlisted = true)
    {
        var operatorId = Guid.NewGuid();
        var tenant = new TenantContext();
        tenant.Resolve(Small);
        return new SuperAdminController(db, tenant, new Hasher(), new Jwt(),
            new AppOptions { SuperAdminEmployeeIds = allowlisted ? operatorId.ToString() : string.Empty })
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("sub", operatorId.ToString()),
                        new Claim("role", nameof(EmployeeRole.Admin)),
                    ], "test")),
                },
            },
        };
    }

    private static async Task<IXLWorksheet> Sheet(AppDbContext db, string? ids = null)
    {
        var file = Assert.IsType<FileContentResult>(await Console(db).ExportBilling(2026, 11, ids));
        Assert.Equal("odenisler_2026-11.xlsx", file.FileDownloadName);
        return new XLWorkbook(new MemoryStream(file.FileContents)).Worksheets.Single();
    }

    [Fact]
    public async Task The_file_carries_the_screen_s_own_figures()
    {
        using var db = NewDb();
        await Console(db).MarkBilling(Large, new BillingMarkRequest(2026, 11, true));

        var ws = await Sheet(db);
        var screen = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await Console(db).Billing(2026, 11)).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("totals");

        Assert.Contains("Noyabr 2026", ws.Cell(1, 1).GetString());
        Assert.StartsWith("Bütün şirkətlər (2)", ws.Cell(2, 1).GetString());
        Assert.Equal(screen.GetProperty("billed").GetDecimal(), ws.Cell(4, 3).GetValue<decimal>());
        Assert.Equal(screen.GetProperty("collected").GetDecimal(), ws.Cell(5, 3).GetValue<decimal>());
        Assert.Equal(screen.GetProperty("outstanding").GetDecimal(), ws.Cell(6, 3).GetValue<decimal>());
        Assert.Equal("1 / 2", ws.Cell(7, 3).GetString());

        // The largest bill first, then the sum.
        Assert.Equal("Böyük", ws.Cell(Head + 1, Company).GetString());
        Assert.Equal(85m, ws.Cell(Head + 1, Amount).GetValue<decimal>());
        Assert.Equal("Ödənilib", ws.Cell(Head + 1, Status).GetString());
        Assert.NotEqual(string.Empty, ws.Cell(Head + 1, PaidOn).GetString());
        Assert.Equal("Kiçik", ws.Cell(Head + 2, Company).GetString());
        Assert.Equal("Avtomatik (Start)", ws.Cell(Head + 2, Package).GetString());
        Assert.Equal(5, ws.Cell(Head + 2, People).GetValue<int>());
        Assert.Equal("5 × 4 ₼ + 1 filial × 5 ₼", ws.Cell(Head + 2, Basis).GetString());
        Assert.Equal(25m, ws.Cell(Head + 2, Amount).GetValue<decimal>());
        Assert.Equal("Gözləyir", ws.Cell(Head + 2, Status).GetString());
        Assert.Equal(string.Empty, ws.Cell(Head + 2, PaidOn).GetString());
        Assert.Equal("Cəmi", ws.Cell(Head + 3, Company).GetString());
        Assert.Equal(110m, ws.Cell(Head + 3, Amount).GetValue<decimal>());
    }

    [Fact]
    public async Task A_narrowed_list_exports_only_itself_and_says_so()
    {
        using var db = NewDb();

        var ws = await Sheet(db, ids: $"{Small}");

        Assert.StartsWith("Seçilmiş 1 şirkət", ws.Cell(2, 1).GetString());
        Assert.Equal("Kiçik", ws.Cell(Head + 1, Company).GetString());
        Assert.Equal("Cəmi", ws.Cell(Head + 2, Company).GetString());
        Assert.Equal(25m, ws.Cell(4, 3).GetValue<decimal>());
    }

    [Fact]
    public async Task A_marked_month_prints_the_amount_it_was_marked_with_not_today_s_sum()
    {
        using var db = NewDb();
        await Console(db).MarkBilling(Large, new BillingMarkRequest(2026, 11, true, 70m, "endirimlə"));
        await Console(db).SetBillingPackage(Large, new BillingPackageRequest("Xüsusi"));

        var ws = await Sheet(db);

        Assert.Equal(70m, ws.Cell(Head + 1, Amount).GetValue<decimal>());
        Assert.Equal("qeyd olunmuş məbləğ", ws.Cell(Head + 1, Basis).GetString());
        Assert.Equal("endirimlə", ws.Cell(Head + 1, 9).GetString());
    }

    [Fact]
    public async Task A_company_that_does_not_pay_yet_is_listed_with_a_dash_and_not_added_up()
    {
        using var db = NewDb();
        await Console(db).SetBillingPackage(Large, new BillingPackageRequest(Pricing.NonPayingPackage));

        var ws = await Sheet(db);

        Assert.StartsWith("Bütün şirkətlər (2)", ws.Cell(2, 1).GetString());
        Assert.Equal(25m, ws.Cell(4, 3).GetValue<decimal>());      // «Kiçik» alone
        Assert.Equal(25m, ws.Cell(6, 3).GetValue<decimal>());
        Assert.Equal("0 / 1", ws.Cell(7, 3).GetString());
        Assert.Equal("Hələ ödəniş etmir", ws.Cell(8, 2).GetString());
        Assert.Equal(1, ws.Cell(8, 3).GetValue<int>());

        // After the companies that pay, whatever its size.
        Assert.Equal("Kiçik", ws.Cell(Head + 1, Company).GetString());
        Assert.Equal("Böyük", ws.Cell(Head + 2, Company).GetString());
        Assert.Equal("Ödənişsiz", ws.Cell(Head + 2, Package).GetString());
        Assert.Equal("cəmə daxil deyil", ws.Cell(Head + 2, Basis).GetString());
        Assert.Equal("—", ws.Cell(Head + 2, Amount).GetString());
        Assert.Equal("Ödəniş etmir", ws.Cell(Head + 2, Status).GetString());
        Assert.Equal(25m, ws.Cell(Head + 3, Amount).GetValue<decimal>());
    }

    [Fact]
    public async Task Nobody_outside_the_operator_list_can_download_it()
    {
        using var db = NewDb();

        var result = await Console(db, allowlisted: false).ExportBilling(2026, 11);

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public void The_paid_day_and_a_company_since_switched_off_are_written_out()
    {
        var bytes = BillingSheet.Build(2026, 12,
            [new BillingSheet.Row("Köhnə MMC", false, "Biznes", 12, "qeyd olunmuş məbləğ", 52m, true, new DateOnly(2026, 12, 3), null)],
            isSelection: false, new DateOnly(2026, 12, 23));
        var ws = new XLWorkbook(new MemoryStream(bytes)).Worksheets.Single();

        Assert.Equal("Dekabr 2026", ws.Name);
        Assert.Contains("23.12.2026", ws.Cell(2, 1).GetString());
        Assert.Equal("Köhnə MMC (deaktiv)", ws.Cell(Head + 1, Company).GetString());
        Assert.Equal("03.12.2026", ws.Cell(Head + 1, PaidOn).GetString());
    }

    [Fact]
    public async Task The_manat_sign_is_never_part_of_a_number_format()
    {
        // Excel on a Russian Windows draws it as «₽» there: the right figure in the wrong currency.
        using var db = NewDb();
        await Console(db).MarkBilling(Large, new BillingMarkRequest(2026, 11, true));

        var ws = await Sheet(db);

        Assert.All(ws.CellsUsed(), c => Assert.DoesNotContain('₼', c.Style.NumberFormat.Format));
        Assert.Equal("Gözlənilən (₼)", ws.Cell(4, 2).GetString());
    }

    [Fact]
    public void A_month_with_nothing_to_bill_is_still_a_readable_file()
    {
        var bytes = BillingSheet.Build(2026, 1, [], isSelection: false, new DateOnly(2026, 1, 5));
        var ws = new XLWorkbook(new MemoryStream(bytes)).Worksheets.Single();

        Assert.Equal("Bu ay üçün faktura yoxdur.", ws.Cell(Head + 1, 1).GetString());
        Assert.Equal(0m, ws.Cell(4, 3).GetValue<decimal>());
    }
}
