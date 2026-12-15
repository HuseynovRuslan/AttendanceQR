using System.Security.Cryptography;
using System.Text;

namespace AttendanceQR.Infrastructure.Services;

/// <summary>
/// A short name for a device, for people to tell two devices apart on a screen — never the device
/// fingerprint itself.
///
/// The fingerprint is what a phone proves possession with, at the scan and as one of the two factors of
/// self-service PIN recovery, so it must not be printed to anybody but that phone (full audit 06.12.2026,
/// SEC-004). The device-change queue still has to say «this is a different phone from the one on the
/// account»; eight hex characters of a SHA-256 of the fingerprint say exactly that. It is one-way, and 32
/// bits of a hash of a random UUID cannot be turned back into the UUID, so knowing the tag gives nothing
/// that forgot-pin/verify or the scan would accept.
/// </summary>
public static class DeviceTag
{
    public static string? For(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint))
            return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        return Convert.ToHexString(hash, 0, 4);
    }
}
