using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The migrations of the security phase 0 met in one branch (integration/security-phase-0): #93 added
/// <c>OfflineScanTimes</c> and #95 <c>AddEmploymentDates</c>, each on a model snapshot that lacked the other's change; the
/// integration then added <c>AttendanceReview</c> (the owner's items 1 and 3) and, on a branch of its own, B1.1's
/// <c>OperatorUnlockCodes</c>, and the kept scans of the owner's second round (<c>KeptScans</c>). Then the iPhone app's
/// consent to face comparison met them: <c>FaceConsent</c>, the same migration as on its own branch, and
/// <c>KeptScanPhotoNotCompared</c>, which carries it to a kept scan's selfie. git merged the snapshot each time — which proves nothing about it. These check what matters:
/// the snapshot the next migration will be diffed against is exactly the model the code runs (nothing missing, nothing left
/// over), the migrations form one ordered, duplicate-free chain, and each of this phase's migrations only adds.
/// </summary>
public class MigrationsMatchModelTests
{
    private static AppDbContext NpgsqlContext()
    {
        var tenant = new TenantContext();
        tenant.Resolve(Guid.NewGuid());
        // Never connected to — the model, the snapshot and the migrations assembly need no server.
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=none;Username=none;Password=none")
            .Options, tenant);
    }

    [Fact]
    public void The_snapshot_is_the_model_the_code_runs()
    {
        // False means: a `dotnet ef migrations add` now would produce an EMPTY migration. True would mean the merged
        // snapshot lost one branch's change (the next migration would re-add it) or kept something the model no longer has.
        using var db = NpgsqlContext();
        Assert.False(db.Database.HasPendingModelChanges(),
            "The model differs from AppDbContextModelSnapshot — a merge of two migrations' snapshots went wrong");
    }

    [Fact]
    public void The_migrations_are_one_ordered_chain_ending_with_both_branches()
    {
        using var db = NpgsqlContext();
        var ids = db.Database.GetMigrations().ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(ids.OrderBy(i => i, StringComparer.Ordinal).ToList(), ids);
        Assert.Contains("20261207123615_OfflineScanTimes", ids);     // #93, SEC-003
        Assert.Contains("20261207134714_AddEmploymentDates", ids);   // #95, DAT-002/003
        Assert.Contains("20261208124957_AttendanceReview", ids);     // integration, 08.12.2026 — items 1 and 3
        // B1.1 part 2 (the operator's break-glass code) comes after all of them; the kept scans (08.12.2026, round 2) after
        // it; the consent to face comparison (25.12.2026) after them, its mark on a kept scan last.
        Assert.True(ids.IndexOf("20261207123615_OfflineScanTimes") < ids.IndexOf("20261208160000_OperatorUnlockCodes"));
        Assert.True(ids.IndexOf("20261207134714_AddEmploymentDates") < ids.IndexOf("20261208160000_OperatorUnlockCodes"));
        Assert.True(ids.IndexOf("20261208124957_AttendanceReview") < ids.IndexOf("20261208160000_OperatorUnlockCodes"));
        Assert.True(ids.IndexOf("20261208160000_OperatorUnlockCodes") < ids.IndexOf("20261208170000_KeptScans"));
        Assert.True(ids.IndexOf("20261208170000_KeptScans") < ids.IndexOf("20261225080835_FaceConsent"));
        // HR Faza 1A (29.12.2026): the HR card's table, after all of them.
        Assert.True(ids.IndexOf("20261225103821_KeptScanPhotoNotCompared") < ids.IndexOf("20261229115314_AddEmployeeHrProfiles"));
        Assert.Equal("20261229115314_AddEmployeeHrProfiles", ids[^1]);
    }

    /// <summary>
    /// ops/prod-release.sh deploys a pending migration on its own only when its Up() ONLY adds (AddColumn, CreateTable,
    /// CreateIndex …); anything else — a Sql() call above all — needs a human deploy. Every migration this phase brings must
    /// pass that gate as it is: SEC-003's raw «SET LOCAL lock_timeout» moved to the start-up runner (StartupMigrations) for
    /// exactly this reason, and must not come back.
    /// </summary>
    [Theory]
    [InlineData("20261207123615_OfflineScanTimes", new[] { "AddColumn", "CreateIndex" })]
    [InlineData("20261207134714_AddEmploymentDates", new[] { "AddColumn" })]
    [InlineData("20261208124957_AttendanceReview", new[] { "AddColumn", "CreateIndex" })]
    [InlineData("20261208160000_OperatorUnlockCodes", new[] { "CreateIndex", "CreateTable" })]
    [InlineData("20261208170000_KeptScans", new[] { "CreateIndex", "CreateTable" })]
    [InlineData("20261225080835_FaceConsent", new[] { "AddColumn" })]
    [InlineData("20261225103821_KeptScanPhotoNotCompared", new[] { "AddColumn" })]
    [InlineData("20261229115314_AddEmployeeHrProfiles", new[] { "CreateIndex", "CreateTable" })]
    public void The_migrations_of_this_phase_only_add(string migration, string[] expected)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AttendanceQR.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "src", "AttendanceQR.Infrastructure", "Persistence",
            "Migrations", migration + ".cs"));
        var up = source[..source.IndexOf("override void Down(", StringComparison.Ordinal)];
        var calls = System.Text.RegularExpressions.Regex.Matches(up, @"migrationBuilder\s*\.\s*(\w+)")
            .Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, calls);
    }
}
