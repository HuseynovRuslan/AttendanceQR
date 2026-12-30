using System.Net;
using System.Security.Claims;
using System.Text;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.DailyReport;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Hesabatı çıxar» on «Ödənişlər»: the month as an A4 page for management. What must hold: its figures are the
/// screen's, a narrowed list says it is one, a company that does not pay yet is in none of the sums, the page prints
/// offline, and nobody without the platform's business figures can download it.
/// </summary>
public class BillingReportTests
{
    private static readonly Guid Small = Guid.Parse("00000000-0000-0000-0000-0000000000e1");
    private static readonly Guid Large = Guid.Parse("00000000-0000-0000-0000-0000000000e2");
    private static readonly DateOnly Today = new(2026, 12, 29);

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

    /// <summary>Hands the page back as it was given, so a test reads what would have been printed.</summary>
    private sealed class PagePrinter : IPdfRenderer
    {
        public bool Used { get; private set; }

        public Task<byte[]> RenderAsync(string html, CancellationToken ct)
        {
            Used = true;
            return Task.FromResult(Encoding.UTF8.GetBytes(html));
        }
    }

    /// <summary>«Kiçik»: 5 people, 1 branch (25 ₼). «Böyük»: 20 people, 3 branches (85 ₼).</summary>
    private static AppDbContext NewDb()
    {
        var tenant = new TenantContext();
        tenant.Resolve(Small);
        var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"billing-report-{Guid.NewGuid()}").Options,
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

    /// <summary>The encoder writes «ö» as «&amp;#246;»; a reader sees «ö».</summary>
    private static string AsRead(string html) => WebUtility.HtmlDecode(html);

    private static async Task<string> Page(AppDbContext db, string? ids = null)
    {
        var file = Assert.IsType<FileContentResult>(await Console(db).BillingReport(new PagePrinter(), 2026, 11, ids));
        Assert.Equal("application/pdf", file.ContentType);
        Assert.Equal("QRLog-odenisler-2026-11.pdf", file.FileDownloadName);
        return AsRead(Encoding.UTF8.GetString(file.FileContents));
    }

    private static BillingSheet.Row Row(string company, decimal amount, bool paid = false, bool exempt = false, string? note = null) =>
        new(company, true, "Biznes", 12, "", amount, paid, paid ? new DateOnly(2026, 12, 3) : null, note, exempt);

    private static string Fig(string label, string value, string hint) =>
        $"<span class=\"lbl\">{label}</span><span class=\"val\">{value} <small>AZN</small></span><span class=\"hint\">{hint}</span>";

    [Fact]
    public async Task The_page_carries_the_screen_s_own_figures()
    {
        using var db = NewDb();
        await Console(db).MarkBilling(Large, new BillingMarkRequest(2026, 11, true));

        var page = await Page(db);

        Assert.Contains("<b>Noyabr 2026</b> · 2 şirkət:", page);
        Assert.Contains(Fig("Ödənilib", "85.00", "1 şirkət"), page);
        Assert.Contains(Fig("Gözlənilir", "25.00", "1 şirkət"), page);
        Assert.Contains(Fig("Aylıq cəm", "110.00", "2 şirkət üzrə"), page);
        Assert.Contains("<b>Cəmi</b></td><td class=\"num\">25</td><td class=\"num\">110.00</td>", page);
    }

    [Fact]
    public async Task A_narrowed_list_prints_only_itself_and_says_so()
    {
        using var db = NewDb();

        var page = await Page(db, ids: $"{Small}");

        Assert.Contains("seçilmiş 1 şirkət (bütün şirkətlər deyil)", page);
        Assert.Contains("Kiçik", page);
        Assert.DoesNotContain("Böyük", page);
        Assert.Contains(Fig("Aylıq cəm", "25.00", "1 şirkət üzrə"), page);
    }

    [Fact]
    public async Task A_company_that_does_not_pay_yet_is_listed_with_a_dash_and_not_added_up()
    {
        using var db = NewDb();
        await Console(db).SetBillingPackage(Large, new BillingPackageRequest(Pricing.NonPayingPackage));

        var page = await Page(db);

        Assert.Contains("<b>Böyük</b></td><td class=\"num\">20</td><td class=\"num\">—</td>", page);
        Assert.Contains("1 şirkət · cəmə daxil deyil", page);
        Assert.Contains(Fig("Aylıq cəm", "25.00", "1 şirkət üzrə"), page);
    }

    [Fact]
    public async Task Nobody_outside_the_operator_list_can_download_it()
    {
        using var db = NewDb();
        var printer = new PagePrinter();

        var result = await Console(db, allowlisted: false).BillingReport(printer, 2026, 11);

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.False(printer.Used);
    }

    [Fact]
    public void Companies_are_listed_paid_first_then_waiting_then_not_paying()
    {
        var page = AsRead(BillingReportHtml.Render(2026, 12,
            [Row("Gözləyən", 900m), Row("Ödəyən", 20m, paid: true, note: "nağd"), Row("Pulsuz", 0m, exempt: true)],
            isSelection: false, Today));

        int At(string company) => page.IndexOf($"<b>{company}</b>", StringComparison.Ordinal);
        Assert.InRange(At("Ödəyən"), 1, At("Gözləyən"));
        Assert.InRange(At("Gözləyən"), 1, At("Pulsuz"));
        Assert.Contains("<span class=\"sub\">03.12.2026 · nağd</span>", page);
    }

    [Fact]
    public void A_status_nobody_has_is_left_out()
    {
        var page = BillingReportHtml.Render(2026, 12, [Row("Bir", 1414.5m, paid: true)], isSelection: false, Today);

        Assert.Contains("1\u00A0414.50", page);
        Assert.DoesNotContain("Ödəniş gözlənilir", page);
        Assert.DoesNotContain("Hələ ödəniş etmir", page);
    }

    [Fact]
    public void What_people_typed_is_text_not_markup()
    {
        var page = BillingReportHtml.Render(2026, 12,
            [Row("A&B <script>", 10m, paid: true, note: "<img src=x>")], isSelection: false, Today);

        Assert.Contains("A&amp;B &lt;script&gt;", page);
        Assert.DoesNotContain("<script", page);
        Assert.DoesNotContain("<img", page);
    }

    [Fact]
    public void The_page_loads_nothing_from_the_network()
    {
        var page = BillingReportHtml.Render(2026, 12, [Row("Bir", 10m)], isSelection: false, Today);

        Assert.DoesNotContain("http", page);
        Assert.Equal(4, page.Split("url(data:font/woff2;base64,").Length - 1);
    }

    [Fact]
    public void A_month_with_nothing_to_bill_is_still_a_page()
    {
        var page = BillingReportHtml.Render(2026, 1, [], isSelection: false, new DateOnly(2026, 1, 5));

        Assert.Contains("Bu ay üçün faktura yoxdur.", page);
        Assert.DoesNotContain("<table", page);
    }
}
