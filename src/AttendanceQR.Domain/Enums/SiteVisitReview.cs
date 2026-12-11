namespace AttendanceQR.Domain.Enums;

/// <summary>A manager's decision on a site visit the face check could not confirm by itself.</summary>
public enum SiteVisitReview
{
    /// <summary>Nobody has decided. Normal for a verified visit; «waiting for a look» for any other.</summary>
    None = 0,

    /// <summary>A manager looked and accepted the visit.</summary>
    Approved = 1,

    /// <summary>A manager looked and did not accept it. The row stays — nothing is deleted.</summary>
    Rejected = 2,
}
