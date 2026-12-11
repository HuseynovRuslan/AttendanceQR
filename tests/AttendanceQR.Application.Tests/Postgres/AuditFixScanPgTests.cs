using System.Text.Json;
using System.Text.Json.Serialization;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The independent audit of 09.12.2026 — the scan path's fixes, through the real Scan endpoint on a real PostgreSQL (the
/// ledger's and the kept scans' unique tap ids, the person's scan lock, the open-stretch index decide what these assert):
///   • RQ-01: a NEW tap inside the five minutes after an arrival is kept (TooSoonAfterArrival), never the exit; 4:59 and
///     5:00 stay exactly where they were;
///   • RQ-08: a new tap minutes after a kept scan is a kept row of its own, with its own selfie;
///   • AUD-22: the FIRST deferred check-out is kept with what it carried (CheckOutDeferred); the answer is unchanged;
///   • AUD-13: an offline scan timed ahead of the server is kept (ClockAhead), never written by itself;
///   • AUD-03: a queued night arrival the next morning's live scan overtook is kept beside that morning, never a second
///     open stretch.
/// The auditor's scenarios (AuditBoundaryTests, AuditCompatOldClientPgTests C2/C4–C6, AuditDiffHarness S02, S05, S12, S16,
/// S26, S32) are here as targeted assertions.
/// </summary>
public class AuditFixScanPgTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    /// <summary>Tuesday 1 December 2026 — the auditor's day.</summary>
    private static readonly DateOnly D = new(2026, 12, 1);

    private const string Photo = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDA==";
    private const string OtherPhoto = "data:image/jpeg;base64,/9j/4AAQSkZJRgABAgAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDB==";

    private static DateTime Utc(int day, int h, int m, int s = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(D.AddDays(day).ToDateTime(new TimeOnly(h, m, s)), Baku);

    private static bool Kept(IActionResult r) => PgScanRig.Field(r, "kept") is true;

    private static int Status(IActionResult r) => r is ObjectResult o ? o.StatusCode ?? 200 : -1;

    /// <summary>The person's own shift, every day a working day.</summary>
    private static async Task<Guid> ShiftAsync(PgScanRig rig, TimeOnly start, TimeOnly end, bool flexible = false)
    {
        await using var db = rig.Db();
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = flexible ? "Elastik qrafik" : "Növbə",
            ShiftStart = start, ShiftEnd = end, LateThresholdMinutes = 15, WorkDaysMask = 127, IsFlexible = flexible,
            CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        if (flexible) schedule.LocationId = rig.LocationId;
        db.Schedules.Add(schedule);
        (await db.Employees.SingleAsync(e => e.Id == rig.EmployeeId)).ScheduleId = schedule.Id;
        (await db.Locations.SingleAsync(l => l.Id == rig.LocationId)).WorkDaysMask = 127;
        await db.SaveChangesAsync();
        return schedule.Id;
    }

    private static async Task<Guid> SeedAsync(PgScanRig rig, int day, DateTime inUtc, DateTime? outUtc = null)
    {
        await using var db = rig.Db();
        var r = new AttendanceRecord
        {
            Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, LocationId = rig.LocationId,
            AttendanceDate = D.AddDays(day), CheckInAtUtc = inUtc, CheckOutAtUtc = outUtc, Status = AttendanceStatus.OnTime,
        };
        db.AttendanceRecords.Add(r);
        await db.SaveChangesAsync();
        return r.Id;
    }

    /// <summary>A live tap, or (with <paramref name="sentUtc"/>) one taken at <paramref name="tapUtc"/> and sent later from the queue.</summary>
    private static ScanRequest Tap(PgScanRig rig, DateTime tapUtc, DateTime? sentUtc = null, Guid? id = null,
        bool confirm = false, string? photo = null, string? token = null) =>
        rig.Scan(id ?? Guid.NewGuid(), offline: sentUtc is not null, takenUtc: sentUtc is not null ? tapUtc : null,
            token: token, photoBase64: photo) with { ConfirmEarlyCheckOut = confirm, Accuracy = 12 };

    private static async Task<IActionResult> SendAsync(PgScanRig rig, DateTime serverUtc, ScanRequest request)
    {
        await using var db = rig.Db();
        return await rig.Controller(db, serverUtc).Scan(request);
    }

    private static Task<IActionResult> LiveAsync(PgScanRig rig, DateTime atUtc, bool confirm = false, Guid? id = null, string? photo = null) =>
        SendAsync(rig, atUtc, Tap(rig, atUtc, id: id, confirm: confirm, photo: photo));

    private static Task<IActionResult> QueuedAsync(PgScanRig rig, DateTime tapUtc, DateTime sentUtc, bool confirm = false,
        Guid? id = null, string? photo = null) =>
        SendAsync(rig, sentUtc, Tap(rig, tapUtc, sentUtc, id, confirm, photo));

    private static async Task<List<AttendanceRecord>> RecordsAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        return await db.AttendanceRecords.AsNoTracking().Where(r => r.EmployeeId == rig.EmployeeId)
            .OrderBy(r => r.CheckInAtUtc).ToListAsync();
    }

    private static async Task<List<KeptScan>> KeptAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        return await db.KeptScans.AsNoTracking().OrderBy(k => k.ScanAtUtc).ToListAsync();
    }

    private static async Task<List<AuditLog>> AuditAsync(PgScanRig rig, AuditEventType type)
    {
        await using var db = rig.Db();
        return await db.AuditLogs.AsNoTracking().Where(a => a.EventType == type).ToListAsync();
    }

    private static async Task<T[]> TogetherAsync<T>(params Func<Task<T>>[] requests)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = requests.Select(r => Task.Run(async () => { await gate.Task; return await r(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(running);
    }

    // ─── RQ-01: a new tap inside the five minutes after an arrival ─────────────────────────────────────────────────

    private static readonly TimeOnly DayStart = new(9, 0), DayEnd = new(18, 0);

    [PgFact]
    public async Task Online_4_59_after_the_arrival_is_kept_with_what_it_carried_and_the_day_stays_open()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(0, 8, 55))));

        var answer = await LiveAsync(rig, Utc(0, 8, 59, 59), photo: Photo);

        Assert.Equal(409, Status(answer));
        Assert.Equal("TooSoonToCheckOut", PgScanRig.Error(answer));
        Assert.Equal(5, PgScanRig.Field(answer, "minutes"));
        Assert.True(Kept(answer));
        Assert.Equal(KeptScanReason.TooSoonAfterArrival, PgScanRig.Field(answer, "keptReason"));
        Assert.Equal(Utc(0, 8, 59, 59), PgScanRig.Field(answer, "scanAtUtc"));
        // Nothing written to the attendance: the arrival stands, open.
        var day = Assert.Single(await RecordsAsync(rig));
        Assert.Equal((Utc(0, 8, 55), (DateTime?)null), (day.CheckInAtUtc!.Value, day.CheckOutAtUtc));
        // The tap itself is kept, beside the stretch it follows, with its selfie, position and accuracy.
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((PgScanRig.Field(answer, "keptScanId"), KeptScanReason.TooSoonAfterArrival, Utc(0, 8, 59, 59), (Guid?)day.Id),
            ((object?)kept.Id, kept.Reason, kept.ScanAtUtc, kept.RelatedRecordId));
        Assert.NotNull(kept.Photo);
        Assert.Equal((12, false), (kept.AccuracyMeters, kept.Offline));
        Assert.Null(kept.ResolvedAtUtc);
        // Its audit line, and no refusal line of its own.
        Assert.StartsWith("Kept|TooSoonAfterArrival|skan 01.12 08:59, giriş 01.12 08:55",
            Assert.Single(await AuditAsync(rig, AuditEventType.ScanKeptForReview)).Reason);
        Assert.DoesNotContain(await AuditAsync(rig, AuditEventType.CheckOutRejected), a => a.Reason == "TooSoonToCheckOut");
    }

    [PgFact]
    public async Task Offline_4_59_after_the_arrival_is_kept_and_nothing_is_written()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);
        Assert.Equal("CheckIn", PgScanRig.Action(await QueuedAsync(rig, Utc(0, 8, 55), Utc(0, 12, 0))));

        var answer = await QueuedAsync(rig, Utc(0, 8, 59, 59), Utc(0, 12, 0), photo: Photo);

        Assert.Equal("TooSoonToCheckOut", PgScanRig.Error(answer));
        Assert.True(Kept(answer));
        Assert.Null(Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((KeptScanReason.TooSoonAfterArrival, Utc(0, 8, 59, 59), Utc(0, 12, 0), true),
            (kept.Reason, kept.ScanAtUtc, kept.ReceivedAtUtc, kept.Offline));
        Assert.NotNull(kept.Photo);
    }

    [PgFact]
    public async Task At_5_00_the_scan_is_what_it_was_before_the_fix()
    {
        // The edge did not move (AuditBoundaryTests): 5:00 is past the cool-off — online it is asked about, confirmed it is
        // the exit; from the queue unconfirmed it is kept as an unconfirmed early exit, confirmed it is the exit.
        foreach (var (offline, confirm, expected) in new[]
                 {
                     (false, false, "ConfirmEarlyCheckOut"), (false, true, "CheckOut"),
                     (true, false, "ConfirmEarlyCheckOut"), (true, true, "CheckOut"),
                 })
        {
            await using var rig = await PgScanRig.CreateAsync();
            await ShiftAsync(rig, DayStart, DayEnd);
            await LiveAsync(rig, Utc(0, 8, 55));

            var answer = offline
                ? await QueuedAsync(rig, Utc(0, 9, 0), Utc(0, 12, 0), confirm)
                : await LiveAsync(rig, Utc(0, 9, 0), confirm);

            Assert.Equal(expected, PgScanRig.Error(answer) ?? PgScanRig.Action(answer));
            var kept = await KeptAsync(rig);
            if (offline && !confirm)
                Assert.Equal(KeptScanReason.EarlyExitUnconfirmed, Assert.Single(kept).Reason);
            else
                Assert.Empty(kept);
            Assert.Equal(confirm ? Utc(0, 9, 0) : null, Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
        }
    }

    [PgFact]
    public async Task After_the_exit_4_59_is_still_its_repeat_and_5_00_is_kept_as_before()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);
        await LiveAsync(rig, Utc(0, 8, 55));
        Assert.Equal("CheckOut", PgScanRig.Action(await LiveAsync(rig, Utc(0, 18, 0))));

        var repeat = await LiveAsync(rig, Utc(0, 18, 4, 59));
        Assert.Equal("AlreadyCompleted", PgScanRig.Error(repeat));
        Assert.False(Kept(repeat));
        Assert.Empty(await KeptAsync(rig));

        var later = await LiveAsync(rig, Utc(0, 18, 5));
        Assert.True(Kept(later));
        Assert.Equal(KeptScanReason.AfterDayClosed, Assert.Single(await KeptAsync(rig)).Reason);
    }

    [PgFact]
    public async Task The_same_tap_sent_again_is_answered_by_the_ledger_and_kept_once()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);
        await LiveAsync(rig, Utc(0, 8, 55));
        var id = Guid.NewGuid();
        var token = rig.Qr.Generate(rig.LocationId, 1);

        Assert.True(Kept(await SendAsync(rig, Utc(0, 8, 57), Tap(rig, Utc(0, 8, 57), id: id, token: token))));
        // The answer was lost: the phone sends the same tap again, live and then from its queue.
        var again = await SendAsync(rig, Utc(0, 8, 58), Tap(rig, Utc(0, 8, 58), id: id, token: token));
        var queued = await SendAsync(rig, Utc(0, 9, 30), Tap(rig, Utc(0, 8, 57), Utc(0, 9, 30), id, token: token));

        foreach (var replay in new[] { again, queued })
        {
            Assert.Equal("AlreadyRecorded", PgScanRig.Action(replay));
            Assert.Equal(AttendanceController.KeptForReview, PgScanRig.Field(replay, "recordedAction"));
        }
        Assert.Single(await KeptAsync(rig));
        await using var db = rig.Db();
        Assert.Equal(1, await db.ProcessedScans.CountAsync(p => p.ClientScanId == id));
        Assert.Null(Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
    }

    [PgFact]
    public async Task The_same_tap_sent_twice_at_once_inside_the_cool_off_is_kept_once()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);
        await LiveAsync(rig, Utc(0, 8, 55));
        var id = Guid.NewGuid();
        var token = rig.Qr.Generate(rig.LocationId, 1);

        await using var live = rig.Db();
        await using var queue = rig.Db();
        var answers = await TogetherAsync(
            () => rig.Controller(live, Utc(0, 8, 57)).Scan(Tap(rig, Utc(0, 8, 57), id: id, token: token)),
            () => rig.Controller(queue, Utc(0, 8, 58)).Scan(Tap(rig, Utc(0, 8, 57), Utc(0, 8, 58), id, token: token)));

        Assert.Equal(1, answers.Count(Kept));
        Assert.Equal(1, answers.Count(a => PgScanRig.Action(a) == "AlreadyRecorded"));
        Assert.Single(await KeptAsync(rig));
        await using var db = rig.Db();
        Assert.Equal(1, await db.ProcessedScans.CountAsync(p => p.ClientScanId == id));
    }

    [PgFact]
    public async Task S02_a_double_tap_two_minutes_after_arriving_is_kept_and_the_evening_exit_closes_the_day()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);

        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(0, 8, 55))));
        var tap = await LiveAsync(rig, Utc(0, 8, 57));
        Assert.Equal("TooSoonToCheckOut", PgScanRig.Error(tap));
        Assert.True(Kept(tap));
        Assert.Equal("CheckOut", PgScanRig.Action(await LiveAsync(rig, Utc(0, 18, 5))));

        var day = Assert.Single(await RecordsAsync(rig));
        Assert.Equal((Utc(0, 8, 55), (DateTime?)Utc(0, 18, 5)), (day.CheckInAtUtc!.Value, day.CheckOutAtUtc));
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((KeptScanReason.TooSoonAfterArrival, Utc(0, 8, 57)), (kept.Reason, kept.ScanAtUtc));
    }

    [PgFact]
    public async Task S26_a_queued_tap_three_minutes_after_a_queued_arrival_is_kept_not_written()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);

        Assert.Equal("CheckIn", PgScanRig.Action(await QueuedAsync(rig, Utc(0, 8, 55), Utc(0, 12, 0))));
        var tap = await QueuedAsync(rig, Utc(0, 8, 58), Utc(0, 12, 0));

        Assert.Equal("TooSoonToCheckOut", PgScanRig.Error(tap));
        Assert.True(Kept(tap));
        Assert.Null(Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
        Assert.Equal(KeptScanReason.TooSoonAfterArrival, Assert.Single(await KeptAsync(rig)).Reason);
    }

    [PgFact]
    public async Task S05_an_unconfirmed_queued_early_exit_is_still_kept_as_one()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);

        await LiveAsync(rig, Utc(0, 8, 55));
        var early = await QueuedAsync(rig, Utc(0, 9, 30), Utc(0, 12, 0));
        Assert.Equal("ConfirmEarlyCheckOut", PgScanRig.Error(early));
        Assert.Equal(KeptScanReason.EarlyExitUnconfirmed, PgScanRig.Field(early, "keptReason"));
        Assert.Equal("CheckOut", PgScanRig.Action(await LiveAsync(rig, Utc(0, 18, 5))));

        Assert.Equal(Utc(0, 18, 5), Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
        Assert.Equal(KeptScanReason.EarlyExitUnconfirmed, Assert.Single(await KeptAsync(rig)).Reason);
    }

    [PgFact]
    public async Task S12_a_night_workers_taps_after_the_exit_are_unchanged()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, new TimeOnly(20, 0), new TimeOnly(8, 0));

        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(0, 19, 50))));
        Assert.Equal("CheckOut", PgScanRig.Action(await LiveAsync(rig, Utc(1, 8, 5))));
        var repeat = await LiveAsync(rig, Utc(1, 8, 7));
        Assert.Equal("AlreadyCompleted", PgScanRig.Error(repeat));
        Assert.False(Kept(repeat));
        Assert.Equal(KeptScanReason.AfterNightClosed, PgScanRig.Field(await LiveAsync(rig, Utc(1, 9, 30)), "keptReason"));
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(1, 19, 55))));
        Assert.Equal("CheckOut", PgScanRig.Action(await LiveAsync(rig, Utc(2, 8, 2))));

        Assert.Equal(2, (await RecordsAsync(rig)).Count);
        Assert.Equal(KeptScanReason.AfterNightClosed, Assert.Single(await KeptAsync(rig)).Reason);
    }

    [PgFact]
    public async Task A_tap_minutes_after_a_night_arrival_filed_under_last_night_is_kept_beside_that_night()
    {
        // The overnight close: 00:30 opens last night's shift (its first half), 00:33 is inside its cool-off.
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, new TimeOnly(20, 0), new TimeOnly(8, 0));
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(1, 0, 30))));
        var night = Assert.Single(await RecordsAsync(rig));
        Assert.Equal(D, night.AttendanceDate);

        var tap = await LiveAsync(rig, Utc(1, 0, 33));

        Assert.Equal("TooSoonToCheckOut", PgScanRig.Error(tap));
        Assert.True(Kept(tap));
        Assert.Equal((KeptScanReason.TooSoonAfterArrival, (Guid?)night.Id),
            (Assert.Single(await KeptAsync(rig)).Reason, Assert.Single(await KeptAsync(rig)).RelatedRecordId));
        Assert.Null(Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
    }

    [PgFact]
    public async Task Flexible_a_tap_minutes_after_the_sessions_arrival_is_kept_beside_it()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(0, 10, 0))));

        var tap = await LiveAsync(rig, Utc(0, 10, 3));

        Assert.Equal("TooSoonToCheckOut", PgScanRig.Error(tap));
        Assert.True(Kept(tap));
        var session = Assert.Single(await RecordsAsync(rig));
        Assert.Null(session.CheckOutAtUtc);
        Assert.Equal((KeptScanReason.TooSoonAfterArrival, (Guid?)session.Id),
            (Assert.Single(await KeptAsync(rig)).Reason, Assert.Single(await KeptAsync(rig)).RelatedRecordId));
    }

    [PgFact]
    public async Task Flexible_a_queued_tap_inside_the_cool_off_of_a_recorded_arrival_is_kept_beside_that_session()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, new TimeOnly(0, 0), new TimeOnly(23, 59), flexible: true);
        await LiveAsync(rig, Utc(0, 10, 0));
        Assert.Equal("CheckOut", PgScanRig.Action(await LiveAsync(rig, Utc(0, 14, 0))));

        var tap = await QueuedAsync(rig, Utc(0, 9, 58), Utc(0, 15, 0));

        Assert.Equal("TooSoonToCheckOut", PgScanRig.Error(tap));
        Assert.True(Kept(tap));
        var session = Assert.Single(await RecordsAsync(rig));
        Assert.Equal((KeptScanReason.TooSoonAfterArrival, (Guid?)session.Id, Utc(0, 9, 58)),
            (Assert.Single(await KeptAsync(rig)).Reason, Assert.Single(await KeptAsync(rig)).RelatedRecordId,
                Assert.Single(await KeptAsync(rig)).ScanAtUtc));
    }

    // ─── RQ-08: a new tap after a kept scan ───────────────────────────────────────────────────────────────────────

    [PgFact]
    public async Task C2_a_new_tap_minutes_after_a_kept_scan_is_kept_as_its_own_row_with_its_own_selfie()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, new TimeOnly(8, 0), new TimeOnly(17, 0));
        await SeedAsync(rig, 0, Utc(0, 8, 0));

        var first = await QueuedAsync(rig, Utc(0, 8, 30), Utc(0, 9, 0), photo: Photo);
        var second = await QueuedAsync(rig, Utc(0, 8, 33), Utc(0, 9, 1), photo: OtherPhoto);

        Assert.Equal(("ConfirmEarlyCheckOut", "ConfirmEarlyCheckOut"), (PgScanRig.Error(first), PgScanRig.Error(second)));
        Assert.True(Kept(first) && Kept(second));
        Assert.NotEqual(PgScanRig.Field(first, "keptScanId"), PgScanRig.Field(second, "keptScanId"));
        var rows = await KeptAsync(rig);
        Assert.Equal(2, rows.Count);
        Assert.Equal((Utc(0, 8, 30), Utc(0, 8, 33)), (rows[0].ScanAtUtc, rows[1].ScanAtUtc));
        Assert.All(rows, r => Assert.NotNull(r.Photo));
        Assert.NotEqual(rows[0].Photo, rows[1].Photo);
        Assert.Null(Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
    }

    // ─── AUD-22: the first deferred check-out keeps its evidence ───────────────────────────────────────────────────

    /// <summary>What production's MVC writes: web defaults (camelCase) and the string-enum converter (Program.cs).</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>The body an OLDER phone posts — no clientSentAtUtc, no lastServerTimeUtc — bound as MVC binds it.</summary>
    private static ScanRequest OldBody(PgScanRig rig, Guid id, bool offline, DateTime? taken, string? photo, bool? mock = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["qrToken"] = rig.Qr.Generate(rig.LocationId, 1),
            ["deviceFingerprint"] = "device-fp-1",
            ["latitude"] = PgScanRig.Lat,
            ["longitude"] = PgScanRig.Lng,
            ["clientScanId"] = id.ToString(),
            ["clientTimestampUtc"] = (taken ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["offline"] = offline,
            ["accuracy"] = 12,
        };
        if (photo is not null) body["photoBase64"] = photo;
        if (mock is not null) body["mockLocation"] = mock;
        var request = JsonSerializer.Deserialize<ScanRequest>(JsonSerializer.Serialize(body), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(request.ClientSentAtUtc);
        return request;
    }

    /// <summary>A 24-hour duty 08:00–07:59 on a one-on, two-off rotation from <see cref="D"/>.</summary>
    private static async Task SutkaAsync(PgScanRig rig)
    {
        await using var db = rig.Db();
        var location = await db.Locations.SingleAsync(l => l.Id == rig.LocationId);
        location.ShiftStart = new TimeOnly(8, 0);
        location.ShiftEnd = new TimeOnly(7, 59);
        location.WorkDaysMask = 127;
        var e = await db.Employees.SingleAsync(x => x.Id == rig.EmployeeId);
        e.WorkCycleDays = 3;
        e.WorkCycleOnDays = 1;
        e.WorkCycleAnchor = D;
        await db.SaveChangesAsync();
    }

    [PgFact]
    public async Task C4_the_first_deferred_exit_is_kept_with_its_selfie_accuracy_and_mock_mark_and_answered_as_before()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await SutkaAsync(rig);
        var record = await SeedAsync(rig, 0, Utc(0, 7, 45));
        var id = Guid.NewGuid();
        var body = OldBody(rig, id, offline: false, null, Photo, mock: true);

        // After noon the next day, past the handover margin: nobody's guess — deferred (AfterHandover).
        var first = await SendAsync(rig, Utc(1, 12, 30), body);

        // The answer an older phone reads, exactly as before: 200, the same five fields.
        Assert.Equal(200, Status(first));
        Assert.Equal(
            $$"""{"action":"CheckOutDeferred","recordId":"{{record}}","checkInAtUtc":"{{Utc(0, 7, 45):yyyy-MM-ddTHH:mm:ss}}Z","scanAtUtc":"{{Utc(1, 12, 30):yyyy-MM-ddTHH:mm:ss}}Z","proposedCheckOutAtUtc":"{{Utc(1, 12, 30):yyyy-MM-ddTHH:mm:ss}}Z"}""",
            JsonSerializer.Serialize(((ObjectResult)first).Value, Json));
        // And now its evidence is kept beside the stretch.
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((KeptScanReason.CheckOutDeferred, (Guid?)record, Utc(1, 12, 30), false, (Guid?)id),
            (kept.Reason, kept.RelatedRecordId, kept.ScanAtUtc, kept.Offline, kept.ClientScanId));
        Assert.Equal(((int?)12, (bool?)true), (kept.AccuracyMeters, kept.MockLocation));
        Assert.NotNull(kept.Photo);
        Assert.Equal((PgScanRig.Lat, PgScanRig.Lng), (kept.Latitude, kept.Longitude));
        var open = Assert.Single(await RecordsAsync(rig));
        Assert.Null(open.CheckOutAtUtc);
        Assert.Equal((AttendanceReview.CheckOutDeferred, (DateTime?)Utc(1, 12, 30)), (open.ReviewReason, open.ProposedCheckOutAtUtc));

        // The same tap again: the ledger answers it — no second row.
        var replay = await SendAsync(rig, Utc(1, 12, 31), body);
        Assert.Equal(("AlreadyRecorded", (object?)AttendanceReview.CheckOutDeferred),
            (PgScanRig.Action(replay), PgScanRig.Field(replay, "recordedAction")));
        Assert.Single(await KeptAsync(rig));

        // A NEW tap three minutes later (the old card said «not accepted»; the person taps again) is a row of its own
        // (RQ-08), and so is one twenty minutes later. The first time proposed stays.
        Assert.Equal(AttendanceReview.CheckOutDeferred,
            PgScanRig.Action(await SendAsync(rig, Utc(1, 12, 33), OldBody(rig, Guid.NewGuid(), false, null, OtherPhoto))));
        Assert.Equal(AttendanceReview.CheckOutDeferred,
            PgScanRig.Action(await SendAsync(rig, Utc(1, 12, 50), OldBody(rig, Guid.NewGuid(), false, null, null))));
        var rows = await KeptAsync(rig);
        Assert.Equal(new[] { KeptScanReason.CheckOutDeferred, KeptScanReason.DeferredAgain, KeptScanReason.DeferredAgain },
            rows.Select(k => k.Reason).ToArray());
        Assert.Equal(new DateTime?[] { Utc(1, 12, 30), Utc(1, 12, 33), Utc(1, 12, 50) }, rows.Select(k => (DateTime?)k.ScanAtUtc).ToArray());
        Assert.NotNull(rows[1].Photo);
        Assert.Null(rows[2].Photo);
        Assert.Equal(Utc(1, 12, 30), Assert.Single(await RecordsAsync(rig)).ProposedCheckOutAtUtc);
        // The selfie is on the kept row, not queued as anybody's check-in photo.
        await using var db = rig.Db();
        Assert.Equal(0, await db.PendingPhotoUploads.CountAsync());
    }

    [PgFact]
    public async Task C5_a_first_deferred_exit_from_the_queue_is_kept_with_its_selfie_and_offline_marks()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await SutkaAsync(rig);
        var record = await SeedAsync(rig, 0, Utc(0, 7, 45));

        var answer = await SendAsync(rig, Utc(1, 14, 0), OldBody(rig, Guid.NewGuid(), offline: true, Utc(1, 12, 30), Photo));

        Assert.Equal(AttendanceReview.CheckOutDeferred, PgScanRig.Action(answer));
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((KeptScanReason.CheckOutDeferred, (Guid?)record, Utc(1, 12, 30), Utc(1, 14, 0), true),
            (kept.Reason, kept.RelatedRecordId, kept.ScanAtUtc, kept.ReceivedAtUtc, kept.Offline));
        Assert.NotNull(kept.Photo);
    }

    [PgFact]
    public async Task C6_a_first_deferred_exit_past_the_hand_typed_limit_is_kept_and_with_no_selfie_without_one()
    {
        // No new rule that an exit needs a selfie: a scan sent with none is kept with none.
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, new TimeOnly(20, 0), new TimeOnly(8, 0));
        var record = await SeedAsync(rig, 0, Utc(0, 2, 30));

        var answer = await SendAsync(rig, Utc(1, 7, 0), OldBody(rig, Guid.NewGuid(), offline: false, null, photo: null));

        Assert.Equal(AttendanceReview.CheckOutDeferred, PgScanRig.Action(answer));
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((KeptScanReason.CheckOutDeferred, (Guid?)record, (int?)12), (kept.Reason, kept.RelatedRecordId, kept.AccuracyMeters));
        Assert.Null(kept.Photo);
        Assert.Null(Assert.Single(await RecordsAsync(rig)).CheckOutAtUtc);
    }

    // ─── AUD-13: an offline scan timed ahead of the server ─────────────────────────────────────────────────────────

    [PgFact]
    public async Task S32_an_offline_scan_15_minutes_ahead_is_kept_at_the_time_it_arrived_and_nothing_is_written()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);
        var id = Guid.NewGuid();
        var token = rig.Qr.Generate(rig.LocationId, 1);

        // Phone 09:10, server 08:55; an older phone says nothing of when it sent it.
        var answer = await SendAsync(rig, Utc(0, 8, 55), Tap(rig, Utc(0, 9, 10), Utc(0, 8, 55), id, photo: Photo, token: token));

        Assert.Equal(409, Status(answer));
        Assert.Equal("OfflineTooOld", PgScanRig.Error(answer));
        Assert.True(Kept(answer));
        Assert.Equal(KeptScanReason.ClockAhead, PgScanRig.Field(answer, "keptReason"));
        Assert.Equal(Utc(0, 8, 55), PgScanRig.Field(answer, "scanAtUtc"));
        Assert.Empty(await RecordsAsync(rig));
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((KeptScanReason.ClockAhead, Utc(0, 8, 55), Utc(0, 8, 55), true, (Guid?)null, D),
            (kept.Reason, kept.ScanAtUtc, kept.ReceivedAtUtc, kept.Offline, kept.RelatedRecordId, kept.AttendanceDate));
        Assert.True(kept.OfflineFlags.HasFlag(OfflineScanFlags.ClockSkew));
        Assert.NotNull(kept.Photo);
        // The audit line keeps the phone's own time; nothing is written as refused.
        var line = Assert.Single(await AuditAsync(rig, AuditEventType.ScanKeptForReview)).Reason!;
        Assert.StartsWith("Kept|ClockAhead|skan ~01.12 08:55, telefonun saatı ilə: skan 01.12.2026 09:10, göndərmə —", line);
        Assert.Empty(await AuditAsync(rig, AuditEventType.CheckInRejected));

        // Its replay is answered by the ledger; the person's next live scan is their arrival, as if nothing were kept.
        var replay = await SendAsync(rig, Utc(0, 8, 57), Tap(rig, Utc(0, 9, 10), Utc(0, 8, 57), id, token: token));
        Assert.Equal((object?)AttendanceController.KeptForReview, PgScanRig.Field(replay, "recordedAction"));
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(0, 9, 0))));
        Assert.Single(await KeptAsync(rig));
    }

    [PgFact]
    public async Task With_the_phones_send_time_the_scan_is_kept_at_the_estimate_of_when_it_was_taken()
    {
        // The phone runs two hours fast. Taken at 08:30 (phone: 10:30), sent at 09:00 (phone: 11:00).
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);

        var answer = await SendAsync(rig, Utc(0, 9, 0), Tap(rig, Utc(0, 10, 30), Utc(0, 9, 0)) with { ClientSentAtUtc = Utc(0, 11, 0) });

        Assert.Equal(KeptScanReason.ClockAhead, PgScanRig.Field(answer, "keptReason"));
        Assert.Equal(Utc(0, 8, 30), PgScanRig.Field(answer, "scanAtUtc"));
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((Utc(0, 8, 30), Utc(0, 9, 0)), (kept.ScanAtUtc, kept.ReceivedAtUtc));
        Assert.True(kept.OfflineFlags.HasFlag(OfflineScanFlags.ClockSkew));
        Assert.Contains("telefonun saatı ilə: skan 01.12.2026 10:30, göndərmə 01.12.2026 11:00",
            Assert.Single(await AuditAsync(rig, AuditEventType.ScanKeptForReview)).Reason);
        Assert.Empty(await RecordsAsync(rig));
    }

    [PgFact]
    public async Task An_estimate_outside_the_window_or_after_the_receipt_falls_back_to_the_receipt_and_never_fails()
    {
        foreach (var (phoneScan, phoneSent) in new (DateTime, DateTime?)[]
                 {
                     (Utc(0, 9, 15), Utc(0, 9, 0)),                                         // estimate 09:15, after the receipt
                     (Utc(0, 9, 15), DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)), // a crafted send time
                     (Utc(0, 9, 15), DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)),
                     (DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), Utc(0, 9, 0)), // a phone in year 9999
                     (DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), null),
                     (Utc(0, 9, 15), Utc(60, 9, 0)),                                        // estimate 60 days back
                 })
        {
            await using var rig = await PgScanRig.CreateAsync();
            await ShiftAsync(rig, DayStart, DayEnd);

            var answer = await SendAsync(rig, Utc(0, 9, 0), Tap(rig, phoneScan, Utc(0, 9, 0)) with { ClientSentAtUtc = phoneSent });

            Assert.True(Kept(answer), $"phone {phoneScan:o} sent {phoneSent:o}: {PgScanRig.Error(answer)}");
            Assert.Equal(Utc(0, 9, 0), Assert.Single(await KeptAsync(rig)).ScanAtUtc);
            Assert.Empty(await RecordsAsync(rig));
        }
    }

    [PgFact]
    public async Task The_too_old_side_is_still_refused_and_nothing_is_kept()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);

        var answer = await QueuedAsync(rig, Utc(0, 8, 55), Utc(31, 9, 0));

        Assert.Equal(400, Status(answer));
        Assert.Equal("OfflineTooOld", PgScanRig.Error(answer));
        Assert.False(Kept(answer));
        Assert.Empty(await KeptAsync(rig));
        Assert.Empty(await RecordsAsync(rig));
        Assert.StartsWith("OfflineTooOld|", Assert.Single(await AuditAsync(rig, AuditEventType.CheckInRejected)).Reason);
    }

    [PgFact]
    public async Task A_scan_ahead_of_the_server_still_passes_every_check_before_it_is_kept()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);

        // Outside the fence.
        var far = await SendAsync(rig, Utc(0, 8, 55), Tap(rig, Utc(0, 9, 10), Utc(0, 8, 55)) with { Latitude = PgScanRig.Lat + 0.05 });
        Assert.Equal("OutsideRadius", PgScanRig.Error(far));
        // A revoked poster (its version bumped).
        await using (var db = rig.Db())
        {
            (await db.Locations.SingleAsync(l => l.Id == rig.LocationId)).QrVersion = 2;
            await db.SaveChangesAsync();
        }
        Assert.Equal("TokenExpired", PgScanRig.Error(await QueuedAsync(rig, Utc(0, 9, 10), Utc(0, 8, 55))));
        // An unknown phone that may not be adopted.
        await using (var db = rig.Db())
        {
            (await db.Locations.SingleAsync(l => l.Id == rig.LocationId)).QrVersion = 1;
            await db.SaveChangesAsync();
        }
        var stranger = await SendAsync(rig, Utc(0, 8, 55), Tap(rig, Utc(0, 9, 10), Utc(0, 8, 55)) with { DeviceFingerprint = "device-fp-2" });
        Assert.False(Kept(stranger));

        Assert.Empty(await KeptAsync(rig));
        Assert.Empty(await RecordsAsync(rig));
    }

    // ─── AUD-03: a queued night arrival overtaken by the next morning's live scan ─────────────────────────────────

    private static readonly TimeOnly NightStart = new(20, 0), NightEnd = new(8, 0);

    [PgFact]
    public async Task S16_a_queued_night_arrival_sent_after_the_live_morning_exit_is_kept_never_a_second_open_stretch()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, NightStart, NightEnd);

        // 02.12 08:05 the exit goes out live and finds no night open: a stretch on the 2nd.
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(1, 8, 5))));
        var morning = Assert.Single(await RecordsAsync(rig));
        // 08:06 the queue sends 01.12 19:50.
        var answer = await QueuedAsync(rig, Utc(0, 19, 50), Utc(1, 8, 6), photo: Photo);

        Assert.Equal(409, Status(answer));
        Assert.Equal("OutOfOrder", PgScanRig.Error(answer));
        Assert.True(Kept(answer));
        Assert.Equal(KeptScanReason.OutOfOrder, PgScanRig.Field(answer, "keptReason"));
        var only = Assert.Single(await RecordsAsync(rig));
        Assert.Equal((morning.Id, D.AddDays(1), (DateTime?)null), (only.Id, only.AttendanceDate, only.CheckOutAtUtc));
        var kept = Assert.Single(await KeptAsync(rig));
        Assert.Equal((KeptScanReason.OutOfOrder, (Guid?)morning.Id, Utc(0, 19, 50), D),
            (kept.Reason, kept.RelatedRecordId, kept.ScanAtUtc, kept.AttendanceDate));
        Assert.NotNull(kept.Photo);
    }

    [PgFact]
    public async Task The_same_after_a_morning_stretch_on_the_nights_own_day()
    {
        // The 1st held a closed morning (09:00–13:00), so the queued 19:50 would open the night after it.
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, NightStart, NightEnd);
        await SeedAsync(rig, 0, Utc(0, 9, 0), Utc(0, 13, 0));
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(1, 8, 5))));

        var answer = await QueuedAsync(rig, Utc(0, 19, 50), Utc(1, 8, 6));

        Assert.Equal("OutOfOrder", PgScanRig.Error(answer));
        Assert.True(Kept(answer));
        var records = await RecordsAsync(rig);
        Assert.Equal(2, records.Count);
        Assert.Equal(1, records.Count(r => r.CheckOutAtUtc is null));
        Assert.Equal(records[1].Id, Assert.Single(await KeptAsync(rig)).RelatedRecordId);
    }

    [PgFact]
    public async Task A_queued_after_midnight_night_arrival_sent_after_the_morning_scan_is_kept_too()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, NightStart, NightEnd);
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(1, 8, 5))));

        var answer = await QueuedAsync(rig, Utc(1, 0, 30), Utc(1, 8, 6));

        Assert.Equal("OutOfOrder", PgScanRig.Error(answer));
        Assert.True(Kept(answer));
        Assert.Single(await RecordsAsync(rig));
    }

    [PgFact]
    public async Task In_order_the_night_is_written_as_it_always_was()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, NightStart, NightEnd);

        Assert.Equal("CheckIn", PgScanRig.Action(await QueuedAsync(rig, Utc(0, 19, 50), Utc(0, 21, 0))));
        Assert.Equal("CheckOut", PgScanRig.Action(await LiveAsync(rig, Utc(1, 8, 5))));

        var night = Assert.Single(await RecordsAsync(rig));
        Assert.Equal((D, Utc(0, 19, 50), (DateTime?)Utc(1, 8, 5)), (night.AttendanceDate, night.CheckInAtUtc!.Value, night.CheckOutAtUtc));
        Assert.Empty(await KeptAsync(rig));
    }

    [PgFact]
    public async Task When_the_next_days_own_morning_shift_claims_that_arrival_the_queued_night_opens_as_before()
    {
        // The 2nd is a day shift 08:00–17:00 (a plan row): 08:05 is that day's arrival, not the night's exit.
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, NightStart, NightEnd);
        await using (var db = rig.Db())
        {
            var day = new Schedule
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, Name = "Gündüz", ShiftStart = new TimeOnly(8, 0),
                ShiftEnd = new TimeOnly(17, 0), LateThresholdMinutes = 15, WorkDaysMask = 127,
                CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            db.Schedules.Add(day);
            db.ShiftOverrides.Add(new ShiftOverride
            {
                Id = Guid.NewGuid(), TenantId = PgScanRig.TenantId, EmployeeId = rig.EmployeeId, Date = D.AddDays(1),
                ScheduleId = day.Id, CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(1, 8, 5))));

        Assert.Equal("CheckIn", PgScanRig.Action(await QueuedAsync(rig, Utc(0, 19, 50), Utc(1, 8, 6))));

        Assert.Equal(2, (await RecordsAsync(rig)).Count);
        Assert.Empty(await KeptAsync(rig));
    }

    [PgFact]
    public async Task A_voided_morning_stretch_does_not_hold_the_queued_night_back()
    {
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, NightStart, NightEnd);
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(1, 8, 5))));
        await using (var db = rig.Db())
        {
            (await db.AttendanceRecords.SingleAsync()).VoidedAtUtc = Utc(1, 8, 5, 30);
            await db.SaveChangesAsync();
        }

        Assert.Equal("CheckIn", PgScanRig.Action(await QueuedAsync(rig, Utc(0, 19, 50), Utc(1, 8, 6))));
        Assert.Empty(await KeptAsync(rig));
    }

    [PgFact]
    public async Task A_day_shift_is_unchanged_its_queued_arrival_after_a_live_exit_is_kept_as_out_of_order()
    {
        // S40, the same day: already kept before this fix — and untouched by it.
        await using var rig = await PgScanRig.CreateAsync();
        await ShiftAsync(rig, DayStart, DayEnd);
        Assert.Equal("CheckIn", PgScanRig.Action(await LiveAsync(rig, Utc(0, 18, 5))));

        var answer = await QueuedAsync(rig, Utc(0, 8, 55), Utc(0, 18, 6));

        Assert.Equal("OutOfOrder", PgScanRig.Error(answer));
        Assert.True(Kept(answer));
        Assert.Single(await RecordsAsync(rig));
    }
}
