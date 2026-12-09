using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Api.Multitenancy;

/// <summary>
/// One of the company's opt-in switches (Tenant.EnabledFeatures) as a check-out asks for it: does «Çıxış selfisi» apply
/// here? Without a copy every check-out paid a read of its own — on a savepoint, inside the scan's transaction — and in
/// every company that has not switched the module on the answer was the same «no» each time.
///
/// Only that «no» is kept: 30 seconds per company and switch, in this server's memory, generation-guarded as the
/// notification outbox keeps «does anybody here want this» (NotificationOutbox). A «yes» is never kept; it is read from
/// the database on every check-out. There can be more than one server, and the operator's switch drops the copy only on
/// the server that ran it (<see cref="Forget"/>): a kept «yes» would let every other server go on taking, storing and
/// comparing exit selfies for up to half a minute after the company switched the module off. A kept «no» can only err
/// the other way — a module just switched on starts on another server up to 30 seconds late — so nothing runs that the
/// company has not allowed. A read that failed is not kept, nor one a switch overtook. The copy is per company (the key
/// is the company's id), so one company's switches never answer another's.
/// </summary>
public static class CompanySwitches
{
    internal static readonly TimeSpan KeptFor = TimeSpan.FromSeconds(30);

    private static string OffKey(Guid tenantId, string feature) =>
        $"company-switch-off:{tenantId:N}:{feature.ToLowerInvariant()}";

    private static string GenerationKey(Guid tenantId) => $"company-switches-gen:{tenantId:N}";

    private static long Generation(IMemoryCache cache, Guid tenantId) =>
        cache.TryGetValue(GenerationKey(tenantId), out long g) ? g : 0;

    /// <summary>
    /// Drops this server's copies of a company's switches — after the operator changed one. Also moves the company's
    /// generation on, so a read that was already under way when the switch changed (and saw the old list) cannot put a
    /// «no» back for 30 s. Another server's copies are out of reach; they can only hold a «no», so the most they do is start
    /// a module just switched on up to 30 seconds late.
    /// </summary>
    public static void Forget(IMemoryCache cache, Guid tenantId)
    {
        cache.Set(GenerationKey(tenantId), Generation(cache, tenantId) + 1);
        foreach (var (key, _, _) in TenantFeatures.OptIn)
            cache.Remove(OffKey(tenantId, key));
    }

    /// <summary>
    /// Is the opt-in <paramref name="feature"/> on for the current company? A kept «no» answers without a read; otherwise the
    /// list is read as stored. A read that failed answers «no» for this one call, hands back the exception and keeps
    /// nothing. <paramref name="run"/> is how the one read is made: the scan passes its savepoint (a read that fails on the
    /// server must not abort the check-out's transaction).
    /// </summary>
    public static async Task<(bool On, Exception? Failed)> IsOnAsync(
        AppDbContext db, IMemoryCache cache, string feature, Func<Func<Task>, Task<Exception?>> run)
    {
        // Only the enabled list is read here, which says nothing about an opt-OUT feature: asking for one is a mistake.
        if (!TenantFeatures.IsOptIn(feature))
            throw new ArgumentException($"'{feature}' is not an opt-in feature", nameof(feature));

        var tenantId = db.CurrentTenantId;
        var offKey = OffKey(tenantId, feature);
        if (cache.TryGetValue(offKey, out _))
            return (false, null);

        var generation = Generation(cache, tenantId);
        string? read = null;
        var failed = await run(async () => read = await db.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.EnabledFeatures)
            .FirstOrDefaultAsync());
        if (failed is not null)
            return (false, failed);

        var on = TenantFeatures.IsEnabled(null, read, feature);
        // A «no» is kept only if nobody flipped a switch on this server while the question was being asked. A «yes», never.
        if (!on && Generation(cache, tenantId) == generation)
            cache.Set(offKey, true, KeptFor);
        return (on, null);
    }
}
