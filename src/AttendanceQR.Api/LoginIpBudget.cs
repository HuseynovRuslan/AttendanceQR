using Microsoft.Extensions.Caching.Memory;

namespace AttendanceQR.Api;

/// <summary>
/// The per-IP failure cap of the sign-in doors (audit 06.12.2026, SEC-024).
///
/// The cap is what stops one source spraying one obvious PIN across every number — the per-identifier lock cannot,
/// since each number has its own. Two things used to undo it:
/// <list type="bullet">
/// <item>every successful sign-in paid ONE failure back, whoever's failure it was — so anybody with a working account
/// of their own could sign in between guesses at other people's numbers and hold the counter near zero for ever;</item>
/// <item>the counter was read and written back in two steps, so failures arriving together overwrote each other.</item>
/// </list>
/// Now a success refunds only the failures the SAME identifier made from this address — a person who mistyped their
/// own PIN twice and then got it right gives those two back, which is all the self-healing a shared NAT needs — and every
/// change is one step under a lock.
///
/// And an attempt takes its place under the cap BEFORE its PIN is checked (<see cref="TryReserve"/>), not after: checked
/// first and counted last, a burst of guesses at many different numbers all passed the check before any had been counted.
/// The place stays taken if the attempt fails; a success, or the right PIN of a switched-off account, gives it back.
///
/// The counters stay plain integers under their old keys (<c>login-ip:</c>, <c>applogin-ip:</c>, <c>oplogin-ip:</c>), so
/// the cap and its window behave exactly as before: 15 minutes after the last failure, the address starts afresh.
/// </summary>
public static class LoginIpBudget
{
    private static readonly object Gate = new();

    /// <summary>Has <paramref name="ipKey"/> reached <paramref name="cap"/> failures? A cheap look before any work; the
    /// place itself is taken by <see cref="TryReserve"/>.</summary>
    public static bool IsSpent(IMemoryCache cache, string ipKey, int cap)
    {
        lock (Gate)
            return (cache.TryGetValue(ipKey, out int failures) ? failures : 0) >= cap;
    }

    /// <summary>
    /// Takes one place under <paramref name="cap"/> for an attempt by <paramref name="who"/> (the identifier's lockout
    /// key) — counted as its failure unless <see cref="Refund"/> gives it back. False, and nothing counted, when the
    /// address is already at the cap.
    /// </summary>
    public static bool TryReserve(IMemoryCache cache, string ipKey, string who, int cap, TimeSpan window)
    {
        lock (Gate)
        {
            var total = cache.TryGetValue(ipKey, out int t) ? t : 0;
            if (total >= cap)
                return false;
            cache.Set(ipKey, total + 1, window);
            var mine = MineKey(ipKey, who);
            cache.Set(mine, (cache.TryGetValue(mine, out int own) ? own : 0) + 1, window);
            return true;
        }
    }

    /// <summary><paramref name="who"/> signed in from this address: the failures THEY made here are given back, and
    /// nobody else's.</summary>
    public static void Refund(IMemoryCache cache, string ipKey, string who, TimeSpan window)
    {
        lock (Gate)
        {
            var mine = MineKey(ipKey, who);
            if (!cache.TryGetValue(mine, out int own) || own <= 0)
                return;
            cache.Remove(mine);
            if (cache.TryGetValue(ipKey, out int total))
                cache.Set(ipKey, Math.Max(0, total - own), window);
        }
    }

    private static string MineKey(string ipKey, string who) => $"{ipKey}|{who}";
}
