namespace AttendanceQR.Domain.Entities;

/// <summary>
/// A one-time «keçid kodu» (B1.1, part 2): lets ONE locked-out operator back into the console, once, with their PIN.
///
/// Issued only by the server-side command (<c>dotnet AttendanceQR.Api.dll ops operator-unlock</c>, run as root inside the
/// backend container) and sent straight to the owner's Telegram. Nothing but its SHA-256 is stored here, so the row
/// cannot be turned back into a code. It opens nothing on its own: the operator still types their PIN, the code is bound
/// to this account, lives 30 minutes, allows 3 PIN checks, and is used once. It bypasses only this account's lock and the
/// console lock of the identifier typed with it — the locks themselves and the failure history stay for everybody else.
///
/// GLOBAL, like <see cref="OperatorProfile"/> and <see cref="SuperAdminAuditLog"/>: operators are a platform concept, so
/// there is no TenantId and no query filter. Rows are deleted 30 days after they were issued (DataRetentionJob).
/// </summary>
public class OperatorUnlockCode
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The operator account the code opens — and the only one it opens.</summary>
    public Guid EmployeeId { get; set; }

    /// <summary>SHA-256 of the normalised code (12 characters, no dashes). Never the code.</summary>
    public byte[] CodeHash { get; set; } = [];

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Always <see cref="CreatedAtUtc"/> + 30 minutes. The sign-in also refuses a code older than that, whatever
    /// this says (B1.1 review, R-14 and R-17).</summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>When a sign-in with it succeeded. Set once, by one request: a second sign-in with the same code fails.</summary>
    public DateTime? UsedAtUtc { get; set; }

    /// <summary>When it stopped counting before use: a newer code was issued, it could not be delivered, or the account it
    /// names can no longer sign in to the console.</summary>
    public DateTime? RevokedAtUtc { get; set; }

    /// <summary>PIN checks left. Taken one at a time, atomically, BEFORE each PIN check; at 0 the code is burnt.</summary>
    public int AttemptsLeft { get; set; }

    /// <summary>Who ran the command, as the break-glass script reported it — e.g. «root: deploy, 203.0.113.7». A claim, not
    /// proof: whoever holds root can run the command without the script.</summary>
    public string IssuedBy { get; set; } = string.Empty;

    /// <summary>Why, as typed on the server (at least 10 characters).</summary>
    public string Reason { get; set; } = string.Empty;
}
