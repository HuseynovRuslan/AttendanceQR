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
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The operator console's companies screens as the new design draws them: the «Yeni şirkət» form with its
/// profile (VÖEN, sector, the responsible person) and initial status, the login invitation mailed to that
/// person, «Redaktə et», several companies switched off and back on at once, and one company's people,
/// branches and scans.
/// </summary>
public class TenantConsoleTests
{
    private static readonly Guid OperatorTenantId = Guid.Parse("00000000-0000-0000-0000-0000000000c1");

    private sealed class Harness : IDisposable
    {
        public AppDbContext Db { get; }
        public SuperAdminController Controller { get; }
        public Guid OperatorId { get; } = Guid.NewGuid();
        public FakeMail Mail { get; }

        public Harness(bool mailConfigured = false, bool mailFails = false)
        {
            var tenant = new TenantContext();
            tenant.Resolve(OperatorTenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"console-{Guid.NewGuid()}").Options,
                tenant);

            Db.Tenants.Add(new Tenant
            {
                Id = OperatorTenantId, Name = "Operator", Slug = "operator",
                DisplayName = "Operator", IsActive = true,
            });
            Db.Employees.Add(new Employee
            {
                Id = OperatorId, TenantId = OperatorTenantId, FullName = "Operator Ozu",
                Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "h",
                LocationId = Guid.NewGuid(),
            });
            Db.SaveChanges();

            Mail = new FakeMail(mailConfigured, mailFails);
            // The owner named Full in configuration (SEC-032: nobody is Full by default).
            var options = new AppOptions { SuperAdminEmployeeIds = OperatorId.ToString(), FullOperatorEmployeeIds = OperatorId.ToString() };
            var claims = new List<Claim>
            {
                new("sub", OperatorId.ToString()),
                new("role", nameof(EmployeeRole.Admin)),
                new(OperatorSession.ClaimType, OperatorSession.ClaimValue), // operator-login's session
            };

            Controller = new SuperAdminController(Db, tenant, new Hasher(), new Jwt(), options, email: Mail)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                    },
                },
            };
        }

        public async Task<OkObjectResult> CreateAsync(CreateTenantRequest request)
            => Assert.IsType<OkObjectResult>(await Controller.CreateTenant(request));

        public Tenant TenantRow(Guid id) => Db.Tenants.AsNoTracking().Single(t => t.Id == id);

        public List<Employee> EmployeesOf(Guid tenantId) =>
            Db.Employees.IgnoreQueryFilters().AsNoTracking().Where(e => e.TenantId == tenantId).ToList();

        public void Dispose() => Db.Dispose();
    }

    private sealed class FakeMail(bool configured, bool fails) : IEmailSender
    {
        public List<(string To, string Subject, string Html, string Text)> Sent { get; } = new();
        public bool IsConfigured => configured;
        public string LoginUrl => "https://app.qrlog.az";

        public Task<EmailSendResult> SendAsync(string to, string subject, string htmlBody, string textBody, CancellationToken ct = default)
        {
            if (!configured) return Task.FromResult(EmailSendResult.NotConfigured);
            if (fails) return Task.FromResult(EmailSendResult.Failed);
            Sent.Add((to, subject, htmlBody, textBody));
            return Task.FromResult(EmailSendResult.Sent);
        }
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }

    private sealed class Jwt : IJwtService
    {
        public string GenerateToken(Employee employee) => "token";
        public string GenerateImpersonationToken(Employee employee, Guid impersonatedBy, bool readOnly = false) => "imp";
    }

    private static object? Prop(object value, string name)
        => value.GetType().GetProperty(name)?.GetValue(value);

    private static string ErrorOf(IActionResult result)
    {
        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        return Prop(obj.Value!, "error")?.ToString() ?? "";
    }

    private static CreateTenantRequest FullForm(string slug = "numune", bool? isActive = null) => new(
        Slug: slug,
        DisplayName: "Nümunə şirkət",
        TaxId: "1234567890",
        Industry: "İaşə və restoran",
        ContactName: "Aysel Məmmədova",
        ContactEmail: "  Admin@Example.COM ",
        ContactPhone: "+994 50 123 45 67",
        LocationName: "Baş ofis",
        LocationAddress: "Nizami küç. 12",
        IsActive: isActive);

    // --- «Yeni şirkət» -------------------------------------------------------------------------

    [Fact]
    public async Task The_form_stores_the_profile_and_names_the_responsible_person_as_admin()
    {
        using var h = new Harness();
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;

        var t = h.TenantRow(id);
        Assert.Equal("1234567890", t.TaxId);
        Assert.Equal("İaşə və restoran", t.Industry);
        Assert.Equal("Aysel Məmmədova", t.ContactName);
        Assert.Equal("admin@example.com", t.ContactEmail);
        Assert.Equal("501234567", t.ContactPhone);
        Assert.True(t.IsActive);

        // The responsible person IS the admin — one account, signing in with the address the operator typed,
        // lowercased because sign-in matches it exactly.
        var admin = Assert.Single(h.EmployeesOf(id));
        Assert.Equal("Aysel Məmmədova", admin.FullName);
        Assert.Equal("admin@example.com", admin.Email);
        Assert.Equal("501234567", admin.PhoneNumber);
        Assert.True(admin.MustChangePin);

        var pin = (string?)Prop(ok.Value!, "tempPin");
        Assert.False(string.IsNullOrWhiteSpace(pin));
        Assert.Equal("hashed:" + pin, admin.PasswordHash);
    }

    [Fact]
    public async Task The_first_branch_keeps_its_address()
    {
        using var h = new Harness();
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;

        var branch = Assert.Single(h.Db.Locations.IgnoreQueryFilters().Where(l => l.TenantId == id));
        Assert.Equal("Baş ofis", branch.Name);
        Assert.Equal("Nizami küç. 12", branch.Address);
    }

    [Fact]
    public async Task The_invitation_is_mailed_when_mail_is_configured()
    {
        using var h = new Harness(mailConfigured: true);
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;
        var pin = (string)Prop(ok.Value!, "tempPin")!;

        Assert.Equal(true, Prop(ok.Value!, "inviteSent"));
        Assert.Null(Prop(ok.Value!, "inviteError"));
        var mail = Assert.Single(h.Mail.Sent);
        Assert.Equal("admin@example.com", mail.To);
        Assert.Contains("Nümunə şirkət", mail.Subject);
        // The mail carries what the console's copy card always carried: where, with what, and the PIN.
        Assert.Contains(pin, mail.Text);
        Assert.Contains("admin@example.com", mail.Text);
        Assert.Contains("https://app.qrlog.az", mail.Text);
        Assert.NotNull(h.TenantRow(id).InviteSentAtUtc);
    }

    [Fact]
    public async Task Without_mail_the_invitation_is_handed_back_to_the_operator()
    {
        using var h = new Harness(mailConfigured: false);
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;

        Assert.Equal(false, Prop(ok.Value!, "inviteSent"));
        Assert.Equal("NotConfigured", Prop(ok.Value!, "inviteError"));
        // The PIN still comes back, so the console can show it for a hand-over.
        Assert.False(string.IsNullOrWhiteSpace((string?)Prop(ok.Value!, "tempPin")));
        Assert.Null(h.TenantRow(id).InviteSentAtUtc);
    }

    [Fact]
    public async Task A_failed_send_does_not_fail_the_company()
    {
        using var h = new Harness(mailConfigured: true, mailFails: true);
        var ok = await h.CreateAsync(FullForm());

        Assert.Equal(false, Prop(ok.Value!, "inviteSent"));
        Assert.Equal("SendFailed", Prop(ok.Value!, "inviteError"));
        Assert.Single(h.Db.Tenants.Where(t => t.Slug == "numune"));
    }

    [Fact]
    public async Task The_invitation_can_be_held_back_while_the_operator_builds_the_company()
    {
        // The console's old order still works: build first, hand over when ready. The account exists and
        // carries the address, so impersonation can build through it; nothing is mailed until «Dəvəti göndər».
        using var h = new Harness(mailConfigured: true);
        var ok = await h.CreateAsync(FullForm() with { SendInvite = false });
        var id = (Guid)Prop(ok.Value!, "id")!;

        Assert.Equal(false, Prop(ok.Value!, "inviteSent"));
        Assert.Null(Prop(ok.Value!, "inviteError"));
        Assert.Empty(h.Mail.Sent);
        Assert.Null(h.TenantRow(id).InviteSentAtUtc);

        var later = Assert.IsType<OkObjectResult>(await h.Controller.SendInvite(id));
        Assert.Equal(true, Prop(later.Value!, "inviteSent"));
        Assert.Single(h.Mail.Sent);
    }

    [Fact]
    public async Task A_company_created_passive_is_passive_and_its_invitation_waits()
    {
        using var h = new Harness(mailConfigured: true);
        var ok = await h.CreateAsync(FullForm(isActive: false));
        var id = (Guid)Prop(ok.Value!, "id")!;

        Assert.False(h.TenantRow(id).IsActive);
        Assert.Equal(false, Prop(ok.Value!, "isActive"));
        // A passive company's address does not resolve — an invitation now would be a PIN that opens nothing.
        Assert.Equal("TenantInactive", Prop(ok.Value!, "inviteError"));
        Assert.Empty(h.Mail.Sent);
    }

    [Theory]
    [InlineData("12345", null, null, "TaxIdInvalid")]
    [InlineData("12345abcde", null, null, "TaxIdInvalid")]
    [InlineData(null, "Kosmos", null, "IndustryInvalid")]
    [InlineData(null, null, "admin@", "ContactEmailInvalid")]
    [InlineData(null, null, "admin sirket.az", "ContactEmailInvalid")]
    public async Task Each_profile_field_is_checked(string? taxId, string? industry, string? email, string expected)
    {
        using var h = new Harness();
        var result = await h.Controller.CreateTenant(new CreateTenantRequest(
            Slug: "yoxla", DisplayName: "Yoxla", TaxId: taxId, Industry: industry, ContactEmail: email));
        Assert.Equal(expected, ErrorOf(result));
        Assert.False(h.Db.Tenants.Any(t => t.Slug == "yoxla"));
    }

    [Fact]
    public async Task A_phone_that_is_not_a_phone_is_refused()
    {
        using var h = new Harness();
        var result = await h.Controller.CreateTenant(new CreateTenantRequest(
            Slug: "yoxla", DisplayName: "Yoxla", ContactPhone: "12"));
        Assert.Equal("ContactPhoneInvalid", ErrorOf(result));
    }

    [Fact]
    public async Task The_old_one_line_create_is_unchanged()
    {
        // The API predates the form; a bare name still builds a company with an unclaimed admin.
        using var h = new Harness();
        var ok = await h.CreateAsync(new CreateTenantRequest(Slug: "kohne", DisplayName: "Köhnə"));
        var id = (Guid)Prop(ok.Value!, "id")!;

        Assert.Null(Prop(ok.Value!, "tempPin"));
        Assert.Null(Prop(ok.Value!, "inviteError"));
        var admin = Assert.Single(h.EmployeesOf(id));
        Assert.Null(admin.Email);
        Assert.Null(admin.PhoneNumber);
    }

    // --- «Redaktə et» --------------------------------------------------------------------------

    [Fact]
    public async Task Editing_replaces_the_profile_and_never_touches_the_login()
    {
        using var h = new Harness();
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;
        var adminBefore = Assert.Single(h.EmployeesOf(id));

        var result = await h.Controller.SetProfile(id, new TenantProfileRequest(
            DisplayName: "Yeni Ad MMC", TaxId: "", Industry: "Tikinti", ContactName: "Başqa Şəxs",
            ContactEmail: "yeni@sirket.az", ContactPhone: null));
        Assert.IsType<OkObjectResult>(result);

        var t = h.TenantRow(id);
        Assert.Equal("Yeni Ad MMC", t.DisplayName);
        Assert.Equal("Yeni Ad MMC", t.Name);
        Assert.Null(t.TaxId);
        Assert.Equal("Tikinti", t.Industry);
        Assert.Equal("yeni@sirket.az", t.ContactEmail);
        Assert.Null(t.ContactPhone);

        var adminAfter = Assert.Single(h.EmployeesOf(id));
        Assert.Equal(adminBefore.Email, adminAfter.Email);
        Assert.Equal(adminBefore.PasswordHash, adminAfter.PasswordHash);
    }

    [Fact]
    public async Task A_company_cannot_be_renamed_to_nothing()
    {
        using var h = new Harness();
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;

        Assert.Equal("NameRequired", ErrorOf(await h.Controller.SetProfile(id, new TenantProfileRequest(DisplayName: " "))));
    }

    // --- «Dəvəti göndər» -----------------------------------------------------------------------

    [Fact]
    public async Task Inviting_a_company_built_without_an_owner_claims_its_admin()
    {
        using var h = new Harness(mailConfigured: true);
        var ok = await h.CreateAsync(new CreateTenantRequest(Slug: "qurulur", DisplayName: "Qurulur"));
        var id = (Guid)Prop(ok.Value!, "id")!;
        await h.Controller.SetProfile(id, new TenantProfileRequest(
            DisplayName: "Qurulur", ContactName: "Sahib Bəy", ContactEmail: "sahib@qurulur.az"));

        var result = Assert.IsType<OkObjectResult>(await h.Controller.SendInvite(id));

        // One admin, not two: the account the company was built through is the one handed over.
        var admin = Assert.Single(h.EmployeesOf(id));
        Assert.Equal("sahib@qurulur.az", admin.Email);
        Assert.Equal("Sahib Bəy", admin.FullName);
        Assert.True(admin.MustChangePin);
        Assert.Equal("hashed:" + Prop(result.Value!, "tempPin"), admin.PasswordHash);
        Assert.Equal(true, Prop(result.Value!, "inviteSent"));
        Assert.Single(h.Mail.Sent);
    }

    [Fact]
    public async Task Inviting_again_before_the_first_sign_in_issues_a_fresh_PIN()
    {
        using var h = new Harness();
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;

        var again = Assert.IsType<OkObjectResult>(await h.Controller.SendInvite(id));
        var secondPin = (string)Prop(again.Value!, "tempPin")!;

        // Still one account — the same person, re-credentialed rather than doubled.
        var admin = Assert.Single(h.EmployeesOf(id));
        Assert.Equal("hashed:" + secondPin, admin.PasswordHash);
        Assert.True(admin.MustChangePin);
        Assert.Equal("NotConfigured", Prop(again.Value!, "inviteError"));
    }

    [Fact]
    public async Task An_invitation_already_accepted_is_not_reissued()
    {
        // Re-inviting a person who has set their own PIN would quietly take it away from them.
        using var h = new Harness();
        var ok = await h.CreateAsync(FullForm());
        var id = (Guid)Prop(ok.Value!, "id")!;
        var admin = h.Db.Employees.IgnoreQueryFilters().Single(e => e.TenantId == id);
        admin.MustChangePin = false;
        h.Db.SaveChanges();

        Assert.Equal("InviteAlreadyAccepted", ErrorOf(await h.Controller.SendInvite(id)));
    }

    [Fact]
    public async Task A_passive_company_is_not_invited()
    {
        using var h = new Harness();
        var ok = await h.CreateAsync(FullForm(isActive: false));
        var id = (Guid)Prop(ok.Value!, "id")!;

        Assert.Equal("TenantInactive", ErrorOf(await h.Controller.SendInvite(id)));
    }

    [Fact]
    public async Task A_company_with_no_contact_address_cannot_be_invited()
    {
        using var h = new Harness();
        var ok = await h.CreateAsync(new CreateTenantRequest(Slug: "unvansiz", DisplayName: "Ünvansız"));
        var id = (Guid)Prop(ok.Value!, "id")!;

        Assert.Equal("NoContactEmail", ErrorOf(await h.Controller.SendInvite(id)));
    }

    // --- «Passiv et» / «Geri qaytar» -----------------------------------------------------------

    [Fact]
    public async Task Several_companies_go_passive_at_once_and_come_back()
    {
        using var h = new Harness();
        var a = (Guid)Prop((await h.CreateAsync(FullForm("birinci"))).Value!, "id")!;
        var b = (Guid)Prop((await h.CreateAsync(FullForm("ikinci"))).Value!, "id")!;

        var off = Assert.IsType<OkObjectResult>(await h.Controller.BulkSetActive(new BulkTenantActiveRequest([a, b], false)));
        Assert.Equal(2, ((IEnumerable<Guid>)Prop(off.Value!, "updated")!).Count());
        Assert.False(h.TenantRow(a).IsActive);
        Assert.False(h.TenantRow(b).IsActive);

        Assert.IsType<OkObjectResult>(await h.Controller.BulkSetActive(new BulkTenantActiveRequest([a, b], true)));
        Assert.True(h.TenantRow(a).IsActive);
        Assert.True(h.TenantRow(b).IsActive);

        // Every change is in the operator's trail.
        Assert.Equal(2, h.Db.SuperAdminAuditLogs.Count(l => l.Action == "TenantDisabled"));
        Assert.Equal(2, h.Db.SuperAdminAuditLogs.Count(l => l.Action == "TenantEnabled"));
    }

    [Fact]
    public async Task The_operators_own_company_is_skipped_not_switched_off()
    {
        using var h = new Harness();
        var a = (Guid)Prop((await h.CreateAsync(FullForm("birinci"))).Value!, "id")!;

        var result = Assert.IsType<OkObjectResult>(await h.Controller.BulkSetActive(
            new BulkTenantActiveRequest([a, OperatorTenantId], false)));

        Assert.False(h.TenantRow(a).IsActive);
        Assert.True(h.TenantRow(OperatorTenantId).IsActive);
        Assert.Single((IEnumerable<object>)Prop(result.Value!, "skipped")!);
    }

    [Fact]
    public async Task An_empty_selection_is_refused()
    {
        using var h = new Harness();
        Assert.Equal("NothingSelected", ErrorOf(await h.Controller.BulkSetActive(new BulkTenantActiveRequest([], false))));
    }

    // --- one company's people, branches and scans ----------------------------------------------

    [Fact]
    public async Task The_people_tab_pages_and_searches_one_company_only()
    {
        using var h = new Harness();
        var id = (Guid)Prop((await h.CreateAsync(FullForm())).Value!, "id")!;
        var branch = h.Db.Locations.IgnoreQueryFilters().Single(l => l.TenantId == id);
        for (var i = 0; i < 30; i++)
        {
            h.Db.Employees.Add(new Employee
            {
                TenantId = id, FullName = $"Worker {i:00}", Role = EmployeeRole.Employee, IsActive = i != 0,
                LocationId = branch.Id, PasswordHash = "h",
            });
        }
        h.Db.SaveChanges();

        var page = Assert.IsType<OkObjectResult>(await h.Controller.TenantEmployees(id, pageSize: 10));
        Assert.Equal(30, Prop(page.Value!, "total")); // 29 active staff + the admin
        Assert.Equal(10, ((IEnumerable<object>)Prop(page.Value!, "rows")!).Count());

        var found = Assert.IsType<OkObjectResult>(await h.Controller.TenantEmployees(id, q: "WORKER 1"));
        Assert.Equal(10, Prop(found.Value!, "total")); // Worker 10 … Worker 19

        var inactive = Assert.IsType<OkObjectResult>(await h.Controller.TenantEmployees(id, status: "inactive"));
        Assert.Equal(1, Prop(inactive.Value!, "total"));

        // The operator's own company is not in it.
        Assert.DoesNotContain(((IEnumerable<object>)Prop(page.Value!, "rows")!),
            r => (string?)Prop(r, "fullName") == "Operator Ozu");
    }

    [Fact]
    public async Task The_branches_tab_counts_people_and_reads_the_last_scan()
    {
        using var h = new Harness();
        var id = (Guid)Prop((await h.CreateAsync(FullForm())).Value!, "id")!;
        var branch = h.Db.Locations.IgnoreQueryFilters().Single(l => l.TenantId == id);
        var worker = new Employee
        {
            TenantId = id, FullName = "Skan Edən", Role = EmployeeRole.Employee, IsActive = true,
            LocationId = branch.Id, PasswordHash = "h",
        };
        h.Db.Employees.Add(worker);
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            TenantId = id, EmployeeId = worker.Id, LocationId = branch.Id,
            AttendanceDate = new DateOnly(2026, 11, 30), CheckInAtUtc = new DateTime(2026, 11, 30, 5, 0, 0, DateTimeKind.Utc),
        });
        h.Db.SaveChanges();

        var result = Assert.IsType<OkObjectResult>(await h.Controller.TenantLocations(id));
        var row = Assert.Single((IEnumerable<object>)result.Value!);
        Assert.Equal("Nizami küç. 12", Prop(row, "address"));
        Assert.Equal(2, Prop(row, "employeeCount")); // the admin and the worker
        Assert.Equal("2026-11-30", Prop(row, "lastScanDate"));

        var scans = Assert.IsType<OkObjectResult>(await h.Controller.TenantScans(id));
        var scan = Assert.Single((IEnumerable<object>)scans.Value!);
        Assert.Equal("Skan Edən", Prop(scan, "employeeName"));
        Assert.Equal("Baş ofis", Prop(scan, "locationName"));
    }

    [Fact]
    public async Task The_list_says_which_companies_scanned_today()
    {
        using var h = new Harness();
        var id = (Guid)Prop((await h.CreateAsync(FullForm())).Value!, "id")!;
        var branch = h.Db.Locations.IgnoreQueryFilters().Single(l => l.TenantId == id);
        var admin = h.EmployeesOf(id).Single();
        var baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, baku));
        h.Db.AttendanceRecords.Add(new AttendanceRecord
        {
            TenantId = id, EmployeeId = admin.Id, LocationId = branch.Id,
            AttendanceDate = today, CheckInAtUtc = DateTime.UtcNow,
        });
        h.Db.SaveChanges();

        var list = Assert.IsType<OkObjectResult>(await h.Controller.Tenants());
        var rows = ((IEnumerable<object>)list.Value!).ToList();
        Assert.Equal(true, Prop(rows.Single(r => (Guid)Prop(r, "id")! == id), "scannedToday"));
        Assert.Equal(false, Prop(rows.Single(r => (Guid)Prop(r, "id")! == OperatorTenantId), "scannedToday"));
        Assert.Equal("1234567890", Prop(rows.Single(r => (Guid)Prop(r, "id")! == id), "taxId"));
    }

    [Fact]
    public async Task The_export_is_a_workbook()
    {
        using var h = new Harness();
        var id = (Guid)Prop((await h.CreateAsync(FullForm())).Value!, "id")!;

        var file = Assert.IsType<FileContentResult>(await h.Controller.ExportTenants(id.ToString()));
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.ContentType);
        // A .xlsx is a zip: PK.
        Assert.Equal((byte)'P', file.FileContents[0]);
        Assert.Equal((byte)'K', file.FileContents[1]);
    }

    [Fact]
    public void The_sector_catalogue_is_served_as_is()
    {
        using var h = new Harness();
        var ok = Assert.IsType<OkObjectResult>(h.Controller.Industries());
        Assert.Equal(TenantIndustries.All, ok.Value);
    }
}
