using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0A: the day-leave endpoints as they behave TODAY, before any of their code is moved. Two companies; in the
/// first, two branches, an admin, a manager with a colleague, a manager of the other branch, staff, a switched-off
/// employee and a platform operator's row — the people the admin and manager desks treat differently.
///
/// Every test that builds on this pins what the endpoints answer now. Where today's answer is a known gap rather than a
/// rule (docs: HR Faza 0 plan, G1–G9) the test says so and carries <c>[Trait("Category", "KnownGap")]</c>: it is there
/// so a later change to that answer is made on purpose, not so the gap is kept.
/// </summary>
internal sealed class LeaveWorld : IDisposable
{
    public static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-0000001ea0a1");
    public static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-0000001ea0b2");

    /// <summary>Baku's today — the endpoints decide past/future by it, and CI runs in UTC.</summary>
    public static DateOnly Today => ScheduleRevisions.Today(ScheduleRevisions.Zone("Asia/Baku"));

    /// <summary>Far enough ahead that no test date is ever in the past, so no rebuild runs unless a test wants one.</summary>
    public static readonly DateOnly Future = new(2031, 3, 10);

    private readonly string _name = $"leave-world-{Guid.NewGuid()}";
    private readonly InMemoryDatabaseRoot _root = new();
    private readonly List<AppDbContext> _open = [];

    public Guid BranchA1 { get; } = Guid.NewGuid();
    public Guid BranchA2 { get; } = Guid.NewGuid();
    public Guid BranchB { get; } = Guid.NewGuid();

    /// <summary>Company A's admin; clocks in at A1.</summary>
    public Guid Admin { get; } = Guid.NewGuid();
    /// <summary>Manages A1, works at A1.</summary>
    public Guid Manager { get; } = Guid.NewGuid();
    /// <summary>A second manager at A1 who manages nothing — the first manager's colleague.</summary>
    public Guid Colleague { get; } = Guid.NewGuid();
    /// <summary>Manages A2, works at A2.</summary>
    public Guid OtherManager { get; } = Guid.NewGuid();
    public Guid Staff1 { get; } = Guid.NewGuid();
    public Guid Staff2 { get; } = Guid.NewGuid();
    /// <summary>Plain staff at A2 — another branch for <see cref="Manager"/>.</summary>
    public Guid StaffA2 { get; } = Guid.NewGuid();
    /// <summary>At A1, switched off.</summary>
    public Guid Inactive { get; } = Guid.NewGuid();
    /// <summary>A platform operator's row at A1, an ordinary Employee by role.</summary>
    public Guid Operator { get; } = Guid.NewGuid();
    public Guid AdminB { get; } = Guid.NewGuid();
    public Guid StaffB { get; } = Guid.NewGuid();

    public RecordingSummaries Summaries { get; } = new();

    public AppOptions Options => new() { TimeZone = "Asia/Baku", SuperAdminEmployeeIds = Operator.ToString() };

    public LeaveWorld()
    {
        using var db = Context(TenantA);
        db.Tenants.Add(new Tenant { Id = TenantA, Name = "A", Slug = "leave-a", DisplayName = "A", IsActive = true });
        db.Tenants.Add(new Tenant { Id = TenantB, Name = "B", Slug = "leave-b", DisplayName = "B", IsActive = true });
        db.Locations.Add(Branch(BranchA1, TenantA, "Mərkəz"));
        db.Locations.Add(Branch(BranchA2, TenantA, "Sahil"));
        db.Locations.Add(Branch(BranchB, TenantB, "Başqa şirkət"));

        Person(db, Admin, TenantA, "Admin Əliyev", EmployeeRole.Admin, BranchA1);
        Person(db, Manager, TenantA, "Menecer Həsənov", EmployeeRole.Manager, BranchA1);
        Person(db, Colleague, TenantA, "Həmkar Menecer", EmployeeRole.Manager, BranchA1);
        Person(db, OtherManager, TenantA, "Sahil Meneceri", EmployeeRole.Manager, BranchA2);
        Person(db, Staff1, TenantA, "Birinci İşçi", EmployeeRole.Employee, BranchA1);
        Person(db, Staff2, TenantA, "İkinci İşçi", EmployeeRole.Employee, BranchA1);
        Person(db, StaffA2, TenantA, "Sahil İşçisi", EmployeeRole.Employee, BranchA2);
        Person(db, Inactive, TenantA, "Deaktiv İşçi", EmployeeRole.Employee, BranchA1, active: false);
        Person(db, Operator, TenantA, "Platforma Operatoru", EmployeeRole.Employee, BranchA1);
        Person(db, AdminB, TenantB, "B Admini", EmployeeRole.Admin, BranchB);
        Person(db, StaffB, TenantB, "B İşçisi", EmployeeRole.Employee, BranchB);

        db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantA, EmployeeId = Manager, LocationId = BranchA1 });
        db.ManagedLocations.Add(new ManagedLocation { TenantId = TenantA, EmployeeId = OtherManager, LocationId = BranchA2 });
        db.SaveChanges();
    }

    private static Location Branch(Guid id, Guid tenant, string name) => new()
    {
        Id = id, TenantId = tenant, Name = name, Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
        ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15,
        WorkDaysMask = 127, QrVersion = 1, IsActive = true,
    };

    private static void Person(AppDbContext db, Guid id, Guid tenant, string name, EmployeeRole role, Guid branch, bool active = true) =>
        db.Employees.Add(new Employee
        {
            Id = id, TenantId = tenant, FullName = name, Email = $"{id:N}@leave.local", Role = role, LocationId = branch,
            IsActive = active, PasswordHash = "hashed:1234", ActivatedAtUtc = DateTime.UtcNow.AddYears(-1),
        });

    public AppDbContext Context(Guid tenantId, IInterceptor? interceptor = null)
    {
        var tenant = new TenantContext();
        tenant.Resolve(tenantId);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root);
        if (interceptor is not null)
            options.AddInterceptors(interceptor);
        var db = new AppDbContext(options.Options, tenant);
        _open.Add(db);
        return db;
    }

    public AdminLeaveController AdminDesk(Guid? who = null, Guid? tenant = null, CancellationToken aborted = default) =>
        new(Context(tenant ?? TenantA), Summaries, Options)
        {
            ControllerContext = As(who ?? Admin, EmployeeRole.Admin, aborted),
        };

    /// <summary>The manager desk as <paramref name="who"/>. Built without the lock-out store, so it compiles on main too.</summary>
    public ManagerController Desk(Guid? who = null, Guid? tenant = null) =>
        new(Context(tenant ?? TenantA), new Hasher(), Summaries, Options)
        {
            ControllerContext = As(who ?? Manager, EmployeeRole.Manager, default),
        };

    public static ControllerContext As(Guid id, EmployeeRole role, CancellationToken aborted) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", id.ToString()), new Claim("role", role.ToString())], "test")),
            RequestAborted = aborted,
        },
    };

    public LeaveRecord Seed(Guid employee, DateOnly from, DateOnly to, LeaveType type = LeaveType.Vacation, Guid? tenant = null)
    {
        using var db = Context(tenant ?? TenantA);
        var leave = new LeaveRecord
        {
            TenantId = tenant ?? TenantA, EmployeeId = employee, FromDate = from, ToDate = to, Type = type,
            CreatedByEmployeeId = Admin,
        };
        db.LeaveRecords.Add(leave);
        db.SaveChanges();
        return leave;
    }

    /// <summary>Every leave row in the store, both companies — what was really written.</summary>
    public List<LeaveRecord> AllLeaves()
    {
        using var db = Context(TenantA);
        return db.LeaveRecords.IgnoreQueryFilters().AsNoTracking().ToList();
    }

    public List<PendingSummaryRebuild> AllNotes()
    {
        using var db = Context(TenantA);
        return db.PendingSummaryRebuilds.IgnoreQueryFilters().AsNoTracking().ToList();
    }

    public void Update(Action<AppDbContext> change, Guid? tenant = null)
    {
        using var db = Context(tenant ?? TenantA);
        change(db);
        db.SaveChanges();
    }

    /// <summary>Names for the ids a response may carry, so a contract can be written down as text.</summary>
    public IReadOnlyDictionary<Guid, string> Names => new Dictionary<Guid, string>
    {
        [Admin] = "Admin", [Manager] = "Manager", [Colleague] = "Colleague", [OtherManager] = "OtherManager",
        [Staff1] = "Staff1", [Staff2] = "Staff2", [StaffA2] = "StaffA2", [Inactive] = "Inactive",
        [Operator] = "Operator", [AdminB] = "AdminB", [StaffB] = "StaffB",
    };

    public static LeaveRecordRequest Request(Guid[] who, DateOnly from, DateOnly to, LeaveType type = LeaveType.Vacation,
        string? note = null) => new(who[0], from, to, type, note, who);

    public void Dispose()
    {
        foreach (var db in _open)
            db.Dispose();
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "hashed:" + password;
        public bool Verify(string hash, string password) => hash == "hashed:" + password;
    }
}

/// <summary>The daily-summary service the endpoints call after a save: records which days it was asked to rebuild.</summary>
internal sealed class RecordingSummaries : IDailySummaryService
{
    public List<DateOnly> Rebuilt { get; } = [];
    public bool Fail { get; set; }

    public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default)
    {
        if (Fail)
            throw new InvalidOperationException("simulated: the rebuild of this day failed");
        Rebuilt.Add(date);
        return Task.FromResult(1);
    }
}

/// <summary>What the client receives: the status, and the body exactly as the API's JSON settings write it.</summary>
internal static class Http
{
    /// <summary>MVC's defaults (camelCase) plus the converter Program.cs adds (enums as names).</summary>
    public static readonly JsonSerializerOptions Mvc = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static int Status(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new InvalidOperationException($"unexpected result {result.GetType().Name}"),
    };

    /// <summary>
    /// The same settings, but Azerbaijani letters written as letters. The API sends «İ» as \u0130 (MVC's default encoder);
    /// the client reads both as the same text, and only the field names, their order and their values are the contract.
    /// </summary>
    private static readonly JsonSerializerOptions Readable = new(Mvc) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Json(IActionResult result) => JsonSerializer.Serialize(((ObjectResult)result).Value, Readable);

    public static JsonElement Body(IActionResult result) => JsonDocument.Parse(Json(result)).RootElement.Clone();

    public static string? Error(IActionResult result) =>
        Body(result) is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("error", out var e) ? e.GetString() : null;

    /// <summary>
    /// The body with every person's id replaced by their name in <paramref name="names"/>, any other id (a new leave's)
    /// by «#id», and times by «#t» — the parts that change from run to run.
    /// </summary>
    public static string Contract(IActionResult result, IReadOnlyDictionary<Guid, string> names)
    {
        var json = Json(result);
        foreach (var (id, name) in names)
            json = json.Replace(id.ToString(), name, StringComparison.OrdinalIgnoreCase);
        json = Regex.Replace(json, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", "#id");
        return Regex.Replace(json, "\"createdAtUtc\":\"[^\"]+\"", "\"createdAtUtc\":\"#t\"");
    }
}
