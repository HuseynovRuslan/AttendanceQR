using System.Net;
using System.Security.Claims;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Leaves;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0C — every day leave filed or removed, from either desk, leaves one audit row (LeaveRecordAudit): against
/// the person it is for, in their company, naming who did it, through which route, for which days and type. Nothing
/// for a person a batch skipped or a request refused, and never the note or a personal detail. That the row and the
/// leave are one save — both or neither — is shown on PostgreSQL (LeaveRecordAuditPgTests); the in-memory store has
/// no transaction to show it with.
/// </summary>
public class LeaveRecordAuditTests
{
    private static readonly AuditEventType[] LeaveEvents = [AuditEventType.LeaveRecordCreated, AuditEventType.LeaveRecordDeleted];

    private static List<(AuditLog Row, LeaveRecordAudit.Entry Entry)> Audit(LeaveWorld w, Guid? tenant = null)
    {
        using var db = w.Context(tenant ?? LeaveWorld.TenantA);
        return db.AuditLogs.AsNoTracking().Where(a => LeaveEvents.Contains(a.EventType)).ToList()
            .Select(a => (a, LeaveRecordAudit.Parse(a.Reason)!)).ToList();
    }

    private static LeaveRecordRequest Request(Guid[] who, LeaveType type = LeaveType.Vacation, string? note = null) =>
        LeaveWorld.Request(who, LeaveWorld.Future, LeaveWorld.Future.AddDays(2), type, note);

    [Fact]
    public async Task Filing_one_leave_writes_one_row_against_the_person_naming_who_what_and_from_where()
    {
        using var w = new LeaveWorld();
        var desk = w.AdminDesk();
        desk.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");

        Assert.Equal(200, Http.Status(await desk.Create(Request([w.Staff1], LeaveType.Sick, "arayış"))));

        var leave = Assert.Single(w.AllLeaves());
        var (row, entry) = Assert.Single(Audit(w));
        Assert.Equal((AuditEventType.LeaveRecordCreated, (Guid?)w.Staff1, LeaveWorld.TenantA, "203.0.113.7"),
            (row.EventType, row.EmployeeId, row.TenantId, row.IpAddress));
        Assert.InRange(row.CreatedAtUtc, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        Assert.NotNull(entry.Batch);
        Assert.Equal(
            new LeaveRecordAudit.Entry(1, "created", LeaveWorld.TenantA, w.Staff1, w.Admin, null, LeaveRecordAudit.Via.AdminCreate,
                leave.Id, LeaveWorld.Future, LeaveWorld.Future.AddDays(2), "Sick", true, entry.Batch, null, null),
            entry);
    }

    [Fact]
    public async Task A_batch_audits_exactly_the_people_it_filed_under_one_batch_id_and_nobody_it_skipped()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff2, LeaveWorld.Future, LeaveWorld.Future);

        var result = await w.AdminDesk().Create(Request([w.Staff1, w.Staff2, Guid.NewGuid(), w.Colleague, w.Manager]));

        Assert.Equal(200, Http.Status(result));
        var filed = w.AllLeaves().Where(l => l.EmployeeId != w.Staff2).ToList();
        Assert.Equal(3, filed.Count);
        var audit = Audit(w);
        Assert.Equal(filed.Select(l => l.Id).Order(), audit.Select(a => a.Entry.Leave).Order());
        Assert.Equal(filed.Select(l => (Guid?)l.EmployeeId).Order(), audit.Select(a => a.Row.EmployeeId).Order());
        Assert.Single(audit.Select(a => a.Entry.Batch).Distinct());
        Assert.All(audit, a => Assert.Equal(AuditEventType.LeaveRecordCreated, a.Row.EventType));
    }

    [Fact]
    public async Task One_person_named_twice_or_a_request_sent_twice_is_audited_once()
    {
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(Request([w.Staff1, w.Staff1]))));
        Assert.Equal(409, Http.Status(await w.AdminDesk().Create(Request([w.Staff1, w.Staff1]))));

        Assert.Single(w.AllLeaves());
        Assert.Single(Audit(w));
    }

    [Theory]
    [InlineData("admin: dates backwards", 400)]
    [InlineData("admin: note too long", 400)]
    [InlineData("admin: nobody found", 400)]
    [InlineData("admin: everybody already off", 409)]
    [InlineData("admin: remove a leave that is not there", 404)]
    [InlineData("manager: nobody within reach", 403)]
    [InlineData("manager: everybody already off", 409)]
    [InlineData("manager: remove another branch's leave", 404)]
    [InlineData("manager: remove an operator's leave", 403)]
    public async Task A_refused_request_writes_no_audit_row(string how, int status)
    {
        using var w = new LeaveWorld();
        var held = w.Seed(w.Staff1, LeaveWorld.Future, LeaveWorld.Future.AddDays(5));
        var elsewhere = w.Seed(w.StaffA2, LeaveWorld.Future, LeaveWorld.Future);
        var operators = w.Seed(w.Operator, LeaveWorld.Future, LeaveWorld.Future);

        IActionResult result = how switch
        {
            "admin: dates backwards" => await w.AdminDesk().Create(LeaveWorld.Request([w.Staff2], LeaveWorld.Future, LeaveWorld.Future.AddDays(-1))),
            "admin: note too long" => await w.AdminDesk().Create(Request([w.Staff2], note: new string('x', 501))),
            "admin: nobody found" => await w.AdminDesk().Create(Request([Guid.NewGuid()])),
            "admin: everybody already off" => await w.AdminDesk().Create(Request([w.Staff1])),
            "admin: remove a leave that is not there" => await w.AdminDesk().Delete(Guid.NewGuid()),
            "manager: nobody within reach" => await w.Desk().CreateLeave(Request([w.StaffA2])),
            "manager: everybody already off" => await w.Desk().CreateLeave(Request([w.Staff1])),
            "manager: remove another branch's leave" => await w.Desk().DeleteLeave(elsewhere.Id),
            "manager: remove an operator's leave" => await w.Desk().DeleteLeave(operators.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(how)),
        };

        Assert.Equal(status, Http.Status(result));
        Assert.Empty(Audit(w));
        Assert.Contains(w.AllLeaves(), l => l.Id == held.Id);
    }

    [Fact]
    public async Task Removing_a_leave_writes_one_row_with_what_was_removed_and_who_had_filed_it_and_when()
    {
        using var w = new LeaveWorld();
        var seeded = w.Seed(w.Staff1, LeaveWorld.Future, LeaveWorld.Future.AddDays(1), LeaveType.Rest);
        var desk = w.AdminDesk();
        desk.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("2001:db8::5");

        Assert.Equal(200, Http.Status(await desk.Delete(seeded.Id)));

        var (row, entry) = Assert.Single(Audit(w));
        Assert.Equal((AuditEventType.LeaveRecordDeleted, (Guid?)w.Staff1, "2001:db8::5"), (row.EventType, row.EmployeeId, row.IpAddress));
        Assert.Equal(
            new LeaveRecordAudit.Entry(1, "deleted", LeaveWorld.TenantA, w.Staff1, w.Admin, null, LeaveRecordAudit.Via.AdminDelete,
                seeded.Id, LeaveWorld.Future, LeaveWorld.Future.AddDays(1), "Rest", false, null, seeded.CreatedByEmployeeId,
                seeded.CreatedAtUtc),
            entry);
    }

    [Fact]
    public async Task The_manager_desk_is_named_as_such_and_a_managers_own_leave_is_by_its_target()
    {
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.Desk().CreateLeave(Request([w.Manager, w.Staff1]))));
        var own = w.AllLeaves().Single(l => l.EmployeeId == w.Manager);
        Assert.Equal(200, Http.Status(await w.Desk().DeleteLeave(own.Id)));

        var audit = Audit(w);
        Assert.Equal(3, audit.Count);
        Assert.All(audit, a => Assert.Equal(w.Manager, a.Entry.By));
        var filedForSelf = audit.Single(a => a.Entry.Action == "created" && a.Entry.Target == w.Manager).Entry;
        Assert.Equal((LeaveRecordAudit.Via.ManagerCreate, w.Manager), (filedForSelf.Via, filedForSelf.Target));
        var removed = audit.Single(a => a.Entry.Action == "deleted").Entry;
        Assert.Equal((LeaveRecordAudit.Via.ManagerDelete, own.Id, (Guid?)w.Manager), (removed.Via, removed.Leave, removed.CreatedBy));
    }

    [Fact]
    public async Task A_support_session_names_the_operator_behind_the_company_account()
    {
        using var w = new LeaveWorld();
        var supportOperator = Guid.NewGuid();
        var desk = w.AdminDesk();
        desk.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", w.Admin.ToString()), new Claim("role", "Admin"), new Claim("imp", supportOperator.ToString())], "test")),
            },
        };

        Assert.Equal(200, Http.Status(await desk.Create(Request([w.Staff1]))));

        var entry = Assert.Single(Audit(w)).Entry;
        Assert.Equal((w.Admin, (Guid?)supportOperator), (entry.By, entry.Operator));
    }

    [Fact]
    public async Task The_note_and_the_persons_details_never_reach_the_audit_row()
    {
        using var w = new LeaveWorld();
        w.Update(db =>
        {
            var p = db.Employees.Single(e => e.Id == w.Staff1);
            p.PhoneNumber = "+994501112233";
            p.Position = "Baş mühasib";
        });
        const string marker = "Diaqnoz-ZX9142";

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(Request([w.Staff1], LeaveType.Sick, $"Həkim arayışı: {marker}"))));
        Assert.Equal(200, Http.Status(await w.AdminDesk().Delete(Assert.Single(w.AllLeaves()).Id)));

        var audit = Audit(w);
        Assert.Equal(2, audit.Count);
        Assert.All(audit, a =>
        {
            Assert.True(a.Entry.HasNote);
            foreach (var secret in new[] { marker, "Həkim", "Birinci İşçi", "+994501112233", "1112233", "Baş mühasib", $"{w.Staff1:N}@leave.local" })
                Assert.DoesNotContain(secret, a.Row.Reason!, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task A_companys_leave_audit_is_its_own()
    {
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.AdminDesk().Create(Request([w.Staff1]))));
        Assert.Equal(200, Http.Status(await w.AdminDesk(w.AdminB, LeaveWorld.TenantB).Create(Request([w.StaffB]))));

        var a = Assert.Single(Audit(w, LeaveWorld.TenantA));
        var b = Assert.Single(Audit(w, LeaveWorld.TenantB));
        Assert.Equal((LeaveWorld.TenantA, LeaveWorld.TenantA, (Guid?)w.Staff1), (a.Row.TenantId, a.Entry.Tenant, a.Row.EmployeeId));
        Assert.Equal((LeaveWorld.TenantB, LeaveWorld.TenantB, (Guid?)w.StaffB), (b.Row.TenantId, b.Entry.Tenant, b.Row.EmployeeId));
    }

    [Fact]
    public void An_entry_reads_back_as_written_and_a_long_one_gives_up_the_screen_before_anything_else()
    {
        var entry = new LeaveRecordAudit.Entry(1, "deleted", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            LeaveRecordAudit.Via.ManagerDelete, Guid.NewGuid(), new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 3), "Sick", true,
            null, Guid.NewGuid(), new DateTime(2026, 11, 30, 8, 15, 0, DateTimeKind.Utc));

        var full = LeaveRecordAudit.Serialize(entry, 1000);
        Assert.Equal(entry, LeaveRecordAudit.Parse(full));
        Assert.Contains("Menecer › Məzuniyyət / İcazə", full);
        Assert.InRange(full.Length, 300, 700);

        var cut = LeaveRecordAudit.Serialize(entry, full.Length - 1);
        Assert.Equal(entry with { Via = "DELETE /api/manager/leaves/{id}" }, LeaveRecordAudit.Parse(cut));
        Assert.Null(LeaveRecordAudit.Parse("not json"));
    }
}
