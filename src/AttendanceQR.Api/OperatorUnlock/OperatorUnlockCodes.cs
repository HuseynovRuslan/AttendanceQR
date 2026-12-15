using System.Linq.Expressions;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.OperatorUnlock;

/// <summary>The SuperAdminAuditLog actions of the break-glass path. Strings in a global, append-only log — never
/// renamed, so a year of rows keeps reading the same.</summary>
public static class OperatorUnlockAudit
{
    public const string Issued = "OperatorUnlockCodeIssued";
    public const string NotSent = "OperatorUnlockCodeNotSent";
    public const string Refused = "OperatorUnlockRefused";
    public const string Used = "OperatorUnlockCodeUsed";
    public const string Failed = "OperatorUnlockCodeFailed";
    public const string SessionsRevoked = "OperatorSessionsRevoked";

    /// <summary>The actor of a row written by the server command: nobody signed in, so no employee — the script's
    /// account and address, as it reported them (a claim, not proof: R-17).</summary>
    public static string ServerActor(string by, string from) => $"Server (root: {by}, {from})";
}

/// <summary>An attempt taken from a code (<see cref="OperatorUnlockCodes.ReserveAttemptAsync"/>): which code, whose, and
/// how many PIN checks it has left after this one.</summary>
public sealed record ReservedAttempt(Guid CodeId, Guid EmployeeId, int AttemptsLeft);

/// <summary>What issuing a code came to: the row and the code to deliver, or why not.</summary>
public sealed record IssueOutcome(OperatorUnlockCode? Row, string? Code, string? Refusal)
{
    public static IssueOutcome Refuse(string why) => new(null, null, why);
}

/// <summary>
/// The «keçid kodu» table (B1.1, part 2): issuing, taking an attempt, using, revoking, ageing out. Every step that decides
/// is one statement or one transaction, so requests that arrive together cannot both win.
///
/// On PostgreSQL the decisions are SQL. The in-memory store the unit tests run on has no statements and no transactions,
/// so there the same rules run in C# under one lock (as ReferencePhoto and the reference-photo reset do); the races
/// themselves are proven against a real PostgreSQL (OperatorUnlockPgTests).
/// </summary>
public static class OperatorUnlockCodes
{
    /// <summary>Rows are deleted this long after they were issued (DataRetentionJob).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    // pg_advisory_xact_lock(namespace, key): the issue command for one account runs one at a time, because its limits are
    // a read followed by an insert. A constant of its own, so it cannot meet another feature's lock.
    private const int LockNamespace = 0x0B11;

    // The in-memory store's stand-in for the statements below.
    private static readonly SemaphoreSlim InMemoryGate = new(1, 1);

    /// <summary>
    /// A new code for <paramref name="employeeId"/>, written together with its <paramref name="audit"/> row in one
    /// transaction — or the refusal, when the account already had <see cref="UnlockCode.MaxPerDay"/> codes in the last
    /// 24 hours or one in the last <see cref="UnlockCode.MinSpacing"/>. Every earlier code of the account that is still
    /// unused is revoked in the same transaction: never more than one counts. Whether the account may have a code at all
    /// (the operator allowlist) is the caller's question.
    /// </summary>
    public static async Task<IssueOutcome> IssueAsync(
        AppDbContext db, Guid employeeId, string issuedBy, string reason, DateTime now,
        Func<OperatorUnlockCode, SuperAdminAuditLog> audit, CancellationToken ct)
    {
        var code = UnlockCode.Generate();
        var row = new OperatorUnlockCode
        {
            EmployeeId = employeeId,
            CodeHash = UnlockCode.Hash(code),
            CreatedAtUtc = now,
            ExpiresAtUtc = now + UnlockCode.Lifetime,
            AttemptsLeft = UnlockCode.Attempts,
            IssuedBy = issuedBy,
            Reason = reason,
        };

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockNamespace}, {LockKey(employeeId)})", ct);
            var refusal = await LimitRefusalAsync(db, employeeId, now, ct);
            if (refusal is not null)
            {
                await tx.RollbackAsync(ct);
                return IssueOutcome.Refuse(refusal);
            }
            await db.OperatorUnlockCodes
                .Where(c => c.EmployeeId == employeeId && c.UsedAtUtc == null && c.RevokedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAtUtc, (DateTime?)now), ct);
            db.OperatorUnlockCodes.Add(row);
            db.SuperAdminAuditLogs.Add(audit(row));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new IssueOutcome(row, code, null);
        }

        await InMemoryGate.WaitAsync(ct);
        try
        {
            var refusal = await LimitRefusalAsync(db, employeeId, now, ct);
            if (refusal is not null)
                return IssueOutcome.Refuse(refusal);
            foreach (var earlier in await FreshAsync(db, c => c.EmployeeId == employeeId, ct))
                if (earlier is { UsedAtUtc: null, RevokedAtUtc: null })
                    earlier.RevokedAtUtc = now;
            db.OperatorUnlockCodes.Add(row);
            db.SuperAdminAuditLogs.Add(audit(row));
            await db.SaveChangesAsync(ct);
            return new IssueOutcome(row, code, null);
        }
        finally
        {
            InMemoryGate.Release();
        }
    }

    // The issue limits: at most MaxPerDay codes in any 24 hours, never two within MinSpacing. Every code issued counts —
    // used, revoked, expired or never delivered alike.
    private static async Task<string?> LimitRefusalAsync(AppDbContext db, Guid employeeId, DateTime now, CancellationToken ct)
    {
        var since = now - UnlockCode.DayWindow;
        var issued = await db.OperatorUnlockCodes.AsNoTracking()
            .Where(c => c.EmployeeId == employeeId && c.CreatedAtUtc > since)
            .Select(c => c.CreatedAtUtc)
            .ToListAsync(ct);
        if (issued.Count >= UnlockCode.MaxPerDay)
            return $"this account already had {UnlockCode.MaxPerDay} codes in the last 24 hours";
        var spacingFrom = now - UnlockCode.MinSpacing;
        if (issued.Any(t => t > spacingFrom))
            return $"the previous code was issued less than {(int)UnlockCode.MinSpacing.TotalMinutes} minutes ago";
        return null;
    }

    /// <summary>
    /// Takes ONE PIN check from the code whose hash is <paramref name="hash"/>, if it belongs to one of
    /// <paramref name="employeeIds"/> and may still be honoured — BEFORE the PIN is looked at (R-05). One UPDATE … RETURNING:
    /// of any number of requests arriving together, exactly as many as the code has attempts get one, and no request runs
    /// a PIN check without one. Null when nothing was taken — no such code, someone else's, used, revoked, expired, burnt,
    /// or not honourable under the limits below; the caller answers every one of those alike.
    ///
    /// The limits are enforced here again rather than trusted from the row (R-14): never more than
    /// <see cref="UnlockCode.Attempts"/> attempts and never older than <see cref="UnlockCode.Lifetime"/>, whatever the row
    /// says; only the account's newest code; and only a code issued within the issue limits (at most
    /// <see cref="UnlockCode.MaxPerDay"/> in the 24 hours up to it, none in the <see cref="UnlockCode.MinSpacing"/> before
    /// it). A row written by hand outside the command opens no more than the command could have issued.
    /// </summary>
    public static async Task<ReservedAttempt?> ReserveAttemptAsync(
        AppDbContext db, IReadOnlyCollection<Guid> employeeIds, byte[] hash, DateTime now, CancellationToken ct)
    {
        var ids = employeeIds.Distinct().ToArray();
        var bornAfter = now - UnlockCode.Lifetime;

        if (db.Database.IsRelational())
        {
            var taken = await db.Database.SqlQuery<ReservedRow>($"""
                UPDATE "OperatorUnlockCodes" AS c
                SET "AttemptsLeft" = c."AttemptsLeft" - 1
                WHERE c."EmployeeId" = ANY({ids})
                  AND c."CodeHash" = {hash}
                  AND c."UsedAtUtc" IS NULL
                  AND c."RevokedAtUtc" IS NULL
                  AND c."AttemptsLeft" > 0
                  AND c."AttemptsLeft" <= {UnlockCode.Attempts}
                  AND c."ExpiresAtUtc" > {now}
                  AND c."CreatedAtUtc" > {bornAfter}
                  AND c."CreatedAtUtc" <= {now}
                  AND NOT EXISTS (SELECT 1 FROM "OperatorUnlockCodes" AS later
                                  WHERE later."EmployeeId" = c."EmployeeId" AND later."Id" <> c."Id"
                                    AND later."CreatedAtUtc" >= c."CreatedAtUtc")
                  AND NOT EXISTS (SELECT 1 FROM "OperatorUnlockCodes" AS nearby
                                  WHERE nearby."EmployeeId" = c."EmployeeId" AND nearby."Id" <> c."Id"
                                    AND nearby."CreatedAtUtc" > c."CreatedAtUtc" - {UnlockCode.MinSpacing})
                  AND (SELECT count(*) FROM "OperatorUnlockCodes" AS lastday
                       WHERE lastday."EmployeeId" = c."EmployeeId"
                         AND lastday."CreatedAtUtc" > c."CreatedAtUtc" - {UnlockCode.DayWindow}
                         AND lastday."CreatedAtUtc" <= c."CreatedAtUtc") <= {UnlockCode.MaxPerDay}
                RETURNING c."Id", c."EmployeeId", c."AttemptsLeft"
                """).ToListAsync(ct);
            // A hash is 256 bits: two live rows sharing one is not a thing. Should it ever happen, nobody is let in.
            return taken.Count == 1 ? new ReservedAttempt(taken[0].Id, taken[0].EmployeeId, taken[0].AttemptsLeft) : null;
        }

        await InMemoryGate.WaitAsync(ct);
        try
        {
            var rows = await FreshAsync(db, c => ids.Contains(c.EmployeeId), ct);
            var match = rows.Where(c => UnlockCode.HashEquals(c.CodeHash, hash)).ToList();
            if (match.Count != 1 || !Honourable(match[0], rows, now))
                return null;
            match[0].AttemptsLeft--;
            await db.SaveChangesAsync(ct);
            return new ReservedAttempt(match[0].Id, match[0].EmployeeId, match[0].AttemptsLeft);
        }
        finally
        {
            InMemoryGate.Release();
        }
    }

    // The WHERE clause above, for the in-memory store. `rows` holds every row of the code's account (and maybe more).
    private static bool Honourable(OperatorUnlockCode c, IReadOnlyCollection<OperatorUnlockCode> rows, DateTime now)
    {
        var others = rows.Where(o => o.EmployeeId == c.EmployeeId && o.Id != c.Id).ToList();
        return c.UsedAtUtc is null && c.RevokedAtUtc is null
               && c.AttemptsLeft is > 0 and <= UnlockCode.Attempts
               && c.ExpiresAtUtc > now
               && c.CreatedAtUtc > now - UnlockCode.Lifetime && c.CreatedAtUtc <= now
               && !others.Any(o => o.CreatedAtUtc >= c.CreatedAtUtc)
               && !others.Any(o => o.CreatedAtUtc > c.CreatedAtUtc - UnlockCode.MinSpacing)
               && others.Count(o => o.CreatedAtUtc > c.CreatedAtUtc - UnlockCode.DayWindow && o.CreatedAtUtc <= c.CreatedAtUtc) + 1
                  <= UnlockCode.MaxPerDay;
    }

    /// <summary>
    /// The code worked: it is marked used and <paramref name="audit"/> written, in one transaction — or false, and nothing
    /// written, when another request used it first, or it was revoked or ran out meanwhile. Of two correct sign-ins sent
    /// together, exactly one is told true.
    /// </summary>
    public static async Task<bool> ConsumeAsync(AppDbContext db, Guid codeId, DateTime now, SuperAdminAuditLog audit,
        CancellationToken ct)
    {
        var bornAfter = now - UnlockCode.Lifetime;
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var won = await db.OperatorUnlockCodes
                .Where(c => c.Id == codeId && c.UsedAtUtc == null && c.RevokedAtUtc == null
                            && c.ExpiresAtUtc > now && c.CreatedAtUtc > bornAfter)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAtUtc, (DateTime?)now), ct);
            if (won != 1)
            {
                await tx.RollbackAsync(ct);
                return false;
            }
            db.SuperAdminAuditLogs.Add(audit);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }

        await InMemoryGate.WaitAsync(ct);
        try
        {
            var row = (await FreshAsync(db, c => c.Id == codeId, ct)).SingleOrDefault();
            if (row is null || row.UsedAtUtc is not null || row.RevokedAtUtc is not null
                || row.ExpiresAtUtc <= now || row.CreatedAtUtc <= bornAfter)
                return false;
            row.UsedAtUtc = now;
            db.SuperAdminAuditLogs.Add(audit);
            await db.SaveChangesAsync(ct);
            return true;
        }
        finally
        {
            InMemoryGate.Release();
        }
    }

    /// <summary>
    /// Takes a code out of use — undelivered, or naming an account that can no longer use the console — and writes
    /// <paramref name="audit"/> with it, in one transaction. A code already used stays used (false is answered); the audit
    /// row is written either way.
    /// </summary>
    public static async Task<bool> RevokeAsync(AppDbContext db, Guid codeId, DateTime now, SuperAdminAuditLog audit,
        CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var revoked = await db.OperatorUnlockCodes
                .Where(c => c.Id == codeId && c.UsedAtUtc == null && c.RevokedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAtUtc, (DateTime?)now), ct);
            db.SuperAdminAuditLogs.Add(audit);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return revoked == 1;
        }

        await InMemoryGate.WaitAsync(ct);
        try
        {
            var row = (await FreshAsync(db, c => c.Id == codeId, ct)).SingleOrDefault();
            var revoked = row is { UsedAtUtc: null, RevokedAtUtc: null };
            if (revoked)
                row!.RevokedAtUtc = now;
            db.SuperAdminAuditLogs.Add(audit);
            await db.SaveChangesAsync(ct);
            return revoked;
        }
        finally
        {
            InMemoryGate.Release();
        }
    }

    /// <summary>Deletes the codes issued more than <see cref="Retention"/> ago. The audit rows about them stay (365 days).</summary>
    public static async Task<int> PruneAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        var before = now - Retention;
        if (db.Database.IsRelational())
            return await db.OperatorUnlockCodes.Where(c => c.CreatedAtUtc < before).ExecuteDeleteAsync(ct);

        var old = await db.OperatorUnlockCodes.Where(c => c.CreatedAtUtc < before).ToListAsync(ct);
        db.OperatorUnlockCodes.RemoveRange(old);
        await db.SaveChangesAsync(ct);
        return old.Count;
    }

    // In-memory only: the rows as the store holds them now. A row this context read earlier is otherwise handed back as it
    // was then, and another request's change since would go unseen.
    private static async Task<List<OperatorUnlockCode>> FreshAsync(
        AppDbContext db, Expression<Func<OperatorUnlockCode, bool>> where, CancellationToken ct)
    {
        var rows = await db.OperatorUnlockCodes.Where(where).ToListAsync(ct);
        foreach (var row in rows)
            await db.Entry(row).ReloadAsync(ct);
        return rows;
    }

    private static int LockKey(Guid employeeId) => BitConverter.ToInt32(employeeId.ToByteArray(), 0);

    /// <summary>The columns RETURNING hands back.</summary>
    internal sealed class ReservedRow
    {
        public Guid Id { get; set; }
        public Guid EmployeeId { get; set; }
        public int AttemptsLeft { get; set; }
    }
}
