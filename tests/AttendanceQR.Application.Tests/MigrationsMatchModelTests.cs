using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The migrations of the security phase 0 met in one branch (integration/security-phase-0): #93 added
/// <c>OfflineScanTimes</c> and #95 <c>AddEmploymentDates</c>, each on a model snapshot that lacked the other's change. git
/// merged the snapshot without a conflict — which proves nothing about it. These check what matters: the snapshot the next
/// migration will be diffed against is exactly the model the code runs (nothing missing, nothing left over), and the
/// migrations form one ordered, duplicate-free chain that ends with both.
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
        Assert.Equal("20261208124957_AttendanceReview", ids[^1]);
    }
}
