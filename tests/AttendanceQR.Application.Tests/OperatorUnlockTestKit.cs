using System.Text.Json;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.OperatorUnlock;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Security;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace AttendanceQR.Application.Tests;

/// <summary>What the B1.1 break-glass tests share: a clock to move, a logger that keeps every line, a PIN checker that
/// counts, the answer as the client would read it, and the stand-ins the sign-in controller needs.</summary>
internal static class OperatorUnlockTestKit
{
    public const string Pin = "4839";
    public const string WrongPin = "0000";

    /// <summary>The answer exactly as it goes over the wire: status and JSON body (web defaults, as MVC writes it).</summary>
    public static (int Status, string Body) Wire(IActionResult result) => result switch
    {
        ObjectResult o => (o.StatusCode ?? 200, JsonSerializer.Serialize(o.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
        StatusCodeResult s => (s.StatusCode, string.Empty),
        _ => (200, string.Empty),
    };

    public static int Status(IActionResult result) => Wire(result).Status;

    public static string Error(IActionResult result) =>
        JsonDocument.Parse(Wire(result).Body).RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";

    public static int? Remaining(IActionResult result) =>
        JsonDocument.Parse(Wire(result).Body).RootElement.TryGetProperty("remaining", out var r) ? r.GetInt32() : null;

    public static string Token(IActionResult result) =>
        JsonDocument.Parse(Wire(result).Body).RootElement.GetProperty("token").GetString()!;

    /// <summary>Every spelling of a code a careless line could carry.</summary>
    public static string[] Spellings(string code) =>
        [code, UnlockCode.Format(code), code.ToLowerInvariant(), UnlockCode.Format(code).ToLowerInvariant()];

    public static async Task<(OperatorUnlockCode Row, string Code)> IssueAsync(AppDbContext db, Guid employeeId, DateTime at)
    {
        var outcome = await OperatorUnlockCodes.IssueAsync(db, employeeId, "root: tester, 192.0.2.10", "Test: kilidlənmiş operator", at,
            row => new SuperAdminAuditLog
            {
                ActorEmployeeId = Guid.Empty,
                ActorName = OperatorUnlockAudit.ServerActor("tester", "192.0.2.10"),
                Action = OperatorUnlockAudit.Issued,
                Details = $"Keçid kodu {row.Id:N}",
                IpAddress = "192.0.2.10",
            }, CancellationToken.None);
        Assert.Null(outcome.Refusal);
        return (outcome.Row!, outcome.Code!);
    }
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
    public DateTime UtcNow => _now.UtcDateTime;
}

/// <summary>Keeps every line, with its exception and its structured values, so a test can say what never got logged.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get { lock (_lines) return _lines.ToList(); }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? string.Join(";", pairs.Select(p => $"{p.Key}={p.Value}"))
            : string.Empty;
        lock (_lines)
            _lines.Add($"{logLevel}|{formatter(state, exception)}|{values}|{exception}");
    }
}

/// <summary>Counts the PIN checks made against real accounts (never the decoy); optionally slow, so requests overlap.</summary>
internal sealed class CountingPinChecker : IPasswordHasher
{
    private int _checks;
    private int _arrived;
    private readonly ManualResetEventSlim _allArrived = new(false);
    public int Checks => _checks;
    public int DelayMs { get; set; }

    /// <summary>
    /// When set, no PIN check finishes until this many have begun (or <see cref="RendezvousTimeout"/> has passed). A sleep
    /// only hopes the requests overlap: under load a request was seen to reach the database 316 ms after its twin, past a
    /// 300 ms sleep, and the test failed with the product right. A rendezvous makes the overlap a fact; a request that
    /// never arrives still fails the test, only ten seconds later.
    /// </summary>
    public int Rendezvous { get; set; }
    public static readonly TimeSpan RendezvousTimeout = TimeSpan.FromSeconds(10);

    public string Hash(string password) => "hashed:" + password;

    public bool Verify(string hash, string password)
    {
        if (hash.StartsWith("hashed:", StringComparison.Ordinal))
            Interlocked.Increment(ref _checks);
        if (Rendezvous > 0)
        {
            if (Interlocked.Increment(ref _arrived) >= Rendezvous)
                _allArrived.Set();
            _allArrived.Wait(RendezvousTimeout);
        }
        if (DelayMs > 0)
            Thread.Sleep(DelayMs);
        return hash == "hashed:" + password;
    }
}

internal sealed class NoPhotoStore : IPhotoStorageService
{
    public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult("");
    public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
    public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult("");
    public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult("");
    public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult("");
    public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
    public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
    public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(0);
}

internal sealed class NoFaceMatch : IFaceMatchService
{
    public bool Enabled => false;
    public Task<FaceMatchOutcome> CompareAsync(byte[] r, byte[] c, CancellationToken ct = default)
        => Task.FromResult(new FaceMatchOutcome(0, 0, AttendanceQR.Domain.Enums.FaceMatchStatus.NotChecked));
    public Task<int> DetectFaceCountAsync(byte[] p, CancellationToken ct = default) => Task.FromResult(-1);
}

internal sealed class NoPushNotifier : IPushNotifier
{
    public Task<int> NotifyEmployeesAsync(IReadOnlyCollection<Guid> ids, string title, string body, string? url = null, CancellationToken ct = default)
        => Task.FromResult(0);
}
