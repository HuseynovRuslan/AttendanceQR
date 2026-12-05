using AttendanceQR.Api;
using AttendanceQR.Api.Jobs;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Faza 1 (04.12.2026, audit P2-h): the work two in-memory queues held is found again after a restart. The summary
/// rebuild has a durable note (see Postgres/DurableQueuesPgTests for the scan's half); the face match is recovered from
/// the records themselves — a check-in photo uploaded, no verdict.
/// </summary>
public class DurableQueuesTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000d9");

    private static AppDbContext Db(string name)
    {
        var tenant = new TenantContext();
        tenant.Resolve(TenantId);
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, tenant);
    }

    private sealed class Summaries(Func<DateOnly, Task>? during = null) : IDailySummaryService
    {
        public List<DateOnly> Built { get; } = [];

        public async Task<int> GenerateForDateAsync(DateOnly date, CancellationToken ct = default)
        {
            Built.Add(date);
            if (during is not null)
                await during(date);
            return 1;
        }
    }

    // ── the summary-rebuild note ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_rebuilt_day_clears_the_note_written_before_the_rebuild_began()
    {
        var name = Guid.NewGuid().ToString();
        var day = new DateOnly(2026, 11, 9);
        await using var db = Db(name);
        db.PendingSummaryRebuilds.Add(new PendingSummaryRebuild { Date = day, RequestedAtUtc = DateTime.UtcNow.AddMinutes(-10) });
        await db.SaveChangesAsync();

        var (rebuilt, pending) = await PlanRebuilds.RunAsync(db, new Summaries(), [day], NullLogger.Instance, CancellationToken.None);

        Assert.Equal((1, 0), (rebuilt, pending));
        Assert.Empty(await db.PendingSummaryRebuilds.ToListAsync());
    }

    [Fact]
    public async Task A_note_touched_while_its_day_was_being_rebuilt_stays_for_the_next_turn()
    {
        // A scan lands on the day while it is being rebuilt: this rebuild may not have seen that record, so the note the
        // scan touched must survive it — the worker rebuilds the day once more.
        var name = Guid.NewGuid().ToString();
        var day = new DateOnly(2026, 11, 9);
        await using (var seed = Db(name))
        {
            seed.PendingSummaryRebuilds.Add(new PendingSummaryRebuild { Date = day, RequestedAtUtc = DateTime.UtcNow.AddMinutes(-10) });
            await seed.SaveChangesAsync();
        }
        var touchedBy = Db(name);
        var summaries = new Summaries(async _ =>
        {
            var note = await touchedBy.PendingSummaryRebuilds.SingleAsync();
            note.RequestedAtUtc = DateTime.UtcNow.AddSeconds(1);
            await touchedBy.SaveChangesAsync();
        });

        await using var db = Db(name);
        await PlanRebuilds.RunAsync(db, summaries, [day], NullLogger.Instance, CancellationToken.None);

        await using var check = Db(name);
        Assert.Single(await check.PendingSummaryRebuilds.ToListAsync());
        await touchedBy.DisposeAsync();
    }

    // ── the face match ───────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Recovery_finds_only_uploaded_photos_left_without_a_verdict_past_the_quiet_time()
    {
        var now = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        await using var db = Db(Guid.NewGuid().ToString());
        AttendanceRecord Record(string? key, FaceMatchStatus status, TimeSpan uploadedAgo) => new()
        {
            EmployeeId = Guid.NewGuid(), LocationId = Guid.NewGuid(), AttendanceDate = new DateOnly(2026, 12, 4),
            CheckInAtUtc = now - uploadedAgo, CheckInPhotoKey = key, CheckInPhotoTakenAtUtc = key is null ? null : now - uploadedAgo,
            FaceMatchStatus = status,
        };
        var lost = Record("k1", FaceMatchStatus.NotChecked, TimeSpan.FromMinutes(30));
        db.AttendanceRecords.AddRange(
            lost,
            Record("k2", FaceMatchStatus.NotChecked, TimeSpan.FromMinutes(2)),   // its job may still be running
            Record("k3", FaceMatchStatus.Ok, TimeSpan.FromMinutes(30)),          // decided
            Record("k4", FaceMatchStatus.Error, TimeSpan.FromMinutes(30)),       // a verdict of its own («could not say»)
            Record(null, FaceMatchStatus.NotChecked, TimeSpan.FromMinutes(30)),  // photo not uploaded yet: the upload worker's
            Record("k6", FaceMatchStatus.NotChecked, TimeSpan.FromDays(8)));     // past the horizon: an admin re-check's
        await db.SaveChangesAsync();

        var found = await FaceMatchRecovery.LostAsync(db, now, FaceMatchRecovery.MaxPerSweep, CancellationToken.None);

        Assert.Equal([lost.Id], found);
    }
}
