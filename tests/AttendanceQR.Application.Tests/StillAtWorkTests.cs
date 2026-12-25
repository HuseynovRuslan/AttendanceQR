using System.Globalization;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// «Çıxış etməmisiniz» must mean a day that ENDED without a check-out — never a shift in progress.
///
/// Reported from a phone: a worker clocked in at 16:18 and «Saatlarım» immediately answered with a red
/// «1 gün çıxış etməmisiniz — bu günlər 0 saat sayılıb», about the shift they were standing in the
/// middle of. The rule already existed one method away (GetDashboardAsync draws exactly this
/// distinction, and says so in its own comment); the report those screens share never applied it.
///
/// Both halves matter and they pull in opposite directions: today must stay inside WorkDays — the day
/// IS being worked, and the green «1 gün» on that screen is right — while staying out of
/// IncompleteDays until it is over.
///
/// The clock is pinned where the answer turns on the hour: for the first minutes after Baku midnight — as long as the
/// company's longest late threshold, 15 here — the report judges yesterday live from its records instead of reading its
/// stored day (ReportQueryService.LoadDayRowsAsync), so a test that seeds one source and not the other passed or failed
/// by the hour the suite ran at.
/// </summary>
public class StillAtWorkTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000f7");
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById(new AppOptions().TimeZone);

    /// <summary>Hour and minute on a company date, as the instant it is.</summary>
    private static DateTime BakuAt(DateOnly date, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(hour, minute)), Baku);

    private static DateTime Utc(string instant) =>
        DateTime.Parse(instant, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static DateOnly Day(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class Harness : IDisposable
    {
        public AppDbContext Db { get; }
        public ReportQueryService Reports { get; }
        public Guid EmployeeId { get; } = Guid.NewGuid();
        public Guid BranchId { get; } = Guid.NewGuid();

        /// <summary>The clock the report reads, and the seeds with it.</summary>
        public TimeProvider Clock { get; }

        /// <summary>The company's today by <see cref="Clock"/> — what the report compares dates against.</summary>
        public DateOnly Today { get; }

        /// <param name="nowUtc">The instant the report reads. Null: the real clock.</param>
        public Harness(DateTime? nowUtc = null)
        {
            Clock = nowUtc is DateTime pinned ? new FixedClock(pinned) : TimeProvider.System;
            Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Clock.GetUtcNow().UtcDateTime, Baku));

            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"still-at-work-{Guid.NewGuid()}").Options,
                tenant);

            Db.Tenants.Add(new Tenant { Id = TenantId, Name = "A", Slug = "a", DisplayName = "A", IsActive = true });
            Db.Locations.Add(new Location
            {
                Id = BranchId, TenantId = TenantId, Name = "Merkez",
                Latitude = 40.4, Longitude = 49.8, RadiusMeters = 150,
                ShiftStart = new TimeOnly(9, 0), ShiftEnd = new TimeOnly(18, 0),
                LateThresholdMinutes = 15, QrVersion = 1, IsActive = true, WorkDaysMask = 127,
            });
            Db.Employees.Add(new Employee
            {
                Id = EmployeeId, TenantId = TenantId, FullName = "Isci", Role = EmployeeRole.Employee,
                IsActive = true, PasswordHash = "h", LocationId = BranchId,
                ActivatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            Db.SaveChanges();

            Reports = new ReportQueryService(Db, new AppOptions(), Clock);
        }

        /// <summary>The stored day only — the nightly job's row saying «checked in, never checked out». Read on its own
        /// it is the stored source; nothing behind it for a live reading to find.</summary>
        public void OpenSummaryOn(DateOnly date)
        {
            Db.DailySummaries.Add(new DailySummary
            {
                TenantId = TenantId, EmployeeId = EmployeeId, LocationId = BranchId,
                SummaryDate = date, Status = DailySummaryStatus.Incomplete,
            });
            Db.SaveChanges();
        }

        /// <summary>A real forgotten check-out, as the system holds one: the scan's record (in at 09:00, never out) and
        /// the nightly job's stored day for it. Both sources say the same, so the answer does not depend on which is read.</summary>
        public void ForgotToCheckOutOn(DateOnly date)
        {
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = EmployeeId, LocationId = BranchId,
                AttendanceDate = date, CheckInAtUtc = BakuAt(date, 9), Status = AttendanceStatus.Incomplete,
            });
            Db.SaveChanges();
            OpenSummaryOn(date);
        }

        /// <summary>A finished day in the records — in at 09:00, out at 18:00 — that a live reading scores as worked.</summary>
        public void WorkedOn(DateOnly date)
        {
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = EmployeeId, LocationId = BranchId,
                AttendanceDate = date, CheckInAtUtc = BakuAt(date, 9), CheckOutAtUtc = BakuAt(date, 18),
                Status = AttendanceStatus.OnTime,
            });
            Db.SaveChanges();
        }

        /// <summary>A live, still-running shift: checked in today an hour ago — or at midnight, when today is not an hour
        /// old yet — no check-out yet.</summary>
        public void CheckedInTodayOn(DateOnly today)
        {
            var hourAgo = Clock.GetUtcNow().UtcDateTime.AddHours(-1);
            var midnight = BakuAt(today, 0);
            Db.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = EmployeeId, LocationId = BranchId,
                AttendanceDate = today,
                CheckInAtUtc = hourAgo > midnight ? hourAgo : midnight,
                Status = AttendanceStatus.OnTime,
            });
            Db.SaveChanges();
        }

        public Task<(ReportAccess Access, AttendanceReport? Report)> MineAsync(DateOnly from, DateOnly to)
            => Reports.GetSummaryAsync(from, to, null, EmployeeId, EmployeeRole.Employee);

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task A_shift_still_running_today_is_NOT_a_missed_check_out()
    {
        // The reported bug, as a number: clock in, open «Saatlarım», be told you forgot to leave.
        using var h = new Harness();
        var today = h.Today;
        h.CheckedInTodayOn(today);

        var (_, report) = await h.MineAsync(today, today);

        Assert.Equal(0, report!.Totals.IncompleteDays);
    }

    [Fact]
    public async Task But_today_still_counts_as_a_day_worked()
    {
        // The other half — and the reason this cannot be fixed by dropping today from the rows: the
        // green «Aylıq işlənmiş gün» on the same screen was right all along.
        using var h = new Harness();
        var today = h.Today;
        h.CheckedInTodayOn(today);

        var (_, report) = await h.MineAsync(today, today);

        Assert.Equal(1, report!.Totals.WorkDays);
    }

    [Theory]
    // Inside the grace after midnight (yesterday read live), at its last minute, past it (read from the stored day), midday.
    [InlineData("2026-12-17T20:05:00Z", "2026-12-17")] // 00:05 Baku, 18.12
    [InlineData("2026-12-17T20:15:00Z", "2026-12-17")] // 00:15 Baku
    [InlineData("2026-12-17T20:16:00Z", "2026-12-17")] // 00:16 Baku
    [InlineData("2026-12-18T08:00:00Z", "2026-12-17")] // 12:00 Baku
    public async Task A_FINISHED_day_with_no_check_out_is_still_reported(string nowUtc, string yesterday)
    {
        // The guard: this is a real forgotten check-out, it really does score zero hours, and the
        // person really does need telling. Yesterday, so the day is over — whichever source the hour reads.
        using var h = new Harness(Utc(nowUtc));
        var day = Day(yesterday);
        Assert.Equal(day, h.Today.AddDays(-1));
        h.ForgotToCheckOutOn(day);

        var (_, report) = await h.MineAsync(day, day);

        Assert.Equal(1, report!.Totals.IncompleteDays);
    }

    [Theory]
    [InlineData("2026-12-17T20:05:00Z", "2026-12-18")] // 00:05 Baku
    [InlineData("2026-12-17T20:14:00Z", "2026-12-18")] // 00:14 Baku
    [InlineData("2026-12-17T20:16:00Z", "2026-12-18")] // 00:16 Baku
    [InlineData("2026-12-18T08:00:00Z", "2026-12-18")] // 12:00 Baku
    public async Task Yesterdays_forgotten_check_out_survives_a_range_that_includes_today(string nowUtc, string today)
    {
        // Both rules at once, which is where an "exclude today" fix most easily goes wrong: the open
        // day before is counted, the one in progress is not.
        using var h = new Harness(Utc(nowUtc));
        var companyToday = Day(today);
        Assert.Equal(companyToday, h.Today);
        h.ForgotToCheckOutOn(companyToday.AddDays(-1));
        h.CheckedInTodayOn(companyToday);

        var (_, report) = await h.MineAsync(companyToday.AddDays(-1), companyToday);

        Assert.Equal(1, report!.Totals.IncompleteDays);
        Assert.Equal(2, report.Totals.WorkDays);
    }

    [Theory]
    [InlineData("2026-12-17T19:59:00Z", "2026-12-16", "stored")] // 23:59 Baku, 17.12: yesterday long over
    [InlineData("2026-12-17T20:00:00Z", "2026-12-17", "live")]   // 00:00 Baku, 18.12
    [InlineData("2026-12-17T20:05:00Z", "2026-12-17", "live")]   // 00:05
    [InlineData("2026-12-17T20:14:00Z", "2026-12-17", "live")]   // 00:14
    [InlineData("2026-12-17T20:15:00Z", "2026-12-17", "live")]   // 00:15 — the threshold itself is still inside
    [InlineData("2026-12-17T20:16:00Z", "2026-12-17", "stored")] // 00:16
    [InlineData("2026-12-18T08:00:00Z", "2026-12-17", "stored")] // 12:00
    public async Task Yesterday_is_read_live_for_the_grace_after_midnight_and_from_its_stored_day_after_it(
        string nowUtc, string yesterday, string source)
    {
        // The two sources disagree on purpose, so the answer names the one that was read: the stored day says «never
        // checked out», the records say a full day, in at 09:00 and out at 18:00. Until the longest late threshold (15
        // minutes) has passed since midnight a stored row cannot know whether last night's shift is still in its grace,
        // so yesterday is judged live; after it, the stored day stands.
        using var h = new Harness(Utc(nowUtc));
        var day = Day(yesterday);
        Assert.Equal(day, h.Today.AddDays(-1));
        h.OpenSummaryOn(day);
        h.WorkedOn(day);

        var (_, report) = await h.MineAsync(day, day);

        Assert.Equal(source == "stored" ? 1 : 0, report!.Totals.IncompleteDays);
        Assert.Equal(1, report.Totals.WorkDays);
    }
}
