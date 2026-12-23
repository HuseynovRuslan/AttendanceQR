using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0A — <c>/api/admin/leaves</c> as it answers today: the order its refusals come in, what a batch does when
/// some of it cannot be filed, where two leaves count as overlapping, and who an admin may file for. The JSON is
/// compared as text (<see cref="Http.Contract"/>): a field renamed, added or turned into a number fails here before a
/// screen finds out. Already pinned elsewhere and not repeated: the post-save rebuild and the note's column limit
/// (LeaveRebuildDurabilityTests).
/// </summary>
public class AdminLeaveCharacterizationTests
{
    private static readonly DateOnly D = LeaveWorld.Future;

    // ─── refusals, and the order they come in ──────────────────────────────────────────────────────

    [Fact]
    public async Task An_end_before_the_start_is_refused_first_whatever_else_is_wrong()
    {
        using var w = new LeaveWorld();
        var tooLong = new string('x', LeaveNote.MaxLength + 1);

        var result = await w.AdminDesk().Create(new LeaveRecordRequest(Guid.NewGuid(), D, D.AddDays(-1), LeaveType.Vacation, tooLong));

        Assert.Equal(400, Http.Status(result));
        Assert.Equal("""{"error":"DateRangeInvalid"}""", Http.Json(result));
        Assert.Empty(w.AllLeaves());
    }

    [Fact]
    public async Task A_range_of_367_days_is_refused_and_366_is_not()
    {
        using var w = new LeaveWorld();

        var tooLong = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D.AddDays(366)));
        Assert.Equal(400, Http.Status(tooLong));
        Assert.Equal("""{"error":"DateRangeTooLong"}""", Http.Json(tooLong));

        var longest = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D.AddDays(365)));
        Assert.Equal(200, Http.Status(longest));
    }

    [Fact]
    public async Task Nobody_known_is_refused_before_the_note_is_looked_at()
    {
        // The admin desk checks the people before the note; the manager desk the other way round
        // (ManagerLeaveCharacterizationTests) — both orders pinned, so moving the checks into one place keeps them.
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([Guid.NewGuid()], D, D, note: new string('x', LeaveNote.MaxLength + 1)));

        Assert.Equal(400, Http.Status(result));
        Assert.Equal("""{"error":"EmployeeNotFound"}""", Http.Json(result));
    }

    [Fact]
    public async Task A_note_over_the_limit_names_the_limit()
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D, note: new string('x', LeaveNote.MaxLength + 1)));

        Assert.Equal(400, Http.Status(result));
        Assert.Equal("""{"error":"NoteTooLong","max":500}""", Http.Json(result));
        Assert.Empty(w.AllLeaves());
    }

    [Fact]
    public async Task A_blank_note_is_stored_as_no_note()
    {
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D, note: "   \t "))));

        Assert.Null(Assert.Single(w.AllLeaves()).Note);
    }

    [Fact]
    public async Task An_empty_employee_id_is_nobody()
    {
        // G9: Subjects is never empty (an empty list falls back to EmployeeId), so the «no subjects» branch is never
        // reached; Guid.Empty simply finds nobody.
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(new LeaveRecordRequest(Guid.Empty, D, D, LeaveType.Vacation, null, []));

        Assert.Equal(400, Http.Status(result));
        Assert.Equal("""{"error":"EmployeeNotFound"}""", Http.Json(result));
        Assert.Single(new LeaveRecordRequest(Guid.Empty, D, D, LeaveType.Vacation, null, []).Subjects);
    }

    // ─── who the request names ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_id_named_twice_in_a_batch_is_filed_once()
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1, w.Staff1, w.Staff2, w.Staff1], D, D));

        Assert.Equal(200, Http.Status(result));
        Assert.Equal(2, Http.Body(result).GetProperty("created").GetArrayLength());
        Assert.Equal(new[] { w.Staff1, w.Staff2 }.Order(), w.AllLeaves().Select(l => l.EmployeeId).Order());
    }

    [Fact]
    public async Task A_list_of_ids_overrides_the_single_id()
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(new LeaveRecordRequest(w.Staff1, D, D, LeaveType.Vacation, null, [w.Staff2]));

        Assert.Equal(200, Http.Status(result));
        Assert.Equal(w.Staff2, Assert.Single(w.AllLeaves()).EmployeeId);
    }

    [Fact]
    public async Task An_empty_list_falls_back_to_the_single_id()
    {
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(new LeaveRecordRequest(w.Staff1, D, D, LeaveType.Vacation, null, []))));

        Assert.Equal(w.Staff1, Assert.Single(w.AllLeaves()).EmployeeId);
    }

    // ─── a batch that cannot all be filed ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_mixed_batch_files_who_it_can_and_says_why_for_the_rest()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff2, D.AddDays(-2), D.AddDays(1), LeaveType.Sick);
        var stranger = Guid.NewGuid();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1, w.Staff2, stranger, w.StaffB], D, D.AddDays(2),
            LeaveType.Vacation, "Ailə səbəbi"));

        Assert.Equal(200, Http.Status(result));
        var names = new Dictionary<Guid, string>(w.Names) { [stranger] = "Stranger" };
        Assert.Equal(
            """{"created":[{"id":"#id","employeeId":"Staff1","fullName":"Birinci İşçi"}],"skipped":[""" +
            """{"employeeId":"Staff2","fullName":"İkinci İşçi","reason":"Overlaps","conflictType":"Sick","conflictFrom":"2031-03-08","conflictTo":"2031-03-11"},""" +
            """{"employeeId":"Stranger","fullName":"","reason":"EmployeeNotFound"},""" +
            """{"employeeId":"StaffB","fullName":"","reason":"EmployeeNotFound"}],"fromDate":"2031-03-10","toDate":"2031-03-12","type":"Vacation"}""",
            Http.Contract(result, names));

        var filed = Assert.Single(w.AllLeaves(), l => l.EmployeeId == w.Staff1);
        Assert.Equal((LeaveWorld.TenantA, w.Admin, "Ailə səbəbi"), (filed.TenantId, filed.CreatedByEmployeeId, filed.Note));
    }

    [Fact]
    public async Task A_batch_where_everyone_already_has_leave_is_a_conflict_and_writes_nothing()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D);
        w.Seed(w.Staff2, D, D.AddDays(3), LeaveType.Rest);
        var past = LeaveWorld.Today.AddDays(-3);

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1, w.Staff2], D, D));

        Assert.Equal(409, Http.Status(result));
        Assert.Equal(
            """{"error":"AllOverlap","skipped":[""" +
            """{"employeeId":"Staff1","fullName":"Birinci İşçi","reason":"Overlaps","conflictType":"Vacation","conflictFrom":"2031-03-10","conflictTo":"2031-03-10"},""" +
            """{"employeeId":"Staff2","fullName":"İkinci İşçi","reason":"Overlaps","conflictType":"Rest","conflictFrom":"2031-03-10","conflictTo":"2031-03-13"}]}""",
            Http.Contract(result, w.Names));
        Assert.Equal(2, w.AllLeaves().Count);

        // A past refusal notes and rebuilds nothing either.
        w.Seed(w.Staff1, past, past);
        Assert.Equal(409, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], past, past))));
        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
    }

    [Fact]
    public async Task Unknown_people_and_overlaps_with_nobody_filed_is_a_conflict_not_a_bad_request()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D);

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1, Guid.NewGuid()], D, D));

        Assert.Equal(409, Http.Status(result));
        Assert.Equal("AllOverlap", Http.Error(result));
        Assert.Equal(2, Http.Body(result).GetProperty("skipped").GetArrayLength());
    }

    // ─── where two leaves overlap ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(-5, -1, false)]   // ends the day before
    [InlineData(6, 10, false)]    // starts the day after
    [InlineData(-5, 0, true)]     // ends on the first day — both ends count
    [InlineData(5, 10, true)]     // starts on the last day
    [InlineData(-9, 20, true)]    // around it
    [InlineData(2, 3, true)]      // inside it
    [InlineData(0, 5, true)]      // the same days
    public async Task Leave_overlaps_when_any_day_is_shared_ends_included(int fromOffset, int toOffset, bool refused)
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D.AddDays(5));

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D.AddDays(fromOffset), D.AddDays(toOffset)));

        Assert.Equal(refused ? 409 : 200, Http.Status(result));
    }

    [Fact]
    public async Task Any_type_blocks_any_other_type()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D, LeaveType.Permission);

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D, LeaveType.Sick));

        Assert.Equal(409, Http.Status(result));
        Assert.Equal("Permission", Http.Body(result).GetProperty("skipped")[0].GetProperty("conflictType").GetString());
    }

    [Fact]
    public async Task Someone_elses_leave_on_the_same_days_does_not_block()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff2, D, D);

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D))));
    }

    [Fact]
    public async Task An_hourly_leave_on_the_day_does_not_block_a_day_leave()
    {
        using var w = new LeaveWorld();
        w.Update(db => db.HourlyLeaves.Add(new HourlyLeave
        {
            TenantId = LeaveWorld.TenantA, EmployeeId = w.Staff1, Date = D,
            StartsAtUtc = D.ToDateTime(new TimeOnly(8, 0), DateTimeKind.Utc), EndsAtUtc = D.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc),
            Minutes = 120, Reason = "Həkim", Status = HourlyLeaveStatus.Approved, RequestedByEmployeeId = w.Staff1,
        }));

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D))));
    }

    // ─── who an admin may file for ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_admin_may_file_their_own_leave()
    {
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Admin], D, D))));

        var own = Assert.Single(w.AllLeaves());
        Assert.Equal((w.Admin, w.Admin), (own.EmployeeId, own.CreatedByEmployeeId));
    }

    [Fact]
    public async Task An_admin_may_file_for_anyone_in_the_company_whatever_their_branch_or_role()
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.StaffA2, w.OtherManager, w.Colleague], D, D));

        Assert.Equal(3, Http.Body(result).GetProperty("created").GetArrayLength());
    }

    [Fact]
    [Trait("Category", "KnownGap")]
    public async Task G4_an_admin_can_file_leave_for_a_switched_off_employee()
    {
        // Today's answer, not a rule: nothing on the admin desk looks at IsActive. The owner decided (23.12.2026) to
        // leave it as it is in Faza 0.
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Inactive], D, D))));
        Assert.Single(w.AllLeaves(), l => l.EmployeeId == w.Inactive);
    }

    [Fact]
    [Trait("Category", "KnownGap")]
    public async Task G4_an_admin_can_file_leave_for_a_platform_operators_row()
    {
        // The manager desk keeps operators out (ManagerLeaveCharacterizationTests); the admin desk does not look.
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Operator], D, D))));
        Assert.Single(w.AllLeaves(), l => l.EmployeeId == w.Operator);
    }

    // ─── removing ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Removing_answers_with_the_id_and_a_second_removal_is_not_found()
    {
        using var w = new LeaveWorld();
        var leave = w.Seed(w.Staff1, D, D);

        var first = await w.AdminDesk().Delete(leave.Id);
        var second = await w.AdminDesk().Delete(leave.Id);

        Assert.Equal(200, Http.Status(first));
        Assert.Equal($$"""{"deleted":"{{leave.Id}}"}""", Http.Json(first));
        Assert.Equal(404, Http.Status(second));
        Assert.Equal("""{"error":"NotFound"}""", Http.Json(second));
        Assert.Empty(w.AllLeaves());
    }

    [Fact]
    public async Task Removing_an_unknown_id_is_not_found()
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Delete(Guid.NewGuid());

        Assert.Equal(404, Http.Status(result));
        Assert.Equal("""{"error":"NotFound"}""", Http.Json(result));
    }

    [Fact]
    public async Task An_admin_may_remove_any_leave_in_the_company_whoever_filed_it()
    {
        using var w = new LeaveWorld();
        var switchedOff = w.Seed(w.Inactive, D, D);
        Assert.Equal(200, Http.Status(await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1], D, D))));
        var managers = Assert.Single(w.AllLeaves(), l => l.EmployeeId == w.Staff1);

        Assert.Equal(200, Http.Status(await w.AdminDesk().Delete(managers.Id)));
        Assert.Equal(200, Http.Status(await w.AdminDesk().Delete(switchedOff.Id)));
        Assert.Empty(w.AllLeaves());
    }

    // ─── the list ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_list_row_names_the_person_and_carries_when_it_was_filed()
    {
        using var w = new LeaveWorld();
        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D.AddDays(1), LeaveType.Sick, "Arayış var"))));

        var result = await w.AdminDesk().List(null, null, null);

        Assert.Equal(
            """[{"id":"#id","employeeId":"Staff1","employeeName":"Birinci İşçi","fromDate":"2031-03-10","toDate":"2031-03-11","type":"Sick","note":"Arayış var","createdAtUtc":"#t"}]""",
            Http.Contract(result, w.Names));
    }

    [Fact]
    public async Task The_list_filters_by_any_shared_day_and_by_person_newest_first()
    {
        using var w = new LeaveWorld();
        var early = w.Seed(w.Staff1, D, D.AddDays(2));
        var late = w.Seed(w.Staff1, D.AddDays(10), D.AddDays(12));
        var other = w.Seed(w.Staff2, D.AddDays(5), D.AddDays(5));

        async Task<List<Guid>> Ids(DateOnly? from, DateOnly? to, Guid? who)
        {
            var rows = Http.Body(await w.AdminDesk().List(from, to, who));
            return rows.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();
        }

        Assert.Equal([late.Id, other.Id, early.Id], await Ids(null, null, null));
        Assert.Equal([early.Id], await Ids(D.AddDays(2), D.AddDays(2), null));          // the last day counts
        Assert.Equal([late.Id, other.Id], await Ids(D.AddDays(3), null, null));
        Assert.Equal([other.Id, early.Id], await Ids(null, D.AddDays(9), null));
        Assert.Equal([late.Id, early.Id], await Ids(null, null, w.Staff1));
    }
}
