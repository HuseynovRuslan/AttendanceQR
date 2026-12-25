using System.Text.Json;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0A — the manager desk's leave endpoints (<c>/api/manager/leaves</c>, <c>/leave-subjects</c>) as they answer
/// today, in a Legacy company. Where the desk differs from the admin's — the order of its refusals, the reason it gives
/// for someone it cannot reach, the 403 when it can reach nobody, the list without the filing time — both answers are
/// pinned, so moving the shared parts into one place cannot quietly make one desk answer like the other.
/// Already pinned elsewhere and not repeated: self, a colleague and a same-branch admin may be filed for, another branch
/// may not (ManagerSelfLeaveTests, ManagerAccountScopeTests).
/// </summary>
public class ManagerLeaveCharacterizationTests
{
    private static readonly DateOnly D = LeaveWorld.Future;

    // ─── refusals, and their order ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Dates_are_refused_first_and_with_the_admins_codes()
    {
        using var w = new LeaveWorld();

        var backwards = await w.Desk().CreateLeave(LeaveWorld.Request([w.StaffA2], D, D.AddDays(-1)));
        var tooLong = await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1], D, D.AddDays(366)));

        Assert.Equal((400, """{"error":"DateRangeInvalid"}"""), (Http.Status(backwards), Http.Json(backwards)));
        Assert.Equal((400, """{"error":"DateRangeTooLong"}"""), (Http.Status(tooLong), Http.Json(tooLong)));
    }

    [Fact]
    public async Task The_note_is_checked_before_who_the_leave_is_for()
    {
        // The admin desk answers EmployeeNotFound here (AdminLeaveCharacterizationTests): it checks the people first.
        using var w = new LeaveWorld();

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.StaffA2], D, D, note: new string('x', LeaveNote.MaxLength + 1)));

        Assert.Equal(400, Http.Status(result));
        Assert.Equal("""{"error":"NoteTooLong","max":500}""", Http.Json(result));
    }

    [Fact]
    public async Task Nobody_within_reach_is_forbidden_with_one_reason()
    {
        using var w = new LeaveWorld();

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.StaffA2, w.StaffB, Guid.NewGuid()], D, D));

        Assert.Equal(403, Http.Status(result));
        Assert.Equal("""{"error":"EmployeeNotManaged"}""", Http.Json(result));
        Assert.Empty(w.AllLeaves());
    }

    [Fact]
    public async Task An_unknown_or_empty_id_is_not_managed_rather_than_not_found()
    {
        using var w = new LeaveWorld();

        var unknown = await w.Desk().CreateLeave(LeaveWorld.Request([Guid.NewGuid()], D, D));
        var empty = await w.Desk().CreateLeave(new LeaveRecordRequest(Guid.Empty, D, D, LeaveType.Vacation, null));

        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(unknown), Http.Error(unknown)));
        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(empty), Http.Error(empty)));
    }

    [Fact]
    public async Task A_platform_operator_at_the_branch_is_not_managed_and_the_reason_does_not_say_operator()
    {
        // The scope rule itself answers CannotManageOperator; the create loop folds every refusal into one reason.
        using var w = new LeaveWorld();

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.Operator], D, D));

        Assert.Equal(403, Http.Status(result));
        Assert.Equal("""{"error":"EmployeeNotManaged"}""", Http.Json(result));
    }

    // ─── a batch ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_batch_files_the_managers_own_people_and_names_nobody_beyond_them()
    {
        using var w = new LeaveWorld();
        var stranger = Guid.NewGuid();

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1, w.StaffA2, w.Operator, w.StaffB, stranger], D, D));

        Assert.Equal(200, Http.Status(result));
        var names = new Dictionary<Guid, string>(w.Names) { [stranger] = "Stranger" };
        Assert.Equal(
            """{"created":[{"id":"#id","employeeId":"Staff1","fullName":"Birinci İşçi"}],"skipped":[""" +
            """{"employeeId":"StaffA2","fullName":"","reason":"EmployeeNotManaged"},""" +
            """{"employeeId":"Operator","fullName":"","reason":"EmployeeNotManaged"},""" +
            """{"employeeId":"StaffB","fullName":"","reason":"EmployeeNotManaged"},""" +
            """{"employeeId":"Stranger","fullName":"","reason":"EmployeeNotManaged"}],"fromDate":"2031-03-10","toDate":"2031-03-10","type":"Vacation"}""",
            Http.Contract(result, names));
        var filed = Assert.Single(w.AllLeaves());
        Assert.Equal((w.Staff1, w.Manager, LeaveWorld.TenantA), (filed.EmployeeId, filed.CreatedByEmployeeId, filed.TenantId));
    }

    [Fact]
    public async Task Out_of_reach_and_overlapping_with_nobody_filed_is_a_conflict_listing_both()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D, LeaveType.Sick);

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1, w.StaffA2], D, D));

        Assert.Equal(409, Http.Status(result));
        Assert.Equal(
            """{"error":"AllOverlap","skipped":[""" +
            """{"employeeId":"Staff1","fullName":"Birinci İşçi","reason":"Overlaps","conflictType":"Sick","conflictFrom":"2031-03-10","conflictTo":"2031-03-10"},""" +
            """{"employeeId":"StaffA2","fullName":"","reason":"EmployeeNotManaged"}]}""",
            Http.Contract(result, w.Names));
    }

    [Fact]
    public async Task An_id_named_twice_is_filed_once()
    {
        using var w = new LeaveWorld();

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1, w.Staff1, w.Manager], D, D));

        Assert.Equal(2, Http.Body(result).GetProperty("created").GetArrayLength());
        Assert.Equal(2, w.AllLeaves().Count);
    }

    [Fact]
    public async Task A_manager_of_two_branches_files_for_both_in_one_batch()
    {
        using var w = new LeaveWorld();
        w.Update(db => db.ManagedLocations.Add(new ManagedLocation { TenantId = LeaveWorld.TenantA, EmployeeId = w.Manager, LocationId = w.BranchA2 }));

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1, w.StaffA2, w.OtherManager], D, D));

        Assert.Equal(3, Http.Body(result).GetProperty("created").GetArrayLength());
    }

    [Fact]
    public async Task A_manager_who_manages_no_branch_reaches_only_themselves_not_the_branch_they_work_at()
    {
        using var w = new LeaveWorld();

        var own = await w.Desk(w.Colleague).CreateLeave(LeaveWorld.Request([w.Colleague], D, D));
        var workmate = await w.Desk(w.Colleague).CreateLeave(LeaveWorld.Request([w.Staff1], D, D));

        Assert.Equal(200, Http.Status(own));
        Assert.Equal((403, "EmployeeNotManaged"), (Http.Status(workmate), Http.Error(workmate)));
    }

    [Fact]
    [Trait("Category", "KnownGap")]
    public async Task G4_a_switched_off_employee_at_the_branch_can_be_filed_though_the_picker_leaves_them_out()
    {
        // Today's answer, not a rule (owner, 23.12.2026: unchanged in Faza 0). The scope rule does not look at IsActive;
        // only the picker does.
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.Desk().CreateLeave(LeaveWorld.Request([w.Inactive], D, D))));

        var picker = Http.Body(await w.Desk().LeaveSubjectList()).EnumerateArray().Select(r => r.GetProperty("id").GetGuid());
        Assert.DoesNotContain(w.Inactive, picker);
    }

    // ─── removing ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Removing_answers_with_the_id_and_a_second_removal_is_not_found()
    {
        using var w = new LeaveWorld();
        var leave = w.Seed(w.Staff1, D, D);

        var first = await w.Desk().DeleteLeave(leave.Id);
        var second = await w.Desk().DeleteLeave(leave.Id);

        Assert.Equal((200, $$"""{"deleted":"{{leave.Id}}"}"""), (Http.Status(first), Http.Json(first)));
        Assert.Equal((404, """{"error":"NotFound"}"""), (Http.Status(second), Http.Json(second)));
    }

    [Fact]
    public async Task Another_branchs_leave_reads_as_not_found_and_stays()
    {
        using var w = new LeaveWorld();
        var leave = w.Seed(w.StaffA2, D, D);

        var result = await w.Desk().DeleteLeave(leave.Id);

        Assert.Equal((404, """{"error":"NotFound"}"""), (Http.Status(result), Http.Json(result)));
        Assert.Single(w.AllLeaves());
    }

    [Fact]
    public async Task An_operators_leave_at_the_branch_is_refused_by_name()
    {
        // Unlike filing, removing passes the scope rule's own refusal through.
        using var w = new LeaveWorld();
        var leave = w.Seed(w.Operator, D, D);

        var result = await w.Desk().DeleteLeave(leave.Id);

        Assert.Equal((403, """{"error":"CannotManageOperator"}"""), (Http.Status(result), Http.Json(result)));
        Assert.Single(w.AllLeaves());
    }

    [Fact]
    public async Task An_unknown_id_and_another_companys_leave_are_not_found()
    {
        using var w = new LeaveWorld();
        var theirs = w.Seed(w.StaffB, D, D, tenant: LeaveWorld.TenantB);

        Assert.Equal(404, Http.Status(await w.Desk().DeleteLeave(Guid.NewGuid())));
        Assert.Equal(404, Http.Status(await w.Desk().DeleteLeave(theirs.Id)));
        Assert.Single(w.AllLeaves());
    }

    [Fact]
    public async Task A_switched_off_employees_leave_at_the_branch_can_be_removed()
    {
        using var w = new LeaveWorld();
        var leave = w.Seed(w.Inactive, D, D);

        Assert.Equal(200, Http.Status(await w.Desk().DeleteLeave(leave.Id)));
    }

    [Fact]
    public async Task Reach_follows_the_branch_a_person_is_at_now_not_where_they_were_when_it_was_filed()
    {
        using var w = new LeaveWorld();
        Assert.Equal(200, Http.Status(await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1], D, D))));
        var leave = Assert.Single(w.AllLeaves());
        w.Update(db => db.Employees.Single(e => e.Id == w.Staff1).LocationId = w.BranchA2);

        Assert.Empty(Http.Body(await w.Desk().Leaves(null, null)).EnumerateArray());
        Assert.Equal(404, Http.Status(await w.Desk().DeleteLeave(leave.Id)));
        Assert.Equal(200, Http.Status(await w.Desk(w.OtherManager).DeleteLeave(leave.Id)));
    }

    // ─── the list and the picker ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_list_row_has_the_admins_fields_without_the_filing_time()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D.AddDays(1), LeaveType.Sick);

        var result = await w.Desk().Leaves(null, null);

        Assert.Equal(
            """[{"id":"#id","employeeId":"Staff1","employeeName":"Birinci İşçi","fromDate":"2031-03-10","toDate":"2031-03-11","type":"Sick","note":null}]""",
            Http.Contract(result, w.Names));
    }

    [Fact]
    public async Task The_list_is_the_branch_and_self_switched_off_included_operators_and_other_branches_not()
    {
        using var w = new LeaveWorld();
        foreach (var who in new[] { w.Staff1, w.Colleague, w.Admin, w.Manager, w.Inactive, w.StaffA2, w.Operator })
            w.Seed(who, D, D);
        w.Seed(w.StaffB, D, D, tenant: LeaveWorld.TenantB);

        var listed = Http.Body(await w.Desk().Leaves(null, null)).EnumerateArray()
            .Select(r => r.GetProperty("employeeId").GetGuid()).ToHashSet();

        Assert.Equal(new HashSet<Guid> { w.Staff1, w.Colleague, w.Admin, w.Manager, w.Inactive }, listed);
    }

    [Fact]
    public async Task The_list_filters_by_any_shared_day_newest_first()
    {
        using var w = new LeaveWorld();
        var early = w.Seed(w.Staff1, D, D.AddDays(2));
        var late = w.Seed(w.Staff2, D.AddDays(10), D.AddDays(12));

        List<Guid> Ids(JsonElement rows) => rows.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();

        Assert.Equal([late.Id, early.Id], Ids(Http.Body(await w.Desk().Leaves(null, null))));
        Assert.Equal([early.Id], Ids(Http.Body(await w.Desk().Leaves(D.AddDays(2), D.AddDays(2)))));
        Assert.Equal([late.Id], Ids(Http.Body(await w.Desk().Leaves(D.AddDays(3), null))));
    }

    [Fact]
    public async Task The_picker_is_the_active_branch_and_self_without_operators()
    {
        using var w = new LeaveWorld();

        var rows = Http.Body(await w.Desk().LeaveSubjectList()).EnumerateArray().ToList();

        Assert.Equal(new HashSet<Guid> { w.Manager, w.Colleague, w.Admin, w.Staff1, w.Staff2 },
            rows.Select(r => r.GetProperty("id").GetGuid()).ToHashSet());
        var self = rows.Single(r => r.GetProperty("id").GetGuid() == w.Manager);
        var admin = rows.Single(r => r.GetProperty("id").GetGuid() == w.Admin);
        var staff = rows.Single(r => r.GetProperty("id").GetGuid() == w.Staff1);
        Assert.Equal((true, false), (self.GetProperty("isSelf").GetBoolean(), self.GetProperty("isColleague").GetBoolean()));
        Assert.Equal((false, true), (admin.GetProperty("isSelf").GetBoolean(), admin.GetProperty("isColleague").GetBoolean()));
        Assert.Equal((false, false), (staff.GetProperty("isSelf").GetBoolean(), staff.GetProperty("isColleague").GetBoolean()));
        Assert.Equal("Mərkəz", staff.GetProperty("locationName").GetString());
    }
}
