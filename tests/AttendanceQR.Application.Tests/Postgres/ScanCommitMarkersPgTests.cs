using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Notifications;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static AttendanceQR.Application.Tests.Postgres.PgScanRig;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// 26.12.2026, Mərhələ 1: what a scan says in the log when the database does not answer it plainly — the SCAN … lines
/// ScanUnitOfWork writes and ops/watchdog.sh counts. Each marker once per event and only in its own case; the answer — its
/// status, its body, the exception a 500 is made of — exactly what it was without them; and nothing in them that names a
/// person. The failures are real: a COMMIT that throws, a COMMIT that lands and then throws, and a failure before it —
/// the selfie's queue row waiting on the database until its command timeout, and the connection given up under it. That
/// one alone has changed its answer (Mərhələ 3, 28.12.2026): its COMMIT was NOT SENT, nothing of it is written, and it is
/// answered 503 «ScanBusy» with a SCAN BUSY reason=connection-lost line, which the phone keeps — see
/// ScanBusyClassificationPgTests for what is answered «busy» and what is not.
/// </summary>
public class ScanCommitMarkersPgTests
{
    /// <summary>08:00 in Baku on a Tuesday, inside the rig's 07:00–17:00 shift.</summary>
    private static readonly DateTime Morning = new(2026, 11, 10, 4, 0, 0, DateTimeKind.Utc);

    /// <summary>17:30 in Baku the same day — after the shift's end.</summary>
    private static readonly DateTime Evening = new(2026, 11, 10, 13, 30, 0, DateTimeKind.Utc);

    /// <summary>A photograph by its first bytes, as the exit check wants one (ExitFaceCheckPgTests).</summary>
    internal static readonly string Selfie =
        Convert.ToBase64String([0xFF, 0xD8, 0xFF, .. Enumerable.Repeat((byte)0x33, 3000), 0xFF, 0xD9]);

    private const string PhotoQueueFailed =
        "Photo audit: failed to queue check-in photo for employee {EmployeeId}, record {RecordId}";

    // ─── a COMMIT that throws: the API cannot know what became of it ─────────────────────────────────

    [PgFact]
    public async Task A_commit_that_throws_before_reaching_the_server_is_logged_uncertain_and_writes_nothing()
    {
        await using var rig = await CreateAsync();
        var commit = new CommitInjector(CommitInjector.Fault.Before);
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        await using var db = rig.Db(commit);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Controller(db, Morning, logger: log).Scan(rig.Scan(id)));

        // The very exception a 500 is made of, unchanged; logged as UNCERTAIN, because from the API's side a COMMIT that
        // throws on a live connection may or may not have been sent — never NOT SENT, which is a claim it cannot prove.
        Assert.Equal(CommitInjector.Message, thrown.Message);
        var line = Assert.Single(log.Scan);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Matches($"^SCAN COMMIT UNCERTAIN commitMs=\\d+ txMs=\\d+ scanId={id:D} offline=False traceId=\\S+$", line.Message);
        Assert.Same(thrown, line.Exception);
        AssertWellFormed(log);
        await using var check = rig.Db();
        Assert.Equal((0, 0, 0), await CheckInsWrittenAsync(check, id));
    }

    [PgFact]
    public async Task A_commit_that_lands_and_then_throws_is_logged_uncertain_and_the_record_stands()
    {
        await using var rig = await CreateAsync();
        var commit = new CommitInjector(CommitInjector.Fault.After);
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        await using var db = rig.Db(commit);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Controller(db, Morning, logger: log).Scan(rig.Scan(id)));

        // A request can fail this way while its check-in is committed. UNCERTAIN is what says «look
        // the scanId up»: here it is there, with its ledger row and its audit line — all three, as one commit.
        Assert.Equal(CommitInjector.Message, thrown.Message);
        var line = Assert.Single(log.Scan);
        Assert.Matches($"^SCAN COMMIT UNCERTAIN commitMs=\\d+ txMs=\\d+ scanId={id:D} offline=False traceId=\\S+$", line.Message);
        await using var check = rig.Db();
        Assert.Equal((1, 1, 1), await CheckInsWrittenAsync(check, id));
    }

    // ─── the selfie's queue row takes the connection with it ─────────────────────────────────────────

    [PgFact]
    public async Task A_selfie_queue_that_breaks_the_connection_dooms_the_check_in_is_logged_not_sent_and_answered_busy()
    {
        await using var rig = await CreateAsync();
        // The photo row's INSERT waits — on a lock held elsewhere here, as it would on a stalled disk — until its command
        // timeout, and the connection is given up at once (no wait for the cancellation's answer), as Npgsql gives it up.
        await using var blocker = new NpgsqlConnection(rig.Database.ConnectionString);
        await blocker.OpenAsync();
        await using var hold = await blocker.BeginTransactionAsync();
        await using (var lockIt = new NpgsqlCommand("""LOCK TABLE "PendingPhotoUploads" IN SHARE MODE""", blocker, hold))
            await lockIt.ExecuteNonQueryAsync();
        var timeout = new CommandTimeoutInjector(sql => sql.Contains("INSERT INTO \"PendingPhotoUploads\"", StringComparison.Ordinal), 1);
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        var tap = rig.Scan(id, photoBase64: Selfie);
        IActionResult answer;
        var watch = Stopwatch.StartNew();
        await using (var db = NoCancellationWait(rig, timeout))
            answer = await rig.Controller(db, Morning, logger: log).Scan(tap);
        watch.Stop();
        await hold.RollbackAsync();

        // What this failure looks like: the transaction's object disposed under the COMMIT, with the timeout inside. It
        // was a 500, which the phone set aside for a live tap; since Mərhələ 3 it is «busy», which the phone keeps.
        var thrown = AssertAnsweredBusy(answer, log, tap, "commit");
        Assert.IsType<ObjectDisposedException>(thrown);
        Assert.Equal(1, timeout.Fired);
        Assert.Contains(Chain(thrown), e => e is TimeoutException);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 7.5); // the 1 s command timeout, not the 8 s lock_timeout

        // In this order: the photo's own warning (unchanged), the transaction found lost there, the COMMIT never sent, the
        // answer — «busy» for the very failure NOT SENT was logged with.
        var photo = log.Entries.ToList().FindIndex(e => e.Template == PhotoQueueFailed);
        Assert.True(photo >= 0, "the photo warning is logged as it always was");
        var scan = log.Scan;
        Assert.Equal(3, scan.Count);
        var lost = Regex.Match(scan[0].Message,
            $"^SCAN TX LOST step=photo-queue stepMs=(\\d+) txMs=\\d+ reopened=False scanId={id:D} offline=False traceId=\\S+$");
        Assert.True(lost.Success, scan[0].Message);
        Assert.InRange(long.Parse(lost.Groups[1].Value), 900, 7_500);
        Assert.Matches($"^SCAN COMMIT NOT SENT commitMs=\\d+ txMs=\\d+ reopened=False scanId={id:D} offline=False traceId=\\S+$", scan[1].Message);
        Assert.Same(thrown, scan[1].Exception);
        Assert.Same(thrown, scan[2].Exception);
        var entries = log.Entries.ToList();
        Assert.True(photo < entries.IndexOf(scan[0]) && entries.IndexOf(scan[0]) < entries.IndexOf(scan[1])
                    && entries.IndexOf(scan[1]) < entries.IndexOf(scan[2]), "photo, then TX LOST, then NOT SENT, then BUSY");
        AssertWellFormed(log);

        // NOT SENT is a promise: nothing of the scan is in the database — not the arrival, not its ledger row, not its
        // audit line, not the selfie.
        await using (var check = rig.Db())
        {
            Assert.Equal((0, 0, 0), await CheckInsWrittenAsync(check, id));
            Assert.Equal(0, await check.PendingPhotoUploads.CountAsync());
        }

        // The phone's replay records it once, selfie and all, at the time it was tapped.
        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning.AddSeconds(42)).Scan(SentAgain(tap, Morning))));
        await using (var check = rig.Db())
        {
            Assert.Equal((1, 1, 1), await CheckInsWrittenAsync(check, id));
            Assert.Equal(Morning, (await check.AttendanceRecords.AsNoTracking().SingleAsync()).CheckInAtUtc);
            Assert.Equal(Convert.FromBase64String(Selfie), (await check.PendingPhotoUploads.AsNoTracking().SingleAsync()).Bytes);
        }
    }

    // ─── a slow COMMIT ──────────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_commit_slower_than_a_second_is_logged_slow_and_still_answers_ok()
    {
        await using var rig = await CreateAsync();
        var commit = new CommitInjector(CommitInjector.Fault.None, delay: TimeSpan.FromMilliseconds(1100));
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        await using var db = rig.Db(commit);

        var result = await rig.Controller(db, Morning, logger: log).Scan(rig.Scan(id));

        Assert.Equal("CheckIn", Action(result));
        var line = Assert.Single(log.Scan);
        Assert.Equal(LogLevel.Warning, line.Level);
        var slow = Regex.Match(line.Message, $"^SCAN SLOW COMMIT commitMs=(\\d+) txMs=(\\d+) scanId={id:D} offline=False traceId=\\S+$");
        Assert.True(slow.Success, line.Message);
        Assert.True(long.Parse(slow.Groups[1].Value) >= ScanUnitOfWork.SlowCommitMs);
        Assert.True(long.Parse(slow.Groups[2].Value) >= long.Parse(slow.Groups[1].Value));
        Assert.Null(line.Exception);
        await using var check = rig.Db();
        Assert.Equal((1, 1, 1), await CheckInsWrittenAsync(check, id));
    }

    // ─── a healthy scan says nothing ────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_healthy_check_in_and_check_out_log_no_scan_marker()
    {
        await using var rig = await CreateAsync();
        await WantNotificationsAsync(rig);
        var outbox = new NotificationOutbox(new MemoryCache(new MemoryCacheOptions()), NullLogger<NotificationOutbox>.Instance);
        var log = new CapturedScanLog();

        await using (var db = rig.Db())
            Assert.Equal("CheckIn", Action(await rig.Controller(db, Morning, outbox: outbox, logger: log)
                .Scan(rig.Scan(Guid.NewGuid(), photoBase64: Selfie))));
        await using (var db = rig.Db())
            Assert.Equal("CheckOut", Action(await rig.Controller(db, Evening, outbox: outbox, logger: log)
                .Scan(rig.Scan(Guid.NewGuid()))));

        // SLOW is left out: a test machine can take a second over a COMMIT. Nothing else may appear on a healthy scan.
        Assert.DoesNotContain(log.Scan, e => !e.Message.StartsWith("SCAN SLOW COMMIT ", StringComparison.Ordinal));
        await using var check = rig.Db();
        Assert.Equal(2, await check.NotificationEvents.CountAsync());
        Assert.Equal(1, await check.PendingPhotoUploads.CountAsync());
    }

    // ─── what a marker may say ──────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task Scan_markers_carry_no_personal_data()
    {
        await using var rig = await CreateAsync();
        await using (var setup = rig.Db())
        {
            foreach (var person in await setup.Employees.ToListAsync())
                person.PhoneNumber = person.Id == rig.EmployeeId ? "+994501112233" : "+994554445566";
            await setup.SaveChangesAsync();
        }
        var log = new CapturedScanLog();
        var ip = IPAddress.Parse("203.0.113.7");
        var first = rig.Scan(Guid.NewGuid());
        var other = rig.Scan(Guid.NewGuid(), fingerprint: "device-fp-2", photoBase64: Selfie);

        AttendanceController Endpoint(AppDbContext db, DateTime now, Guid? who = null)
        {
            var c = rig.Controller(db, now, who, logger: log);
            c.HttpContext.Connection.RemoteIpAddress = ip;
            return c;
        }

        // TX LOST + NOT SENT + BUSY connection-lost: the other employee's check-in, its selfie row's connection broken.
        await using (var db = rig.Db(new BreakConnectionInjector(sql => sql.Contains("INSERT INTO \"PendingPhotoUploads\"", StringComparison.Ordinal))))
            Assert.Equal("ScanBusy", Error(await Endpoint(db, Morning, rig.OtherEmployeeId).Scan(other)));
        // CANCELLED: the first employee's phone hangs up before its scan began.
        await using (var db = rig.Db())
        {
            var endpoint = Endpoint(db, Morning);
            endpoint.HttpContext.RequestAborted = new CancellationToken(canceled: true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => endpoint.Scan(first));
        }
        // UNCERTAIN: the first employee's check-in, its COMMIT failing.
        await using (var db = rig.Db(new CommitInjector(CommitInjector.Fault.Before)))
            await Assert.ThrowsAnyAsync<Exception>(() => Endpoint(db, Morning).Scan(first));
        // SLOW: the same tap again, its COMMIT slow — recorded this time.
        await using (var db = rig.Db(new CommitInjector(CommitInjector.Fault.None, TimeSpan.FromMilliseconds(1100))))
            Assert.Equal("CheckIn", Action(await Endpoint(db, Morning).Scan(first)));
        // BUSY: no free connection.
        await using (var holder = new NpgsqlConnection(TinyPool(rig)))
        {
            await holder.OpenAsync();
            await using var db = TenantContextOn(TinyPool(rig));
            Assert.Equal("ScanBusy", Error(await Endpoint(db, Evening).Scan(rig.Scan(Guid.NewGuid()))));
        }

        var lines = log.Scan.Select(e => e.Message).ToList();
        Assert.Contains(lines, l => l.StartsWith("SCAN TX LOST ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("SCAN COMMIT NOT SENT ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("SCAN COMMIT UNCERTAIN ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("SCAN SLOW COMMIT ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("SCAN BUSY reason=pool ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("SCAN BUSY reason=connection-lost step=commit ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("SCAN CANCELLED step=begin ", StringComparison.Ordinal));
        AssertWellFormed(log);

        string[] personal;
        await using (var check = rig.Db())
        {
            var people = await check.Employees.AsNoTracking().ToListAsync();
            personal =
            [
                .. people.SelectMany(p => new[] { p.FullName, p.Email ?? "", p.PhoneNumber ?? "", p.Id.ToString("D"), p.Id.ToString("N") }),
                first.QrToken!, other.QrToken!, "device-fp-1", "device-fp-2", ip.ToString(),
                Selfie[..24], "40.4093", "49.8671", rig.LocationId.ToString("D"), TenantId.ToString("D"),
            ];
        }
        foreach (var line in lines)
            foreach (var value in personal.Where(v => v.Length >= 2))
                Assert.DoesNotContain(value, line, StringComparison.OrdinalIgnoreCase);
    }

    // ─── what ConnectionLost reads ──────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task ConnectionLost_is_false_on_a_live_transaction_and_true_once_its_connection_is_gone()
    {
        await using var rig = await CreateAsync();

        // Broken under it: Npgsql reports the connection Closed.
        await using (var db = rig.Db())
        {
            await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None);
            Assert.True(work.IsOpen);
            Assert.False(work.ConnectionLost);
            await ConnectionBreaks.TerminateAsync(db);
            Assert.True(work.ConnectionLost);
        }

        // Reopened by EF Core: a read after the break runs on a fresh connection (closed again after it), and the
        // transaction is no longer EF Core's. Still lost.
        await using (var db = rig.Db())
        {
            await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None);
            await ConnectionBreaks.TerminateAsync(db);
            await db.Tenants.IgnoreQueryFilters().CountAsync();
            Assert.Null(db.Database.CurrentTransaction);
            Assert.True(work.ConnectionLost);
        }

        // Committed: nothing is open, nothing is lost.
        await using (var db = rig.Db())
        {
            await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None);
            await work.CommitAsync();
            Assert.False(work.IsOpen);
            Assert.False(work.ConnectionLost);
        }
    }

    [PgFact]
    public async Task TX_LOST_is_said_once_and_once_more_when_EF_Core_has_since_gone_on_outside_the_transaction()
    {
        // A unit that is not pinned — any but the scan's own: nothing refuses EF Core the fresh connection, and the log is
        // the safety net that says so (reopened=True, which ops/watchdog.sh counts as possibly written).
        await using var rig = await CreateAsync();
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        await using var db = rig.Db();
        await using var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, log, id, offline: true, "00-t-00");

        work.NoteIfLost("photo-queue");
        Assert.Empty(log.Scan); // a live transaction is not lost

        await ConnectionBreaks.TerminateAsync(db);
        work.NoteIfLost("photo-queue");
        work.NoteIfLost("before-commit");
        Assert.Single(log.Scan); // once

        // EF Core goes on with a fresh connection (a read): from now on a save would commit outside the transaction — which
        // is worth one more line, and only one.
        await db.Tenants.IgnoreQueryFilters().CountAsync();
        work.NoteIfLost("before-commit");
        work.NoteIfLost("before-commit");

        Assert.Equal(2, log.Scan.Count);
        Assert.Matches($"^SCAN TX LOST step=photo-queue txMs=\\d+ reopened=False scanId={id:D} offline=True traceId=00-t-00$", log.Scan[0].Message);
        Assert.Matches($"^SCAN TX LOST step=before-commit txMs=\\d+ reopened=True scanId={id:D} offline=True traceId=00-t-00$", log.Scan[1].Message);
        Assert.All(log.Scan, line => Assert.Equal(LogLevel.Error, line.Level));
        AssertWellFormed(log);
    }

    [PgFact]
    public async Task A_pinned_unit_refused_a_fresh_connection_says_tx_lost_once_and_not_sent_both_reopened_false()
    {
        // The scan's own unit (pinConnection): after the break EF Core lets the transaction go on its way to a fresh
        // connection, and ScanConnectionGuard refuses that connection — lost, but nothing went on without the transaction.
        // So one TX LOST, reopened=False, never a second one; and the COMMIT, which cannot go out, is NOT SENT reopened=False.
        await using var rig = await CreateAsync();
        var log = new CapturedScanLog();
        var id = Guid.NewGuid();
        await using var db = rig.Db();
        var work = await ScanUnitOfWork.BeginAsync(db, rig.EmployeeId, CancellationToken.None, log, id, offline: false, "00-t-00",
            pinConnection: true);

        await ConnectionBreaks.TerminateAsync(db);
        work.NoteIfLost("photo-queue");
        await Assert.ThrowsAsync<ScanTransactionLostException>(() => db.Tenants.IgnoreQueryFilters().CountAsync());
        Assert.Null(db.Database.CurrentTransaction);
        Assert.True(work.ConnectionLost);
        work.NoteIfLost("before-commit");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => work.CommitAsync());
        await work.DisposeAsync();

        Assert.Equal(2, log.Scan.Count);
        Assert.Matches($"^SCAN TX LOST step=photo-queue txMs=\\d+ reopened=False scanId={id:D} offline=False traceId=00-t-00$", log.Scan[0].Message);
        Assert.Matches($"^SCAN COMMIT NOT SENT commitMs=\\d+ txMs=\\d+ reopened=False scanId={id:D} offline=False traceId=00-t-00$", log.Scan[1].Message);
        AssertWellFormed(log);
        Assert.False(ScanConnectionGuard.IsPinned(db));
        Assert.True(await db.Tenants.IgnoreQueryFilters().CountAsync() > 0);
    }

    // ─── a trace id is the caller's to choose ───────────────────────────────────────────────────────

    [Fact]
    public void A_trace_id_is_written_as_one_word_of_safe_characters()
    {
        const string w3c = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        Assert.Equal(w3c, ScanUnitOfWork.TraceIdOf(w3c));
        Assert.Equal("0HN8ABCDEF123:00000001", ScanUnitOfWork.TraceIdOf("0HN8ABCDEF123:00000001"));
        Assert.Equal("|abc.1_2.", ScanUnitOfWork.TraceIdOf("|abc.1_2."));
        Assert.Equal("none", ScanUnitOfWork.TraceIdOf(null));
        Assert.Equal("none", ScanUnitOfWork.TraceIdOf(""));
        // A Request-Id header of the caller's choosing: no space, no «=», nothing a watchdog field could be forged with.
        Assert.Equal("x_scanId_11111111-1111-1111-1111-111111111111__", ScanUnitOfWork.TraceIdOf("x scanId=11111111-1111-1111-1111-111111111111 ə"));
        Assert.Equal(128, ScanUnitOfWork.TraceIdOf(new string('a', 500)).Length);

        var log = new CapturedScanLog();
        ScanUnitOfWork.LogBusy(log, "pool", Stopwatch.GetTimestamp(), null, offline: true, "a b=c\td");
        Assert.Matches("^SCAN BUSY reason=pool elapsedMs=\\d+ scanId=none offline=True traceId=a_b_c_d$", Assert.Single(log.Scan).Message);
    }

    // ─── helpers ────────────────────────────────────────────────────────────────────────────────────

    private const string Uuid = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
    private const string Tail = " scanId=(" + Uuid + "|none) offline=(True|False) traceId=[A-Za-z0-9._:|-]{1,128}$";

    /// <summary>The markers' wording, field for field — the contract ops/watchdog.sh reads them by.</summary>
    private static readonly Regex[] Templates =
    [
        new("^SCAN BUSY reason=(advisory-lock|lock-timeout|pool) elapsedMs=\\d+" + Tail),
        new("^SCAN BUSY reason=connection-lost step=(begin|before-commit|commit) elapsedMs=\\d+" + Tail),
        new("^SCAN CANCELLED step=(begin|before-commit|commit|after-commit) elapsedMs=\\d+" + Tail),
        new("^SCAN COMMIT UNCERTAIN commitMs=\\d+ txMs=\\d+" + Tail),
        new("^SCAN COMMIT NOT SENT commitMs=\\d+ txMs=\\d+ reopened=(True|False)" + Tail),
        new("^SCAN SLOW COMMIT commitMs=\\d+ txMs=\\d+" + Tail),
        new("^SCAN TX LOST step=(photo-queue|before-commit)( stepMs=\\d+)? txMs=\\d+ reopened=(True|False)" + Tail),
    ];

    /// <summary>Every SCAN line is one of the templates, word for word — and so carries nothing else.</summary>
    internal static void AssertWellFormed(CapturedScanLog log)
    {
        foreach (var line in log.Scan)
            Assert.True(Templates.Count(t => t.IsMatch(line.Message)) == 1, "not a SCAN template: " + line.Message);
    }

    /// <summary>
    /// Mərhələ 3: the scan was answered «busy» because its connection went — 503 with exactly the body every «busy»
    /// answer has, <c>{ error: "ScanBusy" }</c>, which the phone keeps a tap for — and said so in one SCAN BUSY line,
    /// reason=connection-lost at <paramref name="step"/>, for this tap, the last of its SCAN lines. Returns the failure the
    /// scan ended in, which rides with that line.
    /// </summary>
    internal static Exception AssertAnsweredBusy(IActionResult answer, CapturedScanLog log, ScanRequest tap, string step)
    {
        var busy = Assert.IsAssignableFrom<ObjectResult>(answer);
        Assert.Equal(Microsoft.AspNetCore.Http.StatusCodes.Status503ServiceUnavailable, busy.StatusCode);
        Assert.Equal("ScanBusy", Error(answer));
        Assert.Equal(["error"], busy.Value!.GetType().GetProperties().Select(p => p.Name));
        var line = log.Scan[^1];
        Assert.Matches(
            $"^SCAN BUSY reason=connection-lost step={step} elapsedMs=\\d+ scanId={ScanIdOf(tap)} offline={tap.Offline} traceId=\\S+$",
            line.Message);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Single(log.Scan, e => e.Message.StartsWith("SCAN BUSY ", StringComparison.Ordinal));
        return Assert.IsAssignableFrom<Exception>(line.Exception);
    }

    /// <summary>What the phone sends when a tap it was answered «busy» for goes again (ScanPage saveLocally, offlineSync):
    /// the same tap — its id, its selfie, its place — from the queue, offline, with the time it was tapped. A tap that came
    /// from the queue goes again exactly as it was.</summary>
    internal static ScanRequest SentAgain(ScanRequest tap, DateTime tappedAt) =>
        tap.Offline ? tap : tap with { Offline = true, ClientTimestampUtc = tappedAt };

    private static string ScanIdOf(ScanRequest tap) => tap.ClientScanId is Guid id ? id.ToString("D") : "none";

    /// <summary>What a check-in left: its record, its ledger row and its audit line (each 0 or 1 here).</summary>
    internal static async Task<(int Records, int Ledger, int Audits)> CheckInsWrittenAsync(AppDbContext check, Guid scanId) =>
        (await check.AttendanceRecords.CountAsync(),
         await check.ProcessedScans.CountAsync(p => p.ClientScanId == scanId),
         await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.CheckInSuccess));

    /// <summary>Somebody in the company wants attendance notifications, so a scan stages its event (NotificationOutbox).</summary>
    internal static async Task WantNotificationsAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        db.NotificationPreferences.Add(new NotificationPreference
        {
            TenantId = TenantId, EmployeeId = rig.OtherEmployeeId, EnabledTypes = "CheckIn,CheckOut",
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A context on the rig's database whose connection is given up as soon as a command times out, without
    /// waiting for the cancellation's answer — what a database that does not answer at all comes to.</summary>
    internal static AppDbContext NoCancellationWait(PgScanRig rig, params IInterceptor[] interceptors) =>
        TenantContextOn(new NpgsqlConnectionStringBuilder(rig.Database.ConnectionString)
        {
            CancellationTimeout = -1, ApplicationName = "qrlog-no-cancellation-wait",
        }.ConnectionString, interceptors);

    internal static string TinyPool(PgScanRig rig) =>
        new NpgsqlConnectionStringBuilder(rig.Database.ConnectionString)
        {
            MaxPoolSize = 1, Timeout = 1, ApplicationName = "qrlog-marker-pool-test",
        }.ConnectionString;

    /// <summary>A context on <paramref name="connectionString"/>, set up as the API's own are (PgDatabase.Context).</summary>
    internal static AppDbContext TenantContextOn(string connectionString, params IInterceptor[] interceptors)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString).AddInterceptors(PgDatabase.AsTheApiDoes(interceptors)).Options, tenant);
    }

    internal static IEnumerable<Exception> Chain(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            yield return e;
    }
}

/// <summary>
/// The controller's log, kept: each line's level, its text, its template and its exception. <see cref="Scan"/> is the
/// SCAN … markers among them.
/// </summary>
internal sealed class CapturedScanLog : ILogger<AttendanceController>
{
    public sealed record Entry(LogLevel Level, string Message, string? Template, Exception? Exception);

    private readonly ConcurrentQueue<Entry> _entries = new();

    public IReadOnlyList<Entry> Entries => _entries.ToArray();

    public IReadOnlyList<Entry> Scan =>
        _entries.Where(e => e.Message.StartsWith("SCAN ", StringComparison.Ordinal)).ToArray();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var template = state is IReadOnlyList<KeyValuePair<string, object?>> values
            ? values.FirstOrDefault(v => v.Key == "{OriginalFormat}").Value as string
            : null;
        _entries.Enqueue(new Entry(logLevel, formatter(state, exception), template, exception));
    }
}

/// <summary>
/// Makes the scan's COMMIT fail: <see cref="Fault.Before"/> throws as the COMMIT is about to be sent (it never is),
/// <see cref="Fault.After"/> throws once it has been — the transaction committed, the request failed. Optionally slows
/// the COMMIT down first. Fires once.
/// </summary>
internal sealed class CommitInjector(CommitInjector.Fault fault, TimeSpan? delay = null) : DbTransactionInterceptor
{
    public enum Fault { None, Before, After }

    public const string Message = "Injected commit failure (test)";

    private int _done;

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (delay is { } wait && Volatile.Read(ref _done) == 0)
            await Task.Delay(wait, cancellationToken);
        if (fault == Fault.Before && Interlocked.Exchange(ref _done, 1) == 0)
            throw new InvalidOperationException(Message);
        return await base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        if (fault == Fault.After && Interlocked.Exchange(ref _done, 1) == 0)
            throw new InvalidOperationException(Message);
        if (fault == Fault.None)
            Interlocked.Exchange(ref _done, 1);
    }
}

/// <summary>Gives the statement whose SQL matches <paramref name="when"/> a command timeout of its own, once.</summary>
internal sealed class CommandTimeoutInjector(Func<string, bool> when, int seconds) : DbCommandInterceptor
{
    private int _left = 1;

    public int Fired => 1 - _left;

    private void Maybe(DbCommand command)
    {
        if (when(command.CommandText) && Interlocked.Exchange(ref _left, 0) == 1)
            command.CommandTimeout = seconds;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}

/// <summary>
/// Breaks the request's own connection just before the statement whose SQL matches <paramref name="when"/>, once: its
/// server process is terminated from outside, so the statement meets a connection that is gone and Npgsql marks it
/// broken — the way a database that stops answering ends a connection, and unlike <see cref="ServerFaultInjector"/>, whose
/// server-side error a savepoint can undo. <see cref="FiredOn"/> is the statement it broke.
/// </summary>
internal sealed class BreakConnectionInjector(Func<string, bool> when) : DbCommandInterceptor
{
    private int _left = 1;

    public int Fired => 1 - _left;

    public string? FiredOn { get; private set; }

    private async Task MaybeAsync(DbCommand command, CancellationToken ct)
    {
        if (!when(command.CommandText) || Interlocked.Exchange(ref _left, 0) == 0)
            return;
        FiredOn = command.CommandText;
        await ConnectionBreaks.KillAsync(((NpgsqlConnection)command.Connection!).ProcessID, ct);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await MaybeAsync(command, cancellationToken);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await MaybeAsync(command, cancellationToken);
        return await base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await MaybeAsync(command, cancellationToken);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}

/// <summary>Ends a connection's server process from outside — the break the tests above are about.</summary>
internal static class ConnectionBreaks
{
    /// <summary>Terminates server process <paramref name="pid"/> and waits until it is gone.</summary>
    public static async Task KillAsync(int pid, CancellationToken ct = default)
    {
        await using var admin = new NpgsqlConnection(PgDatabase.Server);
        await admin.OpenAsync(ct);
        await using (var kill = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", admin))
        {
            kill.Parameters.AddWithValue("pid", pid);
            await kill.ExecuteScalarAsync(ct);
        }
        for (var i = 0; i < 250; i++)
        {
            await using var gone = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE pid = @pid", admin);
            gone.Parameters.AddWithValue("pid", pid);
            if ((long)(await gone.ExecuteScalarAsync(ct))! == 0)
                return;
            await Task.Delay(20, ct);
        }
        throw new InvalidOperationException($"server process {pid} did not end");
    }

    /// <summary>
    /// Breaks <paramref name="db"/>'s connection inside whatever transaction it has open: its server process is ended,
    /// and one statement — whose failure is swallowed, as an optional step's is — lets Npgsql find out.
    /// </summary>
    public static async Task TerminateAsync(AppDbContext db)
    {
        await KillAsync(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1");
        }
        catch (Exception)
        {
            // Expected: the connection is gone.
        }
        Assert.NotEqual(System.Data.ConnectionState.Open, db.Database.GetDbConnection().State);
    }
}
