using System.Security.Cryptography;
using AttendanceQR.Api.Approvals;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using ClosedXML.Excel;
using AttendanceQR.Infrastructure.Services.Access;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/employees")]
public class AdminController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly InvitationOptions _invitationOptions;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ILoginLockoutStore _lockout;
    private readonly string[] _hiddenEmails;
    // Platform operators, by employee id. They usually live inside a tenant as ordinary-looking rows,
    // so a tenant admin can see them — but must never be able to take their credentials.
    private readonly Guid[] _operatorIds;
    private readonly IPhotoStorageService _photoStorage;
    private readonly ILogger<AdminController> _logger;

    // The approval flow's deployment switch. Null (the tests that build this controller by hand) reads as off.
    private readonly ApprovalOptions? _approvals;

    public AdminController(
        AppDbContext db,
        IOptions<InvitationOptions> invitationOptions,
        IPasswordHasher passwordHasher,
        ILoginLockoutStore lockout,
        AppOptions appOptions,
        IPhotoStorageService photoStorage,
        ILogger<AdminController> logger,
        ApprovalOptions? approvals = null)
    {
        _approvals = approvals;
        _db = db;
        _invitationOptions = invitationOptions.Value;
        _passwordHasher = passwordHasher;
        _lockout = lockout;
        _hiddenEmails = appOptions.HiddenEmailList();
        _operatorIds = appOptions.SuperAdminIdList();
        _photoStorage = photoStorage;
        _logger = logger;
    }


    /// <summary>
    /// The roster, narrowed in SQL rather than in the browser.
    ///
    /// Every filter the Employees screen offers is applied here, so one page of twenty-five people
    /// costs one page of twenty-five rows. It used to cost the whole company: the list loaded every
    /// employee WITH their device bindings, plus all locations, all schedules, all managed-location
    /// rows and every push subscription, and the browser did the searching and paging afterwards. On
    /// production (2026-10-01) that path had read 227 million rows out of a 1,081-row table.
    /// </summary>
    internal IQueryable<Employee> FilteredEmployees(
        string? search, string? status, Guid? locationId, string? role, bool showLeft)
    {
        // AsNoTracking: nothing here is written back, and the change tracker on nine hundred entities
        // is pure cost.
        var q = _db.Employees.AsNoTracking()
            // Admins/managers ARE shown (so they can be managed), EXCEPT the system/root accounts in
            // AppOptions.HiddenEmails — they are operators, not staff.
            .Where(e => e.Email == null || !_hiddenEmails.Contains(e.Email.ToLower()));

        // «İşdən çıxanlar» is a separate list, not a filter on the main one.
        q = showLeft ? q.Where(e => !e.IsActive) : q.Where(e => e.IsActive);

        if (locationId is Guid loc)
            q = q.Where(e => e.LocationId == loc);

        if (!string.IsNullOrWhiteSpace(role) && Enum.TryParse<EmployeeRole>(role, out var parsedRole))
            q = q.Where(e => e.Role == parsedRole);

        // These five must mean exactly what the same five words mean on screen, or a count and the
        // list under it stop agreeing. See StatusSel in EmployeesPage.tsx.
        q = status switch
        {
            // Signed in and chose their own PIN.
            "activated" => q.Where(e => e.ActivatedAtUtc != null && !e.MustChangePin),
            // The invite was never accepted.
            "pending" => q.Where(e => e.ActivatedAtUtc == null),
            // Never got going: no invite accepted, OR still holding the PIN an admin generated.
            "notstarted" => q.Where(e => e.ActivatedAtUtc == null || e.MustChangePin),
            // A device counts only while its session is the current one (PushSessionBinding) — a revoked
            // session's row reaches nobody, so it must not read as «push açıq».
            "nopush" => q.Where(e => !_db.PushSubscriptions.Any(p => p.EmployeeId == e.Id
                && (p.TokenVersion == e.TokenVersion || p.TokenVersion < 0))),
            "nodevice" => q.Where(e => !_db.DeviceBindings.Any(d => d.EmployeeId == e.Id && d.IsActive)),
            _ => q,
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            // Same four fields the browser used to search: name, phone, job title and the id prefix
            // the list prints.
            // Azerbaijani-safe on both sides, by one rule (SearchText): lowering the text here and the name in
            // Postgres disagreed about «İ», and «İsmayılov» found nobody.
            var s = SearchText.Fold(search.Trim());
            q = q.Where(e =>
                SearchText.Fold(e.FullName).Contains(s)
                || (e.PhoneNumber != null && e.PhoneNumber.Contains(s))
                || (e.Position != null && SearchText.Fold(e.Position).Contains(s))
                || e.Id.ToString().Contains(s));
        }

        return q;
    }

    /// <summary>
    /// Ordered the way an Azerbaijani reader expects, IN THE DATABASE.
    ///
    /// This is not a detail. Postgres' default collation sorts «Ə», «İ» and «Ç» after «Z», so an
    /// alphabetical roster would put a third of Azerbaijani surnames in a block at the end. The
    /// browser used to avoid that with localeCompare('az'); moving the ordering server-side means the
    /// database has to be told the same thing. Id breaks ties so paging is deterministic.
    /// </summary>
    internal IOrderedQueryable<Employee> ByName(IQueryable<Employee> q) =>
        // COLLATE is a relational function and the test suite runs on EF Core InMemory, which cannot
        // translate it. The provider check is only about that: on Postgres the sort happens in the
        // database with the right collation, and the in-memory fallback keeps the same two sort keys
        // so paging stays deterministic there too.
        _db.Database.IsRelational()
            ? q.OrderBy(e => EF.Functions.Collate(e.FullName, AzCollation)).ThenBy(e => e.Id)
            : q.OrderBy(e => e.FullName).ThenBy(e => e.Id);

    /// <summary>
    /// The ICU collation Postgres ships for Azerbaijani. NOT <c>az-AZ-x-icu</c>, which does not exist.
    /// </summary>
    internal const string AzCollation = "az-Latn-AZ-x-icu";

    [Permission(AccessPermissions.EmployeesView, AtCompany = true)]
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] Guid? locationId = null,
        [FromQuery] string? role = null,
        [FromQuery] bool showLeft = false)
    {
        var ct = HttpContext.RequestAborted;
        page = page < 1 ? 1 : page;
        pageSize = pageSize is < 1 or > 200 ? 25 : pageSize;

        var filtered = FilteredEmployees(search, status, locationId, role, showLeft);
        var total = await filtered.CountAsync(ct);

        // Device and push facts come back as SCALARS computed per row, not as loaded collections. The
        // old `.Include(e => e.DeviceBindings)` pulled every binding an employee had ever had — the
        // list only ever showed the newest one and a count.
        var page_ = await ByName(filtered)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(e => new
            {
                e.Id,
                e.FullName,
                e.FatherName,
                e.Position,
                e.PaperEmployer,
                e.PaperSite,
                e.BirthYear,
                e.BirthDate,
                e.WorkStart,
                e.WorkEnd,
                e.ScheduleId,
                e.WorkCycleDays,
                e.WorkCycleOnDays,
                e.CanFieldCheckIn,
                e.CanShareDevice,
                e.PanelOnly,
                e.Role,
                e.PhoneNumber,
                e.LocationId,
                e.IsActive,
                Activated = e.ActivatedAtUtc != null,
                e.MustChangePin,
                e.LastActiveAtUtc,
                PushEnabled = _db.PushSubscriptions.Any(p => p.EmployeeId == e.Id
                    && (p.TokenVersion == e.TokenVersion || p.TokenVersion < 0)),
                DeviceCount = _db.DeviceBindings.Count(d => d.EmployeeId == e.Id && d.IsActive),
                Newest = _db.DeviceBindings
                    .Where(d => d.EmployeeId == e.Id && d.IsActive)
                    .OrderByDescending(d => d.LastSeenAtUtc)
                    .Select(d => new { d.DeviceLabel, d.BoundAtUtc })
                    .FirstOrDefault(),
                ManagedIds = e.Role == EmployeeRole.Manager
                    ? _db.ManagedLocations.Where(m => m.EmployeeId == e.Id).Select(m => m.LocationId).ToList()
                    : new List<Guid>(),
            })
            .ToListAsync(ct);

        // Two tiny lookup tables, read once for the page rather than joined per row. Locations is
        // eighty rows and Schedules is a handful; the thing that mattered was never these.
        var locationNames = await _db.Locations.AsNoTracking()
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var scheduleNames = await _db.Schedules.AsNoTracking()
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var items = page_.Select(e => new
        {
            id = e.Id,
            fullName = e.FullName,
            fatherName = e.FatherName,
            position = e.Position,
            paperEmployer = e.PaperEmployer,
            paperSite = e.PaperSite,
            birthYear = e.BirthYear,
            birthDate = e.BirthDate,
            workStart = e.WorkStart?.ToString("HH:mm"),
            workEnd = e.WorkEnd?.ToString("HH:mm"),
            scheduleId = e.ScheduleId,
            scheduleName = e.ScheduleId is Guid sid ? scheduleNames.GetValueOrDefault(sid) : null,
            workCycleDays = e.WorkCycleDays,
            workCycleOnDays = e.WorkCycleOnDays,
            canFieldCheckIn = e.CanFieldCheckIn,
            canShareDevice = e.CanShareDevice,
            panelOnly = e.PanelOnly,
            role = e.Role.ToString(),
            phoneNumber = e.PhoneNumber,
            locationId = e.LocationId,
            locationName = locationNames.GetValueOrDefault(e.LocationId),
            managedLocationIds = e.ManagedIds,
            managedLocationNames = e.ManagedIds.Select(id => locationNames.GetValueOrDefault(id, "")).ToList(),
            isActive = e.IsActive,
            activated = e.Activated,
            mustChangePin = e.MustChangePin,
            lastActiveAtUtc = e.LastActiveAtUtc,
            pushEnabled = e.PushEnabled,
            hasDevice = e.Newest != null,
            deviceLabel = e.Newest?.DeviceLabel,
            boundAtUtc = e.Newest?.BoundAtUtc,
            deviceCount = e.DeviceCount,
        }).ToList();

        return Ok(new { items, total, page, pageSize });
    }

    /// <summary>
    /// ONE employee, in full — what the edit form and the profile screen read.
    ///
    /// It exists because both of them used to fetch the entire roster and pick one row out of it in
    /// the browser. The shape is deliberately the OLD list row, every field included: the edit form
    /// round-trips most of them, and <c>EmployeeUpdateRequest</c> null-defaults everything it is not
    /// handed — a form fed from a trimmed list DTO would blank whatever the trim left out.
    /// </summary>
    [Permission(AccessPermissions.EmployeesView, AtCompany = true)]
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Detail(Guid id)
    {
        var ct = HttpContext.RequestAborted;

        var e = await _db.Employees.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new
            {
                Employee = x,
                PushEnabled = _db.PushSubscriptions.Any(p => p.EmployeeId == x.Id
                    && (p.TokenVersion == x.TokenVersion || p.TokenVersion < 0)),
                DeviceCount = _db.DeviceBindings.Count(d => d.EmployeeId == x.Id && d.IsActive),
                Newest = _db.DeviceBindings
                    .Where(d => d.EmployeeId == x.Id && d.IsActive)
                    .OrderByDescending(d => d.LastSeenAtUtc)
                    .Select(d => new { d.DeviceLabel, d.BoundAtUtc })
                    .FirstOrDefault(),
                ManagedIds = x.Role == EmployeeRole.Manager
                    ? _db.ManagedLocations.Where(m => m.EmployeeId == x.Id).Select(m => m.LocationId).ToList()
                    : new List<Guid>(),
            })
            .FirstOrDefaultAsync(ct);

        // The tenant query filter has already done the scoping: a row belonging to another company
        // simply is not here, and says so as "not found" rather than as a refusal.
        if (e is null)
            return NotFound(new { error = "EmployeeNotFound" });

        var locationNames = await _db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var scheduleName = e.Employee.ScheduleId is Guid sid
            ? await _db.Schedules.AsNoTracking().Where(s => s.Id == sid).Select(s => s.Name).FirstOrDefaultAsync(ct)
            : null;

        var x = e.Employee;
        // Who switched the account off (or back on), and when — the card says it, so «who deactivated me?» is
        // answered where it is asked. Null for every switch before 04.12.2026: none was recorded.
        var activationChange = await ActivationAudit.LastChangeAsync(_db, x.Id, ct);
        return Ok(new
        {
            id = x.Id,
            fullName = x.FullName,
            firstName = x.FirstName,
            lastName = x.LastName,
            fatherName = x.FatherName,
            position = x.Position,
            paperEmployer = x.PaperEmployer,
            paperSite = x.PaperSite,
            birthYear = x.BirthYear,
            birthDate = x.BirthDate,
            workStart = x.WorkStart?.ToString("HH:mm"),
            workEnd = x.WorkEnd?.ToString("HH:mm"),
            scheduleId = x.ScheduleId,
            scheduleName,
            workCycleDays = x.WorkCycleDays,
            workCycleOnDays = x.WorkCycleOnDays,
            workCycleAnchor = x.WorkCycleAnchor,
            monthlySalary = x.MonthlySalary,
            hireDate = x.HireDate,
            terminationDate = x.TerminationDate,
            photoExempt = x.PhotoExempt,
            canFieldCheckIn = x.CanFieldCheckIn,
            qrlessCheckInOverride = x.QrlessCheckInOverride,
            requireGeofenceOverride = x.RequireGeofenceOverride,
            canShareDevice = x.CanShareDevice,
            consentAcceptedAtUtc = x.ConsentAcceptedAtUtc,
            email = x.Email,
            role = x.Role.ToString(),
            phoneNumber = x.PhoneNumber,
            locationId = x.LocationId,
            locationName = locationNames.GetValueOrDefault(x.LocationId),
            managedLocationIds = e.ManagedIds,
            managedLocationNames = e.ManagedIds.Select(lid => locationNames.GetValueOrDefault(lid, "")).ToList(),
            isActive = x.IsActive,
            activationChange,
            activated = x.ActivatedAtUtc != null,
            mustChangePin = x.MustChangePin,
            lastActiveAtUtc = x.LastActiveAtUtc,
            pushEnabled = e.PushEnabled,
            hasDevice = e.Newest != null,
            deviceLabel = e.Newest?.DeviceLabel,
            boundAtUtc = e.Newest?.BoundAtUtc,
            deviceCount = e.DeviceCount,
            createdAtUtc = x.CreatedAtUtc,
        });
    }

    /// <summary>
    /// The numbers above the list — counted in the database, over the WHOLE company.
    ///
    /// They have to be, now that the list is paged: the metric cards and the «Diqqət tələb edir»
    /// tiles answer «how many people here have not started yet», and a page of twenty-five cannot
    /// answer that.
    ///
    /// Only <paramref name="locationId"/> narrows them, and every count is over ACTIVE staff —
    /// because that is exactly what the browser computed before. Search, role and «İşdən çıxanlar»
    /// never touched these figures (a search box that moved the headline counts would just be
    /// repeating «N nəticə» underneath), and `status` must not: the tiles ARE the status filter, so a
    /// tile that recounted itself after being pressed would only ever read its own number back.
    /// </summary>
    [Permission(AccessPermissions.EmployeesView, AtCompany = true)]
    [HttpGet("stats")]
    public async Task<IActionResult> Stats([FromQuery] Guid? locationId = null)
    {
        var ct = HttpContext.RequestAborted;
        var q = FilteredEmployees(null, null, locationId, null, showLeft: false);

        // Five counts, one round trip each, and not one of them brings a row back to the application.
        var total = await q.CountAsync(ct);
        var activated = await q.CountAsync(e => e.ActivatedAtUtc != null && !e.MustChangePin, ct);
        // «Bildiriş çatmır» counts only people who have actually started: somebody who has never
        // opened the app has no push subscription for a reason that is not about notifications, and
        // counting them would hide how well the reachable ones are covered.
        var noPush = await q.CountAsync(
            e => e.ActivatedAtUtc != null && !_db.PushSubscriptions.Any(p => p.EmployeeId == e.Id
                && (p.TokenVersion == e.TokenVersion || p.TokenVersion < 0)), ct);
        var noDevice = await q.CountAsync(
            e => !_db.DeviceBindings.Any(d => d.EmployeeId == e.Id && d.IsActive), ct);
        // «İşdən çıxanlar» is counted company-wide and whichever list is on screen, because the button
        // that opens it carries the number.
        var left = await _db.Employees.AsNoTracking()
            .Where(e => e.Email == null || !_hiddenEmails.Contains(e.Email.ToLower()))
            .CountAsync(e => !e.IsActive, ct);

        return Ok(new
        {
            total,
            activated,
            notStarted = total - activated,
            noPush,
            noDevice,
            leftCount = left,
        });
    }

    /// <summary>
    /// Every employee the current filters match — ids and the handful of flags a bulk action decides
    /// from, and nothing else.
    ///
    /// This is what keeps «apply to everyone matching this filter» meaning what it says once the list
    /// is paged. Without it, «Hamısını seç» would quietly mean «these twenty-five», and a permission
    /// granted to a branch of forty would reach the first page of it. Nine hundred rows of five small
    /// fields is a payload the browser can hold; nine hundred full employees was not.
    /// </summary>
    [Permission(AccessPermissions.EmployeesView, AtCompany = true)]
    [HttpGet("selection")]
    public async Task<IActionResult> Selection(
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] Guid? locationId = null,
        [FromQuery] string? role = null,
        [FromQuery] bool showLeft = false)
    {
        var rows = await ByName(FilteredEmployees(search, status, locationId, role, showLeft))
            .Select(e => new
            {
                id = e.Id,
                fullName = e.FullName,
                // The announcements screen picks its audience from this list, so it needs the branch
                // beside the name — two people called Ramin at two sites are otherwise the same row.
                locationName = _db.Locations.Where(l => l.Id == e.LocationId).Select(l => l.Name).FirstOrDefault(),
                isActive = e.IsActive,
                activated = e.ActivatedAtUtc != null,
                mustChangePin = e.MustChangePin,
                canShareDevice = e.CanShareDevice,
                canFieldCheckIn = e.CanFieldCheckIn,
            })
            .ToListAsync(HttpContext.RequestAborted);

        return Ok(rows);
    }


    // Photo audit: clear ONE employee's reference selfie so their next check-in re-seeds it with the
    // correct face. Needed because the reference is auto-seeded from the first check-in photo — if
    // that first scan was an admin's (their face), the reference is wrong.
    //
    // The cleared picture is deleted too. It used to be overwritten in place by the next seed; every
    // reference is an object of its own now (SEC-020, ReferencePhoto), so nothing would ever replace it,
    // and a face nobody uses must not stay in the bucket — the account-deletion page promises it goes.
    //
    // On the record (owner's decision of 07.12.2026): the admin gives a reason, and the reset writes an audit row in
    // the same save as the clear — who, whose, when, why, and how the picture's deletion went (ReferencePhotoAudit).
    // The deletion is after the commit and never undoes the reset; one that fails is retried nightly (PhotoCleanupJob).
    [Permission(AccessPermissions.EmployeesReferencePhoto)]
    [HttpPost("{id:guid}/reset-reference-photo")]
    public async Task<IActionResult> ResetReferencePhoto(Guid id, [FromBody] ReferenceResetRequest? request)
    {
        if (ReferenceResetReasonRefusal(request?.Reason, out var why) is { } refusal)
            return refusal;

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id, HttpContext.RequestAborted);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });

        var cleared = employee.ReferencePhotoKey;
        var hadReference = !string.IsNullOrEmpty(cleared) || employee.ReferencePhotoTakenAtUtc is not null;
        AuditLog row;
        if (_db.Database.IsRelational())
        {
            // The clear is conditional on the picture read above, and shares one transaction with its row. If the
            // reference changed in between — another admin's reset and a re-seed from the next check-in — nothing is
            // cleared and nothing is recorded: the row must name the picture that was cleared, and a picture the person
            // just got must not be cut loose with no row naming it (it would never be deleted).
            var ct = HttpContext.RequestAborted;
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var changed = await _db.Employees
                .Where(e => e.Id == id && e.ReferencePhotoKey == cleared)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.ReferencePhotoKey, (string?)null)
                    .SetProperty(e => e.ReferencePhotoTakenAtUtc, (DateTime?)null), ct);
            if (changed == 0)
                return Conflict(new { error = "ReferenceChanged" });
            row = ReferencePhotoAudit.Add(_db, User, ClientIp(), employee.TenantId, employee.Id, cleared, hadReference, why,
                ReferencePhotoAudit.Via.AdminReset, ReferencePhotoAudit.Actions.Reset, batch: null, count: 1);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            // The in-memory store used by unit tests has no statements and no transactions; there one save carries both.
            employee.ReferencePhotoKey = null;
            employee.ReferencePhotoTakenAtUtc = null;
            row = ReferencePhotoAudit.Add(_db, User, ClientIp(), employee.TenantId, employee.Id, cleared, hadReference, why,
                ReferencePhotoAudit.Via.AdminReset, ReferencePhotoAudit.Actions.Reset, batch: null, count: 1);
            await _db.SaveChangesAsync(HttpContext.RequestAborted);
        }
        await ReferencePhotoAudit.DeleteClearedAsync(_db, _photoStorage, [row], _logger, DateTime.UtcNow);
        return Ok(new { id = employee.Id });
    }

    // GET /api/admin/employees/reference-photos/summary — how many people a «reset everyone» would touch: the number the
    // admin is shown, types back, and sends with the reset (ResetAllReferencePhotos refuses a stale one).
    [Permission(AccessPermissions.EmployeesReferencePhoto, AtCompany = true)]
    [HttpGet("reference-photos/summary")]
    public async Task<IActionResult> ReferencePhotoSummary()
    {
        var withReference = await _db.Employees.CountAsync(e => e.ReferencePhotoKey != null, HttpContext.RequestAborted);
        return Ok(new { withReference });
    }

    // Bulk version — clears every employee's reference selfie in one shot (e.g. all references were
    // seeded from the admin's face during setup). Each re-seeds on that employee's next check-in.
    //
    // Confirmed twice: the admin is shown how many people it touches and must send that number back; if it changed in
    // between (a reference seeded or cleared meanwhile), nothing is cleared and the answer carries the new number to
    // confirm again. Then the same record as ResetReferencePhoto, one row per person with one batch id, all in one save.
    [Permission(AccessPermissions.EmployeesReferencePhoto, AtCompany = true)]
    [HttpPost("reset-all-reference-photos")]
    public async Task<IActionResult> ResetAllReferencePhotos([FromBody] ReferenceResetAllRequest? request)
    {
        if (ReferenceResetReasonRefusal(request?.Reason, out var why) is { } refusal)
            return refusal;
        if (request?.ExpectedCount is not int expected || expected < 0)
            return BadRequest(new { error = "ExpectedCountRequired" });

        var employees = await _db.Employees
            .Where(e => e.ReferencePhotoKey != null)
            .ToListAsync(HttpContext.RequestAborted);
        if (employees.Count != expected)
            return Conflict(new { error = "CountChanged", count = employees.Count });
        if (employees.Count == 0)
            return Ok(new { reset = 0 });

        var batch = Guid.NewGuid();
        var ip = ClientIp();
        var rows = new List<AuditLog>(employees.Count);
        if (_db.Database.IsRelational())
        {
            // As in ResetReferencePhoto: cleared only if every reference is still the one read, in one transaction with
            // the rows. A reference is a new object per upload, so «still one of the keys read» is «unchanged». If any
            // changed meanwhile, nothing is cleared and the admin confirms the current number again.
            var ct = HttpContext.RequestAborted;
            var ids = employees.Select(e => e.Id).ToList();
            var keys = employees.Select(e => e.ReferencePhotoKey!).Distinct(StringComparer.Ordinal).ToList();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var changed = await _db.Employees
                .Where(e => ids.Contains(e.Id) && e.ReferencePhotoKey != null && keys.Contains(e.ReferencePhotoKey))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.ReferencePhotoKey, (string?)null)
                    .SetProperty(e => e.ReferencePhotoTakenAtUtc, (DateTime?)null), ct);
            if (changed != employees.Count)
            {
                await tx.RollbackAsync(ct);
                var now = await _db.Employees.CountAsync(e => e.ReferencePhotoKey != null, ct);
                return Conflict(new { error = "CountChanged", count = now });
            }
            foreach (var e in employees)
                rows.Add(ReferencePhotoAudit.Add(_db, User, ip, e.TenantId, e.Id, e.ReferencePhotoKey, hadReference: true, why,
                    ReferencePhotoAudit.Via.AdminResetAll, ReferencePhotoAudit.Actions.ResetAll, batch, employees.Count));
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            // The in-memory store used by unit tests: one save carries every clear and every row.
            foreach (var e in employees)
            {
                var cleared = e.ReferencePhotoKey;
                e.ReferencePhotoKey = null;
                e.ReferencePhotoTakenAtUtc = null;
                rows.Add(ReferencePhotoAudit.Add(_db, User, ip, e.TenantId, e.Id, cleared, hadReference: true, why,
                    ReferencePhotoAudit.Via.AdminResetAll, ReferencePhotoAudit.Actions.ResetAll, batch, employees.Count));
            }
            await _db.SaveChangesAsync(HttpContext.RequestAborted);
        }
        // Deleted as well — see ResetReferencePhoto.
        await ReferencePhotoAudit.DeleteClearedAsync(_db, _photoStorage, rows, _logger, DateTime.UtcNow);
        return Ok(new { reset = employees.Count });
    }

    /// <summary>The admin's reason for a reference reset, cleaned (ReferencePhotoAudit.CleanReason) — or the refusal when
    /// there is none, or it is longer than the audit row keeps: 300 characters, and — for a reason full of characters
    /// JSON must escape — whatever still fits the row at its longest, so an accepted reason is never cut later.</summary>
    private IActionResult? ReferenceResetReasonRefusal(string? reason, out string why)
    {
        why = ReferencePhotoAudit.CleanReason(reason) ?? "";
        if (why.Length == 0)
            return BadRequest(new { error = "ReasonRequired" });
        if (why.Length > ReferencePhotoAudit.MaxReasonLength
            || !ReferencePhotoAudit.ReasonFits(why, RoleChangeAudit.MaxReasonLength(_db)))
            return BadRequest(new { error = "ReasonTooLong", max = ReferencePhotoAudit.MaxReasonLength });
        return null;
    }

    [Permission(AccessPermissions.EmployeesCreate, AtCompany = true)]
    [HttpPost("invite")]
    public async Task<IActionResult> Invite([FromBody] InviteRequest request)
    {
        // A borrowed hour must not leave a permanent key behind. Every creation route hands the CALLER
        // the new account's credential (an activation token here, a temporary PIN in bulk-import), so an
        // admin created from an impersonation session is one the OPERATOR can sign in as long after the
        // session has expired — and nothing inside the tenant would show where it came from. The
        // customer's admins are the customer's to appoint; staff rows, which are the actual setup work,
        // are unaffected. Mirrored in bulk-invite/bulk-import (ResolveRowScope) and in Update below.
        if (User.IsImpersonating() && request.Role == EmployeeRole.Admin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotDuringImpersonation" });

        if (!await _db.Locations.AnyAsync(l => l.Id == request.LocationId))
            return BadRequest(new { error = "LocationNotFound" });
        // The Company administrator always decides in an approval area, so this never refuses an admin. It is here so
        // that an admin's direct addition is recorded beside the area's requests, exactly as an operator's is.
        var approval = await ApprovalGate.DirectChangeAsync(_db, _approvals, User.EmployeeId(), request.LocationId,
            HttpContext.RequestAborted);
        if (approval.Outcome == ApprovalGate.Outcome.Refused)
            return StatusCode(StatusCodes.Status403Forbidden, approval.RefusalBody);

        var (takenEmails, takenPhones) = await LoadTakenIdentifiersAsync();

        // Two ways to hand somebody their first credential, and the caller picks. The builders are the
        // ones the bulk paths use, so the validation cannot drift between adding one person and adding
        // forty.
        string? token = null;
        string? tempPin = null;
        Employee? employee;
        string? error;
        if (request.ActivateWithPin)
            (employee, tempPin, error) = BuildActivatedWithTempPin(
                request.FullName, request.Email, request.PhoneNumber, request.FatherName, request.Position,
                request.BirthYear, request.BirthDate, request.LocationId, request.Role, takenEmails, takenPhones);
        else
            (employee, token, error) = BuildInvite(
                request.FullName, request.Email, request.PhoneNumber, request.FatherName, request.Position,
                request.BirthYear, request.BirthDate, request.LocationId, request.Role, takenEmails, takenPhones);

        if (error is not null)
            return error is "EmailAlreadyExists" or "PhoneAlreadyExists"
                ? Conflict(new { error })
                : BadRequest(new { error });

        // Structured name: compose FullName from Ad + Soyad when the form sent them.
        (employee!.FullName, employee.FirstName, employee.LastName) =
            EmployeeName.Resolve(request.FirstName, request.LastName, request.FullName);
        employee.MonthlySalary = request.MonthlySalary;
        employee.CanFieldCheckIn = request.CanFieldCheckIn;
        employee.CanShareDevice = request.CanShareDevice;
        employee.QrlessCheckInOverride = request.QrlessCheckInOverride;
        employee.RequireGeofenceOverride = request.RequireGeofenceOverride;
        employee.WorkStart = ParseTimeOrNull(request.WorkStart);
        employee.WorkEnd = ParseTimeOrNull(request.WorkEnd);
        if (WorkCycle.Apply(employee, request.WorkCycleDays, request.WorkCycleOnDays, request.WorkCycleAnchor) is { } cycleError)
            return BadRequest(new { error = cycleError });
        if (await ApplyScheduleAsync(employee, request.ScheduleId) is { } scheduleError)
            return BadRequest(new { error = scheduleError });
        _db.Employees.Add(employee!);
        await RegisterPositionsAsync();
        ApprovalGate.RecordDirect(_db, approval, User.EmployeeId(), employee!, DateTime.UtcNow);
        AuditCreatedWithRole(employee!, RoleChangeAudit.Via.AdminInvite);
        await _db.SaveChangesAsync();
        // A new Admin or Manager holds their role in the permission model from the first request.
        await AccessSeeder.ReconcileAfterWriteAsync(_db, employee!.TenantId, _logger, HttpContext.RequestAborted);

        // No email/SMS channel yet — the credential comes back in plaintext to be passed on by hand,
        // whichever kind it is. The PIN is shown once and never readable again; the token is
        // Base64Url, so the link needs no further encoding.
        return Ok(new
        {
            employeeId = employee!.Id,
            tempPin,
            activationToken = token,
            activationUrl = token is null ? null : $"/activate?token={token}"
        });
    }

    /// <summary>
    /// Resolves one row's branch and role: the row's own if it names them, otherwise the batch's.
    /// A spreadsheet carries a branch NAME, so it is matched against this tenant's branches — case
    /// and surrounding space are the typist's business, not theirs to get exactly right. A name that
    /// matches nothing fails that row alone rather than silently landing the person somewhere else,
    /// and so does a name that matches more than one branch (see <see cref="BranchesByName"/>).
    /// </summary>
    private static (Guid LocationId, EmployeeRole Role, string? Error) ResolveRowScope(
        BulkInviteRow row, Guid batchLocationId, EmployeeRole batchRole, Dictionary<string, Guid?> locationsByName,
        bool impersonating)
    {
        var locationId = batchLocationId;
        if (!string.IsNullOrWhiteSpace(row.LocationName))
        {
            if (!locationsByName.TryGetValue(row.LocationName.Trim(), out var found))
                return (default, default, "LocationNotFound");
            if (found is not Guid only)
                return (default, default, "LocationAmbiguous");
            locationId = only;
        }

        var role = batchRole;
        if (!string.IsNullOrWhiteSpace(row.RoleName))
        {
            var parsed = ParseRoleName(row.RoleName);
            if (parsed is null)
                return (default, default, "RoleNotRecognised");
            role = parsed.Value;
        }

        // Same rule as Invite: an impersonation session may fill the company with staff, but not appoint
        // its admins — the batch hands the caller each new account's temporary PIN. Failed per row, so
        // the rest of the spreadsheet still imports.
        if (impersonating && role == EmployeeRole.Admin)
            return (default, default, "NotDuringImpersonation");

        return (locationId, role, null);
    }

    /// <summary>Accepts what an admin actually types in a spreadsheet — the Azerbaijani labels the UI
    /// shows them, or the English enum names. Null when it is neither.</summary>
    private static EmployeeRole? ParseRoleName(string value) => value.Trim().ToLowerInvariant() switch
    {
        "işçi" or "isci" or "employee" => EmployeeRole.Employee,
        "menecer" or "manager" => EmployeeRole.Manager,
        "admin" => EmployeeRole.Admin,
        _ => null,
    };

    private async Task<Dictionary<string, Guid?>> LocationsByNameAsync(CancellationToken ct) =>
        BranchesByName((await _db.Locations.Select(l => new { l.Id, l.Name, l.IsActive }).ToListAsync(ct))
            .Select(l => (l.Id, l.Name, l.IsActive)));

    /// <summary>
    /// Each branch name a spreadsheet may carry → the one branch it means, or null when it means more than one.
    ///
    /// Nothing stops a company from having two branches of the same name — most often a deactivated one and the
    /// new one that replaced it, since deactivating is what we tell admins to do instead of deleting. This used to
    /// take the first of the matches in whatever order the database returned them, which is no order: the import
    /// filed new staff under the closed branch on one day and the open one on another, and said nothing either way.
    ///
    /// So: an active branch wins over a deactivated one, because nobody imports people into a closed branch on
    /// purpose. A name that leaves more than one candidate after that is refused, never guessed — the row fails
    /// as LocationAmbiguous and the admin decides. A deactivated branch is still found when it is the only one of
    /// that name: naming it is then a deliberate choice, and the template's list offers it. The answer does not
    /// depend on the order the rows arrive in, because a tie is never broken.
    /// </summary>
    internal static Dictionary<string, Guid?> BranchesByName(IEnumerable<(Guid Id, string Name, bool IsActive)> branches) =>
        branches
            .GroupBy(b => b.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var preferred = g.Any(b => b.IsActive) ? g.Where(b => b.IsActive).ToList() : g.ToList();
                    return preferred.Count == 1 ? preferred[0].Id : (Guid?)null;
                },
                StringComparer.OrdinalIgnoreCase);

    // POST /api/admin/employees/bulk-invite — add many employees at once (one shared location + role).
    // Each row is validated on its own: a duplicate phone or missing name is reported back in `failed`
    // without blocking the others. All the good rows are saved in a single transaction.
    [Permission(AccessPermissions.EmployeesImport)]
    [HttpPost("bulk-invite")]
    public async Task<IActionResult> BulkInvite([FromBody] BulkInviteRequest request)
    {
        if (request.Rows is null || request.Rows.Count == 0)
            return BadRequest(new { error = "NoRows" });
        if (request.Rows.Count > 200)
            return BadRequest(new { error = "TooManyRows" });
        if (!await _db.Locations.AnyAsync(l => l.Id == request.LocationId))
            return BadRequest(new { error = "LocationNotFound" });

        var (takenEmails, takenPhones) = await LoadTakenIdentifiersAsync();
        var locationsByName = await LocationsByNameAsync(HttpContext.RequestAborted);
        var created = new List<object>();
        var failed = new List<object>();

        foreach (var row in request.Rows)
        {
            var (rowLocationId, rowRole, scopeError) = ResolveRowScope(
                row, request.LocationId, request.Role, locationsByName, User.IsImpersonating());
            if (scopeError is not null)
            {
                failed.Add(new { fullName = row.FullName, error = scopeError });
                continue;
            }

            var (employee, token, error) = BuildInvite(
                row.FullName, row.Email, row.PhoneNumber, row.FatherName, row.Position, row.BirthYear,
                row.BirthDate, rowLocationId, rowRole, takenEmails, takenPhones);

            if (error is not null)
            {
                failed.Add(new { fullName = row.FullName, error });
                continue;
            }

            _db.Employees.Add(employee!);
            AuditCreatedWithRole(employee!, RoleChangeAudit.Via.AdminBulkInvite);
            created.Add(new
            {
                employeeId = employee!.Id,
                fullName = employee.FullName,
                phoneNumber = employee.PhoneNumber,
                activationToken = token,
                activationUrl = $"/activate?token={token}"
            });
        }

        if (created.Count > 0)
        {
            await RegisterPositionsAsync();
            await _db.SaveChangesAsync();
        }

        return Ok(new { createdCount = created.Count, failedCount = failed.Count, created, failed });
    }

    // POST /api/admin/employees/bulk-import — add many employees at once, each ACTIVATED with a random
    // temporary PIN the admin hands out (no activation link). The employee signs in with phone + temp
    // PIN and is forced to set their own PIN on first login (MustChangePin). The device binds later, at
    // the first scan inside the geofence. Same per-row validation as bulk-invite.
    [Permission(AccessPermissions.EmployeesImport)]
    [HttpPost("bulk-import")]
    public async Task<IActionResult> BulkImport([FromBody] BulkInviteRequest request)
    {
        if (request.Rows is null || request.Rows.Count == 0)
            return BadRequest(new { error = "NoRows" });
        if (request.Rows.Count > 200)
            return BadRequest(new { error = "TooManyRows" });
        if (!await _db.Locations.AnyAsync(l => l.Id == request.LocationId))
            return BadRequest(new { error = "LocationNotFound" });

        var (takenEmails, takenPhones) = await LoadTakenIdentifiersAsync();
        var locationsByName = await LocationsByNameAsync(HttpContext.RequestAborted);
        var created = new List<object>();
        var failed = new List<object>();

        foreach (var row in request.Rows)
        {
            var (rowLocationId, rowRole, scopeError) = ResolveRowScope(
                row, request.LocationId, request.Role, locationsByName, User.IsImpersonating());
            if (scopeError is not null)
            {
                failed.Add(new { fullName = row.FullName, error = scopeError });
                continue;
            }

            var (employee, tempPin, error) = BuildActivatedWithTempPin(
                row.FullName, row.Email, row.PhoneNumber, row.FatherName, row.Position, row.BirthYear,
                row.BirthDate, rowLocationId, rowRole, takenEmails, takenPhones);

            if (error is not null)
            {
                failed.Add(new { fullName = row.FullName, error });
                continue;
            }

            _db.Employees.Add(employee!);
            AuditCreatedWithRole(employee!, RoleChangeAudit.Via.AdminBulkImport);
            created.Add(new
            {
                employeeId = employee!.Id,
                fullName = employee.FullName,
                phoneNumber = employee.PhoneNumber,
                tempPin
            });
        }

        if (created.Count > 0)
        {
            await RegisterPositionsAsync();
            await _db.SaveChangesAsync();
        }

        return Ok(new { createdCount = created.Count, failedCount = failed.Count, created, failed });
    }

    /// <summary>The header text this importer understands, per field. Several spellings each, because
    /// the file comes back from a person who may have retyped the header or kept an older template.</summary>
    private static readonly (string Field, string[] Headers)[] XlsxColumns =
    [
        ("fullName", ["ad soyad ata adı", "ad soyad ata adi", "soyad ad ata adı", "s.a.a.", "s.a.a", "ad soyad", "ad, soyad", "adı soyadı", "ad", "full name", "fullname"]),
        ("phoneNumber", ["telefon", "telefon nömrəsi", "nömrə", "phone"]),
        ("position", ["vəzifə", "vezife", "position"]),
        ("fatherName", ["ata adı", "ata adi", "atasının adı", "father"]),
        ("birthYear", ["təvəllüd ili", "təvəllüd", "tevellud", "doğum ili", "birth year", "birthyear"]),
        ("birthDate", ["doğum tarixi", "dogum tarixi", "təvəllüd tarixi", "tevellud tarixi", "birth date", "birthdate"]),
        ("email", ["email", "e-mail", "poçt", "e-poçt"]),
        ("roleName", ["rol", "role"]),
        ("locationName", ["filial", "ərazi", "lokasiya", "location", "branch"]),
    ];

    /// <summary>
    /// "Ruslan Hüseynov Rasim oğlu" → ("Ruslan Hüseynov", "Rasim oğlu"). Every customer's own staff
    /// list writes the patronymic straight after the name, so the name column accepts it and the
    /// split happens here — but ONLY on an explicit «oğlu»/«qızı» suffix. A bare third word may be a
    /// second surname; guessing it into FatherName would corrupt names silently.
    /// </summary>
    private static (string FullName, string? FatherName) SplitPatronymic(string fullName)
    {
        var tokens = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length >= 3 && tokens[^1].ToLowerInvariant() is "oğlu" or "oglu" or "qızı" or "qizi")
            return (string.Join(' ', tokens[..^2]), $"{tokens[^2]} {tokens[^1]}");
        return (fullName, null);
    }

    // POST /api/admin/employees/parse-xlsx — read an uploaded .xlsx and return its rows so the admin can
    // review, then import, them. Parsing only — creates nothing.
    //
    // Columns are found by their HEADER TEXT, not their position. That is what lets an older
    // three-column file (Ad Soyad · Telefon · Vəzifə) still import correctly after the template grew
    // to eight: by position, its phone column would have landed in "Ata adı" — silently, and the
    // import would have looked like it worked. It also means the admin may reorder or delete columns.
    [Permission(AccessPermissions.EmployeesImport)]
    [HttpPost("parse-xlsx")]
    [RequestSizeLimit(5 * 1024 * 1024)]
    public IActionResult ParseXlsx(IFormFile? file)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "NoFile" });

        var rows = new List<object>();
        try
        {
            using var stream = file.OpenReadStream();
            using var wb = new XLWorkbook(stream);
            var ws = wb.Worksheets.FirstOrDefault();
            if (ws is null)
                return BadRequest(new { error = "EmptyFile" });

            var used = ws.RowsUsed().ToList();
            if (used.Count == 0)
                return Ok(new { rows });

            // Map field -> column number from the header row. The header is no longer necessarily the
            // FIRST row — the template carries a title banner above it now — so scan the first few
            // rows for the one that says "Ad Soyad"; everything above it is banner, not data.
            var map = new Dictionary<string, int>();
            var headerIdx = -1;
            for (var i = 0; i < Math.Min(used.Count, 6) && headerIdx < 0; i++)
            {
                var candidate = new Dictionary<string, int>();
                foreach (var cell in used[i].CellsUsed())
                {
                    var text = cell.GetString().Trim().ToLowerInvariant();
                    var match = XlsxColumns.FirstOrDefault(c => c.Headers.Contains(text));
                    if (match.Field is not null && !candidate.ContainsKey(match.Field))
                        candidate[match.Field] = cell.Address.ColumnNumber;
                }
                if (candidate.ContainsKey("fullName")) { map = candidate; headerIdx = i; }
            }

            // No recognisable header (someone deleted it, or typed their own): fall back to the
            // original positional layout, which is what every file predating this change looks like.
            var hasHeader = headerIdx >= 0;
            if (!hasHeader)
                map = new Dictionary<string, int> { ["fullName"] = 1, ["phoneNumber"] = 2, ["position"] = 3 };

            string? Get(IXLRow row, string field)
            {
                if (!map.TryGetValue(field, out var col)) return null;
                var v = row.Cell(col).GetString().Trim();
                return string.IsNullOrWhiteSpace(v) ? null : v;
            }

            foreach (var row in used.Skip(hasHeader ? headerIdx + 1 : 0))
            {
                var fullName = Get(row, "fullName");
                var phone = Get(row, "phoneNumber");

                // Headerless file: the old rule for spotting a title row it might still carry.
                if (!hasHeader && ReferenceEquals(row, used[0])
                    && !string.IsNullOrEmpty(phone) && !phone.Any(char.IsDigit))
                    continue;

                if (string.IsNullOrWhiteSpace(fullName))
                    continue;

                var birthYearText = Get(row, "birthYear");
                var birthYear = int.TryParse(birthYearText?.Split('.', ',')[0], out var by) ? by : (int?)null;

                // The date column may hold a REAL Excel date (the template formats it as one) or typed
                // text. The DataType check matters: TryGetValue<DateTime> on a plain number like 1990
                // would happily read it as an OADate in 1905. A bare year typed into the date column
                // degrades to birthYear instead of being dropped.
                DateOnly? birthDate = null;
                if (map.TryGetValue("birthDate", out var bdCol))
                {
                    var bdCell = row.Cell(bdCol);
                    if (bdCell.DataType == XLDataType.DateTime && bdCell.TryGetValue<DateTime>(out var dt) && dt.Year > 1900)
                        birthDate = DateOnly.FromDateTime(dt);
                    else
                    {
                        var s = bdCell.GetString().Trim();
                        if (DateTime.TryParseExact(s,
                                ["dd.MM.yyyy", "d.M.yyyy", "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd"],
                                System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out var typed) && typed.Year > 1900)
                            birthDate = DateOnly.FromDateTime(typed);
                        else if (int.TryParse(s, out var yearOnly) && yearOnly > 1900)
                            birthYear ??= yearOnly;
                    }
                }

                // A separate Ata adı column (older files) wins; otherwise the name cell may carry the
                // patronymic and gives it up here.
                var fatherName = Get(row, "fatherName");
                if (string.IsNullOrWhiteSpace(fatherName))
                    (fullName, fatherName) = SplitPatronymic(fullName!);

                rows.Add(new
                {
                    fullName,
                    phoneNumber = phone,
                    position = Get(row, "position"),
                    fatherName,
                    birthYear = birthDate?.Year ?? birthYear,
                    birthDate = birthDate?.ToString("yyyy-MM-dd"),
                    email = Get(row, "email"),
                    roleName = Get(row, "roleName"),
                    locationName = Get(row, "locationName"),
                });

                if (rows.Count >= 200)
                    break;
            }
        }
        catch
        {
            return BadRequest(new { error = "ParseFailed" });
        }

        return Ok(new { rows });
    }

    // GET /api/admin/employees/xlsx-template — a ready-to-fill .xlsx carrying every field the
    // single-employee form collects, so importing a spreadsheet is not a lesser way to add someone.
    //
    // This file is also the one an operator SENDS TO A CUSTOMER to collect their staff list, so it
    // has to look like the product: brand banner, a «Təlimat» sheet, dropdowns for Rol/Filial, and a
    // phone column locked to text so Excel cannot eat the leading zero of "0501234567" — the single
    // most common way a customer-filled sheet used to come back broken.
    //
    // Layout contract with parse-xlsx: the banner rows carry no "Ad Soyad" cell, the header row does,
    // and the grey example row keeps column A EMPTY — that emptiness is exactly what stops it from
    // importing as an employee named "Nümunə". The «Təlimat» sheet must stay SECOND: the parser
    // reads only the first worksheet.
    [Permission(AccessPermissions.EmployeesImport)]
    [HttpGet("xlsx-template")]
    public async Task<IActionResult> XlsxTemplate()
    {
        const string LeafDark = "#4E7D26";
        const string Leaf = "#7CB342";
        const string LeafBg = "#F1F8E9";
        const string Grey = "#8A94A6";
        const int DataRows = 200; // matches the parse cap — styling more would promise more

        var locationNames = await _db.Locations
            .OrderBy(l => l.Name)
            .Select(l => l.Name)
            .ToListAsync(HttpContext.RequestAborted);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("İşçilər");
        ws.SetTabColor(XLColor.FromHtml(Leaf));

        // (header, width, grey example under the header). Column A's example stays null on purpose.
        // Name, surname and patronymic share ONE column — that is the shape of every customer's own
        // staff list («Ruslan Hüseynov Rasim oğlu»), and SplitPatronymic separates the «oğlu»/«qızı»
        // tail server-side. parse-xlsx finds columns by header text, so older files with a separate
        // Ata adı column keep importing unchanged.
        (string Header, int Width, string? Note)[] columns =
        [
            ("Ad Soyad Ata adı", 34, null),
            ("Doğum tarixi", 16, "15.03.1990"),
            ("Telefon", 18, "0501234567"),
            ("Vəzifə", 22, "Operator"),
            ("Email", 26, "istəyə bağlı"),
            ("Rol", 14, "boş = İşçi"),
            ("Filial", 24, "boş = səhifədə seçilən"),
        ];

        // Row 1 — brand banner. Row 2 — one-line instruction. Both merged; neither contains a header
        // word, so the parser's header scan walks straight past them.
        ws.Range(1, 1, 1, columns.Length).Merge();
        var title = ws.Cell(1, 1);
        title.Value = "QRLog — işçi siyahısı";
        title.Style.Font.Bold = true;
        title.Style.Font.FontSize = 15;
        title.Style.Font.FontColor = XLColor.White;
        title.Style.Fill.BackgroundColor = XLColor.FromHtml(LeafDark);
        title.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        title.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        ws.Row(1).Height = 30;

        ws.Range(2, 1, 2, columns.Length).Merge();
        var sub = ws.Cell(2, 1);
        sub.Value = "Hər sətir bir işçidir. Ad və Telefon vacibdir (məs.: Ruslan Hüseynov Rasim oğlu — ata adı istəyə bağlıdır). Ətraflı: «Təlimat» vərəqi.";
        sub.Style.Font.Italic = true;
        sub.Style.Font.FontSize = 10;
        sub.Style.Font.FontColor = XLColor.FromHtml(LeafDark);
        sub.Style.Fill.BackgroundColor = XLColor.FromHtml(LeafBg);
        sub.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(2).Height = 18;

        // Row 3 — the header row parse-xlsx recognises. Row 4 — grey examples (column A empty).
        for (var i = 0; i < columns.Length; i++)
        {
            var cell = ws.Cell(3, i + 1);
            cell.Value = columns[i].Header;
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml(Leaf);
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Column(i + 1).Width = columns[i].Width;

            if (columns[i].Note is not null)
            {
                var note = ws.Cell(4, i + 1);
                note.Value = columns[i].Note;
                note.Style.Font.Italic = true;
                note.Style.Font.FontColor = XLColor.FromHtml(Grey);
            }
        }
        ws.Row(3).Height = 20;

        // The fill-in area: light borders so it reads as a form, phone/year columns pre-formatted.
        // Text format on Telefon is the load-bearing part — without it Excel turns 0501234567 into
        // 501234567 the moment the customer types it.
        var dataRange = ws.Range(4, 1, 4 + DataRows, columns.Length);
        dataRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        dataRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        dataRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#DCE3D6");
        dataRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#DCE3D6");
        ws.Range(4, 2, 4 + DataRows, 2).Style.NumberFormat.Format = "dd.mm.yyyy";
        ws.Range(4, 3, 4 + DataRows, 3).Style.NumberFormat.Format = "@";

        // Rol as an in-cell dropdown — the three labels ParseRoleName accepts, nothing to mistype.
        var roleDv = ws.Range(5, 6, 4 + DataRows, 6).CreateDataValidation();
        roleDv.List("\"İşçi,Menecer,Admin\"", true);

        // ---- «Təlimat»: the sheet the customer actually reads. Second on purpose. ----
        var help = wb.Worksheets.Add("Təlimat");
        help.SetTabColor(XLColor.FromHtml(LeafDark));
        help.ShowGridLines = false;
        help.Column(1).Width = 16;
        help.Column(2).Width = 10;
        help.Column(3).Width = 78;

        help.Range(1, 1, 1, 3).Merge();
        var ht = help.Cell(1, 1);
        ht.Value = "Təlimat — işçi siyahısının doldurulması";
        ht.Style.Font.Bold = true;
        ht.Style.Font.FontSize = 14;
        ht.Style.Font.FontColor = XLColor.White;
        ht.Style.Fill.BackgroundColor = XLColor.FromHtml(LeafDark);
        ht.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        help.Row(1).Height = 28;

        help.Range(2, 1, 2, 3).Merge();
        help.Cell(2, 1).Value = "«İşçilər» vərəqini doldurun və faylı sistemə qaytarın — hesablar avtomatik yaradılacaq.";
        help.Cell(2, 1).Style.Font.Italic = true;
        help.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml(Grey);

        (string Col, string Req, string Text)[] guide =
        [
            ("Ad Soyad Ata adı", "Bəli", "Ad və soyad; istəsəniz ata adını da yanına yazın: «Ruslan Hüseynov Rasim oğlu» — «oğlu»/«qızı» ilə bitən hissəni sistem özü ata adı kimi ayırır. Adı boş olan sətirlər nəzərə alınmır."),
            ("Doğum tarixi", "Xeyr", "Tam tarix: 15.03.1990. Yalnız ili bilinərsə, təkcə ili yazın (1990) — tam tarix ad günü təbrikləri üçün lazımdır."),
            ("Telefon", "Bəli", "Sistemə giriş bu nömrə ilədir; 0 ilə başlayır (məs. 0501234567) və təkrarlana bilməz."),
            ("Vəzifə", "Xeyr", "İşçinin vəzifəsi (məs. Operator, Təsərrüfat işçisi)."),
            ("Email", "Xeyr", "Boş qala bilər — giriş telefon nömrəsi ilə də mümkündür."),
            ("Rol", "Xeyr", "İşçi / Menecer / Admin. Boş qalsa, yükləmə səhifəsində seçilən rol tətbiq olunur."),
            ("Filial", "Xeyr", "Boş qalsa, yükləmə səhifəsində seçilən filial tətbiq olunur. Adlar aşağıdakı siyahıdakı kimi yazılmalıdır."),
        ];

        var r = 4;
        var gh = help.Range(r, 1, r, 3);
        help.Cell(r, 1).Value = "Sütun";
        help.Cell(r, 2).Value = "Vacib";
        help.Cell(r, 3).Value = "İzah";
        gh.Style.Font.Bold = true;
        gh.Style.Font.FontColor = XLColor.White;
        gh.Style.Fill.BackgroundColor = XLColor.FromHtml(Leaf);
        r++;
        foreach (var (col, req, text) in guide)
        {
            help.Cell(r, 1).Value = col;
            help.Cell(r, 1).Style.Font.Bold = true;
            help.Cell(r, 2).Value = req;
            if (req == "Bəli") help.Cell(r, 2).Style.Font.FontColor = XLColor.FromHtml(LeafDark);
            help.Cell(r, 3).Value = text;
            help.Cell(r, 3).Style.Alignment.WrapText = true;
            r++;
        }
        var guideRange = help.Range(4, 1, r - 1, 3);
        guideRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        guideRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        guideRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#DCE3D6");
        guideRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#DCE3D6");

        r += 1;
        foreach (var line in new[]
        {
            "• Sütunların yerini dəyişmək və ya lazımsızları silmək olar — sistem sütunu başlığına görə tanıyır.",
            "• Bir faylda ən çox 200 işçi oxunur; daha çox üçün ikinci fayl göndərin.",
            "• Yüklənəndən sonra hər işçiyə müvəqqəti PIN yaradılır — işçi ilk girişdə öz PIN-ini təyin edir.",
        })
        {
            help.Range(r, 1, r, 3).Merge();
            help.Cell(r, 1).Value = line;
            help.Cell(r, 1).Style.Alignment.WrapText = true;
            r++;
        }

        // The tenant's branch names, spelled exactly as they will match — and doubling as the source
        // range for the Filial dropdown on the first sheet (a formula list would choke on commas).
        if (locationNames.Count > 0)
        {
            r += 1;
            help.Cell(r, 1).Value = "Filiallar";
            help.Cell(r, 1).Style.Font.Bold = true;
            help.Cell(r, 1).Style.Font.FontColor = XLColor.FromHtml(LeafDark);
            r++;
            var listStart = r;
            foreach (var name in locationNames)
            {
                help.Cell(r, 1).Value = name;
                r++;
            }
            var locDv = ws.Range(5, 7, 4 + DataRows, 7).CreateDataValidation();
            locDv.List(help.Range(listStart, 1, r - 1, 1));
        }

        ws.SheetView.FreezeRows(3);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(
            ms.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "isciler-sablon.xlsx");
    }

    // Emails + phones already in use, as sets, so a batch can check for collisions in memory (against
    // the DB and against earlier rows in the same batch) without a query per row.
    private async Task<(HashSet<string> Emails, HashSet<string> Phones)> LoadTakenIdentifiersAsync()
    {
        var emails = await _db.Employees.Select(e => e.Email).ToListAsync();
        var phones = await _db.Employees.Where(e => e.PhoneNumber != null).Select(e => e.PhoneNumber!).ToListAsync();
        return (new HashSet<string>(emails, StringComparer.Ordinal), new HashSet<string>(phones, StringComparer.Ordinal));
    }

    // Builds one invited employee (not yet added to the context) + its activation token, or returns an
    // error code. Mutates the taken-sets so the next call in a batch sees this row's identifiers. Shared
    // by the single and bulk invite paths so their validation can never drift apart.
    private (Employee? Employee, string? Token, string? Error) BuildInvite(
        string fullName, string? emailIn, string? phoneIn, string? fatherName, string? position, int? birthYear,
        DateOnly? birthDate, Guid locationId, EmployeeRole role, HashSet<string> takenEmails, HashSet<string> takenPhones)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            return (null, null, "NameRequired");

        var phone = PhoneNumbers.Normalize(phoneIn);
        var hasEmail = !string.IsNullOrWhiteSpace(emailIn);

        // At least one login identifier so the employee can sign in later (phone OR email).
        if (!hasEmail && phone is null)
            return (null, null, "NeedEmailOrPhone");

        // Phone-only employees keep a null email — no synthesised placeholder. Login works by phone.
        string? email = hasEmail ? emailIn!.Trim() : null;

        if (email is not null && takenEmails.Contains(email))
            return (null, null, "EmailAlreadyExists");
        if (phone is not null && takenPhones.Contains(phone))
            return (null, null, "PhoneAlreadyExists");

        var employee = new Employee
        {
            FullName = fullName.Trim(),
            Email = email,
            PhoneNumber = phone,
            FatherName = string.IsNullOrWhiteSpace(fatherName) ? null : fatherName.Trim(),
            Position = string.IsNullOrWhiteSpace(position) ? null : position.Trim(),
            BirthDate = birthDate,
            BirthYear = birthDate?.Year ?? birthYear,   // year stays in sync with the full date
            LocationId = locationId,
            Role = role,
            PasswordHash = string.Empty,       // set by the employee at activation
            IsActive = true,
            ActivatedAtUtc = null,             // not activated yet
            InvitationExpiresUtc = DateTime.UtcNow.AddHours(_invitationOptions.ExpiryHours)
        };

        // The token embeds the (non-secret) employee id so activation can look the account up by a key
        // that survives activation; only the random part's hash is stored.
        var (activationToken, randomHash) = ActivationToken.Create(employee.Id);
        employee.InvitationTokenHash = randomHash;

        takenEmails.Add(email);
        if (phone is not null) takenPhones.Add(phone);

        return (employee, activationToken, null);
    }

    // Builds one ACTIVATED employee (not yet added to the context) with a random temporary PIN, or an
    // error code. Mirrors BuildInvite's validation exactly, but instead of an activation token it sets a
    // hashed temp PIN + MustChangePin, so the employee can sign in immediately and is forced to pick
    // their own PIN. Mutates the taken-sets so later rows in the batch see this row's identifiers.
    private (Employee? Employee, string? TempPin, string? Error) BuildActivatedWithTempPin(
        string fullName, string? emailIn, string? phoneIn, string? fatherName, string? position, int? birthYear,
        DateOnly? birthDate, Guid locationId, EmployeeRole role, HashSet<string> takenEmails, HashSet<string> takenPhones)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            return (null, null, "NameRequired");

        var phone = PhoneNumbers.Normalize(phoneIn);
        var hasEmail = !string.IsNullOrWhiteSpace(emailIn);
        if (!hasEmail && phone is null)
            return (null, null, "NeedEmailOrPhone");

        string? email = hasEmail ? emailIn!.Trim() : null;
        if (email is not null && takenEmails.Contains(email))
            return (null, null, "EmailAlreadyExists");
        if (phone is not null && takenPhones.Contains(phone))
            return (null, null, "PhoneAlreadyExists");

        var tempPin = PinRules.Generate();
        var now = DateTime.UtcNow;
        var employee = new Employee
        {
            FullName = fullName.Trim(),
            Email = email,
            PhoneNumber = phone,
            FatherName = string.IsNullOrWhiteSpace(fatherName) ? null : fatherName.Trim(),
            Position = string.IsNullOrWhiteSpace(position) ? null : position.Trim(),
            BirthDate = birthDate,
            BirthYear = birthDate?.Year ?? birthYear,   // year stays in sync with the full date
            LocationId = locationId,
            Role = role,
            PasswordHash = _passwordHasher.Hash(tempPin),
            IsActive = true,
            ActivatedAtUtc = now,   // no activation link — the temp PIN is the credential
            MustChangePin = true,   // forced to set their own PIN on first login
            InvitationTokenHash = null,
            InvitationExpiresUtc = null
        };

        takenEmails.Add(email);
        if (phone is not null) takenPhones.Add(phone);

        return (employee, tempPin, null);
    }

    [Permission(AccessPermissions.EmployeesUpdate, AtCompany = true)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] EmployeeUpdateRequest request)
    {
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });

        // You cannot lock yourself out. Deleting yourself is already blocked below, but deactivating
        // or demoting yourself was not — and the result is worse: login rejects an inactive account,
        // so the door closes silently and cannot be reopened from inside the tenant. CleanFix's only
        // admin did exactly this and left a 13-person company with nobody who could sign in; it took
        // a hand-written UPDATE to undo.
        if (id == User.EmployeeId())
        {
            if (!request.IsActive)
                return BadRequest(new { error = "CannotDeactivateSelf" });
            if (request.Role != employee.Role)
                return BadRequest(new { error = "CannotChangeOwnRole" });
        }

        // Promotion is account creation by another name — see Invite.
        if (User.IsImpersonating() && request.Role == EmployeeRole.Admin && employee.Role != EmployeeRole.Admin)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "NotDuringImpersonation" });

        // Switching somebody off or back on is «employees.deactivate», asked here as on the manager desk
        // (ManagerController.UpdateEmployee). Whoever reaches this endpoint holds it today — the admin, the
        // Company administrator — so this is the same rule written where the flag is written, not a new door.
        if (employee.IsActive != request.IsActive
            && !(await LocationScopeRules.ScopeAsync(_db, User.EmployeeId(), User.Role(), AccessPermissions.EmployeesDeactivate,
                HttpContext.RequestAborted)).Covers(employee.LocationId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "DeactivateNotAllowed" });

        if (!await _db.Locations.AnyAsync(l => l.Id == request.LocationId))
            return BadRequest(new { error = "LocationNotFound" });

        var phone = PhoneNumbers.Normalize(request.PhoneNumber);
        // Keep the current email if none supplied, so a phone-only edit doesn't wipe it.
        var email = string.IsNullOrWhiteSpace(request.Email) ? employee.Email : request.Email.Trim();
        // Neither a number nor an e-mail leaves nothing to sign in with — the rule the invite already holds
        // (NeedEmailOrPhone), held on the edit too: blanking the only number of a phone-only employee left
        // an account nobody could reach, with nothing on screen to say why. None exists today (2026-10-15).
        if (phone is null && string.IsNullOrWhiteSpace(email))
            return BadRequest(new { error = "NeedEmailOrPhone" });

        // Only probe uniqueness for a real email — a null one (phone-only employee) makes
        // `e.Email == email` become `Email IS NULL`, which matches every other phone-only account and
        // falsely 409s "EmailAlreadyExists", blocking every edit for those employees.
        if (!string.IsNullOrWhiteSpace(email) && await _db.Employees.AnyAsync(e => e.Email == email && e.Id != id))
            return Conflict(new { error = "EmailAlreadyExists" });
        if (phone is not null && await _db.Employees.AnyAsync(e => e.PhoneNumber == phone && e.Id != id))
            return Conflict(new { error = "PhoneAlreadyExists" });

        // The identifier is the credential's other half — it is what Login matches on and where a
        // forgot-PIN reset is delivered. Repointing an admin's (or the borrowed account's own) from an
        // impersonation session aims the customer's login at the operator, and the customer's own number
        // stops working; see ImpersonationRefusal. Ordinary edits by the tenant's own admins, and edits
        // to staff rows, are untouched.
        var identifierChanged =
            !string.Equals(email, employee.Email, StringComparison.OrdinalIgnoreCase) || phone != employee.PhoneNumber;
        if (identifierChanged && ImpersonationRefusal(employee) is { } identifierRefusal)
            return identifierRefusal;

        // The role and branches as they stand, for the audit row below (RoleChangeAudit).
        var roleBefore = employee.Role;
        var wasActive = employee.IsActive;
        var branchesBefore = await _db.ManagedLocations
            .Where(m => m.EmployeeId == employee.Id)
            .Select(m => m.LocationId)
            .ToListAsync(HttpContext.RequestAborted);

        // A token carries the role and never expires, and nothing re-checks it per request — so
        // changing either of these has to invalidate the sessions already issued. Without this a
        // demoted admin keeps the admin panel and a deactivated employee keeps scanning, both for as
        // long as they simply never log in again. Only bump when one of the two actually changed, so
        // an ordinary edit (name, position, hours) doesn't log the employee out for nothing.
        if (employee.Role != request.Role || employee.IsActive != request.IsActive)
            employee.TokenVersion++;

        (employee.FullName, employee.FirstName, employee.LastName) =
            EmployeeName.Resolve(request.FirstName, request.LastName, request.FullName);
        employee.Email = email;
        employee.PhoneNumber = phone;
        employee.FatherName = request.FatherName;
        employee.Position = request.Position;
        // Blank is the same as absent here: an empty box means "no discrepancy", not an empty string
        // that would then show up as a mismatch row with nothing written in it.
        employee.PaperEmployer = Blank(request.PaperEmployer);
        employee.PaperSite = Blank(request.PaperSite);
        employee.PhotoExempt = request.PhotoExempt;
        employee.CanFieldCheckIn = request.CanFieldCheckIn;
        employee.CanShareDevice = request.CanShareDevice;
        // Tri-state: null puts the person back on their branch's setting, which is what the form
        // sends for «Filiala görə». An exception is only ever pinned by an explicit true/false.
        employee.QrlessCheckInOverride = request.QrlessCheckInOverride;
        employee.RequireGeofenceOverride = request.RequireGeofenceOverride;
        await RegisterPositionsAsync();
        employee.BirthDate = request.BirthDate;
        // Full date wins; keep the year in sync from it so the fallback display agrees.
        employee.BirthYear = request.BirthDate?.Year ?? request.BirthYear;
        employee.LocationId = request.LocationId;
        employee.Role = request.Role;
        employee.IsActive = request.IsActive;
        employee.WorkStart = ParseTimeOrNull(request.WorkStart);
        employee.WorkEnd = ParseTimeOrNull(request.WorkEnd);
        employee.MonthlySalary = request.MonthlySalary;
        if (WorkCycle.Apply(employee, request.WorkCycleDays, request.WorkCycleOnDays, request.WorkCycleAnchor) is { } cycleError)
            return BadRequest(new { error = cycleError });
        if (await ApplyScheduleAsync(employee, request.ScheduleId) is { } scheduleError)
            return BadRequest(new { error = scheduleError });

        var scopeError = await ApplyManagedLocationsAsync(employee, request.ManagedLocationIds);
        if (scopeError is not null)
            return BadRequest(new { error = scopeError });

        // Who changed whose role, from what to what, and how — written by the same save as the change.
        RoleChangeAudit.AddIfChanged(_db, User, ClientIp(), employee.TenantId, employee.Id,
            roleBefore, branchesBefore, employee.Role, RoleChangeAudit.PendingBranches(_db, employee.Id),
            RoleChangeAudit.Via.AdminEmployeeEdit);
        // And who switched the account off or back on — the same save again.
        ActivationAudit.AddIfChanged(_db, User, ClientIp(), employee.TenantId, employee.Id, wasActive, employee.IsActive,
            ActivationAudit.Via.AdminEmployeeEdit);

        await _db.SaveChangesAsync();
        // A changed role or set of managed branches reaches the permission model now, not at the next start.
        await AccessSeeder.ReconcileAfterWriteAsync(_db, employee.TenantId, _logger, HttpContext.RequestAborted);
        return Ok(new { id = employee.Id });
    }

    /// <summary>
    /// Sets the hire and leaving dates the payroll prorates by (audit DAT-003: somebody who joined on the 20th was paid
    /// the whole month). Its own endpoint rather than two more fields on <see cref="EmployeeUpdateRequest"/>, which
    /// null-defaults whatever it is not handed: every form that saves a person — the profile, the bulk edits, the
    /// activate/deactivate switch — would otherwise have to carry the dates, and one that did not would wipe them.
    ///
    /// Nothing here is derived. Switching an account off is not leaving the job — it is also a lock, a mistake, a
    /// person on long leave — and activation is not hiring: a bulk import activates a whole crew on one day. The
    /// payroll says so on the line when a date is missing instead of guessing one.
    ///
    /// Every change is audited (<see cref="EmploymentDatesAudit"/>): the dates before and after, a reason — required
    /// whenever a date changes — who made it and from where, written by the same save as the change. A save that
    /// changes nothing needs no reason and writes no row.
    /// </summary>
    [Permission(AccessPermissions.EmployeesUpdate, AtCompany = true)]
    [HttpPut("{id:guid}/employment-dates")]
    public async Task<IActionResult> SetEmploymentDates(Guid id, [FromBody] EmploymentDatesRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });

        // A date picker's empty value can arrive as 0001-01-01; a typed year can lose a digit. Neither is a date a
        // payroll should prorate by.
        static bool Plausible(DateOnly? d) => d is null || (d.Value.Year >= 1900 && d.Value.Year <= 2100);
        if (!Plausible(request.HireDate) || !Plausible(request.TerminationDate))
            return BadRequest(new { error = "DateOutOfRange" });
        if (request.HireDate is { } hire && request.TerminationDate is { } leave && leave < hire)
            return BadRequest(new { error = "TerminationBeforeHire" });

        var hireBefore = employee.HireDate;
        var terminationBefore = employee.TerminationDate;
        if (hireBefore == request.HireDate && terminationBefore == request.TerminationDate)
            return Ok(new { id = employee.Id, hireDate = employee.HireDate, terminationDate = employee.TerminationDate });

        // These dates move money: say why. Kept with the change, never asked for twice.
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            return BadRequest(new { error = "ReasonRequired" });
        if (reason.Length > EmploymentDatesAudit.MaxReasonLength)
            return BadRequest(new { error = "ReasonTooLong", max = EmploymentDatesAudit.MaxReasonLength });

        employee.HireDate = request.HireDate;
        employee.TerminationDate = request.TerminationDate;
        EmploymentDatesAudit.AddIfChanged(_db, User, ClientIp(), employee.TenantId, employee.Id,
            hireBefore, terminationBefore, employee.HireDate, employee.TerminationDate, reason,
            EmploymentDatesAudit.Via.AdminEmploymentDates);
        await _db.SaveChangesAsync(ct);
        return Ok(new { id = employee.Id, hireDate = employee.HireDate, terminationDate = employee.TerminationDate });
    }

    /// <summary>
    /// Every recorded change of the person's hire and leaving dates, newest first — what was there before, what it
    /// became, the reason given, and who made it. Seen by whoever may see the dates themselves.
    /// </summary>
    [Permission(AccessPermissions.EmployeesView, AtCompany = true)]
    [HttpGet("{id:guid}/employment-dates/history")]
    public async Task<IActionResult> EmploymentDatesHistory(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        if (!await _db.Employees.AnyAsync(e => e.Id == id, ct))
            return NotFound(new { error = "EmployeeNotFound" });
        return Ok(await EmploymentDatesAudit.HistoryAsync(_db, id, ct));
    }

    /// <summary>Whitespace and empty are the same as "not set" — a blank box must not become a value.</summary>
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The caller's address, as every other audit row here records it.</summary>
    private string? ClientIp() => HttpContext.Connection.RemoteIpAddress?.ToString();

    /// <summary>
    /// A new account that starts above Employee is a role given, and is audited like one (RoleChangeAudit).
    /// Added to the context, not saved: the caller's save writes the account and its row together. Plain staff
    /// are not a role change and write nothing.
    /// </summary>
    private void AuditCreatedWithRole(Employee employee, string via)
    {
        if (employee.Role == EmployeeRole.Employee)
            return;
        RoleChangeAudit.Add(_db, User, ClientIp(), _db.CurrentTenantId, employee.Id, RoleChangeAudit.Actions.Created,
            fromRole: null, fromBranches: [], toRole: employee.Role, toBranches: [], via);
    }

    /// <summary>
    /// Sets which branches a Manager may see in the reports. Null → leave alone; a list → replace.
    ///
    /// Cleared whenever the employee is not a Manager, so a demoted manager's old scope cannot come
    /// back to life if they are ever promoted again — a stale set is a silent grant.
    /// </summary>
    private async Task<string?> ApplyManagedLocationsAsync(Employee employee, IReadOnlyList<Guid>? wanted)
    {
        var existing = await _db.ManagedLocations
            .Where(m => m.EmployeeId == employee.Id)
            .ToListAsync(HttpContext.RequestAborted);

        if (employee.Role != EmployeeRole.Manager)
        {
            // An Admin already sees every branch and an Employee only their own record — a row here
            // would mean nothing for either, and would quietly apply again on a future promotion.
            _db.ManagedLocations.RemoveRange(existing);
            return null;
        }

        if (wanted is null)
            return null; // caller did not say — keep what they have

        var ids = wanted.Distinct().ToList();
        // Tenant-filtered, so this also rejects a branch belonging to another company.
        var validCount = await _db.Locations.CountAsync(l => ids.Contains(l.Id), HttpContext.RequestAborted);
        if (validCount != ids.Count)
            return "ManagedLocationNotFound";

        _db.ManagedLocations.RemoveRange(existing.Where(m => !ids.Contains(m.LocationId)));
        foreach (var locationId in ids.Where(i => existing.All(m => m.LocationId != i)))
            _db.ManagedLocations.Add(new ManagedLocation { EmployeeId = employee.Id, LocationId = locationId });

        return null;
    }

    // "HH:mm" (or empty) → TimeOnly?; empty/unparseable clears the per-employee override.
    /// <summary>
    /// Adds any title the catalogue is missing. Bulk import and the API accept a position as text, and
    /// a title that exists on an employee but not in the list is exactly how the duplicates started —
    /// the next person types it again, slightly differently, because nothing offered it to them.
    /// </summary>
    private async Task RegisterPositionsAsync()
    {
        // Read from the change tracker rather than each call site: every path that sets a position —
        // single invite, bulk invite, bulk import, edit — is covered without being remembered.
        var names = _db.ChangeTracker.Entries<Employee>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified)
            .Select(e => e.Entity.Position)
            .ToList()
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!.Trim())
            .Distinct()
            .ToList();
        if (names.Count == 0) return;

        var known = await _db.JobPositions
            .Where(p => names.Contains(p.Name))
            .Select(p => p.Name)
            .ToListAsync(HttpContext.RequestAborted);

        foreach (var name in names.Except(known))
            _db.JobPositions.Add(new JobPosition { Name = name });
    }

    private static TimeOnly? ParseTimeOrNull(string? value)
        => TimeOnly.TryParse(value, out var t) ? t : null;

    [Permission(AccessPermissions.EmployeesDelete)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] bool force = false)
    {
        if (id == User.EmployeeId())
            return BadRequest(new { error = "CannotDeleteSelf" });

        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });

        // Every row that names this person and that the database will not clean up by itself — read from
        // the model (RowReferences), so a table added next year is found without anyone remembering this
        // action. It used to be a hand-written list of three; role assignments and PIN-reset requests came
        // later, and every delete of a former manager or of anyone who had pressed «PIN-i unutdum» was an
        // unhandled 500 — and, when forced, a 500 AFTER the person's attendance had already been wiped.
        var holding = new List<(RowReferences.Reference Reference, DeleteRules.Rule? Rule, int Count)>();
        foreach (var reference in RowReferences.Holding(_db.Model, typeof(Employee)))
        {
            var count = await RowReferences.CountAsync(_db, reference, id);
            if (count > 0)
                holding.Add((reference, DeleteRules.Employee.GetValueOrDefault(reference.Name), count));
        }

        // A reference nobody has decided about is not guessed at — before anything is touched, and before the
        // admin is asked to confirm a wipe that would then be refused anyway.
        var undecided = holding.Where(h => h.Rule is null).Select(h => h.Reference.Table).Distinct().ToList();
        if (undecided.Count > 0)
        {
            _logger.LogError("Employee {EmployeeId} is held by {Tables}, which DeleteRules.Employee does not cover", id, undecided);
            return Conflict(new { error = "EmployeeReferenced", tables = undecided });
        }

        // Some of it is history somebody may still ask about (DeleteRules says which) — refuse unless the
        // caller explicitly opts into a force delete (e.g. wiping a test account). Say what the history is:
        // «davamiyyət» alone was wrong about an admin whose only past was a phone change they approved.
        // Role rows and PIN-reset requests are not history: they go with the person, no question asked.
        var hasHistory = holding.Any(h => h.Rule!.History is not null);
        if (hasHistory && !force)
        {
            int Of(DeleteRules.Kind kind) => holding.Where(h => h.Rule!.History == kind).Sum(h => h.Count);
            return Conflict(new
            {
                error = "EmployeeHasHistory",
                attendance = Of(DeleteRules.Kind.Attendance),
                requests = Of(DeleteRules.Kind.Requests),
            });
        }

        // Every photo of this person, collected BEFORE the rows that name them are deleted — after
        // that the keys are unrecoverable and the objects are orphans nobody can find, let alone
        // remove. The bucket is not self-cleaning here: the retention job prunes checkins/ by age and
        // deliberately never touches reference/, so a deleted employee's enrollment selfie stayed for
        // ever. qrlog.az/hesab-silinmesi/ tells people otherwise.
        var photoKeys = new List<string>();
        if (!string.IsNullOrWhiteSpace(employee.ReferencePhotoKey))
            photoKeys.Add(employee.ReferencePhotoKey);
        // The profile picture they chose is under its own prefix, which the retention job also never
        // touches — so like the reference selfie it would outlive the account unless named here.
        if (!string.IsNullOrWhiteSpace(employee.AvatarPhotoKey))
            photoKeys.Add(employee.AvatarPhotoKey);
        photoKeys.AddRange(await _db.AttendanceRecords
            .Where(a => a.EmployeeId == id && a.CheckInPhotoKey != null)
            .Select(a => a.CheckInPhotoKey!)
            .ToListAsync());
        // «Çıxış selfisi»: the check-out's own selfie is a separate object from the arrival's.
        photoKeys.AddRange(await _db.AttendanceRecords
            .Where(a => a.EmployeeId == id && a.CheckOutPhotoKey != null)
            .Select(a => a.CheckOutPhotoKey!)
            .ToListAsync());
        // Field visits: two selfies and, on the check-out, a photo of the WORK. The work photo is
        // evidence for a customer invoice rather than a picture of a person — but it is filed under
        // this employee's visit and nothing else will ever come looking for it.
        //
        // Three columns pulled back and flattened HERE, not with a SelectMany over an array literal:
        // that does not translate to SQL and threw at runtime on every delete.
        var visits = await _db.FieldVisits.Where(v => v.EmployeeId == id).ToListAsync();
        photoKeys.AddRange(visits
            .SelectMany(v => new[] { v.CheckInPhotoKey, v.CheckOutPhotoKey, v.WorkPhotoKey })
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!));
        // FieldVisit has no FK to Employee, so these rows outlive the person. Clear the keys: they
        // would otherwise point at objects this request is about to delete, and the field-visit
        // screens would spend a presign call each on a 404.
        foreach (var visit in visits)
        {
            visit.CheckInPhotoKey = null;
            visit.CheckOutPhotoKey = null;
            visit.WorkPhotoKey = null;
        }
        // «Sahə ziyarəti» selfies: the rows cascade with the person, the objects in the bucket would not.
        photoKeys.AddRange(await _db.SiteVisits
            .Where(v => v.EmployeeId == id && v.PhotoKey != null)
            .Select(v => v.PhotoKey!)
            .ToListAsync());
        // «Çıxış selfisi» not yet in storage: the bytes wait in PendingCheckOutPhotos, which names the person by no
        // foreign key — nothing else would take them with the person. Removed in the same save as everything else.
        _db.PendingCheckOutPhotos.RemoveRange(await _db.PendingCheckOutPhotos.Where(p => p.EmployeeId == id).ToListAsync());

        // Their own rows go with them; rows they merely reviewed or resolved belong to someone else — kept,
        // with the name cleared (as the database does for AuditLogs). Removals first, so a request they
        // reviewed themselves simply goes.
        //
        // Tracked, not ExecuteDelete: these used to be bulk statements, each committing on its own before the
        // person's own DELETE ran — so when that DELETE was refused, the history was already gone for good and
        // the person was still there. Now everything is one SaveChanges, one transaction: all of it or none.
        foreach (var (reference, _, _) in holding.Where(h => h.Rule!.Action == DeleteRules.Action.Remove))
            await RowReferences.RemoveAsync(_db, reference, id);
        foreach (var (reference, _, _) in holding.Where(h => h.Rule!.Action == DeleteRules.Action.Detach))
            await RowReferences.DetachAsync(_db, reference, id);

        // DeviceBinding, ManagedLocations, LeaveRecords and PresenceChecks cascade; AuditLogs are set null.
        _db.Employees.Remove(employee);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (DeleteRules.IsForeignKeyRefusal(ex, out var table))
        {
            // Something the model does not see, or a row written in the moment since the count. Nothing has
            // changed — the transaction rolled back — and no photo has been touched yet. Say what holds them.
            _logger.LogError(ex, "Employee {EmployeeId} delete refused by the database: still referenced from {Table}", id, table);
            return Conflict(new { error = "EmployeeReferenced", tables = table is null ? Array.Empty<string>() : new[] { table } });
        }

        // After the database, never before: object storage has no transaction to join, so a purge
        // that ran first would delete a living employee's face if the delete below then failed.
        // Best-effort by design — the row is already gone and re-adding it to keep the two in step
        // would be worse. A failure is logged loudly enough to be swept by hand.
        var photosDeleted = 0;
        if (photoKeys.Count > 0)
        {
            try
            {
                photosDeleted = await _photoStorage.DeleteObjectsAsync(photoKeys);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Employee {EmployeeId} deleted, but {Count} of their photos could not be removed from storage",
                    id, photoKeys.Count);
            }
        }

        return Ok(new { deleted = id, forced = hasHistory && force, photosDeleted });
    }

    // Testing/reset helper: clears an employee's check-in/check-out history so the same account +
    // device can be used to test the scan flow again from a clean slate. Keeps the employee,
    // activation state and device binding untouched — only attendance data is removed.
    [Permission(AccessPermissions.EmployeesResetAttendance)]
    [HttpPost("{id:guid}/reset-attendance")]
    public async Task<IActionResult> ResetAttendance(Guid id)
    {
        if (!await _db.Employees.AnyAsync(e => e.Id == id))
            return NotFound(new { error = "EmployeeNotFound" });

        var recordsDeleted = await _db.AttendanceRecords.Where(a => a.EmployeeId == id).ExecuteDeleteAsync();
        // Exit selfies still waiting for those records: bytes in the database under no foreign key.
        await _db.PendingCheckOutPhotos.Where(p => p.EmployeeId == id).ExecuteDeleteAsync();
        var summariesDeleted = await _db.DailySummaries.Where(d => d.EmployeeId == id).ExecuteDeleteAsync();
        // The scans kept for a person are attendance too (KeptScan): a clean slate has none waiting.
        await _db.KeptScans.Where(k => k.EmployeeId == id).ExecuteDeleteAsync();
        return Ok(new { attendanceRecordsDeleted = recordsDeleted, summariesDeleted });
    }

    // Regenerate the activation link for a not-yet-activated employee (e.g. the original link was
    // lost or expired). Only the new token's hash is stored; the plaintext is returned once.
    [Permission(AccessPermissions.EmployeesReinvite)]
    [HttpPost("{id:guid}/reinvite")]
    public async Task<IActionResult> Reinvite(Guid id)
    {
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });
        if (employee.ActivatedAtUtc is not null)
            return Conflict(new { error = "AlreadyActivated" });
        // The activation token below IS a credential — /api/auth/activate turns it into an account with
        // a PIN of the holder's choosing. Same rule as reset-pin.
        if (ImpersonationRefusal(employee) is { } impersonationRefusal)
            return impersonationRefusal;

        var (activationToken, randomHash) = ActivationToken.Create(employee.Id);
        employee.InvitationTokenHash = randomHash;
        employee.InvitationExpiresUtc = DateTime.UtcNow.AddHours(_invitationOptions.ExpiryHours);
        await _db.SaveChangesAsync();

        return Ok(new
        {
            employeeId = employee.Id,
            activationToken,
            activationUrl = $"/activate?token={activationToken}"
        });
    }

    /// <summary>
    /// 403 <c>NotDuringImpersonation</c> when an impersonation session reaches for a PRIVILEGED
    /// account's credential or login identifier; null otherwise.
    ///
    /// An impersonation token's "sub" is the CUSTOMER's own admin, borrowed for an hour so the operator
    /// can set the company up without enrolling themselves inside it. set-initial-pin and
    /// change-password already refuse that session — but they were not the only ways to the same place.
    /// reset-pin returns the new PIN in plaintext and reinvite returns an activation token, so either
    /// one turns the borrowed hour into an ordinary, never-expiring login for somebody else's admin —
    /// and the temporary PIN written on the customer's handover slip silently stops working. Repointing
    /// the account's email or phone is the same takeover by a quieter route: the operator receives the
    /// forgot-PIN traffic and the customer's own number no longer signs in.
    ///
    /// The line is drawn at ADMINS and at the borrowed account itself, not at every employee: handing
    /// out staff temporary PINs IS the setup work this feature exists for, and an ordinary employee's
    /// PIN buys nothing but their own scan screen.
    /// </summary>
    private IActionResult? ImpersonationRefusal(Employee target) =>
        User.IsImpersonating() && (target.Id == User.EmployeeId() || target.Role == EmployeeRole.Admin)
            ? StatusCode(StatusCodes.Status403Forbidden, new { error = "NotDuringImpersonation" })
            : null;

    // POST /api/admin/employees/{id}/reset-pin — set a random temporary PIN for an activated employee
    // who forgot theirs (a hashed PIN can never be read back). Returns the plaintext temp PIN so the
    // admin can pass it on; the employee logs in and changes it from the menu. Also clears any login
    // lockout so they can sign in straight away. Not-yet-activated accounts use reinvite instead.
    [Permission(AccessPermissions.EmployeesResetPin, AtCompany = true, Twin = true)]
    [HttpPost("{id:guid}/reset-pin")]
    public async Task<IActionResult> ResetPin(Guid id)
    {
        var employee = await _db.Employees.FirstOrDefaultAsync(e => e.Id == id);
        if (employee is null)
            return NotFound(new { error = "EmployeeNotFound" });
        // A platform operator is not a tenant's to reset. They are allowlisted by employee id and
        // typically sit inside some tenant as a normal-looking row, so without this a tenant admin —
        // or a support session impersonating one — could reset that operator's PIN, read the
        // plaintext out of the response below, and sign in to the operator console with it. That
        // turns "help a customer back in" into a route to the whole platform. Refused before the
        // activation check, so the response cannot be used to probe which employees are operators.
        if (_operatorIds.Contains(employee.Id))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "CannotManageOperator" });
        // Nor is a borrowed account's credential the borrower's to replace. See ImpersonationRefusal:
        // this endpoint returns the new PIN in plaintext, so without this an impersonation session
        // could convert its hour into a permanent login for the customer's admin.
        if (ImpersonationRefusal(employee) is { } impersonationRefusal)
            return impersonationRefusal;
        // Never one's own. The reset ends the caller's own session in the same breath (TokenVersion++)
        // and the temporary PIN it returns vanishes with the page — an admin who pressed it on their own
        // card was locked out of their company with nobody left to let them back in (staging,
        // 2026-09-18; CleanFix's sole admin once did the same by switching themselves off). Changing
        // one's own PIN is «PIN dəyiş» on the profile, which asks for the old one.
        if (employee.Id == User.EmployeeId())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "CannotResetOwnPin" });
        if (employee.ActivatedAtUtc is null)
            return Conflict(new { error = "NotActivated" });

        // Cryptographically random 4-digit PIN, zero-padded (0000–9999).
        var pin = PinRules.Generate();
        employee.PasswordHash = _passwordHasher.Hash(pin);
        employee.MustChangePin = true;   // the employee picks their own PIN on next login
        employee.TokenVersion++;         // kill any session still holding the old PIN's token
        await _db.SaveChangesAsync();

        // Clear every lock between them and a sign-in with the new PIN: each door's budget for both identifiers they can
        // log in with — LoginIdentity collapses every spelling of a number onto one key, the same key Login would have
        // locked — and the account's own budget (LoginLockout.Forget, SEC-006).
        LoginLockout.Forget(_lockout, employee);

        return Ok(new { tempPin = pin });
    }

    /// <summary>
    /// Grant or withdraw one opt-in capability for many people at once.
    ///
    /// It exists because of the arithmetic. Around 260 workers own no phone and need the shared-phone
    /// permission; whole brigades work at sites with no QR poster and need field check-in. Setting a
    /// checkbox on each card is an afternoon of clicking nobody finishes, and a permission too tedious
    /// to grant properly gets granted carelessly instead — or the rule protecting it gets turned off.
    ///
    /// Withdrawal is here too, and not as an afterthought. A permission that can only be switched on
    /// is a ratchet: the day a brigade stops sharing a phone there has to be a way back no harder than
    /// the way in.
    ///
    /// Nobody is signed out and no device binding is touched. This changes what may happen NEXT; a
    /// handset already carrying these people keeps working until its bindings are revoked, which is
    /// the shared-devices screen's job. Splitting it that way is deliberate — withdrawing a permission
    /// should never be the thing that strands somebody at a poster mid-morning.
    ///
    /// One route per capability (2026-11-11): «Ortaq telefon» is «devices.share_grant», «Sahə ziyarəti» is
    /// «field_checkin.grant», and an endpoint's gate names one permission. A single route taking the capability
    /// from the body was gated by «field_checkin.grant» for both, so the right to share phones neither opened it
    /// nor was asked for. The manager's twins (ManagerController) split the same way.
    /// </summary>
    [Permission(AccessPermissions.DevicesShareGrant, AtCompany = true)]
    [HttpPost("bulk-permission/share-device")]
    public Task<IActionResult> BulkShareDevice([FromBody] BulkGrantRequest request) =>
        BulkGrantAsync(request, BulkPermission.ShareDevice);

    /// <summary>«Sahə ziyarəti» for many people at once — see <see cref="BulkShareDevice"/>.</summary>
    [Permission(AccessPermissions.FieldCheckInGrant, AtCompany = true)]
    [HttpPost("bulk-permission/field-check-in")]
    public Task<IActionResult> BulkFieldCheckIn([FromBody] BulkGrantRequest request) =>
        BulkGrantAsync(request, BulkPermission.FieldCheckIn);

    private async Task<IActionResult> BulkGrantAsync(BulkGrantRequest request, BulkPermission which)
    {
        var ct = HttpContext.RequestAborted;
        var ids = (request.EmployeeIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
            return BadRequest(new { error = "NoEmployees" });
        // The same ceiling as the bulk PIN reissue: a whole company at once is a legitimate first-day
        // action, beyond that it is a mistake or a script.
        if (ids.Count > 300)
            return BadRequest(new { error = "TooMany" });

        // The capability's own right, over each person's branch — the same rule as the manager's twin. For an
        // admin (and the Company administrator in Enforced) that is the whole company, so nobody is skipped.
        var scope = await LocationScopeRules.ScopeAsync(_db, User.EmployeeId(), User.Role(), RightFor(which), ct);
        var employees = (await _db.Employees.Where(e => ids.Contains(e.Id)).ToListAsync(ct))
            .Where(e => scope.Covers(e.LocationId))
            .ToList();
        var changed = ApplyPermission(employees, which, request.Allowed);

        if (changed > 0)
            await _db.SaveChangesAsync(ct);

        return Ok(new { changed, total = employees.Count, skipped = ids.Count - employees.Count, allowed = request.Allowed });
    }

    /// <summary>The permission-model right each bulk capability stands for — shared with the manager's twins so
    /// the two desks can never ask for different things.</summary>
    public static string RightFor(BulkPermission which) => which switch
    {
        BulkPermission.ShareDevice => AccessPermissions.DevicesShareGrant,
        BulkPermission.FieldCheckIn => AccessPermissions.FieldCheckInGrant,
        _ => throw new ArgumentOutOfRangeException(nameof(which), which, null),
    };

    /// <summary>Sets one capability across a list, returning how many rows actually moved. Shared with
    /// the manager's own bulk endpoint so the two can never mean different things.</summary>
    public static int ApplyPermission(IEnumerable<Employee> employees, BulkPermission permission, bool allowed)
    {
        var changed = 0;
        foreach (var e in employees)
        {
            var current = permission == BulkPermission.ShareDevice ? e.CanShareDevice : e.CanFieldCheckIn;
            if (current == allowed) continue;

            if (permission == BulkPermission.ShareDevice) e.CanShareDevice = allowed;
            else e.CanFieldCheckIn = allowed;
            changed++;
        }
        return changed;
    }

    // POST /api/admin/employees/bulk-schedule — put a list of people on one shift.
    //
    // Shifts became the way hours are described (85 people were moved onto named ones in a single
    // production migration), and per-day hours have just made a shift the only way to say something
    // like "08:00–18:00, but 09:00 at the weekend". Assigning one has stayed a per-person edit
    // though, which for a real crew — forty-six at Heydər Əliyev Mərkəzi — is forty-six passes
    // through a form whose request object null-defaults every field it is not given.
    //
    // Rows out of reach are SKIPPED rather than failing the call, the same as the bulk permission
    // grant: a shift pinned to a branch may only go to that branch's staff, and a filtered list will
    // sometimes carry somebody else. Refusing all of it would teach admins to stop using the button.
    [Permission(AccessPermissions.SchedulesAssign, AtCompany = true)]
    [HttpPost("bulk-schedule")]
    public async Task<IActionResult> BulkSchedule([FromBody] BulkScheduleRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var ids = (request.EmployeeIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
            return BadRequest(new { error = "NoEmployees" });
        if (ids.Count > 300)
            return BadRequest(new { error = "TooMany" });

        // Verified against the query-filtered set rather than trusted from the body: a shift id from
        // another company would otherwise be a tenant leak.
        Guid? scheduleLocationId = null;
        if (request.ScheduleId is Guid sid)
        {
            var schedule = await _db.Schedules.Templates()
                .Where(s => s.Id == sid)
                .Select(s => new { s.LocationId })
                .FirstOrDefaultAsync(ct);
            if (schedule is null)
                return BadRequest(new { error = "ScheduleNotFound" });
            scheduleLocationId = schedule.LocationId;
        }

        var employees = await _db.Employees.Where(e => ids.Contains(e.Id)).ToListAsync(ct);
        var catalogue = await _db.Schedules.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        var items = new List<ShiftPlanChangeItem>();
        int changed = 0, skipped = 0;
        foreach (var e in employees)
        {
            // The same branch rule the single edit uses, shared so the two can never drift.
            if (request.ScheduleId is not null
                && ScheduleAssignmentRule.Refusal(scheduleLocationId, e.LocationId) is not null)
            {
                skipped++;
                continue;
            }
            if (e.ScheduleId == request.ScheduleId) continue;
            // From today on, into the plan's history — the days before keep their shift (StandingShifts).
            if (await StandingShifts.ChangeAsync(_db, e, StandingShifts.StepsOf(request.ScheduleId), StandingShifts.Today(), catalogue, ct) is { } item)
                items.Add(item);
            changed++;
        }

        if (items.Count > 0)
        {
            var change = new ShiftPlanChange
            {
                CreatedByEmployeeId = User.EmployeeId(), People = items.Count, Days = 1,
                LocationId = employees.Select(x => x.LocationId).Distinct().Count() == 1 ? employees[0].LocationId : null,
                Summary = $"{items.Count} işçi: daimi növbə → {items[0].AfterLabel}",
            };
            foreach (var item in items) item.ChangeId = change.Id;
            _db.ShiftPlanChanges.Add(change);
            _db.ShiftPlanChangeItems.AddRange(items);
        }
        if (changed > 0) await _db.SaveChangesAsync(ct);
        return Ok(new { changed, skipped, total = employees.Count });
    }

    // POST /api/admin/employees/bulk-reset-pin — issue a fresh temporary PIN to many people at once
    // and return the whole list, in plaintext, exactly once.
    //
    // A temporary PIN is shown once and hashed immediately, which is right: it passes through several
    // hands and ends up written on paper, so storing it would make it a permanent weakness. The cost
    // of that is real, though, and it landed on the first company onboarded this way — nineteen people
    // were imported, the page was refreshed before the list was copied, and nineteen credentials were
    // gone. Not lost data, exactly: nobody had used them. But the only way back was nineteen separate
    // resets, and there were another hundred and seventy-eight people still to hand PINs to.
    //
    // So this does not recover anything — it reissues. Everyone named gets a NEW PIN, which means any
    // PIN already handed to them stops working, and the screen says so before it is pressed.
    [Permission(AccessPermissions.EmployeesResetPin, AtCompany = true, Twin = true)]
    [HttpPost("bulk-reset-pin")]
    public async Task<IActionResult> BulkResetPin([FromBody] BulkResetPinRequest request)
    {
        var ids = (request.EmployeeIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
            return BadRequest(new { error = "NoEmployees" });
        // A whole company at once is a legitimate first-day action; beyond that it is a mistake or a
        // script, and a response carrying a thousand live credentials is its own hazard.
        if (ids.Count > 300)
            return BadRequest(new { error = "TooMany" });

        var ct = HttpContext.RequestAborted;
        var employees = await _db.Employees.Where(e => ids.Contains(e.Id)).ToListAsync(ct);

        var issued = new List<object>();
        var skipped = new List<object>();

        foreach (var employee in employees)
        {
            // Every guard the single reset applies, per row — this endpoint hands back plaintext just
            // as that one does, so weakening any of them here would simply move the hole.
            if (employee.Id == User.EmployeeId())
            {
                skipped.Add(new { id = employee.Id, fullName = employee.FullName, reason = "CannotResetOwnPin" });
                continue;
            }
            if (_operatorIds.Contains(employee.Id))
            {
                skipped.Add(new { id = employee.Id, fullName = employee.FullName, reason = "CannotManageOperator" });
                continue;
            }
            if (ImpersonationRefusal(employee) is not null)
            {
                skipped.Add(new { id = employee.Id, fullName = employee.FullName, reason = "NotDuringImpersonation" });
                continue;
            }
            if (employee.ActivatedAtUtc is null)
            {
                skipped.Add(new { id = employee.Id, fullName = employee.FullName, reason = "NotActivated" });
                continue;
            }
            if (!await LocationScopeRules.CanManageEmployeeAsync(_db, User.EmployeeId(), User.Role(), employee.Id, ct))
            {
                skipped.Add(new { id = employee.Id, fullName = employee.FullName, reason = "OutOfScope" });
                continue;
            }

            var pin = PinRules.Generate();
            employee.PasswordHash = _passwordHasher.Hash(pin);
            employee.MustChangePin = true;
            employee.TokenVersion++;

            LoginLockout.Forget(_lockout, employee);

            issued.Add(new
            {
                id = employee.Id,
                fullName = employee.FullName,
                phoneNumber = employee.PhoneNumber,
                tempPin = pin,
            });
        }

        // One save for the batch: a half-issued list is a list where some of the PINs on the paper
        // are the live ones and some are not, and nothing on screen would say which.
        await _db.SaveChangesAsync(ct);

        _db.AuditLogs.Add(new AuditLog
        {
            EmployeeId = User.EmployeeId(),
            EventType = AuditEventType.BulkPinReset,
            Reason = $"Toplu PIN: {issued.Count} nəfərə yeni müvəqqəti PIN verildi"
                      + (skipped.Count > 0 ? $", {skipped.Count} buraxıldı" : string.Empty),
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
        });
        await _db.SaveChangesAsync(ct);

        return Ok(new { issued, skipped });
    }

    /// <summary>
    /// Assigns (or clears) the employee's named shift. Returns an error code, or null on success.
    ///
    /// A shift from another company would be an outright tenant leak, so the id is verified against
    /// the query-filtered set rather than trusted from the body.
    /// </summary>
    private async Task<string?> ApplyScheduleAsync(Employee employee, Guid? scheduleId)
    {
        if (scheduleId is not Guid id)
        {
            await StandingShifts.SetFromFormAsync(_db, employee, null, User.EmployeeId(), HttpContext.RequestAborted);
            return null;
        }
        var schedule = await _db.Schedules.Templates()
            .Where(s => s.Id == id)
            .Select(s => new { s.LocationId })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);
        if (schedule is null)
            return "ScheduleNotFound";

        // A shift pinned to a branch is offered only to that branch's staff — see ScheduleAssignmentRule,
        // which the manager path shares so the two can never drift apart.
        if (ScheduleAssignmentRule.Refusal(schedule.LocationId, employee.LocationId) is { } branchRefusal)
            return branchRefusal;

        // From today on: the days before keep the shift they were worked on (StandingShifts).
        await StandingShifts.SetFromFormAsync(_db, employee, id, User.EmployeeId(), HttpContext.RequestAborted);
        return null;
    }
}
