using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0A — a company's leave desk never reaches into another company. Every read, write and refusal below is the
/// query filter at work (multi-tenancy is fail-closed): another company's person is «not found» and stays nameless,
/// another company's leave is «not found» and stays, and what a request writes — the leave and its rebuild notes — is
/// stamped with the company that made it.
/// </summary>
public class LeaveTenantIsolationTests
{
    private static readonly DateOnly D = LeaveWorld.Future;

    [Fact]
    public async Task Another_companys_person_is_not_found_and_nothing_is_written_for_them()
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.StaffB], D, D));

        Assert.Equal((400, "EmployeeNotFound"), (Http.Status(result), Http.Error(result)));
        Assert.Empty(w.AllLeaves());
    }

    [Fact]
    public async Task In_a_mixed_batch_another_companys_person_is_skipped_without_their_name()
    {
        using var w = new LeaveWorld();

        var admin = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1, w.StaffB], D, D));
        var desk = await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff2, w.StaffB], D, D));

        Assert.DoesNotContain("B İşçisi", Http.Json(admin));
        Assert.DoesNotContain("B İşçisi", Http.Json(desk));
        Assert.All(w.AllLeaves(), l => Assert.Equal(LeaveWorld.TenantA, l.TenantId));
        Assert.DoesNotContain(w.AllLeaves(), l => l.EmployeeId == w.StaffB);
    }

    [Fact]
    public async Task Another_companys_leave_cannot_be_removed_from_either_desk()
    {
        using var w = new LeaveWorld();
        var theirs = w.Seed(w.StaffB, D, D, tenant: LeaveWorld.TenantB);

        var admin = await w.AdminDesk().Delete(theirs.Id);
        var desk = await w.Desk().DeleteLeave(theirs.Id);

        Assert.Equal((404, "NotFound"), (Http.Status(admin), Http.Error(admin)));
        Assert.Equal((404, "NotFound"), (Http.Status(desk), Http.Error(desk)));
        Assert.Single(w.AllLeaves(), l => l.Id == theirs.Id);
    }

    [Fact]
    public async Task Each_company_lists_only_its_own_leave()
    {
        using var w = new LeaveWorld();
        var ours = w.Seed(w.Staff1, D, D);
        var theirs = w.Seed(w.StaffB, D, D, tenant: LeaveWorld.TenantB);

        var a = Http.Body(await w.AdminDesk().List(null, null, null)).EnumerateArray().Select(r => r.GetProperty("id").GetGuid());
        var aAskingForB = Http.Body(await w.AdminDesk().List(null, null, w.StaffB)).EnumerateArray();
        var b = Http.Body(await w.AdminDesk(w.AdminB, LeaveWorld.TenantB).List(null, null, null)).EnumerateArray()
            .Select(r => r.GetProperty("id").GetGuid());

        Assert.Equal([ours.Id], a);
        Assert.Empty(aAskingForB);
        Assert.Equal([theirs.Id], b);
    }

    [Fact]
    public async Task Another_companys_leave_on_the_same_days_is_not_a_clash()
    {
        // The same person cannot be in two companies, but the clash read is filtered too: proven with B's own desk.
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D);

        var b = await w.AdminDesk(w.AdminB, LeaveWorld.TenantB).Create(LeaveWorld.Request([w.StaffB], D, D));

        Assert.Equal(200, Http.Status(b));
        Assert.Equal(LeaveWorld.TenantB, Assert.Single(w.AllLeaves(), l => l.EmployeeId == w.StaffB).TenantId);
    }

    [Fact]
    public async Task Rebuild_notes_are_written_under_the_company_that_filed_the_leave()
    {
        using var w = new LeaveWorld();
        w.Summaries.Fail = true;   // the rebuild fails, so its notes stay to be looked at
        var day = LeaveWorld.Today.AddDays(-3);

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], day, day.AddDays(1)))));

        var notes = w.AllNotes();
        Assert.Equal([day, day.AddDays(1)], notes.Select(n => n.Date).Order());
        Assert.All(notes, n => Assert.Equal(LeaveWorld.TenantA, n.TenantId));

        using var b = w.Context(LeaveWorld.TenantB);
        Assert.Empty(await b.PendingSummaryRebuilds.ToListAsync());
    }
}
