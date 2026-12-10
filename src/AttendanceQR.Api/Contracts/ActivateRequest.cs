namespace AttendanceQR.Api.Contracts;

/// <param name="PhotoBase64">
/// Optional enrollment selfie (JPEG/PNG data URL or bare base64) taken deliberately during
/// activation. Stored as the employee's reference photo for face audit — a clean, front-facing
/// reference beats the silent first-check-in fallback — when it passes the reference rules
/// (ReferencePhoto: a picture, one face while face matching is on). Optional: activation succeeds
/// without it, and with one that is not kept.
/// </param>
public record ActivateRequest(
    string ActivationToken,
    string Password,
    string DeviceFingerprint,
    string? DeviceLabel = null,
    string? PhotoBase64 = null);
