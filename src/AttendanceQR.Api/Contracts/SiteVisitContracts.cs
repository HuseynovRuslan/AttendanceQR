using System.ComponentModel.DataAnnotations;

namespace AttendanceQR.Api.Contracts;

/// <summary>
/// A site visit as the app sends it. The coordinates carry <c>[Range]</c> on the parameter, NOT <c>[property: Range]</c>
/// (see the record-validation trap): the rules re-check them anyway (SiteVisitRules.IsValidPosition), because a range
/// check alone lets NaN through.
/// </summary>
public record SiteVisitRequest(
    Guid ClientVisitId,
    [Range(-90d, 90d)] double Latitude,
    [Range(-180d, 180d)] double Longitude,
    double? AccuracyMeters = null,
    // The phone's clock when the selfie was taken — believed only for a visit recorded offline (SiteVisitRules.VisitTime).
    DateTime? CapturedAtUtc = null,
    bool Offline = false,
    // true: a mock-location app supplied the position (refused). false: the Android app checked. null: nobody can tell.
    bool? MockLocation = null,
    string? Note = null,
    string? PhotoBase64 = null);

/// <summary>A manager's decision on a visit the face check could not confirm. A refusal must say why.</summary>
public record SiteVisitReviewRequest(bool Approve, string? Note = null);
