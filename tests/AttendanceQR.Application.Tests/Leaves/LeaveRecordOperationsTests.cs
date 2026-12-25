using AttendanceQR.Api;
using AttendanceQR.Api.Leaves;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0B — the shared leave operations on their own, below either desk: the order in which a request is checked,
/// what a desk's answer about a person turns into, that a batch which files nobody saves nothing, which days are rebuilt,
/// and that the response shapes are the ones the desks always sent. The desks themselves are pinned end to end by the
/// 0A tests beside this file; these say which part of that behaviour lives here.
/// </summary>
public class LeaveRecordOperationsTests
{
    private static readonly TimeZoneInfo Baku = ScheduleRevisions.Zone("Asia/Baku");

    /// <summary>A desk that answers from a fixed list and writes down what it was asked, in order. Asked again under the
    /// lock it lets through whom it let through before, but for <paramref name="revoked"/>.</summary>
    private sealed class FakeDesk(
        LeaveSkipReason notFiled, IReadOnlyDictionary<Guid, string> allowed, bool precheck = true, params Guid[] revoked)
        : ILeaveSubjects
    {
        public List<string> Calls { get; } = [];
        public List<IReadOnlyList<Guid>> AskedAgain { get; } = [];
        public LeaveSkipReason NotFiled => notFiled;

        public Task<bool> PrecheckAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
        {
            Calls.Add("precheck");
            return Task.FromResult(precheck);
        }

        public Task<string?> ResolveAsync(Guid id, CancellationToken ct)
        {
            Calls.Add("resolve");
            return Task.FromResult(allowed.TryGetValue(id, out var name) ? name : null);
        }

        public Task<IReadOnlySet<Guid>> StillAllowedAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
        {
            Calls.Add("again");
            AskedAgain.Add(ids.ToList());
            return Task.FromResult<IReadOnlySet<Guid>>(ids.Except(revoked).ToHashSet());
        }
    }

    private static (LeaveRecordOperations Ops, AppDbContext Db) Operations(LeaveWorld w)
    {
        var db = w.Context(LeaveWorld.TenantA);
        return (new LeaveRecordOperations(db, w.Summaries, Baku, null), db);
    }

    /// <summary>Somebody acting from a test: no route, no address.</summary>
    private static LeaveActor Actor(Guid by) => new(by, null, "test", null);

    private static Dictionary<Guid, string> Allow(params (Guid Id, string Name)[] people) =>
        people.ToDictionary(p => p.Id, p => p.Name);

    [Theory]
    [InlineData("backwards", LeaveCreateError.DateRangeInvalid, "")]
    [InlineData("367 days", LeaveCreateError.DateRangeTooLong, "")]
    [InlineData("nobody found", LeaveCreateError.EmployeeNotFound, "precheck")]
    [InlineData("long note", LeaveCreateError.NoteTooLong, "precheck")]
    public async Task A_refused_request_writes_nothing_and_asks_the_desk_only_what_comes_before_the_refusal(
        string how, LeaveCreateError expected, string asked)
    {
        using var w = new LeaveWorld();
        var (ops, _) = Operations(w);
        var day = LeaveWorld.Today.AddDays(-3);
        var (from, to, note) = how switch
        {
            "backwards" => (day, day.AddDays(-1), (string?)null),
            "367 days" => (day.AddDays(-366), day, null),
            "long note" => (day, day, new string('x', 501)),
            _ => (day, day, null),
        };
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotFound, Allow((w.Staff1, "Birinci İşçi")), precheck: how != "nobody found");

        var result = await ops.CreateAsync(LeaveWorld.Request([w.Staff1], from, to, note: note), desk, Actor(w.Admin), default);

        Assert.Equal(expected, result.Error);
        Assert.Empty(result.Created);
        Assert.Empty(result.Skipped);
        Assert.Equal(asked, string.Join(",", desk.Calls));
        Assert.Empty(w.AllLeaves());
        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
    }

    [Fact]
    public async Task An_undefined_type_is_refused_after_the_dates_and_before_the_desk_is_asked_anything()
    {
        // HR Faza 0D, G3.
        using var w = new LeaveWorld();
        var (ops, _) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotFound, Allow((w.Staff1, "Birinci İşçi")));

        var result = await ops.CreateAsync(
            LeaveWorld.Request([w.Staff1], LeaveWorld.Future, LeaveWorld.Future, (LeaveType)99), desk, Actor(w.Admin), default);

        Assert.Equal(LeaveCreateError.LeaveTypeInvalid, result.Error);
        Assert.Empty(desk.Calls);
        Assert.Empty(w.AllLeaves());
        Assert.Equal("""{"error":"LeaveTypeInvalid"}""", Http.Json(new OkObjectResult(LeaveResponses.Refusal(LeaveCreateError.LeaveTypeInvalid))));
    }

    [Fact]
    public async Task A_leave_gone_by_the_time_it_is_removed_is_reported_as_not_removed_and_nothing_is_written()
    {
        // HR Faza 0D, G2: the desk found it, another removal committed before this one held the person's lock.
        using var w = new LeaveWorld();
        var seeded = w.Seed(w.Staff1, LeaveWorld.Today.AddDays(-3), LeaveWorld.Today.AddDays(-2));
        var (ops, db) = Operations(w);
        var found = db.LeaveRecords.Single(l => l.Id == seeded.Id);
        w.Update(other => other.LeaveRecords.Remove(other.LeaveRecords.Single(l => l.Id == seeded.Id)));

        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotFound, Allow());
        Assert.Equal(LeaveRemoval.Gone, await ops.RemoveAsync(found, desk, Actor(w.Admin), default));
        Assert.Empty(desk.Calls); // gone is gone: nobody to ask about

        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
        using var check = w.Context(LeaveWorld.TenantA);
        Assert.Empty(check.AuditLogs.ToList());
    }

    [Fact]
    public async Task Each_person_is_put_to_the_desk_in_turn_and_one_it_refuses_is_skipped_with_the_desks_reason()
    {
        using var w = new LeaveWorld();
        var (ops, _) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotManaged, Allow((w.Staff1, "Birinci İşçi")));

        var result = await ops.CreateAsync(
            LeaveWorld.Request([w.Staff2, w.Staff1], LeaveWorld.Future, LeaveWorld.Future, LeaveType.Sick, note: "  arayış  "),
            desk, Actor(w.Manager), default);

        Assert.Null(result.Error);
        // Asked again once, under the lock, about the one it let through.
        Assert.Equal("precheck,resolve,resolve,again", string.Join(",", desk.Calls));
        Assert.Equal([[w.Staff1]], desk.AskedAgain);
        Assert.Equal(new LeaveSkip(w.Staff2, "", LeaveSkipReason.EmployeeNotManaged), Assert.Single(result.Skipped));
        var filed = Assert.Single(result.Created);
        var row = Assert.Single(w.AllLeaves());
        Assert.Equal(new LeaveFiled(row.Id, w.Staff1, "Birinci İşçi"), filed);
        Assert.Equal((w.Staff1, LeaveType.Sick, "arayış", w.Manager), (row.EmployeeId, row.Type, row.Note, row.CreatedByEmployeeId));
    }

    [Fact]
    public async Task A_person_already_off_on_one_of_the_days_is_skipped_with_the_leave_they_hold()
    {
        using var w = new LeaveWorld();
        var held = w.Seed(w.Staff1, LeaveWorld.Future.AddDays(-2), LeaveWorld.Future, LeaveType.Rest);
        var (ops, _) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotFound, Allow((w.Staff1, "Birinci İşçi"), (w.Staff2, "İkinci İşçi")));

        var result = await ops.CreateAsync(
            LeaveWorld.Request([w.Staff1, w.Staff2], LeaveWorld.Future, LeaveWorld.Future.AddDays(1)), desk, Actor(w.Admin), default);

        var skip = Assert.Single(result.Skipped);
        Assert.Equal((w.Staff1, "Birinci İşçi", LeaveSkipReason.Overlaps, held.Id), (skip.EmployeeId, skip.FullName, skip.Reason, skip.Conflict!.Id));
        Assert.Equal(w.Staff2, Assert.Single(result.Created).EmployeeId);
    }

    [Fact]
    public async Task A_batch_that_files_nobody_saves_nothing_and_rebuilds_nothing()
    {
        using var w = new LeaveWorld();
        var past = LeaveWorld.Today.AddDays(-5);
        w.Seed(w.Staff1, past, past.AddDays(1));
        var (ops, _) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotFound, Allow((w.Staff1, "Birinci İşçi")));

        var result = await ops.CreateAsync(LeaveWorld.Request([w.Staff1, Guid.NewGuid()], past, past), desk, Actor(w.Admin), default);

        Assert.Null(result.Error);
        Assert.Empty(result.Created);
        Assert.Equal([LeaveSkipReason.EmployeeNotFound, LeaveSkipReason.Overlaps], result.Skipped.Select(s => s.Reason).Order());
        Assert.Single(w.AllLeaves());
        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
    }

    [Fact]
    public async Task Filing_rebuilds_the_past_days_of_the_range_only_and_clears_their_notes()
    {
        using var w = new LeaveWorld();
        var today = LeaveWorld.Today;
        var (ops, _) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotFound, Allow((w.Staff1, "Birinci İşçi")));

        await ops.CreateAsync(LeaveWorld.Request([w.Staff1], today.AddDays(-2), today.AddDays(1)), desk, Actor(w.Admin), default);

        Assert.Equal([today.AddDays(-2), today.AddDays(-1)], w.Summaries.Rebuilt);
        Assert.Empty(w.AllNotes());
        Assert.Single(w.AllLeaves());
    }

    [Fact]
    public async Task Removing_a_leave_deletes_it_and_rebuilds_its_past_days()
    {
        using var w = new LeaveWorld();
        var today = LeaveWorld.Today;
        var seeded = w.Seed(w.Staff1, today.AddDays(-3), today.AddDays(2));
        var (ops, db) = Operations(w);

        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotFound, Allow());
        Assert.Equal(LeaveRemoval.Removed,
            await ops.RemoveAsync(db.LeaveRecords.Single(l => l.Id == seeded.Id), desk, Actor(w.Admin), default));
        Assert.Equal([[w.Staff1]], desk.AskedAgain);

        Assert.Empty(w.AllLeaves());
        Assert.Equal([today.AddDays(-3), today.AddDays(-2), today.AddDays(-1)], w.Summaries.Rebuilt);
        Assert.Empty(w.AllNotes());
    }

    [Fact]
    public async Task The_company_desk_reaches_this_company_only_and_refuses_a_batch_of_nobody()
    {
        using var w = new LeaveWorld();
        var desk = new CompanyLeaveSubjects(w.Context(LeaveWorld.TenantA));

        Assert.Equal(LeaveSkipReason.EmployeeNotFound, desk.NotFiled);
        Assert.False(await desk.PrecheckAsync([w.StaffB, Guid.NewGuid()], default));
        Assert.True(await desk.PrecheckAsync([w.Staff1, w.StaffB, w.Inactive, w.Operator], default));
        Assert.Equal("Birinci İşçi", await desk.ResolveAsync(w.Staff1, default));
        Assert.Equal("Deaktiv İşçi", await desk.ResolveAsync(w.Inactive, default));
        Assert.Null(await desk.ResolveAsync(w.StaffB, default));
        // Never narrowed under the lock: the company is this desk's reach (left as it was in 0D).
        Assert.True((await desk.StillAllowedAsync([w.Staff1, w.Operator], default)).SetEquals([w.Staff1, w.Operator]));
    }

    [Fact]
    public async Task The_managed_desk_reads_nothing_up_front_and_names_whom_its_gate_lets_through()
    {
        using var w = new LeaveWorld();
        var asked = new List<Guid>();
        var askedAgain = new List<IReadOnlyList<Guid>>();
        var desk = new ManagedLeaveSubjects(id =>
        {
            asked.Add(id);
            return Task.FromResult(id == w.Staff1 ? new Employee { Id = id, FullName = "Birinci İşçi" } : null);
        }, (ids, _) =>
        {
            askedAgain.Add(ids);
            return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { w.Staff2 });
        });

        Assert.Equal(LeaveSkipReason.EmployeeNotManaged, desk.NotFiled);
        Assert.True(await desk.PrecheckAsync([w.Staff1, w.StaffA2], default));
        Assert.Empty(asked);
        Assert.Equal("Birinci İşçi", await desk.ResolveAsync(w.Staff1, default));
        Assert.Null(await desk.ResolveAsync(w.StaffA2, default));
        Assert.Equal([w.Staff1, w.StaffA2], asked);
        // Asked again, it answers with what its second function reads — not with the gate's answer.
        Assert.Equal([w.Staff2], await desk.StillAllowedAsync([w.Staff1, w.Staff2], default));
        Assert.Equal([[w.Staff1, w.Staff2]], askedAgain);
    }

    [Fact]
    public async Task A_person_the_desk_no_longer_allows_once_the_lock_is_held_is_skipped_with_its_reason_and_the_rest_are_filed()
    {
        // HR Faza 0D: the gate let both through; asked again under the lock, the desk refuses Staff1 — moved out of its
        // reach while the request waited. Staff1 is skipped as the gate skips, and gets no leave and no audit row.
        using var w = new LeaveWorld();
        var (ops, _) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotManaged,
            Allow((w.Staff1, "Birinci İşçi"), (w.Staff2, "İkinci İşçi")), revoked: w.Staff1);

        var result = await ops.CreateAsync(LeaveWorld.Request([w.Staff1, w.Staff2], LeaveWorld.Future, LeaveWorld.Future),
            desk, Actor(w.Manager), default);

        Assert.Null(result.Error);
        Assert.Equal([w.Staff2], result.Created.Select(c => c.EmployeeId));
        Assert.Equal([(w.Staff1, LeaveSkipReason.EmployeeNotManaged)], result.Skipped.Select(s => (s.EmployeeId, s.Reason)));
        Assert.Equal([w.Staff2], w.AllLeaves().Select(l => l.EmployeeId));
        using var check = w.Context(LeaveWorld.TenantA);
        Assert.Equal([w.Staff2], check.AuditLogs.AsEnumerable().Select(a => a.EmployeeId));
    }

    [Fact]
    public async Task A_batch_whose_every_person_is_refused_once_the_lock_is_held_writes_nothing()
    {
        using var w = new LeaveWorld();
        var (ops, _) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotManaged, Allow((w.Staff1, "Birinci İşçi")), revoked: w.Staff1);

        var result = await ops.CreateAsync(LeaveWorld.Request([w.Staff1], LeaveWorld.Today.AddDays(-3), LeaveWorld.Today.AddDays(-3)),
            desk, Actor(w.Manager), default);

        Assert.Empty(result.Created);
        Assert.Equal([LeaveSkipReason.EmployeeNotManaged], result.Skipped.Select(s => s.Reason));
        Assert.Empty(w.AllLeaves());
        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
        using var check = w.Context(LeaveWorld.TenantA);
        Assert.Empty(check.AuditLogs.ToList());
    }

    [Fact]
    public async Task A_removal_the_desk_no_longer_allows_once_the_lock_is_held_keeps_the_leave_and_writes_nothing()
    {
        using var w = new LeaveWorld();
        var seeded = w.Seed(w.Staff1, LeaveWorld.Today.AddDays(-3), LeaveWorld.Today.AddDays(-2));
        var (ops, db) = Operations(w);
        var desk = new FakeDesk(LeaveSkipReason.EmployeeNotManaged, Allow(), revoked: w.Staff1);

        Assert.Equal(LeaveRemoval.NotAllowed,
            await ops.RemoveAsync(db.LeaveRecords.Single(l => l.Id == seeded.Id), desk, Actor(w.Manager), default));

        Assert.Equal([seeded.Id], w.AllLeaves().Select(l => l.Id));
        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
        using var check = w.Context(LeaveWorld.TenantA);
        Assert.Empty(check.AuditLogs.ToList());
    }

    [Fact]
    public void The_responses_keep_both_shapes_of_a_skipped_row_and_the_limit_on_a_long_note()
    {
        using var w = new LeaveWorld();
        var clash = new LeaveRecord { EmployeeId = w.Inactive, FromDate = new DateOnly(2031, 3, 8), ToDate = new DateOnly(2031, 3, 12), Type = LeaveType.Sick };
        var result = new LeaveCreateResult(null,
            [new LeaveFiled(Guid.NewGuid(), w.Staff1, "Birinci İşçi")],
            [new LeaveSkip(w.Staff2, "", LeaveSkipReason.EmployeeNotManaged), new LeaveSkip(w.Inactive, "Deaktiv İşçi", LeaveSkipReason.Overlaps, clash)]);
        var request = LeaveWorld.Request([w.Staff1], LeaveWorld.Future, LeaveWorld.Future.AddDays(1));

        Assert.Equal(
            """{"created":[{"id":"#id","employeeId":"Staff1","fullName":"Birinci İşçi"}],"skipped":[{"employeeId":"Staff2","fullName":"","reason":"EmployeeNotManaged"},{"employeeId":"Inactive","fullName":"Deaktiv İşçi","reason":"Overlaps","conflictType":"Sick","conflictFrom":"2031-03-08","conflictTo":"2031-03-12"}],"fromDate":"2031-03-10","toDate":"2031-03-11","type":"Vacation"}""",
            Http.Contract(new OkObjectResult(LeaveResponses.Batch(result, request)), w.Names));
        Assert.Equal("""{"error":"NoteTooLong","max":500}""", Http.Json(new OkObjectResult(LeaveResponses.Refusal(LeaveCreateError.NoteTooLong))));
        Assert.Equal("""{"error":"DateRangeTooLong"}""", Http.Json(new OkObjectResult(LeaveResponses.Refusal(LeaveCreateError.DateRangeTooLong))));
    }
}
