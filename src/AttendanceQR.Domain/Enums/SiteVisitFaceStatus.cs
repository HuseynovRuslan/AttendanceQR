namespace AttendanceQR.Domain.Enums;

/// <summary>
/// What the face check says about a site visit's selfie (<see cref="Entities.SiteVisit"/>).
///
/// Only <see cref="Verified"/> confirms the person by itself. Every other value either waits for the check
/// (<see cref="Pending"/>) or asks a manager to look (<see cref="Entities.SiteVisit.NeedsReview"/>) — a visit is never treated as
/// a biometric success because the check could not be done.
/// </summary>
public enum SiteVisitFaceStatus
{
    /// <summary>Not compared yet: recorded offline, or the face service did not answer in time. The worker retries.</summary>
    Pending = 0,

    /// <summary>One clear face that matched the person's reference photo.</summary>
    Verified = 1,

    /// <summary>Compared later and did not match the reference — recorded while it could not be refused (offline).</summary>
    Mismatch = 2,

    /// <summary>No face in the selfie.</summary>
    NoFace = 3,

    /// <summary>More than one face in the selfie.</summary>
    MultiFace = 4,

    /// <summary>The person has no reference photo to compare with. Never approved automatically.</summary>
    NoReference = 5,

    /// <summary>The check could not be done after every retry (or the photo aged out first).</summary>
    Unverifiable = 6,

    /// <summary>Deliberately not compared: the person has not agreed to it (<see cref="FaceMatchStatus.Skipped"/>).
    /// A manager looks at it.</summary>
    Skipped = 7,
}
