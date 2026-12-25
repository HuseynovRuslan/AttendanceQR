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
///
/// G3b: the same converter read a comma list of names as their combination. The request's type now has a converter of
/// its own (SingleLeaveTypeConverter) that refuses a comma list and leaves everything else to the API's converter. The
/// same requests over HTTP, with MVC's real answers, are LeaveTypeHttpTests.
///
/// G3c: a request with no type at all was read as Vacation (0), the field's default. The field is now required.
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
    [InlineData("\"SICK\"", LeaveType.Sick)]
    [InlineData("\"bUsInEsStRiP\"", LeaveType.BusinessTrip)]
    [InlineData("\" Sick \"", LeaveType.Sick)]        // spaces round one name
    [InlineData("0", LeaveType.Vacation)]
    [InlineData("5", LeaveType.BusinessTrip)]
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
    [InlineData("\"   \"")]
    [InlineData("4.0")]
    [InlineData("true")]
    public void An_unknown_name_or_no_type_does_not_bind(string type)
    {
        // MVC answers these with its own 400 before either desk runs.
        Assert.ThrowsAny<JsonException>(() => Read(Body(type)));
    }

    [Theory]
    [InlineData("\"Sick, Rest\"")]      // 1 | 4 = 5: was read as BusinessTrip, a type nobody named
    [InlineData("\"Vacation, Sick\"")]  // 0 | 1 = 1: was read as Sick
    [InlineData("\"Vacation,Sick\"")]
    [InlineData("\"Sick,Sick\"")]       // 1 | 1 = 1: was read as Sick
    [InlineData("\"Unpaid, Rest\"")]    // 2 | 4 = 6: was read as an undefined 6, which the desks refused
    [InlineData("\"Sick\\u002C Rest\"")] // an escaped comma is a comma
    [InlineData("\"1,4\"")]             // numbers in a list never were read
    public void G3b_a_comma_list_of_names_does_not_bind(string type)
    {
        // The request's own converter refuses it, so MVC answers it as it answers an unknown name.
        Assert.ThrowsAny<JsonException>(() => Read(Body(type)));
    }

    [Fact]
    public void The_type_is_read_by_its_own_converter_whatever_the_global_settings_hold()
    {
        // Without the enum converter Program.cs adds, a plain enum is a number only; this field still reads names, still
        // refuses a list, and still leaves an undefined number to the desks.
        var plain = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        LeaveRecordRequest ReadPlain(string type) => JsonSerializer.Deserialize<LeaveRecordRequest>(Body(type), plain)!;

        Assert.Equal(LeaveType.Rest, ReadPlain("\"rest\"").Type);
        Assert.Equal(LeaveType.Rest, ReadPlain("\"4\"").Type);
        Assert.Equal((LeaveType)99, ReadPlain("99").Type);
        Assert.ThrowsAny<JsonException>(() => ReadPlain("\"Sick, Rest\""));
    }

    [Fact]
    public void The_type_is_written_as_its_name_as_before()
    {
        var request = LeaveWorld.Request([Guid.Empty], D, D, LeaveType.BusinessTrip);

        Assert.Contains("\"type\":\"BusinessTrip\"", JsonSerializer.Serialize(request, Http.Mvc), StringComparison.Ordinal);
    }

    [Fact]
    public void G3c_a_request_with_no_type_at_all_does_not_bind()
    {
        // Was read as the field's default, 0 — Vacation — and filed as one on both desks (found in 0D). A converter never
        // runs for a field that is not there, so the field is required instead; MVC answers it as any body it cannot read
        // (LeaveTypeHttpTests).
        var json = $$"""{"employeeId":"{{Guid.Empty}}","fromDate":"2031-03-10","toDate":"2031-03-10","note":null}""";

        var refused = Assert.ThrowsAny<JsonException>(() => Read(json));
        Assert.Contains("'type'", refused.Message, StringComparison.Ordinal);
        // Required under its own settings too, whatever the global ones hold.
        Assert.ThrowsAny<JsonException>(() =>
            JsonSerializer.Deserialize<LeaveRecordRequest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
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
