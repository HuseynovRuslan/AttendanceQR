namespace AttendanceQR.Api.Contracts;

/// <summary>The employee's answer on face comparison, and the version of the text they were shown when they gave it.</summary>
public record FaceConsentRequest(bool? Agree, int TextVersion);
