using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api;

/// <summary>
/// The audit row for an admin clearing somebody's face-match reference photo («Referansı sıfırla»), and the bookkeeping
/// that gets the cleared picture out of the bucket (owner's decision of 07.12.2026: the picture is deleted, and every
/// reset is on the record).
///
/// <para><b>One row per person</b>, against the person whose reference it was (<see cref="AuditLog.EmployeeId"/>), in their
/// company, at <see cref="AuditLog.CreatedAtUtc"/>. Reason is JSON (<see cref="Entry"/>): who did it (and the operator
/// behind a support session), the admin's own reason, the result, and — for the deletion — the cleared picture's key, how
/// its deletion went and how many times it was tried. A reset of everyone writes one row per person, with one batch id
/// and the count the admin confirmed. Never a PIN, phone or e-mail.</para>
///
/// <para><b>Same transaction.</b> <see cref="Add"/> only adds the row; the caller's own SaveChanges writes it together with
/// the cleared reference — there is never a reset without its row, nor a row for a reset that failed.</para>
///
/// <para><b>Deleting the picture.</b> Storage is not part of that transaction, so the picture goes after the commit
/// (<see cref="DeleteClearedAsync"/>) and the row is updated to say how it went: <c>deleted</c> or <c>failed</c>. A failed
/// one — or one still <c>pending</c> because the process stopped between the commit and the delete — is tried again every
/// night by PhotoCleanupJob (<see cref="RetryAsync"/>) for <see cref="RetryDays"/> days, then given up as
/// <c>abandoned</c> with an error in the log. Two rules keep a retry from ever removing a picture somebody needs: only an
/// object under <c>reference/</c> is deleted here, and never one an account names at that moment (it is <c>kept</c>).
/// References are a new object per upload (SEC-020), so the second never happens by itself — but nothing relies on it.</para>
/// </summary>
public static class ReferencePhotoAudit
{
    /// <summary>The longest reason an admin may give, in characters.</summary>
    public const int MaxReasonLength = 300;

    /// <summary>How long a picture whose deletion keeps failing is tried again, nightly.</summary>
    public const int RetryDays = 30;

    /// <summary>A row still <c>pending</c> this long after its reset belongs to the retry: the request that wrote it is gone.</summary>
    public static readonly TimeSpan PendingGrace = TimeSpan.FromMinutes(15);

    /// <summary>Where a reference can be cleared. The route, and where a person presses it.</summary>
    public static class Via
    {
        public const string AdminReset =
            "POST /api/admin/employees/{id}/reset-reference-photo · Admin paneli › İşçilər › Referansı sıfırla";
        public const string AdminResetAll =
            "POST /api/admin/employees/reset-all-reference-photos · Admin paneli › İşçilər › Referansları sıfırla";

        /// <summary>Not an admin: the person's own refusal to have their photos compared (FaceConsent).</summary>
        public const string FaceConsentRefused = "POST /api/attendance/me/face-consent · Tətbiq › Menyu › Üz müqayisəsi";
    }

    public static class Actions
    {
        public const string Reset = "reset";
        public const string ResetAll = "reset-all";
        public const string Refused = "refused";
    }

    /// <summary>What the reset did to the account.</summary>
    public static class Results
    {
        /// <summary>The account had a reference; it has none now and re-seeds on the next good check-in.</summary>
        public const string Cleared = "cleared";

        /// <summary>The account had no reference to clear; nothing about it changed.</summary>
        public const string NothingToClear = "none";
    }

    /// <summary>Where the cleared picture stands.</summary>
    public static class Photo
    {
        /// <summary>No stored picture to delete.</summary>
        public const string None = "none";

        /// <summary>Cleared in the database; its deletion from storage is not confirmed yet.</summary>
        public const string Pending = "pending";

        /// <summary>Storage confirmed the delete.</summary>
        public const string Deleted = "deleted";

        /// <summary>A delete was refused or storage could not be reached; tried again nightly.</summary>
        public const string Failed = "failed";

        /// <summary>Deliberately not deleted: the key is outside <c>reference/</c>, or an account names it again.</summary>
        public const string Kept = "kept";

        /// <summary>Still failing after <see cref="RetryDays"/> days; logged as an error for a person to look at.</summary>
        public const string Abandoned = "abandoned";
    }

    public sealed record Entry(
        int V, string Action, Guid Tenant, Guid Target, Guid? By, Guid? Operator, string Via, string Why,
        Guid? Batch, int Count, string Result, string Photo, string? Key, int Tries, DateTime? PhotoAtUtc);

    /// <summary>What a nightly retry did in one company.</summary>
    public sealed record RetryOutcome(int Tried, int Deleted, int Abandoned);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // The admin's reason is Azerbaijani: kept readable (ə, ş, ğ…) instead of \uXXXX — which would also spend the
        // column's 1000 characters six at a time. Characters that matter to HTML are still escaped.
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    // How a row that still has work to do reads in the column — what the retry looks for before it parses anything.
    // The admin's reason cannot produce it: a quote inside a JSON string is always escaped.
    private static readonly string PendingMarker = $"\"photo\":\"{Photo.Pending}\"";
    private static readonly string FailedMarker = $"\"photo\":\"{Photo.Failed}\"";

    /// <summary>The admin's reason, trimmed, every run of whitespace (a newline too) made one space; null when blank.</summary>
    public static string? CleanReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return null;
        return Regex.Replace(reason.Trim(), @"\s+", " ");
    }

    /// <summary>
    /// Does <paramref name="why"/> fit the row at its longest — every field the deletion fills in later at its widest
    /// (abandoned, tries, a timestamp), the longer route, a key longer than any stored? Checked before anything is
    /// cleared, so a reason the endpoint accepts is never cut afterwards when the row is updated; one full of characters
    /// JSON must escape (each «"» or «&lt;» takes six) is refused instead.
    /// </summary>
    public static bool ReasonFits(string why, int max)
    {
        var route = new[] { Via.AdminReset, Via.AdminResetAll }.Select(v => v.Split(" · ")[0]).MaxBy(r => r.Length)!;
        var widest = new Entry(1, Actions.ResetAll, Guid.Empty, Guid.Empty, Guid.Empty, Guid.Empty, route, why, Guid.Empty,
            int.MaxValue, Results.Cleared, Photo.Abandoned, new string('k', 128), int.MaxValue,
            DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc));
        return JsonSerializer.Serialize(widest, Json).Length <= max;
    }

    /// <summary>Is this a key the reset may delete? Only reference pictures — never a check-in selfie, a work photo or an
    /// avatar, whatever a row ends up naming.</summary>
    public static bool IsReferenceKey(string key) =>
        key.StartsWith(MinioPhotoStorageService.ReferencePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Adds — does not save — the row for clearing <paramref name="targetId"/>'s reference. <paramref name="clearedKey"/>
    /// is the picture the account named before the clear (null or empty when none); <paramref name="hadReference"/> says
    /// whether there was anything to clear at all. The caller's SaveChanges commits the row with the clear.
    /// </summary>
    public static AuditLog Add(
        AppDbContext db, ClaimsPrincipal user, string? ip, Guid tenantId, Guid targetId, string? clearedKey,
        bool hadReference, string why, string via, string action, Guid? batch, int count)
    {
        var hasPicture = !string.IsNullOrEmpty(clearedKey);
        var entry = new Entry(1, action, tenantId, targetId, ActorOf(user), OperatorBehind(user), via, why, batch, count,
            hadReference ? Results.Cleared : Results.NothingToClear,
            hasPicture ? Photo.Pending : Photo.None, hasPicture ? clearedKey : null, 0, null);
        var row = new AuditLog
        {
            TenantId = tenantId,
            EmployeeId = targetId,
            EventType = AuditEventType.ReferencePhotoReset,
            Reason = Serialize(entry, RoleChangeAudit.MaxReasonLength(db)),
            IpAddress = ip,
        };
        db.AuditLogs.Add(row);
        return row;
    }

    /// <summary>The row as JSON. A row that does not fit the column fails the whole save it rides in — the reset with it —
    /// so past the limit the screen half of «via» goes, and then as much of the reason as must.</summary>
    public static string Serialize(Entry entry, int max)
    {
        var full = JsonSerializer.Serialize(entry, Json);
        if (full.Length <= max)
            return full;
        var routeOnly = entry with { Via = entry.Via.Split(" · ")[0] };
        var shorter = JsonSerializer.Serialize(routeOnly, Json);
        if (shorter.Length <= max)
            return shorter;
        // Only a reason full of characters JSON escapes gets here. Each character cut takes at least one out.
        var cut = shorter.Length - max + 1;
        var why = routeOnly.Why.Length > cut ? routeOnly.Why[..(routeOnly.Why.Length - cut)] + "…" : "…";
        return JsonSerializer.Serialize(routeOnly with { Why = why }, Json);
    }

    public static Entry? Parse(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
            return null;
        try
        {
            return JsonSerializer.Deserialize<Entry>(reason, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Right after the reset committed: deletes the pictures the <paramref name="rows"/> cleared and writes down how it
    /// went. Never throws — the reset is done whatever storage says, and whatever failed is the nightly retry's.
    /// </summary>
    public static async Task DeleteClearedAsync(
        AppDbContext db, IPhotoStorageService storage, IReadOnlyCollection<AuditLog> rows, ILogger logger, DateTime nowUtc)
    {
        try
        {
            var work = new List<(AuditLog Row, Entry Entry)>();
            foreach (var row in rows)
                if (Parse(row.Reason) is { Photo: Photo.Pending } entry)
                    work.Add((row, entry));
            if (work.Count > 0)
                await AttemptAsync(db, storage, work, logger, nowUtc, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Reference reset: the cleared picture(s) could not be deleted now; the nightly retry will");
        }
    }

    /// <summary>
    /// The nightly retry in one company — the caller resolves the tenant, as every job does. Every row from the last
    /// <see cref="RetryDays"/> days whose picture is still <c>failed</c>, or <c>pending</c> past <see cref="PendingGrace"/>,
    /// is tried again; an older one is given up (<c>abandoned</c>) with an error in the log.
    /// </summary>
    public static async Task<RetryOutcome> RetryAsync(
        AppDbContext db, IPhotoStorageService storage, ILogger logger, DateTime nowUtc, CancellationToken ct)
    {
        // A week past the window is still read, so a row the job did not reach in time is given up rather than forgotten.
        var since = nowUtc.AddDays(-(RetryDays + 7));
        var rows = await db.AuditLogs
            .Where(a => a.EventType == AuditEventType.ReferencePhotoReset && a.CreatedAtUtc >= since && a.Reason != null
                        && (a.Reason.Contains(PendingMarker) || a.Reason.Contains(FailedMarker)))
            .ToListAsync(ct);

        var max = RoleChangeAudit.MaxReasonLength(db);
        var due = new List<(AuditLog Row, Entry Entry)>();
        var abandoned = 0;
        foreach (var row in rows)
        {
            if (Parse(row.Reason) is not { Photo: Photo.Pending or Photo.Failed } entry)
                continue;
            if (entry.Photo == Photo.Pending && row.CreatedAtUtc > nowUtc - PendingGrace)
                continue;   // its own request may still be deleting it
            if (row.CreatedAtUtc < nowUtc.AddDays(-RetryDays))
            {
                row.Reason = Serialize(entry with { Photo = Photo.Abandoned, PhotoAtUtc = nowUtc }, max);
                abandoned++;
                logger.LogError(
                    "Reference reset: gave up deleting a cleared picture after {Days} days — {Key} (audit row {RowId}); remove it by hand",
                    RetryDays, entry.Key, row.Id);
                continue;
            }
            due.Add((row, entry));
        }

        var deleted = 0;
        if (due.Count > 0)
            deleted = await AttemptAsync(db, storage, due, logger, nowUtc, ct);
        else if (abandoned > 0)
            await db.SaveChangesAsync(ct);
        return new RetryOutcome(due.Count, deleted, abandoned);
    }

    /// <summary>One delete attempt for <paramref name="work"/>, then every row updated to say how it went. Answers how many
    /// pictures are gone.</summary>
    private static async Task<int> AttemptAsync(
        AppDbContext db, IPhotoStorageService storage, IReadOnlyList<(AuditLog Row, Entry Entry)> work, ILogger logger,
        DateTime nowUtc, CancellationToken ct)
    {
        var keys = work.Select(w => w.Entry.Key).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

        // Never a picture an account names at this moment — read now, not trusted from the time of the reset.
        var named = (await db.Employees.AsNoTracking()
                .Where(e => e.ReferencePhotoKey != null && keys.Contains(e.ReferencePhotoKey))
                .Select(e => e.ReferencePhotoKey!)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var deletable = keys.Where(k => IsReferenceKey(k) && !named.Contains(k)).ToList();

        HashSet<string> failed;
        try
        {
            failed = deletable.Count == 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : (await storage.DeleteObjectsReportingFailuresAsync(deletable, ct)).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Reference reset: storage could not delete {Count} cleared picture(s); they are tried again tonight", deletable.Count);
            failed = deletable.ToHashSet(StringComparer.Ordinal);
        }

        var max = RoleChangeAudit.MaxReasonLength(db);
        var gone = 0;
        var kept = 0;
        foreach (var (row, entry) in work)
        {
            string photo;
            if (entry.Key is not { } key)
                photo = Photo.None;
            else if (!IsReferenceKey(key) || named.Contains(key))
            {
                photo = Photo.Kept;
                kept++;
            }
            else if (failed.Contains(key))
                photo = Photo.Failed;
            else
            {
                photo = Photo.Deleted;
                gone++;
            }
            var tried = photo is Photo.Deleted or Photo.Failed;
            row.Reason = Serialize(entry with { Photo = photo, Tries = entry.Tries + (tried ? 1 : 0), PhotoAtUtc = nowUtc }, max);
        }
        if (kept > 0)
            logger.LogWarning(
                "Reference reset: {Count} cleared picture(s) were kept — outside reference/ or named by an account again", kept);

        try
        {
            // Not cancellable: the delete already happened, and the record of it should not be lost to a shutdown.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The rows stay as they were (pending/failed), so the next run tries again — a delete of a picture that is
            // already gone is harmless.
            logger.LogWarning(ex, "Reference reset: how the deletion went could not be written down; it is tried again tonight");
        }
        return gone;
    }

    /// <summary>The account that made the change: the signed-in one. In a support session that is the company admin being
    /// borrowed — the operator behind it is recorded separately.</summary>
    private static Guid? ActorOf(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("sub"), out var id) ? id : null;

    /// <summary>The operator behind a support session (the token's "imp" claim), or null outside one.</summary>
    private static Guid? OperatorBehind(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirstValue("imp"), out var id) ? id : null;
}
