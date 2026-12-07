using System.Text.RegularExpressions;
using AttendanceQR.Api.SiteVisits;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Needs a decision» is asked of the database every time a manager's menu badge refreshes. A partial index
/// (IX_SiteVisits_NeedsReview) holds only the visits that wait — but PostgreSQL uses a partial index only when the
/// query's WHERE implies the index's filter, and a mismatch is not an error: the badge quietly goes back to reading every
/// visit the company ever made. The filter lives in the model (Infrastructure), the predicate in SiteVisitRules (Api);
/// this holds them together, on the real provider's SQL, without a server.
/// </summary>
public class SiteVisitNeedsReviewIndexTests
{
    [Fact]
    public void The_partial_index_is_written_with_the_very_predicate_the_server_asks_with()
    {
        var tenant = new TenantContext();
        tenant.Resolve(Guid.NewGuid());
        // Never connected to: ToQueryString needs the provider's SQL generator, not a server.
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=none;Username=none;Password=none")
            .Options, tenant);

        var index = Assert.Single(db.Model.FindEntityType(typeof(SiteVisit))!.GetIndexes(), i => i.Name == "IX_SiteVisits_NeedsReview");
        var filter = index.GetFilter();
        Assert.False(string.IsNullOrWhiteSpace(filter));
        Assert.Equal(["TenantId", "VisitedAtUtc"], index.Properties.Select(p => p.Name));

        var sql = db.SiteVisits.Where(SiteVisitRules.NeedsReview).ToQueryString();

        // The query names the columns through its alias («s."Review"»); the index names them bare.
        var asQueried = Regex.Replace(filter!, "\"(\\w+)\"", "s.\"$1\"");
        Assert.Contains(asQueried, sql);
    }
}
