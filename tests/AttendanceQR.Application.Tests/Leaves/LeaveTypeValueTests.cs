using System.Text.Json;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Application.Reporting;
using AttendanceQR.Domain.Enums;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0A, G3 — a leave type that is not one of the six. Neither desk checks the value: the request is read with
/// the API's enum converter, which takes a bare number, so a 99 is filed, stored, listed and counted as leave. These
/// tests record that today's behaviour is a gap, not a rule: the owner decided (23.12.2026) it is fixed separately (0D),
/// and the change that fixes it turns these assertions round on purpose.
/// </summary>
[Trait("Category", "KnownGap")]
public class LeaveTypeValueTests
{
    private static readonly DateOnly D = LeaveWorld.Future;

    private static LeaveRecordRequest Read(string json) => JsonSerializer.Deserialize<LeaveRecordRequest>(json, Http.Mvc)!;

    private static string Body(string type) =>
        $$"""{"employeeId":"{{Guid.Empty}}","fromDate":"2031-03-10","toDate":"2031-03-10","type":{{type}},"note":null}""";

    [Theory]
    [InlineData("\"Vacation\"", LeaveType.Vacation)]
    [InlineData("\"sick\"", LeaveType.Sick)]          // the name is read case-blind
    [InlineData("4", LeaveType.Rest)]                 // a defined number is a type
    [InlineData("99", (LeaveType)99)]                 // G3: so is an undefined one
    [InlineData("-1", (LeaveType)(-1))]
    public void G3_the_request_reads_names_and_any_number(string type, LeaveType expected)
    {
        Assert.Equal(expected, Read(Body(type)).Type);
    }

    [Theory]
    [InlineData("\"Holiday\"")]
    [InlineData("null")]
    public void An_unknown_name_or_no_type_does_not_bind(string type)
    {
        Assert.ThrowsAny<JsonException>(() => Read(Body(type)));
    }

    [Theory]
    [InlineData(99)]
    [InlineData(-1)]
    [InlineData(6)]
    public async Task G3_the_admin_desk_files_an_undefined_type_as_given(int value)
    {
        using var w = new LeaveWorld();

        var result = await w.AdminDesk().Create(LeaveWorld.Request([w.Staff1], D, D, (LeaveType)value));

        Assert.Equal(200, Http.Status(result));
        // Written back as the number in quotes: a name where the screens expect one of six.
        Assert.Equal($"\"{value}\"", Http.Body(result).GetProperty("type").GetRawText());
        Assert.Equal((LeaveType)value, Assert.Single(w.AllLeaves()).Type);
    }

    [Fact]
    public async Task G3_the_manager_desk_files_an_undefined_type_too()
    {
        using var w = new LeaveWorld();

        Assert.Equal(200, Http.Status(await w.Desk().CreateLeave(LeaveWorld.Request([w.Staff1], D, D, (LeaveType)99))));
        Assert.Equal((LeaveType)99, Assert.Single(w.AllLeaves()).Type);
    }

    [Fact]
    public async Task G3_an_undefined_type_is_listed_as_its_number_and_blocks_other_leave_on_its_days()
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
    public void G3_an_undefined_type_counts_as_leave_in_the_daily_status()
    {
        Assert.Equal(DailySummaryStatus.OnLeave, AttendanceCalculator.ResolveNoRecordStatus(true, (LeaveType)99));
        Assert.Equal(DailySummaryStatus.OnLeave, AttendanceCalculator.ResolveNoRecordStatus(false, (LeaveType)99));
    }
}
