using AttendanceQR.Api.Approvals;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Hr;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain;
using AttendanceQR.Domain.Access;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Hr;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Controllers;

/// <summary>
/// The HR card and the HR list (HR Faza 1A, 29.12.2026): a person's time at the company and work year, worked out from
/// their hire and leaving dates, and their prior service as HR entered it from a document.
///
/// <list type="bullet">
/// <item><b>A company's own switch.</b> Behind <see cref="TenantFeatures.HrLeave"/>, off for every company until the
/// operator turns it on; off, every endpoint here is 403 and nothing is deleted.</item>
/// <item><b>Company administrators only.</b> Admin-only, company-wide (<c>AtCompany</c>): in Legacy mode the Admin role;
/// in Enforced the company administrator, who holds both HR rights. A branch manager sees none of it (the owner's
/// decision 3) — not their people's cards, not the list.</item>
/// <item><b>Nobody edits their own card</b> (decision 4): extra prior service on one's own card is, later, extra leave.
/// </item>
/// <item><b>Panel-only accounts are not HR's</b> (decision 10): they are kept off the list and their card cannot be
/// written.</item>
/// <item><b>Nothing is derived.</b> The time at the company and the work year come from <see cref="Employee.HireDate"/>
/// and <see cref="Employee.TerminationDate"/> only; with no hire date there is none, never a date made up from the
/// account. They are calendar time, shown for information — not the service a leave is counted from, which is the leave
/// rules' to define (1B).</item>
/// </list>
/// </summary>
[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/hr")]
[RequireFeature(TenantFeatures.HrLeave)]
public class AdminHrController : ControllerBase
{
    /// <summary>The most years of prior service the card takes: a working life, not a typo's extra digit.</summary>
    public const int MaxPriorYears = 60;

    private readonly AppDbContext _db;
    private readonly TimeZoneInfo _timeZone;
    private readonly TimeProvider _clock;
    private readonly string[] _hiddenEmails;

    public AdminHrController(AppDbContext db, AppOptions options, TimeProvider? clock = null)
    {
        _db = db;
        _timeZone = TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone);
        _clock = clock ?? TimeProvider.System;
        _hiddenEmails = options.HiddenEmailList();
    }

    private Guid Me => User.EmployeeId();

    /// <summary>Today in the company's calendar, not the server's: at 01:00 in Baku it is already tomorrow there.</summary>
    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_clock.GetUtcNow().UtcDateTime, _timeZone));

    /// <summary>
    /// The HR list: the company's people with their HR facts, narrowed and paged in SQL like the roster. Panel-only
    /// accounts and the platform's own (AppOptions.HiddenEmails) are not on it.
    ///
    /// <paramref name="status"/> is about the ACCOUNT — «active» (the default), «inactive», «all» — never about leaving:
    /// an account switched off is not a person who left, and one who left may still have theirs on. <paramref name="gap"/>
    /// narrows to the people HR still has to complete: «noHireDate» — no hire date; «incomplete» — any gap (no hire date,
    /// prior service not known, or a leaving date before the hire date). <c>counts</c> are the same list under each gap
    /// filter, so the filter shows how many it holds before it is pressed.
    /// </summary>
    [Permission(AccessPermissions.HrProfileView, AtCompany = true)]
    [HttpGet("employees")]
    public async Task<IActionResult> List(
        [FromQuery] string? search = null,
        [FromQuery] Guid? locationId = null,
        [FromQuery] string? status = null,
        [FromQuery] string? gap = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25)
    {
        var ct = HttpContext.RequestAborted;
        page = page < 1 ? 1 : page;
        pageSize = pageSize is < 1 or > 200 ? 25 : pageSize;

        var people = _db.Employees.AsNoTracking()
            .Where(e => !e.PanelOnly)
            .Where(e => e.Email == null || !_hiddenEmails.Contains(e.Email.ToLower()));
        people = status switch
        {
            "inactive" => people.Where(e => !e.IsActive),
            "all" => people,
            _ => people.Where(e => e.IsActive),
        };
        if (locationId is Guid branch)
            people = people.Where(e => e.LocationId == branch);
        if (!string.IsNullOrWhiteSpace(search))
        {
            // The roster's rule (SearchText): one fold on both sides, so «İsmayılov» finds İsmayılov.
            var s = SearchText.Fold(search.Trim());
            people = people.Where(e =>
                SearchText.Fold(e.FullName).Contains(s)
                || (e.Position != null && SearchText.Fold(e.Position).Contains(s)));
        }

        var noHireDate = people.Where(e => e.HireDate == null);
        var incomplete = people.Where(e =>
            e.HireDate == null
            || (e.TerminationDate != null && e.TerminationDate < e.HireDate)
            || !_db.EmployeeHrProfiles.Any(p => p.EmployeeId == e.Id && p.PriorServiceYears != null));

        var counts = new
        {
            all = await people.CountAsync(ct),
            noHireDate = await noHireDate.CountAsync(ct),
            incomplete = await incomplete.CountAsync(ct),
        };
        var (filtered, total) = gap switch
        {
            "noHireDate" => (noHireDate, counts.noHireDate),
            "incomplete" => (incomplete, counts.incomplete),
            _ => (people, counts.all),
        };

        var rows = await ByName(filtered)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(e => new
            {
                e.Id,
                e.FullName,
                e.Position,
                e.LocationId,
                e.IsActive,
                e.HireDate,
                e.TerminationDate,
                Card = _db.EmployeeHrProfiles
                    .Where(p => p.EmployeeId == e.Id)
                    .Select(p => new { p.PriorServiceYears, p.PriorServiceMonths, p.PriorServiceDays, p.PriorServiceSource })
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        // Eighty rows at most; read once for the page rather than joined per row (as the roster does).
        var branchNames = await _db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var today = Today;
        var items = rows.Select(r =>
        {
            var timeline = EmploymentTimeline.For(r.HireDate, r.TerminationDate, today);
            var prior = r.Card is { PriorServiceYears: { } y, PriorServiceMonths: { } m, PriorServiceDays: { } d, PriorServiceSource: { } src }
                ? new HrProfileAudit.Prior(y, m, d, src)
                : null;
            return new
            {
                id = r.Id,
                fullName = r.FullName,
                position = r.Position,
                locationId = r.LocationId,
                locationName = branchNames.GetValueOrDefault(r.LocationId),
                isActive = r.IsActive,
                hireDate = r.HireDate,
                terminationDate = r.TerminationDate,
                state = timeline.State.ToString(),
                timeAtCompany = SpanJson(timeline.TimeAtCompany),
                workYear = WorkYearJson(timeline.WorkYear),
                priorService = prior,
                gaps = Gaps(timeline.State, prior),
            };
        }).ToList();

        return Ok(new { items, total, page, pageSize, counts, asOf = today });
    }

    /// <summary>
    /// A person's HR card. The hire and leaving dates themselves are not repeated here — the profile shows them on their
    /// own card, the one place they are edited; this shows what follows from them, and the prior service.
    /// </summary>
    [Permission(AccessPermissions.HrProfileView, AtCompany = true)]
    [HttpGet("employees/{id:guid}")]
    public async Task<IActionResult> Card(Guid id)
    {
        var card = await CardAsync(id, HttpContext.RequestAborted);
        return card is null ? NotFound(new { error = "EmployeeNotFound" }) : Ok(card);
    }

    /// <summary>
    /// Sets, changes or clears the prior service on a person's card. In this order: the person (404); a panel-only
    /// account (400 «PanelOnlyAccount»); one's own card (403 «OwnHrProfile»); the value — years 0–60, months 0–11, days
    /// 0–30, a source the enum names (400); the card's version as the screen read it (409 «VersionConflict» with the
    /// current one); nothing changed (200, no row, no reason asked); a reason, required and at most 300 characters (400).
    ///
    /// Saved with its audit row in one SaveChanges. Two admins saving the same card at once: one wins, the other gets the
    /// 409 — whether the card already existed (the version is the concurrency token) or both were making it (the key).
    /// </summary>
    [Permission(AccessPermissions.HrProfileManage, AtCompany = true)]
    [HttpPut("employees/{id:guid}/prior-service")]
    public async Task<IActionResult> SetPriorService(Guid id, [FromBody] HrPriorServiceRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var person = await _db.Employees.AsNoTracking()
            .Where(e => e.Id == id)
            .Select(e => new { e.Id, e.TenantId, e.PanelOnly })
            .FirstOrDefaultAsync(ct);
        if (person is null)
            return NotFound(new { error = "EmployeeNotFound" });
        if (person.PanelOnly)
            return BadRequest(new { error = "PanelOnlyAccount" });
        if (person.Id == Me)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "OwnHrProfile" });

        HrProfileAudit.Prior? after = null;
        if (request.PriorService is { } p)
        {
            if (p.Years is < 0 or > MaxPriorYears || p.Months is < 0 or > 11 || p.Days is < 0 or > 30)
                return BadRequest(new { error = "PriorServiceOutOfRange", maxYears = MaxPriorYears });
            if (!Enum.IsDefined(p.Source))
                return BadRequest(new { error = "PriorServiceSourceInvalid" });
            after = new HrProfileAudit.Prior(p.Years, p.Months, p.Days, p.Source);
        }

        var card = await _db.EmployeeHrProfiles.FirstOrDefaultAsync(c => c.EmployeeId == id, ct);
        var current = card?.Version ?? 0;
        if (request.Version != current)
            return Conflict(new { error = "VersionConflict", version = current });

        var before = PriorOf(card);
        if (before == after)
            return Ok(await CardAsync(id, ct));

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            return BadRequest(new { error = "ReasonRequired" });
        if (reason.Length > HrProfileAudit.MaxReasonLength)
            return BadRequest(new { error = "ReasonTooLong", max = HrProfileAudit.MaxReasonLength });

        var now = _clock.GetUtcNow().UtcDateTime;
        if (card is null)
        {
            card = new EmployeeHrProfile { EmployeeId = id, TenantId = person.TenantId };
            _db.EmployeeHrProfiles.Add(card);
        }
        else
        {
            // Compare against the version the SCREEN read, not the one loaded a moment ago: a save that lands between
            // the two is caught by the database, not missed.
            _db.Entry(card).Property(c => c.Version).OriginalValue = request.Version;
        }

        card.PriorServiceYears = (short?)after?.Years;
        card.PriorServiceMonths = (short?)after?.Months;
        card.PriorServiceDays = (short?)after?.Days;
        card.PriorServiceSource = after?.Source;
        card.PriorServiceConfirmedById = after is null ? null : Me;
        card.PriorServiceConfirmedAtUtc = after is null ? null : now;
        card.UpdatedById = Me;
        card.UpdatedAtUtc = now;
        card.Version = current + 1;

        HrProfileAudit.AddIfChanged(_db, User, ClientIp(), person.TenantId, id, before, after, reason,
            HrProfileAudit.Via.AdminPriorService);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { error = "VersionConflict" });
        }
        catch (DbUpdateException ex) when (ChangeRequestDesk.UniqueViolation(ex) is not null)
        {
            // Both were making the card: the other save made it first. The same answer as a stale version.
            return Conflict(new { error = "VersionConflict" });
        }
        return Ok(await CardAsync(id, ct));
    }

    /// <summary>Every recorded change of the person's card, newest first: before, after, the reason, who.</summary>
    [Permission(AccessPermissions.HrProfileView, AtCompany = true)]
    [HttpGet("employees/{id:guid}/history")]
    public async Task<IActionResult> History(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        if (!await _db.Employees.AnyAsync(e => e.Id == id, ct))
            return NotFound(new { error = "EmployeeNotFound" });
        return Ok(await HrProfileAudit.HistoryAsync(_db, id, ct));
    }

    // ---- the card ---------------------------------------------------------------------------------------------------

    private async Task<object?> CardAsync(Guid id, CancellationToken ct)
    {
        var person = await _db.Employees.AsNoTracking()
            .Where(e => e.Id == id)
            .Select(e => new { e.Id, e.IsActive, e.PanelOnly, e.HireDate, e.TerminationDate })
            .FirstOrDefaultAsync(ct);
        if (person is null)
            return null;

        var self = person.Id == Me;
        if (person.PanelOnly)
        {
            // Not HR's (decision 10): said so, and nothing of HR's shown or offered.
            return new
            {
                employeeId = person.Id, tracked = false, panelOnly = true, isActive = person.IsActive, isSelf = self,
                canEdit = false, state = (string?)null, timeAtCompany = (object?)null, workYear = (object?)null,
                priorService = (HrProfileAudit.Prior?)null, confirmedByName = (string?)null,
                confirmedAtUtc = (DateTime?)null, gaps = Array.Empty<string>(), version = 0, asOf = Today,
            };
        }

        var card = await _db.EmployeeHrProfiles.AsNoTracking().FirstOrDefaultAsync(c => c.EmployeeId == id, ct);
        var prior = PriorOf(card);
        var confirmedBy = card?.PriorServiceConfirmedById is Guid by
            ? await _db.Employees.AsNoTracking().Where(e => e.Id == by).Select(e => e.FullName).FirstOrDefaultAsync(ct)
            : null;
        var today = Today;
        var timeline = EmploymentTimeline.For(person.HireDate, person.TerminationDate, today);
        return new
        {
            employeeId = person.Id,
            tracked = true,
            panelOnly = false,
            isActive = person.IsActive,
            isSelf = self,
            // Whoever reaches this endpoint holds both HR rights (see the class); what is left is the person.
            canEdit = !self,
            state = timeline.State.ToString(),
            timeAtCompany = SpanJson(timeline.TimeAtCompany),
            workYear = WorkYearJson(timeline.WorkYear),
            priorService = prior,
            confirmedByName = prior is null ? null : confirmedBy,
            confirmedAtUtc = prior is null ? null : SpecifyUtc(card!.PriorServiceConfirmedAtUtc),
            gaps = Gaps(timeline.State, prior),
            version = card?.Version ?? 0,
            asOf = today,
        };
    }

    private static HrProfileAudit.Prior? PriorOf(EmployeeHrProfile? card) =>
        card is { PriorServiceYears: { } y, PriorServiceMonths: { } m, PriorServiceDays: { } d, PriorServiceSource: { } src }
            ? new HrProfileAudit.Prior(y, m, d, src)
            : null;

    /// <summary>What HR still has to fill in, by name, for the card and the list to say: «HireDate» (no hire date),
    /// «Dates» (a leaving date before the hire date), «PriorService» (prior service not known).</summary>
    private static string[] Gaps(EmploymentState state, HrProfileAudit.Prior? prior)
    {
        var gaps = new List<string>(3);
        if (state == EmploymentState.NoHireDate)
            gaps.Add("HireDate");
        if (state == EmploymentState.DatesInconsistent)
            gaps.Add("Dates");
        if (prior is null)
            gaps.Add("PriorService");
        return gaps.ToArray();
    }

    private static object? SpanJson(CalendarSpan? span) =>
        span is { } s ? new { years = s.Years, months = s.Months, days = s.Days } : null;

    private static object? WorkYearJson(WorkYear? year) =>
        year is { } y ? new { number = y.Number, start = y.Start, end = y.End, endsAtTermination = y.EndsAtTermination } : null;

    private static DateTime? SpecifyUtc(DateTime? at) => at is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;

    /// <summary>Ordered as an Azerbaijani reader expects, in the database — the roster's rule (AdminController.ByName).</summary>
    private IOrderedQueryable<Employee> ByName(IQueryable<Employee> q) =>
        _db.Database.IsRelational()
            ? q.OrderBy(e => EF.Functions.Collate(e.FullName, AdminController.AzCollation)).ThenBy(e => e.Id)
            : q.OrderBy(e => e.FullName).ThenBy(e => e.Id);

    private string? ClientIp() => HttpContext.Connection.RemoteIpAddress?.ToString();
}
