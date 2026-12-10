using System.Security.Claims;
using System.Threading.Channels;
using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// YENİ-1 (independent re-audit, 10.12.2026): one person's kept scans are bounded — KeptScanBudget — through the real Scan
/// endpoint on a real PostgreSQL, where the person's scan lock, the ledger's unique tap ids and the bytes on disk decide
/// what these assert:
///   • at most MaxPerWindow new kept scans of one person within KeptScanBudget.Window (50 minutes); past it NOTHING is written and the answer is one
///     the phone keeps the scan on and sends again (503 live, 507 from the queue, Retry-After), never «recorded»;
///   • at most MaxWaitingPhotos undecided selfies per person, each at most MaxPhotoBytes, stored as it came; a selfie not
///     stored is said so in the answer (photoKept: false) and in the audit line — the scan itself is kept;
///   • the same tap sent again — one after another or side by side — is one row and no more bytes, at the limit too;
///   • side-by-side new taps cannot get past the limit;
///   • ordinary check-ins and check-outs are never counted nor refused; another person and another company are untouched;
///   • a scan refused at the limit and sent again once its place is free is kept with its own time and selfie.
/// </summary>
public class KeptScanBudgetPgTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    /// <summary>Tuesday 1 December 2026.</summary>
    private static readonly DateOnly D = new(2026, 12, 1);

    private static DateTime Utc(int day, int h, int m, int s = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(D.AddDays(day).ToDateTime(new TimeOnly(h, m, s)), Baku);

    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode ?? (r as StatusCodeResult)?.StatusCode;

    /// <summary>A field of the answer — an anonymous object, or the dictionary an answer becomes when it says
    /// «photoKept: false».</summary>
    private static object? Body(IActionResult r, string name) => r switch
    {
        ObjectResult { Value: IDictionary<string, object?> d } => d.TryGetValue(name, out var v) ? v : null,
        ObjectResult { Value: { } v } => v.GetType().GetProperty(name)?.GetValue(v),
        _ => null,
    };

    private static bool Kept(IActionResult r) => Body(r, "kept") is true;

    /// <summary>Random bytes behind a JPEG header — what TOAST cannot compress, so the bytes on disk are the bytes sent.</summary>
    private static byte[] Jpeg(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        (bytes[0], bytes[1], bytes[2], bytes[3]) = ((byte)0xFF, (byte)0xD8, (byte)0xFF, (byte)0xE0);
        return bytes;
    }

    private static string DataUrl(byte[] bytes) => "data:image/jpeg;base64," + Convert.ToBase64String(bytes);

    private static async Task ShiftAsync(PgScanRig rig, TimeOnly start, TimeOnly end)
    {
        await using var db = rig.Db();
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Növbə", ShiftStart = start, ShiftEnd = end,
            LateThresholdMinutes = 15, WorkDaysMask = 127, CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Schedules.Add(schedule);
        (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = schedule.Id;
        (await db.Locations.SingleAsync(l => l.Id == rig.LocationId)).WorkDaysMask = 127;
        await db.SaveChangesAsync();
    }

    private static Task DayShiftAsync(PgScanRig rig) => ShiftAsync(rig, new TimeOnly(9, 0), new TimeOnly(18, 0));

    /// <summary>The answer, and the Retry-After the endpoint set (null when none).</summary>
    private static async Task<(IActionResult Answer, string? RetryAfter)> SendAsync(
        PgScanRig rig, DateTime serverUtc, ScanRequest request, Guid? employeeId = null, AppDbContext? db = null)
    {
        await using var own = db ?? rig.Db();
        var controller = rig.Controller(own, serverUtc, employeeId);
        var answer = await controller.Scan(request);
        var retry = controller.Response.Headers.RetryAfter.ToString();
        return (answer, string.IsNullOrEmpty(retry) ? null : retry);
    }

    /// <summary>A queued tap from a phone whose clock runs two hours fast — kept (ClockAhead) every time, a new row per tap.</summary>
    private static ScanRequest ClockAhead(PgScanRig rig, DateTime serverUtc, string? photo = null, Guid? id = null,
        string fingerprint = "device-fp-1") =>
        rig.Scan(id ?? Guid.NewGuid(), offline: true, takenUtc: serverUtc.AddHours(2), photoBase64: photo, fingerprint: fingerprint);

    private static ScanRequest Live(PgScanRig rig, Guid? id = null, string? photo = null, bool confirm = false,
        string fingerprint = "device-fp-1") =>
        rig.Scan(id ?? Guid.NewGuid(), photoBase64: photo, fingerprint: fingerprint) with { ConfirmEarlyCheckOut = confirm, Accuracy = 12 };

    /// <summary><paramref name="count"/> kept rows of the person, received from <paramref name="from"/> a second apart.</summary>
    private static async Task SeedKeptAsync(PgScanRig rig, int count, DateTime from, bool photos = false, Guid? employeeId = null)
    {
        await using var db = rig.Db();
        for (var i = 0; i < count; i++)
            db.KeptScans.Add(new KeptScan
            {
                TenantId = PgScanRig.TenantId, EmployeeId = employeeId ?? rig.EmployeeId, LocationId = rig.LocationId,
                AttendanceDate = D, ScanAtUtc = from.AddSeconds(i), ReceivedAtUtc = from.AddSeconds(i), Offline = true,
                Reason = KeptScanReason.ClockAhead, Photo = photos ? Jpeg(30 * 1024, 900 + i) : null,
            });
        await db.SaveChangesAsync();
    }

    private static async Task<List<KeptScan>> KeptAsync(PgScanRig rig, Guid? employeeId = null)
    {
        await using var db = rig.Db();
        var who = employeeId ?? rig.EmployeeId;
        return await db.KeptScans.AsNoTracking().Where(k => k.EmployeeId == who).OrderBy(k => k.ReceivedAtUtc).ToListAsync();
    }

    private static async Task<int> LedgerCountAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        return await db.ProcessedScans.CountAsync(p => p.EmployeeId == rig.EmployeeId);
    }

    private static async Task<List<string>> KeptLinesAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        return await db.AuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.ScanKeptForReview && a.EmployeeId == rig.EmployeeId)
            .Select(a => a.Reason!).ToListAsync();
    }

    /// <summary>The selfie bytes the person's kept rows hold, and the whole table's size on disk (rows, TOAST, indexes).</summary>
    private static async Task<(long PhotoBytes, long TableBytes)> DiskAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(octet_length("Photo")), 0)::bigint, pg_total_relation_size('"KeptScans"')::bigint
            FROM "KeptScans"
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<T[]> TogetherAsync<T>(IEnumerable<Func<Task<T>>> requests)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = requests.Select(r => Task.Run(async () => { await gate.Task; return await r(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(running);
    }

    // ─── the flood: rows, selfies and bytes stay bounded ──────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_flood_of_new_kept_scans_stops_at_the_windows_limit_with_bounded_storage_and_nothing_written_past_it()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        var (_, emptyTable) = await DiskAsync(rig);
        var huge = DataUrl(Jpeg(1900 * 1024, 7));                          // what the 4 MB request limit lets through
        var start = Utc(0, 9, 0);

        var answers = new List<(IActionResult Answer, string? RetryAfter)>();
        for (var i = 0; i < 40; i++)
        {
            var server = start.AddSeconds(30 * i);                        // 40 taps in 20 minutes
            // 0–4: an oversized selfie; 5–29: a real-sized one each; 30–39: past the window's limit.
            var photo = i < 5 ? huge : DataUrl(Jpeg(40 * 1024, 100 + i));
            answers.Add(await SendAsync(rig, server, ClockAhead(rig, server, photo)));
        }

        // Every one of the first 30 is kept and answered as kept — the scan, always; the selfie, within the bounds.
        for (var i = 0; i < 30; i++)
        {
            var (answer, retry) = answers[i];
            Assert.True(Kept(answer), $"tap {i}: {Status(answer)} {Body(answer, "error")}");
            Assert.Equal(409, Status(answer));
            Assert.Null(retry);
            var expected = i switch { < 5 => KeptScanBudget.PhotoTooLarge, < 25 => null, _ => KeptScanBudget.PhotoLimit };
            Assert.Equal(expected, Body(answer, "photoNotKept"));
            Assert.Equal(expected is null ? null : false, Body(answer, "photoKept"));
        }
        // Past the limit: «try again later», with when — and nothing of the scan anywhere.
        for (var i = 30; i < 40; i++)
        {
            var (answer, retry) = answers[i];
            Assert.Equal(StatusCodes.Status507InsufficientStorage, Status(answer));
            Assert.Equal("KeptScanLimit", Body(answer, "error"));
            Assert.False(Kept(answer));
            var seconds = (int)KeptScanBudget.Window.TotalSeconds - 30 * i; // until the first kept one leaves the window
            Assert.Equal(seconds, Body(answer, "retryAfterSeconds"));
            Assert.Equal(seconds.ToString(), retry);
        }

        var kept = await KeptAsync(rig);
        Assert.Equal(KeptScanBudget.MaxPerWindow, kept.Count);
        Assert.Equal(KeptScanBudget.MaxWaitingPhotos, kept.Count(k => k.Photo is not null));
        Assert.All(kept.Where(k => k.Photo is not null), k => Assert.True(k.Photo!.Length <= KeptScanBudget.MaxPhotoBytes));
        Assert.Equal(KeptScanBudget.MaxPerWindow, await LedgerCountAsync(rig));
        var lines = await KeptLinesAsync(rig);
        Assert.Equal(KeptScanBudget.MaxPerWindow, lines.Count);
        Assert.Equal(5, lines.Count(l => l.EndsWith("|şəkil saxlanılmadı: 150 KB-dan böyükdür")));
        Assert.Equal(5, lines.Count(l => l.EndsWith("|şəkil saxlanılmadı: qərar gözləyən 20 şəkil həddi")));
        Assert.Empty(await RecordsAsync(rig));

        // On disk: the 20 selfies as they came (20 × 40 KB), not 5 × 1.9 MB + 35 × 40 KB; the table — rows, TOAST and
        // indexes — within the bound the budget promises (20 × 150 KB) and some pages.
        var (photoBytes, table) = await DiskAsync(rig);
        Assert.Equal(20L * 40 * 1024, photoBytes);
        Assert.True(table - emptyTable < KeptScanBudget.MaxWaitingPhotos * (long)KeptScanBudget.MaxPhotoBytes + 512 * 1024,
            $"KeptScans grew by {(table - emptyTable) / 1024} KB");
    }

    [PgFact]
    public async Task A_selfie_up_to_the_bound_is_stored_byte_for_byte_and_one_not_stored_is_said_so()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        var real = Jpeg(40 * 1024, 1);
        var atBound = Jpeg(KeptScanBudget.MaxPhotoBytes, 2);
        var start = Utc(0, 10, 0);

        var (a, _) = await SendAsync(rig, start, ClockAhead(rig, start, DataUrl(real)));
        var (b, _) = await SendAsync(rig, start.AddMinutes(1), ClockAhead(rig, start.AddMinutes(1), DataUrl(atBound)));
        var (c, _) = await SendAsync(rig, start.AddMinutes(2), ClockAhead(rig, start.AddMinutes(2), DataUrl(Jpeg(KeptScanBudget.MaxPhotoBytes + 1, 3))));
        var (d, _) = await SendAsync(rig, start.AddMinutes(3), ClockAhead(rig, start.AddMinutes(3), "data:image/jpeg;base64,@@not-base64@@"));
        var (e, _) = await SendAsync(rig, start.AddMinutes(4), ClockAhead(rig, start.AddMinutes(4)));

        Assert.All(new[] { a, b, c, d, e }, r => Assert.True(Kept(r)));
        Assert.Equal((null, null), (Body(a, "photoKept"), Body(a, "photoNotKept")));
        Assert.Equal((null, null), (Body(b, "photoKept"), Body(b, "photoNotKept")));
        Assert.Equal(((object?)false, (object?)KeptScanBudget.PhotoTooLarge), (Body(c, "photoKept"), Body(c, "photoNotKept")));
        Assert.Equal(((object?)false, (object?)KeptScanBudget.PhotoUnreadable), (Body(d, "photoKept"), Body(d, "photoNotKept")));
        Assert.Equal((null, null), (Body(e, "photoKept"), Body(e, "photoNotKept")));      // no selfie sent, none missing
        // The answer keeps every field it had: an older phone reads it as before.
        Assert.Equal(("OfflineTooOld", (object?)KeptScanReason.ClockAhead), (Body(c, "error"), Body(c, "keptReason")));
        Assert.NotNull(Body(c, "keptScanId"));

        var kept = await KeptAsync(rig);
        Assert.Equal(real, kept[0].Photo);
        Assert.Equal(atBound, kept[1].Photo);
        Assert.Equal(new byte[]?[] { null, null, null }, kept.Skip(2).Select(k => k.Photo).ToArray());
        Assert.Equal(Body(c, "keptScanId"), kept[2].Id);
        var lines = await KeptLinesAsync(rig);
        Assert.Equal(2, lines.Count(l => l.Contains("şəkil saxlanılmadı")));
        Assert.Single(lines, l => l.EndsWith("|şəkil saxlanılmadı: oxunmadı"));
    }

    // ─── side by side ─────────────────────────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task New_taps_side_by_side_at_the_limit_keep_exactly_the_limit_and_every_kept_answer_has_its_row()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        var server = Utc(0, 11, 0);
        await SeedKeptAsync(rig, KeptScanBudget.MaxPerWindow - 3, server.AddMinutes(-20));

        var answers = await TogetherAsync(Enumerable.Range(0, 8).Select(i => (Func<Task<IActionResult>>)(async () =>
            (await SendAsync(rig, server, ClockAhead(rig, server, DataUrl(Jpeg(20 * 1024, 40 + i))))).Answer)));

        Assert.Equal(3, answers.Count(Kept));
        Assert.Equal(5, answers.Count(r => Status(r) == StatusCodes.Status507InsufficientStorage && (string?)Body(r, "error") == "KeptScanLimit"));
        var kept = await KeptAsync(rig);
        Assert.Equal(KeptScanBudget.MaxPerWindow, kept.Count);
        var ids = kept.Select(k => k.Id).ToHashSet();
        Assert.All(answers.Where(Kept), r => Assert.Contains((Guid)Body(r, "keptScanId")!, ids));
        Assert.Equal(3, await LedgerCountAsync(rig));
        Assert.Equal(3, (await KeptLinesAsync(rig)).Count);
    }

    [PgFact]
    public async Task Selfies_side_by_side_at_the_photo_limit_store_exactly_the_limit()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        var server = Utc(0, 11, 0);
        // 19 undecided selfies from two days ago — outside the window, inside the photo limit.
        await SeedKeptAsync(rig, KeptScanBudget.MaxWaitingPhotos - 1, server.AddDays(-2), photos: true);

        var answers = await TogetherAsync(Enumerable.Range(0, 6).Select(i => (Func<Task<IActionResult>>)(async () =>
            (await SendAsync(rig, server, ClockAhead(rig, server, DataUrl(Jpeg(20 * 1024, 60 + i))))).Answer)));

        Assert.All(answers, r => Assert.True(Kept(r)));
        Assert.Equal(1, answers.Count(r => Body(r, "photoNotKept") is null));
        Assert.Equal(5, answers.Count(r => (string?)Body(r, "photoNotKept") == KeptScanBudget.PhotoLimit));
        var kept = await KeptAsync(rig);
        Assert.Equal(KeptScanBudget.MaxWaitingPhotos - 1 + 6, kept.Count);
        Assert.Equal(KeptScanBudget.MaxWaitingPhotos, kept.Count(k => k.Photo is not null));
    }

    // ─── the same tap again ───────────────────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task The_same_tap_sent_side_by_side_and_again_at_the_limit_is_one_row_and_no_more_bytes()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        var server = Utc(0, 12, 0);
        // The very same request each time, as a phone resends it (the same QR token too — another body under the same id
        // is a ClientScanIdConflict, which keeps nothing either).
        var tap = ClockAhead(rig, server, DataUrl(Jpeg(40 * 1024, 5)), Guid.NewGuid());

        var first = await TogetherAsync(Enumerable.Range(0, 6).Select(_ => (Func<Task<IActionResult>>)(async () =>
            (await SendAsync(rig, server, tap)).Answer)));

        Assert.Equal(1, first.Count(Kept));
        Assert.All(first.Where(r => !Kept(r)), r => Assert.Equal(AttendanceController.KeptForReview, Body(r, "recordedAction")));
        Assert.Single(await KeptAsync(rig));
        Assert.Equal(40L * 1024, (await DiskAsync(rig)).PhotoBytes);

        // The person fills the window; the same tap sent once more is still answered «recorded», never «try again later».
        for (var i = 1; i < KeptScanBudget.MaxPerWindow; i++)
            Assert.True(Kept((await SendAsync(rig, server.AddSeconds(i), ClockAhead(rig, server.AddSeconds(i)))).Answer));
        var (over, _) = await SendAsync(rig, server.AddMinutes(1), ClockAhead(rig, server.AddMinutes(1)));
        Assert.Equal("KeptScanLimit", Body(over, "error"));

        var again = await TogetherAsync(Enumerable.Range(0, 4).Select(_ => (Func<Task<IActionResult>>)(async () =>
            (await SendAsync(rig, server.AddMinutes(2), tap)).Answer)));

        Assert.All(again, r => Assert.Equal(AttendanceController.KeptForReview, Body(r, "recordedAction")));
        Assert.Equal(KeptScanBudget.MaxPerWindow, (await KeptAsync(rig)).Count);
        Assert.Equal(KeptScanBudget.MaxPerWindow, await LedgerCountAsync(rig));
        Assert.Equal(40L * 1024, (await DiskAsync(rig)).PhotoBytes);
    }

    // ─── what the bound must never touch ──────────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task The_person_at_the_limit_still_checks_in_and_out_and_a_live_kept_tap_is_answered_503()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        await SeedKeptAsync(rig, KeptScanBudget.MaxPerWindow, Utc(0, 8, 30));

        var (arrival, _) = await SendAsync(rig, Utc(0, 8, 55), Live(rig));
        Assert.Equal("CheckIn", Body(arrival, "action"));

        // A new tap inside the five minutes after the arrival would be kept (TooSoonAfterArrival) — not past the limit:
        // a LIVE scan is answered 503, which every phone keeps in its queue and sends again. Nothing of it is written.
        var tooSoonId = Guid.NewGuid();
        var (tooSoon, retry) = await SendAsync(rig, Utc(0, 8, 57), Live(rig, tooSoonId, DataUrl(Jpeg(30 * 1024, 8))));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Status(tooSoon));
        Assert.Equal("KeptScanLimit", Body(tooSoon, "error"));
        Assert.Equal((23 * 60).ToString(), retry);                        // the first kept one leaves the window at 09:20
        Assert.Equal(KeptScanBudget.MaxPerWindow, (await KeptAsync(rig)).Count);
        await using (var db = rig.Db())
            Assert.False(await db.ProcessedScans.AnyAsync(p => p.ClientScanId == tooSoonId));

        // The exit, inside the same window: an ordinary scan, never counted, never refused.
        var (exit, exitRetry) = await SendAsync(rig, Utc(0, 9, 15), Live(rig, confirm: true));
        Assert.Equal("CheckOut", Body(exit, "action"));
        Assert.Null(exitRetry);
        var day = Assert.Single(await RecordsAsync(rig));
        Assert.Equal(((DateTime?)Utc(0, 8, 55), (DateTime?)Utc(0, 9, 15)), (day.CheckInAtUtc, day.CheckOutAtUtc));
        Assert.Equal(KeptScanBudget.MaxPerWindow, (await KeptAsync(rig)).Count);
    }

    [PgFact]
    public async Task Another_person_and_another_company_scan_as_usual_while_one_person_is_held_at_the_limit()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        var server = Utc(0, 9, 10);
        await SeedKeptAsync(rig, KeptScanBudget.MaxPerWindow, server.AddMinutes(-10));
        var other = await OtherCompanyPersonAsync(rig);
        var selfie = DataUrl(Jpeg(40 * 1024, 9));

        // The held person floods while the other two scan — all at once.
        var flood = Enumerable.Range(0, 6).Select(_ => (Func<Task<IActionResult>>)(async () =>
            (await SendAsync(rig, server, ClockAhead(rig, server, selfie))).Answer));
        var others = new Func<Task<IActionResult>>[]
        {
            async () => (await SendAsync(rig, server, Live(rig, fingerprint: "device-fp-2"), rig.OtherEmployeeId)).Answer,
            async () => (await SendAsync(rig, server, ClockAhead(rig, server, selfie, fingerprint: "device-fp-2"), rig.OtherEmployeeId)).Answer,
            async () => (await SendAsync(rig, server, other.Live(), other.EmployeeId, OtherDb(rig))).Answer,
            async () => (await SendAsync(rig, server, other.ClockAhead(server, selfie), other.EmployeeId, OtherDb(rig))).Answer,
        };
        var answers = await TogetherAsync(flood.Concat(others));

        Assert.All(answers.Take(6), r => Assert.Equal("KeptScanLimit", Body(r, "error")));
        var (secondIn, secondKept, uIn, uKept) = (answers[6], answers[7], answers[8], answers[9]);
        // The second person's live tap and queued tap may meet under their own lock in either order: one is the arrival,
        // the other is kept (the queued tap, or the live one as too soon after it) — both with what they carried.
        Assert.Contains("CheckIn", new[] { Body(secondIn, "action"), Body(secondKept, "action") });
        Assert.True(Kept(secondKept) || Kept(secondIn));
        Assert.Contains("CheckIn", new[] { Body(uIn, "action"), Body(uKept, "action") });
        Assert.True(Kept(uKept) || Kept(uIn));
        Assert.Equal(KeptScanBudget.MaxPerWindow, (await KeptAsync(rig)).Count);
        Assert.Single(await KeptAsync(rig, rig.OtherEmployeeId));
        await using var u = OtherDb(rig);
        Assert.Equal(1, await u.KeptScans.CountAsync(k => k.EmployeeId == other.EmployeeId));
        Assert.Equal(1, await u.AttendanceRecords.CountAsync(r => r.EmployeeId == other.EmployeeId));
    }

    // ─── refused at the limit, kept later as it was ───────────────────────────────────────────────────────────────

    [PgFact]
    public async Task A_queued_scan_at_the_limit_gets_507_and_sent_again_later_is_kept_with_its_own_time_and_selfie()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        await using (var db = rig.Db())
        {
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                AttendanceDate = D, CheckInAtUtc = Utc(0, 9, 0), CheckOutAtUtc = Utc(0, 18, 0), Status = AttendanceStatus.OnTime,
            });
            await db.SaveChangesAsync();
        }
        await SeedKeptAsync(rig, KeptScanBudget.MaxPerWindow, Utc(0, 19, 0));
        var id = Guid.NewGuid();
        var selfie = Jpeg(40 * 1024, 11);
        // Taken at 12:00 inside the finished day, sent from the queue in the evening.
        ScanRequest Queued() => rig.Scan(id, offline: true, takenUtc: Utc(0, 12, 0), photoBase64: DataUrl(selfie)) with { Accuracy = 9 };

        var (refused, retry) = await SendAsync(rig, Utc(0, 19, 20), Queued());
        Assert.Equal(StatusCodes.Status507InsufficientStorage, Status(refused));
        Assert.Equal("KeptScanLimit", Body(refused, "error"));
        Assert.Equal("1800", retry);                                       // 19:00 + 50 min − 19:20
        await using (var db = rig.Db())
        {
            Assert.False(await db.KeptScans.AnyAsync(k => k.ClientScanId == id));
            Assert.False(await db.ProcessedScans.AnyAsync(p => p.ClientScanId == id));
        }

        var (later, _) = await SendAsync(rig, Utc(0, 20, 1), Queued());
        Assert.True(Kept(later), $"{Status(later)} {Body(later, "error")}");
        Assert.Null(Body(later, "photoNotKept"));
        var kept = (await KeptAsync(rig)).Single(k => k.ClientScanId == id);
        Assert.Equal((Utc(0, 12, 0), Utc(0, 20, 1), true, (int?)9), (kept.ScanAtUtc, kept.ReceivedAtUtc, kept.Offline, kept.AccuracyMeters));
        Assert.Equal(selfie, kept.Photo);
        await using (var db = rig.Db())
            Assert.True(await db.ProcessedScans.AnyAsync(p => p.ClientScanId == id));
        var day = Assert.Single(await RecordsAsync(rig));
        Assert.Equal(((DateTime?)Utc(0, 9, 0), (DateTime?)Utc(0, 18, 0)), (day.CheckInAtUtc, day.CheckOutAtUtc));
    }

    [PgFact]
    public async Task A_decision_on_a_kept_scan_frees_room_for_the_next_selfie()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await DayShiftAsync(rig);
        var admin = await AddAdminAsync(rig);
        await SeedKeptAsync(rig, KeptScanBudget.MaxWaitingPhotos, Utc(-2, 10, 0), photos: true);
        var server = Utc(0, 10, 0);

        var (withheld, _) = await SendAsync(rig, server, ClockAhead(rig, server, DataUrl(Jpeg(40 * 1024, 12))));
        Assert.Equal(KeptScanBudget.PhotoLimit, Body(withheld, "photoNotKept"));

        var oldest = (await KeptAsync(rig))[0];
        await using (var db = rig.Db())
            Assert.IsType<OkObjectResult>(await Desk(db, admin, server.AddMinutes(5)).KeptScanDecision(oldest.Id,
                new KeptScanDecisionRequest(KeptScanDecisionRequest.Dismiss, null, "Təkrar toxunuş")));

        var selfie = Jpeg(40 * 1024, 13);
        var (stored, _) = await SendAsync(rig, server.AddMinutes(10), ClockAhead(rig, server.AddMinutes(10), DataUrl(selfie)));
        Assert.Null(Body(stored, "photoNotKept"));
        var kept = await KeptAsync(rig);
        Assert.Equal(selfie, kept[^1].Photo);
        Assert.Null(kept.Single(k => k.Id == oldest.Id).Photo);            // a decided one gives its selfie up
    }

    [PgFact]
    public async Task The_deferred_check_out_is_bounded_too_and_at_the_limit_nothing_of_the_deferral_is_written()
    {
        // A 24-hour duty 08:00–07:59; the exit the next day after noon is deferred to a person (AfterHandover) and kept
        // (CheckOutDeferred) — the same path the further exits take (DeferredAgain).
        await using var rig = await PgScanRig.CreateAsync();
        await using (var db = rig.Db())
        {
            var location = await db.Locations.SingleAsync(l => l.Id == rig.LocationId);
            (location.ShiftStart, location.ShiftEnd, location.WorkDaysMask) = (new TimeOnly(8, 0), new TimeOnly(7, 59), 127);
            var e = await db.Employees.SingleAsync(x => x.Id == rig.EmployeeId);
            (e.WorkCycleDays, e.WorkCycleOnDays, e.WorkCycleAnchor) = (3, 1, D);
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
                AttendanceDate = D, CheckInAtUtc = Utc(0, 8, 45), Status = AttendanceStatus.OnTime,
            });
            await db.SaveChangesAsync();
        }
        await SeedKeptAsync(rig, KeptScanBudget.MaxPerWindow, Utc(1, 12, 0));
        var id = Guid.NewGuid();
        var selfie = Jpeg(40 * 1024, 14);

        var (held, _) = await SendAsync(rig, Utc(1, 12, 30), Live(rig, id, DataUrl(selfie)));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Status(held));
        Assert.Equal("KeptScanLimit", Body(held, "error"));
        var open = Assert.Single(await RecordsAsync(rig));
        Assert.Equal((null, (DateTime?)null, (DateTime?)null), (open.ReviewReason, open.ProposedCheckOutAtUtc, open.CheckOutAtUtc));
        await using (var db = rig.Db())
        {
            Assert.False(await db.ProcessedScans.AnyAsync(p => p.ClientScanId == id));
            Assert.False(await db.AuditLogs.AnyAsync(a => a.EventType == AuditEventType.CheckOutDeferred));
        }

        // The phone kept it and sends it from the queue once its place is free: deferred at its own time, with its selfie.
        var (deferred, _) = await SendAsync(rig, Utc(1, 13, 31),
            rig.Scan(id, offline: true, takenUtc: Utc(1, 12, 30), photoBase64: DataUrl(selfie)));
        Assert.Equal(AttendanceReview.CheckOutDeferred, Body(deferred, "action"));
        open = Assert.Single(await RecordsAsync(rig));
        Assert.Equal((AttendanceReview.CheckOutDeferred, (DateTime?)Utc(1, 12, 30)), (open.ReviewReason, open.ProposedCheckOutAtUtc));
        var kept = (await KeptAsync(rig)).Single(k => k.ClientScanId == id);
        Assert.Equal((KeptScanReason.CheckOutDeferred, Utc(1, 12, 30)), (kept.Reason, kept.ScanAtUtc));
        Assert.Equal(selfie, kept.Photo);

        // A further exit at the limit (DeferredAgain): held the same way, the first proposal untouched.
        await SeedKeptAsync(rig, KeptScanBudget.MaxPerWindow - 1, Utc(1, 13, 0));
        var (again, _) = await SendAsync(rig, Utc(1, 13, 40), Live(rig));
        Assert.Equal("KeptScanLimit", Body(again, "error"));
        Assert.Equal((DateTime?)Utc(1, 12, 30), Assert.Single(await RecordsAsync(rig)).ProposedCheckOutAtUtc);
    }

    // ─── helpers: records, another company, the desk ─────────────────────────────────────────────────────────────

    private static async Task<List<AttendanceRecord>> RecordsAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        return await db.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId)
            .OrderBy(r => r.CheckInAtUtc).ToListAsync();
    }

    private static AppDbContext OtherDb(PgScanRig rig)
    {
        var tenant = new TenantContext();
        tenant.Resolve(PgScanRig.OtherTenantId);
        return rig.Database.Context(tenant);
    }

    private sealed record OtherPerson(PgScanRig Rig, Guid EmployeeId, Guid LocationId)
    {
        public ScanRequest Live() =>
            new(Rig.Qr.Generate(LocationId, 1), "device-fp-u", PgScanRig.Lat, PgScanRig.Lng, ClientScanId: Guid.NewGuid());

        public ScanRequest ClockAhead(DateTime serverUtc, string photo) =>
            new(Rig.Qr.Generate(LocationId, 1), "device-fp-u", PgScanRig.Lat, PgScanRig.Lng, PhotoBase64: photo,
                ClientScanId: Guid.NewGuid(), ClientTimestampUtc: serverUtc.AddHours(2), Offline: true);
    }

    /// <summary>Company U: a branch and a person on a bound phone of their own.</summary>
    private static async Task<OtherPerson> OtherCompanyPersonAsync(PgScanRig rig)
    {
        await using var u = OtherDb(rig);
        var location = new Location
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.OtherTenantId, Name = "U-filial", Latitude = PgScanRig.Lat,
            Longitude = PgScanRig.Lng, RadiusMeters = 150, ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
            LateThresholdMinutes = 15, QrVersion = 1, IsActive = true, WorkDaysMask = 127,
        };
        var person = new Employee
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.OtherTenantId, FullName = "U işçisi", Email = $"{Guid.NewGuid():N}@u.local",
            LocationId = location.Id, Role = EmployeeRole.Employee, IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow,
        };
        u.Locations.Add(location);
        u.Employees.Add(person);
        u.DeviceBindings.Add(new DeviceBinding
        {
            TenantId = PgScanRig.OtherTenantId, EmployeeId = person.Id, DeviceFingerprint = "device-fp-u",
            BoundAtUtc = DateTime.UtcNow, LastSeenAtUtc = DateTime.UtcNow, IsActive = true,
        });
        await u.SaveChangesAsync();
        return new OtherPerson(rig, person.Id, location.Id);
    }

    private static async Task<Guid> AddAdminAsync(PgScanRig rig)
    {
        var id = Guid.NewGuid();
        await using var db = rig.Db();
        db.Employees.Add(new Employee
        {
            Id = id, TenantId = PgScanRig.TenantId, FullName = "Admin", Email = $"{id:N}@t.local",
            LocationId = rig.LocationId, Role = EmployeeRole.Admin, IsActive = true, PasswordHash = "x", ActivatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static AdminAttendanceController Desk(AppDbContext db, Guid callerId, DateTime nowUtc) =>
        new(db, new NoSummary(), new NoFaceQueue(), new NoPhotos(), NullLogger<AdminAttendanceController>.Instance,
            new AppOptions { TimeZone = "Asia/Baku" }, new FixedClock(nowUtc))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", callerId.ToString()), new Claim("role", "Admin")], "test")),
                },
            },
        };

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class NoSummary : IDailySummaryService
    {
        public Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoFaceQueue : IFaceMatchQueue
    {
        public void Enqueue(Guid tenantId, Guid recordId) { }
        public ChannelReader<FaceMatchJob> Reader => Channel.CreateUnbounded<FaceMatchJob>().Reader;
    }

    private sealed class NoPhotos : IPhotoStorageService
    {
        public Task<string> UploadCheckInPhotoAsync(Guid e, Guid r, byte[] b, CancellationToken ct = default) => Task.FromResult($"checkins/x/{e}/{r}.jpg");
        public Task<string> UploadReferencePhotoAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult($"reference/{e}/x.jpg");
        public Task<string> UploadAvatarAsync(Guid e, byte[] b, CancellationToken ct = default) => Task.FromResult($"avatars/{e}.jpg");
        public Task<string> UploadFieldWorkPhotoAsync(Guid t, Guid v, byte[] b, CancellationToken ct = default) => Task.FromResult($"fieldwork/{t}/{v}.jpg");
        public Task<string> GetPresignedUrlAsync(string key, CancellationToken ct = default) => Task.FromResult($"https://r2/{key}");
        public Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteByPrefixOlderThanAsync(string prefix, DateTime olderThanUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteObjectsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.FromResult(keys.Count);
    }
}
