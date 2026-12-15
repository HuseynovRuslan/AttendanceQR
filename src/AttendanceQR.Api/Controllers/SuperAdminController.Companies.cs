using System.Text.RegularExpressions;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using AttendanceQR.Infrastructure.Services.Access;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// The operator console's «Şirkətlər» screens, beyond create / enable / brand: a company's profile (VÖEN,
/// sector, the responsible person), the login invitation that goes to that person, several companies switched
/// off or back on at once, the list as a workbook, and one company's people, branches and recent scans.
///
/// Everything that READS here looks across tenants with IgnoreQueryFilters — the reason this controller is
/// gated on the employee-id allowlist rather than a role. Everything that WRITES gates on ManageTenants and is
/// audited, and anything written into a customer goes through WithTenantAsync.
/// </summary>
public partial class SuperAdminController
{
    /// <summary>VÖEN: exactly ten digits.</summary>
    [GeneratedRegex(@"^\d{10}$")]
    private static partial Regex TaxIdFormat();

    /// <summary>Deliberately loose — one @, a dot after it, no spaces. The mail server is the real judge; this
    /// only catches «admin@» before it becomes somebody's sign-in.</summary>
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailFormat();

    private readonly record struct CompanyProfile(
        string? TaxId, string? Industry, string? ContactName, string? ContactEmail, string? ContactPhone);

    /// <summary>
    /// The profile fields as they will be stored, or the error code of the first one that cannot be: a VÖEN that
    /// is not ten digits, a sector outside the catalogue, an address that is not one, a number too short to be a
    /// phone. Blank is always allowed and means «none».
    /// </summary>
    private static (CompanyProfile Profile, string? Error) ReadProfile(
        string? taxId, string? industry, string? contactName, string? contactEmail, string? contactPhone)
    {
        string? tax = null;
        if (!string.IsNullOrWhiteSpace(taxId))
        {
            tax = new string(taxId.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (!TaxIdFormat().IsMatch(tax))
                return (default, "TaxIdInvalid");
        }

        var sector = TenantIndustries.Resolve(industry, out var sectorKnown);
        if (!sectorKnown)
            return (default, "IndustryInvalid");

        string? email = null;
        if (!string.IsNullOrWhiteSpace(contactEmail))
        {
            // Lowercased: sign-in matches the address exactly, and nobody types an address the same way twice.
            email = contactEmail.Trim().ToLowerInvariant();
            if (!EmailFormat().IsMatch(email))
                return (default, "ContactEmailInvalid");
        }

        string? phone = null;
        if (!string.IsNullOrWhiteSpace(contactPhone))
        {
            phone = PhoneNumbers.Normalize(contactPhone);
            if (phone is null)
                return (default, "ContactPhoneInvalid");
        }

        var name = string.IsNullOrWhiteSpace(contactName) ? null : contactName.Trim();
        return (new CompanyProfile(tax, sector, name, email, phone), null);
    }

    /// <summary>
    /// Mails the login invitation and stamps the company when it went out. Never throws for a failed send: the
    /// answer says why it did not go (NotConfigured | SendFailed | TenantInactive) and the console falls back to
    /// handing the same details over by hand. Not tied to the request's cancellation — the company and its PIN
    /// already exist by now, and a send cut off halfway is worse than one that finishes after the tab closed.
    /// </summary>
    private async Task<(bool Sent, string? Error)> SendInviteMailAsync(Tenant tenant, string personName, string email, string pin)
    {
        if (!tenant.IsActive)
            return (false, "TenantInactive");
        if (_email is null || !_email.IsConfigured)
            return (false, "NotConfigured");

        var mail = TenantInviteMail.Build(tenant.DisplayName, personName, email, pin, _email.LoginUrl);
        var result = await _email.SendAsync(email, mail.Subject, mail.Html, mail.Text, CancellationToken.None);
        if (result != EmailSendResult.Sent)
            return (false, result == EmailSendResult.NotConfigured ? "NotConfigured" : "SendFailed");

        tenant.InviteSentAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
        return (true, null);
    }

    // GET /api/super/industries — the «Fəaliyyət sahəsi» catalogue, so the form never offers a sector the
    // server would refuse.
    [HttpGet("industries")]
    public IActionResult Industries()
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });
        return Ok(TenantIndustries.All);
    }

    // PUT /api/super/tenants/{id}/profile — «Redaktə et»: the name and the profile, replaced as a whole.
    [HttpPut("tenants/{id:guid}/profile")]
    public async Task<IActionResult> SetProfile(Guid id, [FromBody] TenantProfileRequest request)
    {
        if (!await CanAsync(OperatorPermission.ManageTenants, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var ct = HttpContext.RequestAborted;
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = "TenantNotFound" });

        if (string.IsNullOrWhiteSpace(request.DisplayName))
            return BadRequest(new { error = "NameRequired" });

        var (profile, error) = ReadProfile(
            request.TaxId, request.Industry, request.ContactName, request.ContactEmail, request.ContactPhone);
        if (error is not null)
            return BadRequest(new { error });

        tenant.DisplayName = request.DisplayName.Trim();
        tenant.Name = tenant.DisplayName;
        tenant.TaxId = profile.TaxId;
        tenant.Industry = profile.Industry;
        tenant.ContactName = profile.ContactName;
        tenant.ContactEmail = profile.ContactEmail;
        tenant.ContactPhone = profile.ContactPhone;
        await _db.SaveChangesAsync(ct);

        await AuditAsync("TenantProfileChanged", tenant.Id, tenant.Slug,
            $"ad='{tenant.DisplayName}', vöen={tenant.TaxId ?? "—"}, sahə={tenant.Industry ?? "—"}, " +
            $"məsul={tenant.ContactName ?? "—"} <{tenant.ContactEmail ?? "—"}>", ct);

        return Ok(new
        {
            id = tenant.Id,
            displayName = tenant.DisplayName,
            taxId = tenant.TaxId,
            industry = tenant.Industry,
            contactName = tenant.ContactName,
            contactEmail = tenant.ContactEmail,
            contactPhone = tenant.ContactPhone,
        });
    }

    // POST /api/super/tenants/{id}/invite — «Dəvəti göndər»: issue the responsible person a fresh temporary PIN
    // and mail it to the company's contact address.
    //
    // Which account it lands on, in order: the admin who already signs in with that address (only while they
    // have never set their own PIN — re-inviting a person who has would quietly take their PIN away; the
    // «İstifadəçilər» reset is the tool for that); else the company's unclaimed admin (no phone, no e-mail —
    // the one a company is built through), which is claimed rather than doubled; else a new admin.
    [HttpPost("tenants/{id:guid}/invite")]
    public async Task<IActionResult> SendInvite(Guid id)
    {
        if (!await CanAsync(OperatorPermission.ManageTenants, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var ct = HttpContext.RequestAborted;
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = "TenantNotFound" });
        if (!tenant.IsActive)
            return BadRequest(new { error = "TenantInactive" });
        if (string.IsNullOrWhiteSpace(tenant.ContactEmail))
            return BadRequest(new { error = "NoContactEmail" });

        var email = tenant.ContactEmail;
        var pin = PinRules.Generate();
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();

        var outcome = await WithTenantAsync<(string? Error, Employee? Employee, bool Changed)>(tenant.Id, async () =>
        {
            // Inside the customer's scope the query filter does the tenant check: these ask about THIS company.
            var holder = await _db.Employees
                .Where(e => e.Role == EmployeeRole.Admin && e.IsActive && e.Email == email)
                .OrderBy(e => e.CreatedAtUtc)
                .FirstOrDefaultAsync(ct);
            if (holder is not null)
            {
                if (!holder.MustChangePin)
                    return (Error: "InviteAlreadyAccepted", Employee: (Employee?)null, Changed: false);
                holder.PasswordHash = _passwordHasher.Hash(pin);
                holder.MustChangePin = true;
                // The previous temporary PIN is what this replaces — any session opened with it goes too.
                holder.TokenVersion++;
                holder.ActivatedAtUtc ??= DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                // ...and the locks its guessing left behind (SEC-006): the new PIN must work at once.
                if (_lockout is not null)
                    LoginLockout.Forget(_lockout, holder);
                return (Error: (string?)null, Employee: holder, Changed: false);
            }

            // The address belongs to somebody here who is not an admin — making a second account on it would
            // leave sign-in unable to tell them apart.
            if (await _db.Employees.AnyAsync(e => e.Email == email, ct))
                return (Error: "EmailAlreadyExists", Employee: (Employee?)null, Changed: false);

            var phoneFree = tenant.ContactPhone is { } cp && !await _db.Employees.AnyAsync(e => e.PhoneNumber == cp, ct);
            var name = tenant.ContactName ?? "Admin";

            var unclaimed = await _db.Employees
                .Where(e => e.Role == EmployeeRole.Admin && e.IsActive && e.PhoneNumber == null && e.Email == null)
                .OrderBy(e => e.CreatedAtUtc)
                .FirstOrDefaultAsync(ct);
            if (unclaimed is not null)
            {
                unclaimed.FullName = name;
                unclaimed.Email = email;
                if (phoneFree) unclaimed.PhoneNumber = tenant.ContactPhone;
                unclaimed.PasswordHash = _passwordHasher.Hash(pin);
                unclaimed.MustChangePin = true;
                unclaimed.TokenVersion++;
                RoleChangeAudit.Add(_db, User, ip, tenant.Id, unclaimed.Id,
                    RoleChangeAudit.Actions.Claimed, fromRole: EmployeeRole.Admin, fromBranches: [],
                    toRole: EmployeeRole.Admin, toBranches: [], RoleChangeAudit.Via.OperatorTenantAdmin);
                await _db.SaveChangesAsync(ct);
                return (Error: (string?)null, Employee: unclaimed, Changed: true);
            }

            var location = await _db.Locations
                .Where(l => l.IsActive)
                .OrderBy(l => l.Name == "Baş ofis" ? 0 : 1)
                .ThenBy(l => l.Name)
                .FirstOrDefaultAsync(ct);
            if (location is null)
                return (Error: "NoLocation", Employee: (Employee?)null, Changed: false);

            var admin = new Employee
            {
                FullName = name,
                Email = email,
                PhoneNumber = phoneFree ? tenant.ContactPhone : null,
                Role = EmployeeRole.Admin,
                LocationId = location.Id,
                PasswordHash = _passwordHasher.Hash(pin),
                IsActive = true,
                ActivatedAtUtc = DateTime.UtcNow,
                MustChangePin = true,
            };
            _db.Employees.Add(admin);
            RoleChangeAudit.Add(_db, User, ip, tenant.Id, admin.Id,
                RoleChangeAudit.Actions.Created, fromRole: null, fromBranches: [], toRole: EmployeeRole.Admin,
                toBranches: [], RoleChangeAudit.Via.OperatorTenantAdmin);
            await _db.SaveChangesAsync(ct);
            return (Error: (string?)null, Employee: admin, Changed: true);
        });

        if (outcome.Error is { } refused)
            return refused == "NoLocation" ? Conflict(new { error = refused }) : BadRequest(new { error = refused });

        var invitee = outcome.Employee!;
        if (outcome.Changed)
            await AccessSeeder.ReconcileAfterWriteAsync(_db, tenant.Id, _logger, ct);

        var (sent, mailError) = await SendInviteMailAsync(tenant, invitee.FullName, email, pin);
        await AuditAsync(sent ? "TenantInviteSent" : "TenantInviteIssued", tenant.Id, tenant.Slug,
            sent ? email : $"{email} — e-poçt göndərilmədi ({mailError})", ct);

        return Ok(new
        {
            adminId = invitee.Id,
            fullName = invitee.FullName,
            email,
            // Shown once, like every temporary PIN on this surface — and needed when the mail did not go.
            tempPin = pin,
            inviteSent = sent,
            inviteError = mailError,
        });
    }

    // POST /api/super/tenants/bulk-active — «Passiv et» on a selection, and «Geri qaytar» to undo it. One
    // company that cannot change (it is the operator's own, or it is gone) does not stop the others; it is
    // named in `skipped` with the reason.
    [HttpPost("tenants/bulk-active")]
    public async Task<IActionResult> BulkSetActive([FromBody] BulkTenantActiveRequest request)
    {
        if (!await CanAsync(OperatorPermission.ManageTenants, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Forbidden" });

        var ct = HttpContext.RequestAborted;
        var ids = (request.Ids ?? []).Distinct().ToList();
        if (ids.Count == 0)
            return BadRequest(new { error = "NothingSelected" });
        if (ids.Count > 500)
            return BadRequest(new { error = "TooMany" });

        var tenants = await _db.Tenants.Where(t => ids.Contains(t.Id)).ToListAsync(ct);
        var changed = new List<Tenant>();
        var skipped = new List<object>();

        foreach (var id in ids)
        {
            var tenant = tenants.FirstOrDefault(t => t.Id == id);
            if (tenant is null)
            {
                skipped.Add(new { id, error = "TenantNotFound" });
                continue;
            }
            // Locking the operator out of their own company would take the super-admin panel with it.
            if (!request.IsActive && tenant.Id == _tenant.TenantId)
            {
                skipped.Add(new { id, error = "CannotDisableOwnTenant" });
                continue;
            }
            if (tenant.IsActive == request.IsActive)
                continue;
            tenant.IsActive = request.IsActive;
            changed.Add(tenant);
        }

        await _db.SaveChangesAsync(ct);
        foreach (var tenant in changed)
            await AuditAsync(request.IsActive ? "TenantEnabled" : "TenantDisabled", tenant.Id, tenant.Slug,
                "toplu əməliyyat", ct);

        return Ok(new
        {
            isActive = request.IsActive,
            updated = changed.Select(t => t.Id),
            skipped,
        });
    }

    // GET /api/super/tenants/export?ids=a,b — the companies list as .xlsx. No ids = every company.
    [HttpGet("tenants/export")]
    public async Task<IActionResult> ExportTenants([FromQuery] string? ids = null)
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var ct = HttpContext.RequestAborted;
        var wanted = (ids ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => Guid.TryParse(x, out var g) ? g : (Guid?)null)
            .Where(g => g.HasValue)
            .Select(g => g!.Value)
            .ToHashSet();

        var tenantsQuery = _db.Tenants.AsQueryable();
        if (wanted.Count > 0)
            tenantsQuery = tenantsQuery.Where(t => wanted.Contains(t.Id));
        var tenants = await tenantsQuery.OrderBy(t => t.CreatedAtUtc).ToListAsync(ct);
        var tenantIds = tenants.Select(t => t.Id).ToList();

        var employeeCounts = await _db.Employees.IgnoreQueryFilters()
            .Where(e => e.IsActive && tenantIds.Contains(e.TenantId))
            .GroupBy(e => e.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);
        var locationCounts = await _db.Locations.IgnoreQueryFilters()
            .Where(l => tenantIds.Contains(l.TenantId))
            .GroupBy(l => l.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);
        var lastScan = await _db.AttendanceRecords.IgnoreQueryFilters()
            .Where(r => tenantIds.Contains(r.TenantId))
            .GroupBy(r => r.TenantId)
            .Select(g => new { TenantId = g.Key, Last = g.Max(x => x.AttendanceDate) })
            .ToDictionaryAsync(x => x.TenantId, x => x.Last, ct);

        var tz = TimeZoneInfo.FindSystemTimeZoneById(_appOptions.TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));

        // Tax id, contact and plan are the platform's own business (ViewBusiness) — blank in the sheet for «Qrup
        // rəhbəri», as on the screen (audit P2-14).
        var business = await CanAsync(OperatorPermission.ViewBusiness, ct);
        var bytes = TenantListSheet.Build(
            tenants.Select(t => new TenantListSheet.Row(
                t.DisplayName, $"{t.Slug}.qrlog.az",
                business ? t.TaxId : null, business ? t.Industry : null, business ? t.ContactName : null,
                business ? t.ContactEmail : null, business ? t.ContactPhone : null,
                employeeCounts.GetValueOrDefault(t.Id, 0), locationCounts.GetValueOrDefault(t.Id, 0),
                lastScan.TryGetValue(t.Id, out var d) ? d.ToString("yyyy-MM-dd") : null,
                t.IsActive, t.CreatedAtUtc, business ? t.Plan : null)).ToList(),
            isSelection: wanted.Count > 0, today);

        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"sirketler_{today:yyyy-MM-dd}.xlsx");
    }

    // GET /api/super/tenants/{id}/employees?q=&status=active|inactive|all&page=1&pageSize=25 — the «İşçilər»
    // tab. Paged on the server: the largest company has close to a thousand people.
    [HttpGet("tenants/{id:guid}/employees")]
    public async Task<IActionResult> TenantEmployees(
        Guid id, [FromQuery] string? q = null, [FromQuery] string? status = "active",
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var ct = HttpContext.RequestAborted;
        if (!await _db.Tenants.AnyAsync(t => t.Id == id, ct))
            return NotFound(new { error = "TenantNotFound" });

        var query = _db.Employees.IgnoreQueryFilters().Where(e => e.TenantId == id);
        query = (status ?? "active").ToLowerInvariant() switch
        {
            "inactive" => query.Where(e => !e.IsActive),
            "all" => query,
            _ => query.Where(e => e.IsActive),
        };
        if (!string.IsNullOrWhiteSpace(q))
        {
            var needle = q.Trim().ToLower();
            var digits = new string(needle.Where(char.IsDigit).ToArray());
            query = query.Where(e =>
                e.FullName.ToLower().Contains(needle)
                || (e.Email != null && e.Email.ToLower().Contains(needle))
                || (digits.Length >= 3 && e.PhoneNumber != null && e.PhoneNumber.Contains(digits)));
        }

        var total = await query.CountAsync(ct);
        var size = Math.Clamp(pageSize, 1, 100);
        var current = Math.Max(1, page);

        var rows = await query
            .OrderBy(e => e.FullName)
            .Skip((current - 1) * size)
            .Take(size)
            .Select(e => new
            {
                e.Id, e.FullName, e.Position, e.PhoneNumber, e.Email, e.Role, e.IsActive,
                e.LocationId, e.LastActiveAtUtc, e.CreatedAtUtc,
            })
            .ToListAsync(ct);

        var locationIds = rows.Select(r => r.LocationId).Distinct().ToList();
        var locationNames = await _db.Locations.IgnoreQueryFilters()
            .Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        return Ok(new
        {
            total,
            page = current,
            pageSize = size,
            rows = rows.Select(e => new
            {
                id = e.Id,
                fullName = e.FullName,
                position = e.Position,
                phone = e.PhoneNumber,
                email = e.Email,
                role = e.Role.ToString(),
                isActive = e.IsActive,
                locationName = locationNames.GetValueOrDefault(e.LocationId),
                lastActiveAtUtc = e.LastActiveAtUtc,
                createdAtUtc = e.CreatedAtUtc,
            }),
        });
    }

    // GET /api/super/tenants/{id}/locations — the «Filiallar» tab: every branch, with its people and its last scan.
    [HttpGet("tenants/{id:guid}/locations")]
    public async Task<IActionResult> TenantLocations(Guid id)
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var ct = HttpContext.RequestAborted;
        if (!await _db.Tenants.AnyAsync(t => t.Id == id, ct))
            return NotFound(new { error = "TenantNotFound" });

        var locations = await _db.Locations.IgnoreQueryFilters()
            .Where(l => l.TenantId == id)
            .OrderBy(l => l.Name)
            .Select(l => new
            {
                l.Id, l.Name, l.Address, l.IsActive, l.Latitude, l.Longitude, l.RadiusMeters, l.QrlessCheckIn,
            })
            .ToListAsync(ct);

        var staff = await _db.Employees.IgnoreQueryFilters()
            .Where(e => e.TenantId == id && e.IsActive)
            .GroupBy(e => e.LocationId)
            .Select(g => new { LocationId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LocationId, x => x.Count, ct);
        var lastScan = await _db.AttendanceRecords.IgnoreQueryFilters()
            .Where(r => r.TenantId == id)
            .GroupBy(r => r.LocationId)
            .Select(g => new { LocationId = g.Key, Last = g.Max(x => x.AttendanceDate) })
            .ToDictionaryAsync(x => x.LocationId, x => x.Last, ct);

        return Ok(locations.Select(l => new
        {
            id = l.Id,
            name = l.Name,
            address = l.Address,
            isActive = l.IsActive,
            latitude = l.Latitude,
            longitude = l.Longitude,
            radiusMeters = l.RadiusMeters,
            qrlessCheckIn = l.QrlessCheckIn,
            employeeCount = staff.GetValueOrDefault(l.Id, 0),
            lastScanDate = lastScan.TryGetValue(l.Id, out var d) ? d.ToString("yyyy-MM-dd") : null,
        }));
    }

    // GET /api/super/tenants/{id}/scans?take=100 — «Bütün skanlara bax»: the company's latest check-ins.
    [HttpGet("tenants/{id:guid}/scans")]
    public async Task<IActionResult> TenantScans(Guid id, [FromQuery] int take = 100)
    {
        if (!IsSuperAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotSuperAdmin" });

        var ct = HttpContext.RequestAborted;
        if (!await _db.Tenants.AnyAsync(t => t.Id == id, ct))
            return NotFound(new { error = "TenantNotFound" });

        var records = await _db.AttendanceRecords.IgnoreQueryFilters()
            .Where(r => r.TenantId == id && r.CheckInAtUtc != null)
            .OrderByDescending(r => r.CheckInAtUtc)
            .Take(Math.Clamp(take, 1, 500))
            .Select(r => new
            {
                r.Id, r.EmployeeId, r.LocationId, r.AttendanceDate, r.CheckInAtUtc, r.CheckOutAtUtc, r.FaceMatchStatus,
            })
            .ToListAsync(ct);

        var people = records.Select(r => r.EmployeeId).Distinct().ToList();
        var names = await _db.Employees.IgnoreQueryFilters()
            .Where(e => people.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        var places = records.Select(r => r.LocationId).Distinct().ToList();
        var locations = await _db.Locations.IgnoreQueryFilters()
            .Where(l => places.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        return Ok(records.Select(r => new
        {
            id = r.Id,
            employeeName = names.GetValueOrDefault(r.EmployeeId, "—"),
            locationName = locations.GetValueOrDefault(r.LocationId, "—"),
            date = r.AttendanceDate.ToString("yyyy-MM-dd"),
            checkInAtUtc = r.CheckInAtUtc,
            checkOutAtUtc = r.CheckOutAtUtc,
            faceMatchStatus = r.FaceMatchStatus.ToString(),
        }));
    }
}
