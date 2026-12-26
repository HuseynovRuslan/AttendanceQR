using System.Globalization;
using AttendanceQR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;
using World = AttendanceQR.Application.Tests.ReminderDedupeTests.World;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Which open days the reminder sweep speaks about, and when.
///
/// «Çıxış qeyd olunmayıb» used to look at yesterday's and today's records only, and at the latest open one of them.
/// So it never reached the people it is most for: a flexible evening or a fixed night comes due on the morning after
/// next, when its record was no longer read, and somebody already back at work had a new open day that hid the
/// forgotten one. On 1–24 December 2026, 336 of 556 days that never closed were never mentioned to anybody.
///
/// «Elastik qrafik» also had no reminder to check out at all, having no shift end to send it ahead of.
/// </summary>
public class ReminderOpenDayTests
{
    private static readonly DateOnly Mon = new(2026, 11, 23);
    private static readonly DateOnly Tue = Mon.AddDays(1);
    private static readonly DateOnly Wed = Mon.AddDays(2);
    private static readonly DateOnly Thu = Mon.AddDays(3);

    private const EmployeeNotificationType Soon = EmployeeNotificationType.CheckOutSoon;
    private const EmployeeNotificationType Missed = EmployeeNotificationType.MissedCheckOut;

    /// <summary>A moment of Baku wall time (UTC+4, no DST), as UTC.</summary>
    private static DateTime At(DateOnly day, int hour, int minute = 0) =>
        DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(hour, minute)), DateTimeKind.Utc).AddHours(-4);

    /// <summary>Sweeps every five minutes, as the job does, and returns what was sent about check-outs, with the
    /// moment (Baku) each went out. Each must be pushed once and only once.</summary>
    private static async Task<List<(Guid Who, EmployeeNotificationType Type, DateOnly Day, string SentAt)>> Run(
        World w, params (DateTime From, DateTime To)[] spans)
    {
        var sent = new List<(Guid, EmployeeNotificationType, DateOnly, string)>();
        foreach (var (from, to) in spans)
            for (var at = from; at <= to; at = at.AddMinutes(5))
            {
                var pushed = w.Push.Sent.Count;
                var before = Rows(w);
                w.Clock.Now = at;
                await w.Job.SweepAsync(default);
                var added = Rows(w).ExceptBy(before.Select(n => n.Id), n => n.Id).ToList();
                Assert.Equal(added.Count, w.Push.Sent.Count - pushed);
                sent.AddRange(added.Where(n => n.Type is Soon or Missed)
                    .Select(n => (n.EmployeeId, n.Type, n.RelatedDate,
                        at.AddHours(4).ToString("ddd HH:mm", CultureInfo.InvariantCulture))));
            }
        Assert.Empty(w.Log.Errors);
        return sent;
    }

    private static List<EmployeeNotification> Rows(World w)
    {
        using var db = w.Context();
        return db.EmployeeNotifications.AsNoTracking().ToList();
    }

    private static (DateTime, DateTime) Morning(DateOnly day) => (At(day, 8, 55), At(day, 10, 5));

    [Theory]
    // Still closable by a scan on Tuesday morning (13 hours in), so it is said on Wednesday.
    [InlineData(19, 50, "Wed 09:00")]
    // Sixteen hours are up before Tuesday's nine o'clock: no scan can close it, and it is said that morning.
    [InlineData(12, 0, "Tue 09:00")]
    [InlineData(9, 0, "Tue 09:00")]
    // The sixteen hours end inside the window.
    [InlineData(17, 30, "Tue 09:30")]
    public async Task A_flexible_day_that_never_closed_is_told_once_whatever_hour_it_began(int hour, int minute, string told)
    {
        using var w = new World();
        var who = w.Person(w.Shift(new(0, 0), new(0, 0), flexible: true));
        w.Day(who, Mon, At(Mon, hour, minute));

        var sent = await Run(w, Morning(Tue), Morning(Wed), Morning(Thu));

        Assert.Equal([(who, Missed, Mon, told)], sent);
        // The arrival is named: by then it may be two mornings ago.
        Assert.Contains($"23.11.2026 tarixində çıxışınız qeyd olunmayıb (giriş: {hour:00}:{minute:00})",
            Assert.Single(Rows(w)).Body);
    }

    [Fact]
    public async Task A_night_that_never_closed_is_told_on_the_morning_after_next_not_an_hour_after_its_end()
    {
        using var w = new World();
        var who = w.Person(w.Shift(new(20, 0), new(8, 0)));
        w.Day(who, Mon, At(Mon, 19, 55));

        var sent = await Run(w, (At(Tue, 7, 40), At(Tue, 10, 5)), Morning(Wed), Morning(Thu));

        Assert.Equal([(who, Soon, Mon, "Tue 07:50"), (who, Missed, Mon, "Wed 09:00")], sent);
    }

    [Fact]
    public async Task Being_back_at_work_does_not_hide_yesterdays_open_day()
    {
        using var w = new World();
        var who = w.Person();
        w.Day(who, Mon, At(Mon, 9, 0));
        w.Day(who, Tue, At(Tue, 8, 50));

        Assert.Equal([(who, Missed, Mon, "Tue 09:00")], await Run(w, Morning(Tue)));
    }

    [Fact]
    public async Task An_open_day_is_judged_by_the_shift_of_that_day_and_filed_under_it()
    {
        using var w = new World();
        var night = w.Shift(new(20, 0), new(8, 0));
        // A day worker covering Monday's night, who came in after midnight: Monday's work, on Monday's shift.
        var who = w.Person();
        w.Cover(who, Mon, night);
        w.Day(who, Mon, At(Tue, 0, 30));

        // Reminded ten minutes before that night ends — not at 17:50, by the hours of a Tuesday not worked — and an
        // hour after it ends is too soon to call the check-out missed.
        Assert.Equal([(who, Soon, Mon, "Tue 07:50")], await Run(w, (At(Tue, 0, 35), At(Tue, 23, 55))));
    }

    [Fact]
    public async Task A_day_that_is_closed_voided_or_long_past_is_not_mentioned()
    {
        using var w = new World();
        var flexible = w.Shift(new(0, 0), new(0, 0), flexible: true);
        w.Day(w.Person(flexible), Mon, At(Mon, 19, 50), checkOutUtc: At(Tue, 5, 40));
        w.Day(w.Person(flexible), Mon, At(Mon, 9, 0), voidedUtc: At(Mon, 12, 0));
        w.Day(w.Person(), Tue, At(Tue, 9, 0), voidedUtc: At(Tue, 9, 30));
        // Left open before the sweep could reach it: 48 hours past its end, it is the admin's list, not a message.
        w.Day(w.Person(), Mon.AddDays(-2), At(Mon.AddDays(-2), 9, 0));

        Assert.Empty(await Run(w, Morning(Tue), (At(Tue, 17, 40), At(Tue, 18, 5)), Morning(Wed)));
    }

    [Fact]
    public async Task A_flexible_session_is_reminded_to_check_out_once_after_eight_and_a_half_hours()
    {
        using var w = new World();
        var flexible = w.Shift(new(0, 0), new(0, 0), flexible: true);
        var day = w.Person(flexible);
        w.Day(day, Mon, At(Mon, 10, 0));
        var night = w.Person(flexible);
        w.Day(night, Mon, At(Mon, 19, 0));
        // Gone home before it: nothing to remind them of.
        w.Day(w.Person(flexible), Mon, At(Mon, 10, 0), checkOutUtc: At(Mon, 18, 25));

        var sent = await Run(w, (At(Mon, 10, 5), At(Tue, 8, 0)));

        Assert.Equal([(day, Soon, Mon, "Mon 18:30"), (night, Soon, Mon, "Tue 03:30")], sent);
        var body = Rows(w).Single(n => n.EmployeeId == day).Body;
        Assert.Equal("Girişiniz: 10:00. Gedəndə çıxışı skan edin — yoxsa bu saatlar sayılmayacaq.", body);
    }

    [Fact]
    public async Task Past_twelve_hours_a_flexible_session_is_no_longer_reminded()
    {
        using var w = new World();
        w.Day(w.Person(w.Shift(new(0, 0), new(0, 0), flexible: true)), Mon, At(Mon, 10, 0));

        // The job was down while the reminder was due. By 22:00 the scan itself asks, and whoever has not
        // scanned has most likely gone home.
        Assert.Empty(await Run(w, (At(Mon, 22, 0), At(Mon, 23, 55))));
    }
}
