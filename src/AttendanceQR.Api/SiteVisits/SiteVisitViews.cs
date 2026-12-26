using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.SiteVisits;

/// <summary>What the screens are sent about site visits. Never the photo — that is a separate request, refused for a
/// verified visit nobody has to decide (SiteVisitRules.PhotoMayBeShown).</summary>
public static class SiteVisitViews
{
    public sealed record View(
        Guid Id, Guid EmployeeId, string EmployeeName, string? Position, string? LocationName, string? StructureName,
        DateTime VisitedAtUtc, DateTime ReceivedAtUtc, DateTime? FaceCheckedAtUtc, bool WasOffline, bool ClockAdjusted,
        // Sent more than a day after the phone says it happened: waits for a manager even with a matching face.
        bool SyncedLate,
        double Latitude, double Longitude, double? AccuracyMeters, bool LowAccuracy, bool? MockLocation,
        string? Note,
        // Verified / Pending / NeedsReview / Approved / Rejected — what a reader should make of it.
        string Status,
        // The face check's own word (Pending / Verified / Mismatch / NoFace / MultiFace / NoReference / Unverifiable / Skipped).
        string FaceStatus,
        int? FaceScore,
        string Review, string? ReviewedByName, DateTime? ReviewedAtUtc, string? ReviewNote,
        // The selfie is still kept, and this visit is one whose photo may be looked at: the face check has not confirmed
        // it (still waiting, or no match), it arrived late, or a manager has decided it (SiteVisitRules.PhotoMayBeShown).
        bool PhotoAvailable,
        // The selfie was there and has aged out of the retention period.
        bool PhotoExpired,
        bool Own);

    public static async Task<List<View>> ToViewsAsync(
        AppDbContext db, IReadOnlyList<SiteVisit> rows, Guid caller, DateTime nowUtc, int retentionDays, CancellationToken ct)
    {
        var personIds = rows.Select(r => r.EmployeeId)
            .Concat(rows.Where(r => r.ReviewedByEmployeeId != null).Select(r => r.ReviewedByEmployeeId!.Value))
            .Distinct().ToList();
        var people = await db.Employees.AsNoTracking()
            .Where(e => personIds.Contains(e.Id))
            .Select(e => new { e.Id, e.FullName, e.Position })
            .ToDictionaryAsync(e => e.Id, ct);
        var locationIds = rows.Where(r => r.LocationId != null).Select(r => r.LocationId!.Value).Distinct().ToList();
        var branches = await db.Locations.AsNoTracking()
            .Where(l => locationIds.Contains(l.Id))
            .Select(l => new { l.Id, l.Name })
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        var structureIds = rows.Where(r => r.StructureId != null).Select(r => r.StructureId!.Value).Distinct().ToList();
        var structures = await db.Structures.AsNoTracking()
            .Where(s => structureIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var expiredBefore = nowUtc.AddDays(-retentionDays);
        return rows.Select(r =>
        {
            var person = people.GetValueOrDefault(r.EmployeeId);
            var expired = r.PhotoKey != null && r.ReceivedAtUtc < expiredBefore;
            return new View(
                r.Id, r.EmployeeId, person?.FullName ?? "—", person?.Position,
                r.LocationId is Guid l ? branches.GetValueOrDefault(l) : null,
                r.StructureId is Guid s ? structures.GetValueOrDefault(s) : null,
                r.VisitedAtUtc, r.ReceivedAtUtc, r.FaceCheckedAtUtc, r.WasOffline, r.ClockAdjusted, r.SyncedLate,
                r.Latitude, r.Longitude, r.AccuracyMeters, r.LowAccuracy, r.MockLocation,
                r.Note,
                SiteVisitRules.StatusOf(r), r.FaceStatus.ToString(), r.FaceScore,
                r.Review.ToString(),
                r.ReviewedByEmployeeId is Guid by ? people.GetValueOrDefault(by)?.FullName : null,
                r.ReviewedAtUtc, r.ReviewNote,
                PhotoAvailable: r.PhotoKey != null && !expired && SiteVisitRules.PhotoMayBeShown(r),
                PhotoExpired: expired,
                Own: r.EmployeeId == caller);
        }).ToList();
    }
}
