using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Api.Multitenancy;

/// <summary>
/// The company's opt-in switches (Tenant.EnabledFeatures) as a check-out reads them: from a short copy per company. Without
/// it every check-out paid a read of its own — on a savepoint, inside the scan's transaction — to learn whether the
/// company has «Çıxış selfisi», and in every company that has not switched it on the answer was the same «no» each time.
///
/// The same short, generation-guarded copy the notification outbox keeps for «does anybody here want this»
/// (NotificationOutbox): 30 seconds, dropped at once when the operator flips a switch (<see cref="Forget"/>), so the switch
/// is seen by the next check-out; anything else that changes the list is seen within the 30 seconds. A read that failed
/// is not kept. The copy is per company — the key is the company's id — so one company's switches never answer another's.
/// </summary>
public static class CompanySwitches
{
    internal static readonly TimeSpan KeptFor = TimeSpan.FromSeconds(30);

    private static string Key(Guid tenantId) => $"company-switches:{tenantId:N}";
    private static string GenerationKey(Guid tenantId) => $"company-switches-gen:{tenantId:N}";

    private static long Generation(IMemoryCache cache, Guid tenantId) =>
        cache.TryGetValue(GenerationKey(tenantId), out long g) ? g : 0;

    /// <summary>
    /// Drops the copy of a company's switches — after the operator changed one. Also moves the company's generation on, so
    /// a read that was already under way when the switch changed (and saw the old list) cannot put it back for 30 s.
    /// </summary>
    public static void Forget(IMemoryCache cache, Guid tenantId)
    {
        cache.Set(GenerationKey(tenantId), Generation(cache, tenantId) + 1);
        cache.Remove(Key(tenantId));
    }

    /// <summary>
    /// The current company's enabled list as stored ("" for none), or the exception that stopped the read — then nothing
    /// is kept and the list reads "". <paramref name="run"/> is how the one read is made: the scan passes its savepoint
    /// (a read that fails on the server must not abort the check-out's transaction).
    /// </summary>
    public static async Task<(string Enabled, Exception? Failed)> EnabledAsync(
        AppDbContext db, IMemoryCache cache, Func<Func<Task>, Task<Exception?>> run)
    {
        var tenantId = db.CurrentTenantId;
        if (cache.TryGetValue(Key(tenantId), out string? kept) && kept is not null)
            return (kept, null);

        var generation = Generation(cache, tenantId);
        string? read = null;
        var failed = await run(async () => read = await db.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.EnabledFeatures)
            .FirstOrDefaultAsync());
        if (failed is not null)
            return ("", failed);

        var enabled = read ?? "";
        // Kept only if nobody flipped a switch while the question was being asked.
        if (Generation(cache, tenantId) == generation)
            cache.Set(Key(tenantId), enabled, KeptFor);
        return (enabled, null);
    }
}
