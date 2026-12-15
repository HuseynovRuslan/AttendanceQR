using System.Reflection;
using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.HourlyLeaves;
using AttendanceQR.Api.Multitenancy;
using AttendanceQR.Application.Common;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using AttendanceQR.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Hourly leave from request to decision: what an employee may ask for, who may decide it (the manage rule — a manager
/// for their branches' people, an admin for anybody, nobody for themselves), what a decision writes and who hears of
/// it, and that one company never sees another's.
/// </summary>
public class HourlyLeaveFlowTests
{
    private static readonly TimeZoneInfo Baku = TimeZoneInfo.FindSystemTimeZoneById("Asia/Baku");

    // ---- asking -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_employee_asks_and_the_managers_of_their_branch_are_told()
    {
        using var r = new Rig();
        var created = await r.AskAsync(r.W.E1, r.Today, "12:00", "14:00", "Həkim qəbulu");
        var view = Assert.IsType<HourlyLeaveViews.View>(Assert.IsType<ObjectResult>(created).Value);
        Assert.Equal(StatusCodes.Status201Created, ((ObjectResult)created).StatusCode);
        Assert.Equal("Pending", view.Status);
        Assert.Equal(120, view.Minutes);
        Assert.True(view.IsPaid);
        Assert.Equal("12:00", view.From);
        Assert.Equal("14:00", view.To);

        // E1 works at B1, which M1 and M4 run — they, not the admins, are asked. (M5 also works at B1 but manages B2 and
        // B3: where somebody clocks in is not what they manage.)
        var push = Assert.Single(r.Push.Sent);
        Assert.Equal(new[] { "M1", "M4" }, push.To.Select(r.W.Name).OrderBy(x => x));
        Assert.Equal("/admin/hourly-leaves", push.Url);
        Assert.DoesNotContain("Həkim", push.Title + push.Body);   // the reason never travels in a push
        Assert.Single(r.Audit(AuditEventType.HourlyLeaveRequested));
    }

    [Theory]
    [InlineData("12:00", "14:00", "", HourlyLeaveRules.ReasonRequired)]
    [InlineData("1200", "14:00", "Səbəb", HourlyLeaveRules.TimeInvalid)]
    [InlineData("12:00", "12:10", "Səbəb", HourlyLeaveRules.TooShort)]
    [InlineData("19:00", "20:00", "Səbəb", HourlyLeaveRules.OutsideShift)]
    [InlineData("09:00", "18:00", "Səbəb", HourlyLeaveRules.CoversWholeShift)]
    public async Task What_is_not_an_hourly_leave_is_refused(string from, string to, string reason, string error)
    {
        using var r = new Rig();
        var refused = Assert.IsType<BadRequestObjectResult>(await r.AskAsync(r.W.E1, r.Today, from, to, reason));
        Assert.Equal(error, Error(refused));
        Assert.Empty(r.Leaves());
    }

    [Fact]
    public async Task Too_far_back_a_holiday_a_days_leave_or_an_overlap_is_refused()
    {
        using var r = new Rig();
        Assert.Equal(HourlyLeaveRules.OutOfWindow,
            Error(await r.AskAsync(r.W.E1, r.Today.AddDays(-(HourlyLeaveRules.RequestDaysBack + 1)), "12:00", "13:00", "Səbəb")));

        r.Seed(db => db.NonWorkingDays.Add(new NonWorkingDay { TenantId = AccessWorld.TenantA, Date = r.Today.AddDays(1), Description = "Bayram" }));
        Assert.Equal(HourlyLeaveRules.NotAWorkingDay, Error(await r.AskAsync(r.W.E1, r.Today.AddDays(1), "12:00", "13:00", "Səbəb")));

        r.Seed(db => db.LeaveRecords.Add(new LeaveRecord
        {
            TenantId = AccessWorld.TenantA, EmployeeId = r.W.E1, FromDate = r.Today.AddDays(2), ToDate = r.Today.AddDays(2),
            Type = LeaveType.Vacation, CreatedByEmployeeId = r.W.Admin1,
        }));
        Assert.Equal(HourlyLeaveRules.DayLeaveExists, Error(await r.AskAsync(r.W.E1, r.Today.AddDays(2), "12:00", "13:00", "Səbəb")));

        Assert.IsType<ObjectResult>(await r.AskAsync(r.W.E1, r.Today, "12:00", "14:00", "Birinci"));
        Assert.Equal(HourlyLeaveRules.Overlaps, Error(await r.AskAsync(r.W.E1, r.Today, "13:00", "15:00", "İkinci")));
        // Touching end to start is fine.
        Assert.IsType<ObjectResult>(await r.AskAsync(r.W.E1, r.Today, "14:00", "15:00", "Üçüncü"));
    }

    [Fact]
    public async Task A_submit_retried_over_a_bad_line_is_one_request()
    {
        using var r = new Rig();
        var id = Guid.NewGuid();
        var first = (HourlyLeaveViews.View)((ObjectResult)await r.AskAsync(r.W.E1, r.Today, "12:00", "13:00", "Səbəb", id)).Value!;
        var again = (HourlyLeaveViews.View)((ObjectResult)await r.AskAsync(r.W.E1, r.Today, "12:00", "13:00", "Səbəb", id)).Value!;
        Assert.Equal(first.Id, again.Id);
        Assert.Single(r.Leaves());
        Assert.Single(r.Push.Sent);
    }

    [Fact]
    public async Task The_employee_withdraws_a_pending_request_and_nothing_else()
    {
        using var r = new Rig();
        var id = await r.AskIdAsync(r.W.E1, r.Today, "12:00", "13:00");
        Assert.IsType<NotFoundObjectResult>(await r.Employee(r.W.E2).Cancel(id));   // not theirs
        Assert.IsType<OkObjectResult>(await r.Employee(r.W.E1).Cancel(id));
        Assert.Equal(HourlyLeaveStatus.Cancelled, r.Leave(id).Status);
        Assert.IsType<ConflictObjectResult>(await r.Employee(r.W.E1).Cancel(id));
        Assert.IsType<ConflictObjectResult>(await r.Admin(r.W.M1).Approve(id, new()));
    }

    // ---- deciding -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_branch_manager_approves_unpaid_and_the_employee_hears_of_it()
    {
        using var r = new Rig();
        var id = await r.AskIdAsync(r.W.E1, r.Today, "12:00", "14:00");
        r.Push.Sent.Clear();

        var ok = Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).Approve(id, new(IsPaid: false, Note: "Razıyam")));
        var view = (HourlyLeaveViews.View)ok.Value!;
        Assert.Equal("Approved", view.Status);
        Assert.False(view.IsPaid);
        var row = r.Leave(id);
        Assert.Equal(r.W.M1, row.DecidedByEmployeeId);
        Assert.Equal("Razıyam", row.DecisionNote);

        var push = Assert.Single(r.Push.Sent);
        Assert.Equal(new[] { r.W.E1 }, push.To);
        Assert.Contains("təsdiqləndi", push.Title);
        Assert.Equal("Ətraflı məlumat tətbiqdədir.", push.Body);   // the decision only; details stay in the app
        Assert.DoesNotContain("Razıyam", push.Title + push.Body);
        Assert.Single(r.Audit(AuditEventType.HourlyLeaveDecided));

        Assert.IsType<ConflictObjectResult>(await r.Admin(r.W.M4).Approve(id, new()));   // decided once
    }

    [Fact]
    public async Task Nobody_decides_outside_their_reach_or_for_themselves()
    {
        using var r = new Rig();
        var e1 = await r.AskIdAsync(r.W.E1, r.Today, "12:00", "13:00");
        // M2 runs B2 only; E1 is at B1.
        Assert.Equal(StatusCodes.Status403Forbidden, ((ObjectResult)await r.Admin(r.W.M2).Approve(e1, new())).StatusCode);

        var own = await r.AskIdAsync(r.W.M1, r.Today, "12:00", "13:00");
        var refused = Assert.IsType<ObjectResult>(await r.Admin(r.W.M1).Approve(own, new()));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal("OwnLeave", Error(refused));

        // An admin decides for anybody else.
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.Admin1, "Admin").Approve(own, new()));
    }

    [Fact]
    public async Task Rejecting_and_revoking_need_a_reason_and_keep_the_row()
    {
        using var r = new Rig();
        var a = await r.AskIdAsync(r.W.E1, r.Today, "10:00", "11:00");
        Assert.Equal("NoteRequired", Error(await r.Admin(r.W.M1).Reject(a, new())));
        r.Push.Sent.Clear();
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).Reject(a, new(Note: "Bu gün yoxlama var")));
        Assert.Equal(HourlyLeaveStatus.Rejected, r.Leave(a).Status);
        var rejected = Assert.Single(r.Push.Sent);
        Assert.Contains("rədd edildi", rejected.Title);
        Assert.DoesNotContain("yoxlama", rejected.Title + rejected.Body);   // the note stays in the app

        var b = await r.AskIdAsync(r.W.E1, r.Today, "15:00", "16:00");
        await r.Admin(r.W.M1).Approve(b, new());
        Assert.Equal("NoteRequired", Error(await r.Admin(r.W.M1).Revoke(b, new())));
        r.Push.Sent.Clear();
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).Revoke(b, new(Note: "Səhv yazılıb")));
        Assert.Equal(HourlyLeaveStatus.Revoked, r.Leave(b).Status);
        var revoked = Assert.Single(r.Push.Sent);
        Assert.Contains("ləğv edildi", revoked.Title);
        Assert.DoesNotContain("Səhv", revoked.Title + revoked.Body);
        Assert.Equal(2, r.Leaves().Count);
    }

    [Fact]
    public async Task A_support_session_reads_the_requests_but_decides_and_enters_none()
    {
        // An operator signed in as a company's admin sees what the admin sees — and decides nothing in their name: an
        // approval is the manager's word on somebody's pay, and an impersonated one would carry the wrong name.
        using var r = new Rig();
        var pending = await r.AskIdAsync(r.W.E1, r.Today, "10:00", "11:00");
        var approved = await r.AskIdAsync(r.W.E1, r.Today, "15:00", "16:00");
        Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).Approve(approved, new()));
        var support = () => r.Admin(r.W.Admin1, "Admin", support: true);

        var seen = (List<HourlyLeaveViews.View>)Assert.IsType<OkObjectResult>(await support().List(null, null, null, null)).Value!;
        Assert.Equal(2, seen.Count);

        foreach (var attempt in new Func<Task<IActionResult>>[]
                 {
                     () => support().Approve(pending, new()),
                     () => support().Reject(pending, new(Note: "Yox")),
                     () => support().Revoke(approved, new(Note: "Ləğv")),
                     () => support().Create(new HourlyLeaveDeskBody(r.W.E2, r.Today, "16:00", "17:00", "Dəstək")),
                 })
        {
            var refused = Assert.IsType<ObjectResult>(await attempt());
            Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
            Assert.Equal("NotDuringImpersonation", Error(refused));
        }

        Assert.Equal(HourlyLeaveStatus.Pending, r.Leave(pending).Status);
        Assert.Equal(HourlyLeaveStatus.Approved, r.Leave(approved).Status);
        Assert.Equal(2, r.Leaves().Count);
    }

    [Fact]
    public async Task What_was_free_when_asked_is_checked_again_when_granted()
    {
        using var r = new Rig();
        var id = await r.AskIdAsync(r.W.E1, r.Today.AddDays(3), "12:00", "13:00");
        r.Seed(db => db.LeaveRecords.Add(new LeaveRecord
        {
            TenantId = AccessWorld.TenantA, EmployeeId = r.W.E1, FromDate = r.Today.AddDays(3), ToDate = r.Today.AddDays(3),
            Type = LeaveType.Sick, CreatedByEmployeeId = r.W.Admin1,
        }));
        Assert.Equal(HourlyLeaveRules.DayLeaveExists, Error(await r.Admin(r.W.M1).Approve(id, new())));
        Assert.Equal(HourlyLeaveStatus.Pending, r.Leave(id).Status);
    }

    [Fact]
    public async Task A_manager_enters_one_directly_for_their_people_and_never_for_themselves()
    {
        using var r = new Rig();
        var created = Assert.IsType<ObjectResult>(await r.Admin(r.W.M1).Create(
            new HourlyLeaveDeskBody(r.W.E1, r.Today, "16:00", "18:00", "Ailə işi", IsPaid: false)));
        Assert.Equal(StatusCodes.Status201Created, created.StatusCode);
        var view = (HourlyLeaveViews.View)created.Value!;
        Assert.Equal("Approved", view.Status);
        Assert.False(view.IsPaid);
        Assert.Equal(new[] { r.W.E1 }, Assert.Single(r.Push.Sent).To);

        Assert.Equal("OwnLeave", Error(await r.Admin(r.W.M1).Create(new HourlyLeaveDeskBody(r.W.M1, r.Today, "16:00", "17:00", "Mən"))));
        Assert.Equal(StatusCodes.Status403Forbidden, ((ObjectResult)await r.Admin(r.W.M1).Create(
            new HourlyLeaveDeskBody(r.W.E3, r.Today, "16:00", "17:00", "Başqa filial"))).StatusCode);
    }

    [Fact]
    public async Task A_decision_on_a_past_day_rebuilds_that_days_figures()
    {
        using var r = new Rig();
        var past = r.Today.AddDays(-2);
        r.Seed(db => db.AttendanceRecords.Add(new AttendanceRecord
        {
            TenantId = AccessWorld.TenantA, EmployeeId = r.W.E1, LocationId = r.W.B1, AttendanceDate = past,
            CheckInAtUtc = At(past, 9), CheckOutAtUtc = At(past, 16),
        }));
        await new DailySummaryService(r.W.Context(AccessWorld.TenantA), r.Options).GenerateForDateAsync(past);
        Assert.Equal(120, r.Summary(r.W.E1, past).EarlyLeaveMinutes);

        await r.Admin(r.W.M1).Create(new HourlyLeaveDeskBody(r.W.E1, past, "16:00", "18:00", "Gec yazıldı"));
        var after = r.Summary(r.W.E1, past);
        Assert.Equal(0, after.EarlyLeaveMinutes);
        Assert.Equal(120, after.LeaveMinutes);
        Assert.Equal(120, after.PaidLeaveMinutes);

        var id = r.Leaves().Single().Id;
        await r.Admin(r.W.M1).Revoke(id, new(Note: "Ləğv"));
        Assert.Equal(0, r.Summary(r.W.E1, past).LeaveMinutes);
        Assert.Equal(120, r.Summary(r.W.E1, past).EarlyLeaveMinutes);
    }

    // ---- seeing -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_manager_sees_their_branches_people_an_admin_sees_the_company_nobody_sees_another_company()
    {
        using var r = new Rig();
        await r.AskIdAsync(r.W.E1, r.Today, "12:00", "13:00");   // B1
        await r.AskIdAsync(r.W.E2, r.Today, "12:00", "13:00");   // B2
        await r.AskIdAsync(r.W.M2, r.Today, "12:00", "13:00");   // M2's own
        // Another company's leave, written straight into its tenant.
        using (var b = r.W.Context(AccessWorld.TenantB))
        {
            b.HourlyLeaves.Add(new HourlyLeave
            {
                TenantId = AccessWorld.TenantB, EmployeeId = r.W.OtherCompanyManager, Date = r.Today, Reason = "B",
                StartsAtUtc = At(r.Today, 12), EndsAtUtc = At(r.Today, 13), Minutes = 60,
                RequestedByEmployeeId = r.W.OtherCompanyManager,
            });
            b.SaveChanges();
        }

        var m2 = await r.ListAsync(r.W.M2, "Manager");
        Assert.Equal(new[] { r.W.E2 }, m2.Select(v => v.EmployeeId));       // not B1's E1, not their own

        var admin = await r.ListAsync(r.W.Admin1, "Admin");
        Assert.Equal(3, admin.Count);
        Assert.DoesNotContain(admin, v => v.EmployeeId == r.W.OtherCompanyManager);

        // M1 runs B1 and B2: E1, E2 — and M2, the fellow manager at B2 (the manage rule reaches a colleague at one's
        // own branch, never an admin and never oneself).
        var count = Assert.IsType<OkObjectResult>(await r.Admin(r.W.M1).PendingCount());
        Assert.Equal(3, count.Value!.GetType().GetProperty("count")!.GetValue(count.Value));
    }

    [Fact]
    public async Task The_list_narrows_by_name_structure_and_pay_and_never_reaches_past_the_callers_branches()
    {
        using var r = new Rig();
        var structure = Guid.NewGuid();
        r.Seed(db =>
        {
            db.Structures.Add(new Structure { Id = structure, TenantId = AccessWorld.TenantA, Name = "Şəhər" });
            db.Locations.Single(l => l.Id == r.W.B2).StructureId = structure;
            db.Locations.Single(l => l.Id == r.W.B3).StructureId = structure;
            db.Employees.Single(e => e.Id == r.W.E2).FullName = "Əli İsmayılov";
        });
        var e1 = await r.AskIdAsync(r.W.E1, r.Today, "12:00", "13:00");   // B1
        var e2 = await r.AskIdAsync(r.W.E2, r.Today, "12:00", "13:00");   // B2, inside the structure
        await r.AskIdAsync(r.W.E3, r.Today, "12:00", "13:00");            // B3, inside the structure; waits
        await r.Admin(r.W.Admin1, "Admin").Approve(e1, new(IsPaid: false));
        await r.Admin(r.W.Admin1, "Admin").Approve(e2, new(IsPaid: true));

        async Task<Guid[]> Who(Guid caller, string role, Guid? structureId = null, bool? paid = null, string? q = null) =>
            ((List<HourlyLeaveViews.View>)((OkObjectResult)await r.Admin(caller, role)
                .List("all", null, null, null, structureId, paid, q)).Value!)
            .Select(v => v.EmployeeId).OrderBy(x => x).ToArray();

        // The staff search's rule: typed in capitals on a keyboard with no «İ» or «ı» — still found.
        Assert.Equal(new[] { r.W.E2 }, await Who(r.W.Admin1, "Admin", q: "  ISMAYILOV "));
        Assert.Equal(new[] { r.W.E2, r.W.E3 }.OrderBy(x => x), await Who(r.W.Admin1, "Admin", structureId: structure));
        // A pay kind is a decision's: the waiting request is in neither list.
        Assert.Equal(new[] { r.W.E1 }, await Who(r.W.Admin1, "Admin", paid: false));
        Assert.Equal(new[] { r.W.E2 }, await Who(r.W.Admin1, "Admin", paid: true));
        // M2 runs B2 only: naming the structure does not bring B3's people into reach.
        Assert.Equal(new[] { r.W.E2 }, await Who(r.W.M2, "Manager", structureId: structure));
    }

    [Fact]
    public async Task Past_one_page_the_list_goes_on_with_skip_and_no_row_is_shown_twice_or_left_out()
    {
        using var r = new Rig();
        var total = AdminHourlyLeavesController.ListPage + 7;
        // The same day and hour for everybody: only the id tells the rows apart, so the order must end on it.
        r.Seed(db =>
        {
            for (var i = 0; i < total; i++)
                db.HourlyLeaves.Add(new HourlyLeave
                {
                    TenantId = AccessWorld.TenantA, EmployeeId = r.W.E1, Date = r.Today, Reason = "Növbə",
                    StartsAtUtc = At(r.Today, 10), EndsAtUtc = At(r.Today, 11), Minutes = 60, IsPaid = true,
                    Status = HourlyLeaveStatus.Approved, RequestedByEmployeeId = r.W.Admin1,
                    DecidedByEmployeeId = r.W.Admin1, DecidedAtUtc = At(r.Today, 9),
                });
        });

        async Task<List<Guid>> Page(int skip) =>
            ((List<HourlyLeaveViews.View>)((OkObjectResult)await r.Admin(r.W.Admin1, "Admin")
                .List("all", null, null, null, skip: skip)).Value!)
            .Select(v => v.Id).ToList();

        var first = await Page(0);
        var second = await Page(AdminHourlyLeavesController.ListPage);
        Assert.Equal(AdminHourlyLeavesController.ListPage, first.Count);
        Assert.Equal(7, second.Count);
        Assert.Equal(total, first.Concat(second).Distinct().Count());
        Assert.Equal(first, await Page(0));          // the same question, the same page
        Assert.Equal(first.Skip(3).Take(4), (await Page(3)).Take(4));
        Assert.Equal(first, await Page(-5));         // a negative skip is the first page, not an error
    }

    [Fact]
    public async Task The_summary_counts_what_waits_what_was_granted_today_and_todays_hours_within_reach()
    {
        using var r = new Rig();
        var granted = await r.AskIdAsync(r.W.E1, r.Today, "12:00", "14:00");       // B1 — granted below, for today
        await r.AskIdAsync(r.W.E2, r.Today, "12:00", "13:00");                      // B2 — waits
        await r.AskIdAsync(r.W.E1, r.Today.AddDays(1), "12:00", "13:00");           // B1 — waits, tomorrow
        await r.Admin(r.W.M1).Approve(granted, new(IsPaid: false));
        // Entered at the desk today for a later day: granted today, not part of today's hours.
        await r.Admin(r.W.M1).Create(new HourlyLeaveDeskBody(r.W.E2, r.Today.AddDays(2), "10:00", "11:00", "Bank"));
        // Granted yesterday for today: part of today's hours, not of today's grants.
        r.Seed(db => db.HourlyLeaves.Add(new HourlyLeave
        {
            TenantId = AccessWorld.TenantA, EmployeeId = r.W.E3, Date = r.Today, Reason = "Köhnə",
            StartsAtUtc = At(r.Today, 15), EndsAtUtc = At(r.Today, 16), Minutes = 60, IsPaid = true,
            Status = HourlyLeaveStatus.Approved, RequestedByEmployeeId = r.W.Admin1,
            DecidedByEmployeeId = r.W.Admin1, DecidedAtUtc = At(r.Today.AddDays(-1), 9),
        }));

        async Task<(int, int, int, int)> Figures(Guid caller, string role)
        {
            var v = ((OkObjectResult)await r.Admin(caller, role).Summary()).Value!;
            int F(string name) => (int)v.GetType().GetProperty(name)!.GetValue(v)!;
            return (F("pending"), F("approvedToday"), F("todayCount"), F("todayMinutes"));
        }

        Assert.Equal((2, 2, 2, 180), await Figures(r.W.Admin1, "Admin"));
        // M2 runs B2: E2's waiting request and E2's desk leave — nothing of B1's or B3's.
        Assert.Equal((1, 1, 0, 0), await Figures(r.W.M2, "Manager"));
    }

    [Fact]
    public void Both_sides_are_behind_the_companys_switch()
    {
        foreach (var type in new[] { typeof(HourlyLeavesController), typeof(AdminHourlyLeavesController) })
        {
            var gate = type.GetCustomAttribute<RequireFeatureAttribute>();
            Assert.NotNull(gate);
            Assert.Equal(new object[] { AttendanceQR.Domain.Entities.TenantFeatures.HourlyLeave }, gate!.Arguments);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static string? Error(IActionResult result) =>
        (result as ObjectResult)?.Value?.GetType().GetProperty("error")?.GetValue(((ObjectResult)result).Value) as string;

    private static DateTime At(DateOnly day, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(hour, minute)), DateTimeKind.Unspecified), Baku);

    /// <summary>AccessWorld with 09:00–18:00 branches and a clock at 10:00 today (company time).</summary>
    private sealed class Rig : IDisposable
    {
        public AccessWorld W { get; } = new();
        public AppOptions Options { get; } = new() { TimeZone = "Asia/Baku" };
        public RecordingPush Push { get; } = new();
        public DateOnly Today { get; }
        private readonly TimeProvider _clock;

        public Rig()
        {
            Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Baku));
            _clock = new FixedClock(new DateTimeOffset(At(Today, 10), TimeSpan.Zero));
            using var db = W.Context(AccessWorld.TenantA);
            foreach (var l in db.Locations.ToList())
            {
                l.ShiftStart = new TimeOnly(9, 0);
                l.ShiftEnd = new TimeOnly(18, 0);
                l.LateThresholdMinutes = 15;
            }
            db.SaveChanges();
        }

        public void Seed(Action<AppDbContext> seed)
        {
            using var db = W.Context(AccessWorld.TenantA);
            seed(db);
            db.SaveChanges();
        }

        public HourlyLeavesController Employee(Guid who) =>
            new(W.Context(AccessWorld.TenantA), Options, NullLogger<HourlyLeavesController>.Instance, Push, _clock)
            { ControllerContext = Ctx(who, "Employee") };

        public AdminHourlyLeavesController Admin(Guid who, string role = "Manager", bool support = false)
        {
            var db = W.Context(AccessWorld.TenantA);
            return new(db, new DailySummaryService(W.Context(AccessWorld.TenantA), Options), Options,
                NullLogger<AdminHourlyLeavesController>.Instance, Push, _clock)
            { ControllerContext = Ctx(who, role, support) };
        }

        public Task<IActionResult> AskAsync(Guid who, DateOnly date, string from, string to, string reason, Guid? clientId = null) =>
            Employee(who).Ask(new HourlyLeaveRequestBody(date, from, to, reason, clientId));

        public async Task<Guid> AskIdAsync(Guid who, DateOnly date, string from, string to) =>
            ((HourlyLeaveViews.View)((ObjectResult)await AskAsync(who, date, from, to, "Şəxsi iş")).Value!).Id;

        public async Task<List<HourlyLeaveViews.View>> ListAsync(Guid who, string role) =>
            (List<HourlyLeaveViews.View>)((OkObjectResult)await Admin(who, role).List(null, null, null, null)).Value!;

        public List<HourlyLeave> Leaves()
        {
            using var db = W.Context(AccessWorld.TenantA);
            return db.HourlyLeaves.AsNoTracking().ToList();
        }

        public HourlyLeave Leave(Guid id) => Leaves().Single(l => l.Id == id);

        public DailySummary Summary(Guid employee, DateOnly day)
        {
            using var db = W.Context(AccessWorld.TenantA);
            return db.DailySummaries.AsNoTracking().Single(s => s.EmployeeId == employee && s.SummaryDate == day);
        }

        public List<AuditLog> Audit(AuditEventType type)
        {
            using var db = W.Context(AccessWorld.TenantA);
            return db.AuditLogs.AsNoTracking().Where(a => a.EventType == type).ToList();
        }

        /// <summary><paramref name="support"/>: an operator's support session signed in as <paramref name="who"/> — the
        /// token carries «imp», as the impersonation login issues it.</summary>
        private static ControllerContext Ctx(Guid who, string role, bool support = false) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    support
                        ? [new Claim("sub", who.ToString()), new Claim("role", role), new Claim("imp", Guid.NewGuid().ToString())]
                        : [new Claim("sub", who.ToString()), new Claim("role", role)],
                    "test")),
            },
        };

        public void Dispose() => W.Dispose();
    }

    public sealed class RecordingPush : IPushNotifier
    {
        public List<(Guid[] To, string Title, string Body, string? Url)> Sent { get; } = new();

        public Task<int> NotifyEmployeesAsync(
            IReadOnlyCollection<Guid> employeeIds, string title, string body, string? url, CancellationToken ct = default)
        {
            Sent.Add((employeeIds.ToArray(), title, body, url));
            return Task.FromResult(employeeIds.Count);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
