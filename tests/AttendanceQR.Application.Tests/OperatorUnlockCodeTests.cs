using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AttendanceQR.Api.OperatorUnlock;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The «keçid kodu» of B1.1 (part 2) on its own: how it is drawn, written, read back and stored, and what one code allows
/// — its lifetime, its three PIN checks, its single use, its one account. The sign-in around it is in
/// OperatorUnlockLoginTests; the races, on a real PostgreSQL, in OperatorUnlockPgTests.
/// </summary>
public class OperatorUnlockCodeTests
{
    // ─── the code ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_alphabet_is_32_symbols_without_look_alikes()
    {
        Assert.Equal(32, UnlockCode.Alphabet.Length);
        Assert.Equal(32, UnlockCode.Alphabet.Distinct().Count());
        foreach (var lookAlike in "01IO")
            Assert.DoesNotContain(lookAlike, UnlockCode.Alphabet);
        Assert.All(UnlockCode.Alphabet, c => Assert.True(c is >= '2' and <= '9' or >= 'A' and <= 'Z'));
    }

    [Fact]
    public void A_code_is_twelve_symbols_written_in_three_groups_of_four()
    {
        var code = UnlockCode.Generate();
        Assert.Equal(12, code.Length);
        Assert.All(code, c => Assert.Contains(c, UnlockCode.Alphabet));
        Assert.Matches("^[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}$", UnlockCode.Format(code));
    }

    [Fact]
    public void A_code_carries_sixty_bits_drawn_evenly()
    {
        // 12 symbols × log2(32) = 60 bits — if every symbol is equally likely at every position. 20 000 codes: none
        // repeats, and each symbol's count at each position stays within six standard deviations of the 625 expected.
        Assert.Equal(60, UnlockCode.Length * Math.Log2(UnlockCode.Alphabet.Length));
        const int n = 20_000;
        var codes = Enumerable.Range(0, n).Select(_ => UnlockCode.Generate()).ToList();
        Assert.Equal(n, codes.Distinct().Count());
        var expected = n / 32.0;
        var sigma = Math.Sqrt(n * (1 / 32.0) * (31 / 32.0));
        for (var position = 0; position < UnlockCode.Length; position++)
        {
            var counts = codes.GroupBy(c => c[position]).ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(32, counts.Count);
            Assert.All(counts.Values, count => Assert.InRange(count, expected - 6 * sigma, expected + 6 * sigma));
        }
    }

    [Theory]
    [InlineData("ABCD-EFGH-JKLM", "ABCDEFGHJKLM")]
    [InlineData("abcd-efgh-jklm", "ABCDEFGHJKLM")]
    [InlineData(" abcd efgh jklm ", "ABCDEFGHJKLM")]
    [InlineData("ABCDEFGHJKLM", "ABCDEFGHJKLM")]
    [InlineData("AB-CD-EF-GH-JK-LM", "ABCDEFGHJKLM")]
    [InlineData("2345\t6789-xyzw", "23456789XYZW")]
    public void Typing_is_forgiven_its_case_dashes_and_spaces(string typed, string normalized)
    {
        Assert.True(UnlockCode.TryNormalize(typed, out var result));
        Assert.Equal(normalized, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD-EFGH-JKL")]       // eleven
    [InlineData("ABCD-EFGH-JKLMN")]     // thirteen
    [InlineData("ABCD-EFGH-JKL0")]      // a zero is not in the alphabet
    [InlineData("ABCD-EFGH-JKLO")]      // nor an O
    [InlineData("ABCD-EFGH-JKL1")]
    [InlineData("ABCD-EFGH-JKLI")]
    [InlineData("ABCD_EFGH_JKLM")]      // only dashes and white space are dropped
    [InlineData("АBCD-EFGH-JKLM")]      // a Cyrillic А
    [InlineData("ABCD.EFGH.JKLM")]
    public void Anything_else_is_no_code(string? typed)
    {
        Assert.False(UnlockCode.TryNormalize(typed, out var result));
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void A_long_paste_is_refused_before_any_work()
    {
        Assert.False(UnlockCode.TryNormalize(new string('-', 65), out _));
        Assert.False(UnlockCode.TryNormalize("ABCD-EFGH-JKLM" + new string(' ', 60), out _));
    }

    [Fact]
    public void Only_the_SHA_256_of_the_normalised_code_is_kept()
    {
        Assert.True(UnlockCode.TryNormalize("abcd-efgh-jklm", out var a));
        Assert.True(UnlockCode.TryNormalize("ABCD EFGH JKLM", out var b));
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes("ABCDEFGHJKLM")), UnlockCode.Hash(a));
        Assert.Equal(UnlockCode.Hash(a), UnlockCode.Hash(b));
        Assert.Equal(32, UnlockCode.Hash(a).Length);
    }

    [Fact]
    public void Hashes_are_compared_in_constant_time()
    {
        var hash = UnlockCode.Hash("ABCDEFGHJKLM");
        Assert.True(UnlockCode.HashEquals(hash, (byte[])hash.Clone()));
        var first = (byte[])hash.Clone();
        first[0] ^= 1;
        var last = (byte[])hash.Clone();
        last[^1] ^= 1;
        Assert.False(UnlockCode.HashEquals(hash, first));
        Assert.False(UnlockCode.HashEquals(hash, last));
        Assert.False(UnlockCode.HashEquals(hash, hash[..31]));
        Assert.False(UnlockCode.HashEquals(hash, null));
        Assert.False(UnlockCode.HashEquals(null, null));

        // Constant time is not something a test can time reliably, so the comparison itself is pinned: HashEquals calls
        // CryptographicOperations.FixedTimeEquals, which looks at every byte whatever the first difference.
        Assert.Contains(nameof(CryptographicOperations.FixedTimeEquals), MethodsCalledBy(typeof(UnlockCode).GetMethod(nameof(UnlockCode.HashEquals))!));
    }

    // The names of the methods a method's IL calls.
    private static List<string> MethodsCalledBy(MethodInfo method)
    {
        var il = method.GetMethodBody()!.GetILAsByteArray()!;
        var names = new List<string>();
        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] is not (0x28 or 0x6F))   // call, callvirt
                continue;
            try
            {
                names.Add(method.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1))!.Name);
            }
            catch (Exception)
            {
                // Not a method token: the byte was an operand, not an opcode.
            }
        }
        return names;
    }

    // ─── what one code allows (the in-memory store; the same rules in SQL are proven in OperatorUnlockPgTests) ──────────

    private static readonly DateTime T0 = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);

    private sealed class Store : IDisposable
    {
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly string _name = $"unlock-{Guid.NewGuid()}";
        private readonly List<AppDbContext> _contexts = [];

        public AppDbContext Db()
        {
            var tenant = new TenantContext();
            tenant.Resolve(Guid.NewGuid());
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name, _root).Options, tenant);
            _contexts.Add(db);
            return db;
        }

        public async Task<(OperatorUnlockCode Row, string Code)> IssueAsync(Guid employeeId, DateTime at)
        {
            var outcome = await OperatorUnlockCodes.IssueAsync(Db(), employeeId, "root: test, local", "test reason, long enough", at,
                row => new SuperAdminAuditLog { Action = OperatorUnlockAudit.Issued, ActorName = "Server (root: test, local)" },
                CancellationToken.None);
            Assert.Null(outcome.Refusal);
            return (outcome.Row!, outcome.Code!);
        }

        public Task<ReservedAttempt?> ReserveAsync(Guid employeeId, string code, DateTime at) =>
            OperatorUnlockCodes.ReserveAttemptAsync(Db(), [employeeId], UnlockCode.Hash(code), at, CancellationToken.None);

        public OperatorUnlockCode Row(Guid id) => Db().OperatorUnlockCodes.AsNoTracking().Single(c => c.Id == id);

        public void Dispose()
        {
            foreach (var c in _contexts) c.Dispose();
        }
    }

    private static SuperAdminAuditLog Row(string action) => new() { Action = action, ActorName = "x" };

    [Fact]
    public async Task A_new_code_lives_thirty_minutes_with_three_attempts_and_only_its_hash_is_stored()
    {
        using var s = new Store();
        var who = Guid.NewGuid();
        var (row, code) = await s.IssueAsync(who, T0);

        Assert.Equal(T0.AddMinutes(30), row.ExpiresAtUtc);
        Assert.Equal(3, row.AttemptsLeft);
        Assert.Equal(UnlockCode.Hash(code), s.Row(row.Id).CodeHash);
        Assert.DoesNotContain(code, s.Row(row.Id).IssuedBy + s.Row(row.Id).Reason);
    }

    [Fact]
    public async Task It_works_until_the_thirtieth_minute_and_not_after()
    {
        using var s = new Store();
        var who = Guid.NewGuid();
        var (_, code) = await s.IssueAsync(who, T0);

        Assert.NotNull(await s.ReserveAsync(who, code, T0.AddMinutes(29).AddSeconds(59)));
        Assert.Null(await s.ReserveAsync(who, code, T0.AddMinutes(30)));
        Assert.Null(await s.ReserveAsync(who, code, T0.AddHours(5)));
    }

    [Fact]
    public async Task Three_attempts_and_no_fourth()
    {
        using var s = new Store();
        var who = Guid.NewGuid();
        var (row, code) = await s.IssueAsync(who, T0);

        Assert.Equal(2, (await s.ReserveAsync(who, code, T0.AddMinutes(1)))!.AttemptsLeft);
        Assert.Equal(1, (await s.ReserveAsync(who, code, T0.AddMinutes(2)))!.AttemptsLeft);
        Assert.Equal(0, (await s.ReserveAsync(who, code, T0.AddMinutes(3)))!.AttemptsLeft);
        Assert.Null(await s.ReserveAsync(who, code, T0.AddMinutes(4)));
        Assert.Equal(0, s.Row(row.Id).AttemptsLeft);
    }

    [Fact]
    public async Task Used_once_and_never_again()
    {
        using var s = new Store();
        var who = Guid.NewGuid();
        var (row, code) = await s.IssueAsync(who, T0);

        var first = await s.ReserveAsync(who, code, T0.AddMinutes(1));
        Assert.True(await OperatorUnlockCodes.ConsumeAsync(s.Db(), first!.CodeId, T0.AddMinutes(1), Row(OperatorUnlockAudit.Used), CancellationToken.None));
        Assert.False(await OperatorUnlockCodes.ConsumeAsync(s.Db(), first.CodeId, T0.AddMinutes(2), Row(OperatorUnlockAudit.Used), CancellationToken.None));
        Assert.Null(await s.ReserveAsync(who, code, T0.AddMinutes(2)));
        Assert.Equal(T0.AddMinutes(1), s.Row(row.Id).UsedAtUtc);
    }

    [Fact]
    public async Task It_opens_its_own_account_only()
    {
        using var s = new Store();
        var who = Guid.NewGuid();
        var other = Guid.NewGuid();
        var (row, code) = await s.IssueAsync(who, T0);

        Assert.Null(await s.ReserveAsync(other, code, T0.AddMinutes(1)));
        Assert.Equal(3, s.Row(row.Id).AttemptsLeft);   // a try at another account costs this code nothing
        var mine = await s.ReserveAsync(who, code, T0.AddMinutes(1));
        Assert.Equal(who, mine!.EmployeeId);
    }

    [Fact]
    public async Task A_new_code_revokes_the_one_before_it()
    {
        using var s = new Store();
        var who = Guid.NewGuid();
        var (first, firstCode) = await s.IssueAsync(who, T0);
        var (_, secondCode) = await s.IssueAsync(who, T0.AddMinutes(11));

        Assert.Equal(T0.AddMinutes(11), s.Row(first.Id).RevokedAtUtc);
        Assert.Null(await s.ReserveAsync(who, firstCode, T0.AddMinutes(12)));
        Assert.NotNull(await s.ReserveAsync(who, secondCode, T0.AddMinutes(12)));
    }

    [Fact]
    public async Task At_most_three_codes_a_day_ten_minutes_apart()
    {
        using var s = new Store();
        var who = Guid.NewGuid();
        await s.IssueAsync(who, T0);

        async Task<string?> Refusal(DateTime at) => (await OperatorUnlockCodes.IssueAsync(s.Db(), who, "root: t, local", "reason long enough", at,
            _ => Row(OperatorUnlockAudit.Issued), CancellationToken.None)).Refusal;

        Assert.NotNull(await Refusal(T0.AddMinutes(9)));             // too soon
        Assert.Null(await Refusal(T0.AddMinutes(10).AddSeconds(1)));
        Assert.Null(await Refusal(T0.AddMinutes(30)));
        Assert.NotNull(await Refusal(T0.AddHours(5)));                    // the fourth in 24 hours
        Assert.NotNull(await Refusal(T0.AddHours(24).AddSeconds(-1)));    // still inside the first one's day
        Assert.Null(await Refusal(T0.AddHours(24).AddSeconds(1)));        // the first one has left the window
        Assert.Equal(4, s.Db().OperatorUnlockCodes.Count(c => c.EmployeeId == who));
    }

    [Fact]
    public async Task A_row_written_by_hand_opens_no_more_than_the_command_could_issue()
    {
        // R-14: the sign-in does not take the row's word for its limits.
        var who = Guid.NewGuid();
        const string code = "ABCDEFGHJKLM";

        async Task<bool> Opens(Action<OperatorUnlockCode> shape, DateTime at)
        {
            using var t = new Store();
            var row = new OperatorUnlockCode
            {
                EmployeeId = who, CodeHash = UnlockCode.Hash(code), CreatedAtUtc = T0, ExpiresAtUtc = T0.AddMinutes(30),
                AttemptsLeft = 3, IssuedBy = "hand", Reason = "hand",
            };
            shape(row);
            var db = t.Db();
            db.OperatorUnlockCodes.Add(row);
            await db.SaveChangesAsync();
            return await t.ReserveAsync(who, code, at) is not null;
        }

        Assert.True(await Opens(_ => { }, T0.AddMinutes(5)));
        Assert.False(await Opens(r => r.AttemptsLeft = 50, T0.AddMinutes(5)));                   // more attempts than any code gets
        Assert.False(await Opens(r => r.ExpiresAtUtc = T0.AddDays(30), T0.AddMinutes(45)));      // a lifetime longer than 30 minutes
        Assert.False(await Opens(r => r.CreatedAtUtc = T0.AddMinutes(10), T0.AddMinutes(5)));    // born in the future
    }

    [Fact]
    public async Task Only_the_newest_code_counts_and_only_within_the_issue_limits()
    {
        var who = Guid.NewGuid();

        // An older code that somehow escaped revocation does not open while a newer one exists.
        using (var s = new Store())
        {
            var db = s.Db();
            db.OperatorUnlockCodes.Add(Hand(who, "AAAABBBBCCCC", T0));
            db.OperatorUnlockCodes.Add(Hand(who, "DDDDEEEEFFFF", T0.AddMinutes(12)));
            await db.SaveChangesAsync();
            Assert.Null(await s.ReserveAsync(who, "AAAABBBBCCCC", T0.AddMinutes(13)));
            Assert.NotNull(await s.ReserveAsync(who, "DDDDEEEEFFFF", T0.AddMinutes(13)));
        }

        // A fourth code in 24 hours, or one issued less than ten minutes after another, opens nothing.
        using (var s = new Store())
        {
            var db = s.Db();
            db.OperatorUnlockCodes.Add(Hand(who, "AAAABBBBCCCC", T0.AddHours(-20)));
            db.OperatorUnlockCodes.Add(Hand(who, "DDDDEEEEFFFF", T0.AddHours(-10)));
            db.OperatorUnlockCodes.Add(Hand(who, "GGGGHHHHJJJJ", T0.AddHours(-1)));
            db.OperatorUnlockCodes.Add(Hand(who, "KKKKLLLLMMMM", T0));
            await db.SaveChangesAsync();
            Assert.Null(await s.ReserveAsync(who, "KKKKLLLLMMMM", T0.AddMinutes(1)));
        }
        using (var s = new Store())
        {
            var db = s.Db();
            db.OperatorUnlockCodes.Add(Hand(who, "AAAABBBBCCCC", T0.AddMinutes(-5)));
            db.OperatorUnlockCodes.Add(Hand(who, "DDDDEEEEFFFF", T0));
            await db.SaveChangesAsync();
            Assert.Null(await s.ReserveAsync(who, "DDDDEEEEFFFF", T0.AddMinutes(1)));
        }
    }

    private static OperatorUnlockCode Hand(Guid who, string code, DateTime at) => new()
    {
        EmployeeId = who, CodeHash = UnlockCode.Hash(code), CreatedAtUtc = at, ExpiresAtUtc = at.AddMinutes(30),
        AttemptsLeft = 3, IssuedBy = "hand", Reason = "hand",
    };

    [Fact]
    public async Task Codes_go_after_thirty_days()
    {
        using var s = new Store();
        var db = s.Db();
        db.OperatorUnlockCodes.Add(Hand(Guid.NewGuid(), "AAAABBBBCCCC", T0.AddDays(-31)));
        db.OperatorUnlockCodes.Add(Hand(Guid.NewGuid(), "DDDDEEEEFFFF", T0.AddDays(-29)));
        await db.SaveChangesAsync();

        Assert.Equal(1, await OperatorUnlockCodes.PruneAsync(s.Db(), T0, CancellationToken.None));
        Assert.Equal(1, s.Db().OperatorUnlockCodes.Count());
    }
}
