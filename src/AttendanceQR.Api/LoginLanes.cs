namespace AttendanceQR.Api;

/// <summary>
/// One sign-in at a time per typed identifier (audit 06.12.2026, SEC-024).
///
/// A sign-in asks «is this locked?», checks the PIN, and only then counts a failure. Requests that arrive together all
/// pass the first question before any of them has counted anything: fifty guesses sent at once were fifty PIN checks,
/// though the lock allows eight. Inside a lane the three steps belong to one attempt, so the ninth guess sees the lock
/// the eighth set.
///
/// Keyed by the identifier as the lockout canonicalises it, across every door, so all spellings of one number and all
/// three login routes share the lane. A fixed set of stripes, not a lock per identifier: memory stays bounded however
/// many numbers a script cycles through, and two people who land on the same stripe merely wait a PIN check for each
/// other. A lane that does not come free in time answers «too many attempts» rather than holding the request.
/// </summary>
public static class LoginLanes
{
    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, 512).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>How long a request waits for its lane before it is refused.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>The lane for <paramref name="identifier"/>, held until the returned handle is disposed — or null when it
    /// did not come free within <see cref="Wait"/>.</summary>
    public static async Task<IDisposable?> EnterAsync(string? identifier, CancellationToken ct)
    {
        var lane = Stripes[(uint)StringComparer.Ordinal.GetHashCode(LoginIdentity.LockoutKey(Guid.Empty, identifier)) % (uint)Stripes.Length];
        return await lane.WaitAsync(Wait, ct) ? new Held(lane) : null;
    }

    private sealed class Held(SemaphoreSlim lane) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                lane.Release();
        }
    }
}
