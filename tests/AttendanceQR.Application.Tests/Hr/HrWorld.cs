using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Tests.Postgres;
using AttendanceQR.Application.Common;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace AttendanceQR.Application.Tests.Hr;

/// <summary>
/// HR Faza 1A's two companies. In the first: an admin and a second admin, a branch manager, and people in each state the
/// HR card has to tell apart — hired years ago, never given a hire date, left, switched off without leaving, a panel-only
/// account, the platform's own account (AppOptions.HiddenEmails), and somebody at the second branch. In the second
/// company: an admin and one person, who must never be seen from the first.
///
/// The clock stands at 28 December 20:30 UTC — already 29 December in Baku — so a count made by the server's calendar
/// instead of the company's is a day short and shows.
///
/// The same world in the in-memory store (<c>new HrWorld()</c>) or in a real PostgreSQL database of its own
/// (<see cref="OnPostgresAsync"/>), for what only the database decides: the version check under two saves at once, the
/// check constraint, the foreign keys, the collation and the query's translation.
/// </summary>
internal sealed class HrWorld : IDisposable, IAsyncDisposable
{
    public static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-0000000f1aa1");
    public static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-0000000f1ab2");

    public static readonly DateTimeOffset Now = new(2026, 12, 28, 20, 30, 0, TimeSpan.Zero);
    public static readonly DateOnly Today = new(2026, 12, 29);
    public const string PlatformEmail = "root@qrlog.local";

    private readonly string _name = $"hr-world-{Guid.NewGuid()}";
    private readonly InMemoryDatabaseRoot _root = new();
    private readonly List<AppDbContext> _open = [];
    private readonly PgDatabase? _pg;

    public Guid BranchA1 { get; } = Guid.NewGuid();
    public Guid BranchA2 { get; } = Guid.NewGuid();
    public Guid BranchB { get; } = Guid.NewGuid();

    public Guid Admin { get; } = Guid.NewGuid();
    public Guid SecondAdmin { get; } = Guid.NewGuid();
    public Guid Manager { get; } = Guid.NewGuid();
    /// <summary>Hired 15.03.2021 — five years, nine months and fifteen days on 29.12.2026.</summary>
    public Guid Staff { get; } = Guid.NewGuid();
    /// <summary>No hire date.</summary>
    public Guid NoHire { get; } = Guid.NewGuid();
    /// <summary>Hired 01.01.2020, left 30.06.2025; account still on.</summary>
    public Guid Leaver { get; } = Guid.NewGuid();
    /// <summary>Hired 10.05.2022, account switched off, no leaving date.</summary>
    public Guid SwitchedOff { get; } = Guid.NewGuid();
    public Guid Panel { get; } = Guid.NewGuid();
    public Guid Platform { get; } = Guid.NewGuid();
    /// <summary>At the second branch, hired 01.09.2024.</summary>
    public Guid StaffA2 { get; } = Guid.NewGuid();
    public Guid AdminB { get; } = Guid.NewGuid();
    public Guid StaffB { get; } = Guid.NewGuid();

    public AppOptions Options => new() { TimeZone = "Asia/Baku", HiddenEmails = PlatformEmail };

    public HrWorld() : this(null)
    {
    }

    /// <summary>The world in a PostgreSQL database of its own, cloned from the migrated template (PgDatabase).</summary>
    public static async Task<HrWorld> OnPostgresAsync() => new(await PgDatabase.CreateAsync());

    private HrWorld(PgDatabase? pg)
    {
        _pg = pg;
        using var db = Context(TenantA);
        db.Tenants.Add(new Tenant { Id = TenantA, Name = "A", Slug = "hr-a", DisplayName = "A", IsActive = true });
        db.Tenants.Add(new Tenant { Id = TenantB, Name = "B", Slug = "hr-b", DisplayName = "B", IsActive = true });
        db.Locations.Add(Branch(BranchA1, TenantA, "Mərkəz"));
        db.Locations.Add(Branch(BranchA2, TenantA, "Sahil"));
        db.Locations.Add(Branch(BranchB, TenantB, "Başqa şirkət"));

        Person(db, Admin, TenantA, "Admin Əliyev", EmployeeRole.Admin, BranchA1, hire: new DateOnly(2019, 2, 1));
        Person(db, SecondAdmin, TenantA, "İkinci Admin", EmployeeRole.Admin, BranchA1);
        Person(db, Manager, TenantA, "Menecer Həsənov", EmployeeRole.Manager, BranchA1);
        Person(db, Staff, TenantA, "İsmayılov Vüsal", EmployeeRole.Employee, BranchA1, hire: new DateOnly(2021, 3, 15),
            position: "Operator");
        Person(db, NoHire, TenantA, "Babayev Elçin", EmployeeRole.Employee, BranchA1);
        Person(db, Leaver, TenantA, "Çələbiyev Orxan", EmployeeRole.Employee, BranchA1, hire: new DateOnly(2020, 1, 1),
            termination: new DateOnly(2025, 6, 30));
        Person(db, SwitchedOff, TenantA, "Deaktiv Kamran", EmployeeRole.Employee, BranchA1, active: false,
            hire: new DateOnly(2022, 5, 10));
        Person(db, Panel, TenantA, "Panel Hesabı", EmployeeRole.Admin, BranchA1, panelOnly: true, hire: new DateOnly(2023, 1, 1));
        Person(db, Platform, TenantA, "Platforma", EmployeeRole.Employee, BranchA1, email: PlatformEmail);
        Person(db, StaffA2, TenantA, "Sahil İşçisi", EmployeeRole.Employee, BranchA2, hire: new DateOnly(2024, 9, 1));
        Person(db, AdminB, TenantB, "B Admini", EmployeeRole.Admin, BranchB);
        Person(db, StaffB, TenantB, "B İşçisi", EmployeeRole.Employee, BranchB, hire: new DateOnly(2018, 4, 4));
        db.SaveChanges();
    }

    private static Location Branch(Guid id, Guid tenant, string name) => new()
    {
        Id = id, TenantId = tenant, Name = name, Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
        ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0), LateThresholdMinutes = 15,
        WorkDaysMask = 127, QrVersion = 1, IsActive = true,
    };

    private static void Person(
        AppDbContext db, Guid id, Guid tenant, string name, EmployeeRole role, Guid branch, bool active = true,
        bool panelOnly = false, DateOnly? hire = null, DateOnly? termination = null, string? position = null,
        string? email = null) =>
        db.Employees.Add(new Employee
        {
            Id = id, TenantId = tenant, FullName = name, Email = email ?? $"{id:N}@hr.local", Role = role,
            LocationId = branch, IsActive = active, PanelOnly = panelOnly, HireDate = hire, TerminationDate = termination,
            Position = position, PasswordHash = "hashed:1234", ActivatedAtUtc = DateTime.UtcNow.AddYears(-1),
            PhoneNumber = "+99450" + Random.Shared.Next(1000000, 9999999),
        });

    /// <summary>A context — in PostgreSQL, a connection — of its own, in <paramref name="tenantId"/>'s company.</summary>
    public AppDbContext Context(Guid tenantId, params IInterceptor[] interceptors)
    {
        var tenant = new TenantContext();
        tenant.Resolve(tenantId);
        var db = _pg is not null
            ? _pg.Context(tenant, interceptors)
            : new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root).AddInterceptors(interceptors).Options,
                tenant);
        lock (_open)
            _open.Add(db);
        return db;
    }

    /// <summary>The HR desk as <paramref name="who"/> (an admin by default); <paramref name="supportOperator"/> puts it
    /// inside a support session, as the token's «imp» claim does.</summary>
    public AdminHrController Desk(
        Guid? who = null, Guid? tenant = null, Guid? supportOperator = null, IInterceptor? interceptor = null)
    {
        var claims = new List<Claim> { new("sub", (who ?? Admin).ToString()), new("role", nameof(EmployeeRole.Admin)) };
        if (supportOperator is Guid op)
            claims.Add(new Claim("imp", op.ToString()));
        var db = interceptor is null ? Context(tenant ?? TenantA) : Context(tenant ?? TenantA, interceptor);
        return new AdminHrController(db, Options, new Clock(Now))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                    Connection = { RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.9") },
                },
            },
        };
    }

    /// <summary>Turns the company's HR switch on or off, as the operator console writes it (the opt-in list).</summary>
    public void HrSwitch(Guid tenant, bool on)
    {
        using var db = Context(tenant);
        var row = db.Tenants.Single(t => t.Id == tenant);
        row.EnabledFeatures = on ? TenantFeatures.HrLeave : null;
        db.SaveChanges();
    }

    /// <summary>Every audit row in the store, both companies — what was really written.</summary>
    public List<AuditLog> AuditRows()
    {
        using var db = Context(TenantA);
        return db.AuditLogs.IgnoreQueryFilters().AsNoTracking().OrderBy(a => a.CreatedAtUtc).ToList();
    }

    /// <summary>Every HR card in the store, both companies.</summary>
    public List<EmployeeHrProfile> Cards()
    {
        using var db = Context(TenantA);
        return db.EmployeeHrProfiles.IgnoreQueryFilters().AsNoTracking().ToList();
    }

    public void Dispose()
    {
        lock (_open)
        {
            foreach (var db in _open)
                db.Dispose();
            _open.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_pg is not null)
            await _pg.DisposeAsync();
    }

    internal sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // ---- reading what came back ----------------------------------------------------------------------------------------

    /// <summary>The API's JSON settings: web defaults and enums by name, as Program.cs registers them.</summary>
    public static readonly JsonSerializerOptions ApiJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The result's body as the client would read it, after checking its status.</summary>
    public static JsonElement Body(IActionResult result, int status)
    {
        var answer = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, answer.StatusCode ?? StatusCodes.Status200OK);
        return JsonDocument.Parse(JsonSerializer.Serialize(answer.Value, ApiJson)).RootElement.Clone();
    }

    public static string? Error(IActionResult result) =>
        (result as ObjectResult)?.Value is { } v
            ? JsonDocument.Parse(JsonSerializer.Serialize(v, ApiJson)).RootElement.TryGetProperty("error", out var e) ? e.GetString() : null
            : null;
}
