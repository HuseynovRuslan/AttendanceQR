using System.Text.Json;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Enums;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// G3 — a leave type that is not one of the six. The request is read with the API's enum converter (Program.cs, left
/// as it is), which takes any number, bare or in quotes: until HR Faza 0D a 99 was filed, stored, listed and counted as
/// leave. Since 0D both desks refuse it with 400 «LeaveTypeInvalid» before anything is read, locked or written
/// (LeaveRecordOperations). Rows stored before that are left exactly as they are — nothing changes or removes them on its
/// own — and are still listed, still clash, still count as leave, and can still be removed by hand.
/// </summary>
public class LeaveTypeValueTests
{
    private static readonly DateOnly D = LeaveWorld.Future;

    private static LeaveRecordRequest Read(string json) => JsonSerializer.Deserialize<LeaveRecordRequest>(json, Http.Mvc)!;

    private static string Body(string type) =>
        $$"""{"employeeId":"{{Guid.Empty}}","fromDate":"2031-03-10","toDate":"2031-03-10","type":{{type}},"note":null}""";

    /// <summary>The request as the API reads it from <paramref name="type"/>, addressed to <paramref name="who"/>.</summary>
    private static LeaveRecordRequest Read(string type, Guid who) => Read(Body(type)) with { EmployeeId = who, EmployeeIds = [who] };

    // ─── what the converter reads — why the desks must check ─────────────────────────────────────────

    [Theory]
    [InlineData("\"Vacation\"", LeaveType.Vacation)]
    [InlineData("\"sick\"", LeaveType.Sick)]          // the name is read case-blind
    [InlineData("4", LeaveType.Rest)]                 // a defined number is a type
    [InlineData("\"4\"", LeaveType.Rest)]             // in quotes too
    [InlineData("99", (LeaveType)99)]                 // so is an undefined one: the converter does not check
    [InlineData("-1", (LeaveType)(-1))]
    [InlineData("\"99\"", (LeaveType)99)]
    [InlineData("\"6\"", (LeaveType)6)]
    public void The_request_reads_names_and_any_number_bare_or_quoted(string type, LeaveType expected)
    {
        Assert.Equal(expected, Read(Body(type)).Type);
    }

    [Theory]
    [InlineData("\"Holiday\"")]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("4.0")]
    [InlineData("true")]
    public void An_unknown_name_or_no_type_does_not_bind(string type)
    {
        // MVC answers these with its own 400 before either desk runs.
        Assert.ThrowsAny<JsonException>(() => Read(Body(type)));
    }

    [Theory]
    [Trait("Category", "KnownGap")]
    [InlineData("\"Sick, Rest\"", LeaveType.BusinessTrip)]   // 1 | 4 = 5: a type nobody named
    [InlineData("\"Vacation,Sick\"", LeaveType.Sick)]        // 0 | 1 = 1
    [InlineData("\"Unpaid, Rest\"", (LeaveType)6)]           // 2 | 4 = 6: undefined, and refused by the desks
    public void G3b_a_comma_list_of_names_is_read_as_their_combination(string type, LeaveType expected)
    {
        // Found in 0D, not fixed: the converter reads a list of names as their bitwise OR, and when that is one of the six
        // the desks cannot tell it from a type sent as itself — "Sick, Rest" is filed as BusinessTrip. Only a caller
        // writing the request by hand can send it (the screens send one name), and it stores a defined type. Refusing it
        // needs a converter on this field or a change to the global one; the owner decides whether it is worth one.
        Assert.Equal(expected, Read(Body(type)).Type);
    }

    // ─── what the desks do with it ───────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(99)]
    [InlineData(-1)]
    [InlineData(6)]
    public async Task G3_the_admin_desk_refuses_an_undefined_type_and_writes_nothing(int value)
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D, (LeaveType)value));

        Assert.Equal(400, Http.Status(result));
        Assert.Equal("""{"error":"LeaveTypeInvalid"}""", Http.Json(result));
        Assert.Empty(w.AllLeaves());
        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
        using var db = w.Context(LeaveWorld.TenantA);
        Assert.Empty(db.AuditLogs.ToList());
    }

    [Theory]
    [InlineData(99)]
    [InlineData(-1)]
    [InlineData(6)]
    public async Task G3_the_manager_desk_refuses_an_undefined_type_too(int value)
    {
        using var w = new LeaveWorld();

        var result = await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1], D, D, (LeaveType)value));

        Assert.Equal(400, Http.Status(result));
        Assert.Equal("LeaveTypeInvalid", Http.Error(result));
        Assert.Empty(w.AllLeaves());
        using var db = w.Context(LeaveWorld.TenantA);
        Assert.Empty(db.AuditLogs.ToList());
    }

    [Theory]
    [InlineData("0", 200)]
    [InlineData("5", 200)]
    [InlineData("\"Vacation\"", 200)]
    [InlineData("\"sick\"", 200)]
    [InlineData("\"BusinessTrip\"", 200)]
    [InlineData("\"4\"", 200)]
    [InlineData("6", 400)]
    [InlineData("99", 400)]
    [InlineData("-1", 400)]
    [InlineData("\"99\"", 400)]
    [InlineData("\"6\"", 400)]
    [InlineData("\"-1\"", 400)]
    [InlineData("\"Unpaid, Rest\"", 400)]
    public async Task Both_desks_take_every_defined_type_in_either_form_and_refuse_every_other_number(string type, int expected)
    {
        using var w = new LeaveWorld();

        var admins = await w.AdminDesk().Create(Read(type, w.Staff1));
        var managers = await w.Desk().CreateLeave(Read(type, w.Staff2));

        Assert.Equal((expected, expected), (Http.Status(admins), Http.Status(managers)));
        if (expected == 400)
        {
            Assert.Equal(("LeaveTypeInvalid", "LeaveTypeInvalid"), (Http.Error(admins), Http.Error(managers)));
            Assert.Empty(w.AllLeaves());
        }
        else
        {
            var type1 = Read(Body(type)).Type;
            Assert.All(w.AllLeaves(), l => Assert.Equal(type1, l.Type));
            Assert.Equal(2, w.AllLeaves().Count);
        }
    }

    [Fact]
    public async Task G3_a_bad_type_is_refused_after_bad_dates_and_before_anybody_is_looked_up()
    {
        using var w = new LeaveWorld();

        var backwards = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D.AddDays(-1), (LeaveType)99));
        var nobody = await w.AdminDesk().Create(LeaveWorld.Request([Guid.NewGuid()], D, D, (LeaveType)99));

        Assert.Equal("DateRangeInvalid", Http.Error(backwards));
        Assert.Equal("LeaveTypeInvalid", Http.Error(nobody));
    }

    // ─── rows stored before the check ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task G3_a_type_stored_before_the_check_is_still_listed_as_its_number_and_still_blocks_other_leave_on_its_days()
    {
        using var w = new LeaveWorld();
        w.Seed(w.Staff1, D, D, (LeaveType)99);

        var listed = Http.Body(await w.AdminDesk().List(null, null, null))[0].GetProperty("type").GetString();
        var clash = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D));

        Assert.Equal("99", listed);
        Assert.Equal(409, Http.Status(clash));
        Assert.Equal("99", Http.Body(clash).GetProperty("skipped")[0].GetProperty("conflictType").GetString());
    }

    [Fact]
    public async Task G3_a_leave_stored_with_an_undefined_type_can_still_be_removed_by_hand()
    {
        using var w = new LeaveWorld();
        var stored = w.Seed(w.Staff1, D, D, (LeaveType)99);

        Assert.Equal(200, Http.Status(await w.AdminDesk().Delete(stored.Id)));

        Assert.Empty(w.AllLeaves());
    }

    [Fact]
    public void G3_an_undefined_type_counts_as_leave_in_the_daily_status()
    {
        Assert.Equal(DailySummaryStatus.OnLeave, AttendanceCalculator.ResolveNoRecordStatus(true, (LeaveType)99));
        Assert.Equal(DailySummaryStatus.OnLeave, AttendanceCalculator.ResolveNoRecordStatus(false, (LeaveType)99));
    }
}
