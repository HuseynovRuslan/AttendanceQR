using System.Text.Json;
using System.Text.RegularExpressions;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Leaves;

/// <summary>
/// HR Faza 0D, G3, G3b and G3c over HTTP: the type of a leave request as a client sends it, through MVC's own JSON
/// reading and [ApiController]'s 400, on both desks (<see cref="LeaveHttpHost"/>). One type is filed; a comma list of
/// names is refused with the 400 an unknown name has always had (SingleLeaveTypeConverter); a request with no type at all
/// is refused with MVC's 400 too (the field is required); a number the enum does not name is refused by the desk with
/// «LeaveTypeInvalid». Nothing refused writes a leave, an audit row or a rebuild note, or asks for a rebuild. The day is
/// in the past on purpose: a request that got through would have left all four.
/// </summary>
public class LeaveTypeHttpTests
{
    private static readonly DateOnly Day = LeaveWorld.Today.AddDays(-3);

    private static readonly AuditEventType[] LeaveEvents = [AuditEventType.LeaveRecordCreated, AuditEventType.LeaveRecordDeleted];

    /// <summary>A filing for Staff1 on <see cref="Day"/>; <paramref name="type"/> is the raw JSON value, or null for no type.</summary>
    private static string Body(LeaveWorld w, string? type) =>
        $$"""{"employeeId":"{{w.Staff1}}","employeeIds":["{{w.Staff1}}"],"fromDate":"{{Iso(Day)}}","toDate":"{{Iso(Day)}}"{{(type is null ? "" : $",\"type\":{type}")}},"note":null}""";

    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<LeaveHttpHost.Answer> FileAsync(LeaveWorld w, string desk, string? type)
    {
        await using var host = await LeaveHttpHost.StartAsync(t => w.Context(t), w.Summaries, w.Options);
        return desk switch
        {
            "admin" => await host.PostAsync("/api/admin/leaves", Body(w, type), w.Admin, EmployeeRole.Admin, LeaveWorld.TenantA),
            "manager" => await host.PostAsync("/api/manager/leaves", Body(w, type), w.Manager, EmployeeRole.Manager, LeaveWorld.TenantA),
            _ => throw new ArgumentOutOfRangeException(nameof(desk)),
        };
    }

    private static List<AttendanceQR.Domain.Entities.AuditLog> LeaveAudit(LeaveWorld w)
    {
        using var db = w.Context(LeaveWorld.TenantA);
        return db.AuditLogs.IgnoreQueryFilters().AsNoTracking().Where(a => LeaveEvents.Contains(a.EventType)).ToList();
    }

    private static void AssertNothingWritten(LeaveWorld w)
    {
        Assert.Empty(w.AllLeaves());
        Assert.Empty(LeaveAudit(w));
        Assert.Empty(w.AllNotes());
        Assert.Empty(w.Summaries.Rebuilt);
    }

    /// <summary>The body with what changes from request to request — the position in the line, the trace id — taken out.</summary>
    private static string Shape(string body) =>
        Regex.Replace(Regex.Replace(body, "BytePositionInLine: \\d+", "BytePositionInLine: #"), "\"traceId\":\"[^\"]+\"", "\"traceId\":\"#\"");

    // ─── refused ─────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("admin", "\"Sick, Rest\"")]      // 1 | 4 — was filed as BusinessTrip
    [InlineData("admin", "\"Vacation, Sick\"")]  // 0 | 1 — was filed as Sick
    [InlineData("admin", "\"Sick,Sick\"")]       // 1 | 1 — was filed as Sick
    [InlineData("admin", "\"Unpaid, Rest\"")]    // 2 | 4 = 6 — was refused as LeaveTypeInvalid
    [InlineData("admin", "\"Sick\\u002C Rest\"")] // the comma escaped
    [InlineData("manager", "\"Sick, Rest\"")]
    [InlineData("manager", "\"Vacation, Sick\"")]
    [InlineData("manager", "\"Sick,Sick\"")]
    [InlineData("manager", "\"Unpaid, Rest\"")]
    [InlineData("manager", "\"Sick\\u002C Rest\"")]
    public async Task G3b_a_comma_list_of_names_is_refused_with_the_400_an_unknown_name_gets_and_writes_nothing(string desk, string type)
    {
        using var w = new LeaveWorld();
        using var unknown = new LeaveWorld();

        var answer = await FileAsync(w, desk, type);
        var holiday = await FileAsync(unknown, desk, "\"Holiday\"");

        Assert.Equal(400, answer.Status);
        Assert.Equal("application/problem+json", answer.ContentType?.MediaType);
        // The body is MVC's, as for any JSON it cannot read — field for field what "Holiday" has always been answered with.
        Assert.Equal(
            """{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"request":["The request field is required."],"$.type":["The JSON value could not be converted to AttendanceQR.Api.Contracts.LeaveRecordRequest. Path: $.type | LineNumber: 0 | BytePositionInLine: #."]},"traceId":"#"}""",
            Shape(answer.Body));
        Assert.Equal(Shape(holiday.Body), Shape(answer.Body));
        AssertNothingWritten(w);
    }

    [Theory]
    [InlineData("admin", "\"99\"")]
    [InlineData("admin", "99")]
    [InlineData("admin", "-1")]
    [InlineData("admin", "6")]
    [InlineData("manager", "\"99\"")]
    [InlineData("manager", "99")]
    [InlineData("manager", "-1")]
    [InlineData("manager", "6")]
    public async Task G3_a_number_the_enum_does_not_name_bare_or_quoted_is_refused_by_the_desk_and_writes_nothing(string desk, string type)
    {
        using var w = new LeaveWorld();

        var answer = await FileAsync(w, desk, type);

        Assert.Equal(400, answer.Status);
        Assert.Equal("application/json", answer.ContentType?.MediaType);
        Assert.Equal("""{"error":"LeaveTypeInvalid"}""", answer.Body);
        AssertNothingWritten(w);
    }

    [Theory]
    [InlineData("admin", "\"\"")]
    [InlineData("admin", "\"   \"")]
    [InlineData("admin", "null")]
    [InlineData("manager", "\"\"")]
    [InlineData("manager", "\"   \"")]
    [InlineData("manager", "null")]
    public async Task An_empty_blank_or_null_type_is_refused_as_it_always_was_and_writes_nothing(string desk, string type)
    {
        using var w = new LeaveWorld();

        var answer = await FileAsync(w, desk, type);

        Assert.Equal(400, answer.Status);
        Assert.Equal("application/problem+json", answer.ContentType?.MediaType);
        var errors = JsonDocument.Parse(answer.Body).RootElement.GetProperty("errors");
        Assert.Equal(["$.type", "request"], errors.EnumerateObject().Select(e => e.Name).Order());
        AssertNothingWritten(w);
    }

    // ─── filed ───────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("admin", "\"Sick\"", LeaveType.Sick)]
    [InlineData("admin", "\"sick\"", LeaveType.Sick)]                  // a name is read case-blind
    [InlineData("admin", "\"SICK\"", LeaveType.Sick)]
    [InlineData("admin", "\"bUsInEsStRiP\"", LeaveType.BusinessTrip)]
    [InlineData("admin", "\" Sick \"", LeaveType.Sick)]                // spaces round one name, as before
    [InlineData("admin", "0", LeaveType.Vacation)]
    [InlineData("admin", "1", LeaveType.Sick)]
    [InlineData("admin", "2", LeaveType.Unpaid)]
    [InlineData("admin", "3", LeaveType.Permission)]
    [InlineData("admin", "4", LeaveType.Rest)]
    [InlineData("admin", "5", LeaveType.BusinessTrip)]
    [InlineData("admin", "\"4\"", LeaveType.Rest)]                     // a number in quotes, as before
    [InlineData("manager", "\"Rest\"", LeaveType.Rest)]
    [InlineData("manager", "\"rest\"", LeaveType.Rest)]
    [InlineData("manager", "\"PERMISSION\"", LeaveType.Permission)]
    [InlineData("manager", "\"businesstrip\"", LeaveType.BusinessTrip)]
    [InlineData("manager", "0", LeaveType.Vacation)]
    [InlineData("manager", "1", LeaveType.Sick)]
    [InlineData("manager", "2", LeaveType.Unpaid)]
    [InlineData("manager", "3", LeaveType.Permission)]
    [InlineData("manager", "4", LeaveType.Rest)]
    [InlineData("manager", "5", LeaveType.BusinessTrip)]
    [InlineData("manager", "\"5\"", LeaveType.BusinessTrip)]
    public async Task One_type_by_name_in_any_case_or_by_number_is_filed_as_that_type(string desk, string type, LeaveType expected)
    {
        using var w = new LeaveWorld();

        var answer = await FileAsync(w, desk, type);

        Assert.Equal(200, answer.Status);
        Assert.Equal(expected.ToString(), JsonDocument.Parse(answer.Body).RootElement.GetProperty("type").GetString());
        var leave = Assert.Single(w.AllLeaves());
        Assert.Equal((w.Staff1, expected), (leave.EmployeeId, leave.Type));
        Assert.Equal(AuditEventType.LeaveRecordCreated, Assert.Single(LeaveAudit(w)).EventType);
        Assert.Equal([Day], w.Summaries.Rebuilt);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("manager")]
    public async Task G3c_a_request_with_no_type_at_all_is_refused_with_a_400_and_writes_nothing(string desk)
    {
        // Was filed as Vacation (found in 0D): a field that is not there was read as its default, 0. The type is now
        // required (LeaveRecordRequest), and MVC answers its absence as it answers any body it cannot read.
        using var w = new LeaveWorld();

        var answer = await FileAsync(w, desk, type: null);

        Assert.Equal(400, answer.Status);
        Assert.Equal("application/problem+json", answer.ContentType?.MediaType);
        // MVC's answer for a body it cannot read; the error sits on "$" (the whole body), not on "$.type".
        Assert.Equal(
            """{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"$":["JSON deserialization for type 'AttendanceQR.Api.Contracts.LeaveRecordRequest' was missing required properties including: 'type'."],"request":["The request field is required."]},"traceId":"#"}""",
            Shape(answer.Body));
        AssertNothingWritten(w);
    }

    [Theory]
    [InlineData("admin", "Type")]
    [InlineData("admin", "TYPE")]
    [InlineData("manager", "Type")]
    [InlineData("manager", "TYPE")]
    public async Task The_type_is_found_whatever_the_case_of_its_field_name_as_before(string desk, string field)
    {
        // Required means present under any spelling MVC has always matched (its JSON reads field names case-blind).
        using var w = new LeaveWorld();
        await using var host = await LeaveHttpHost.StartAsync(t => w.Context(t), w.Summaries, w.Options);
        var body = Body(w, "\"Rest\"").Replace("\"type\":", $"\"{field}\":", StringComparison.Ordinal);

        var answer = desk == "admin"
            ? await host.PostAsync("/api/admin/leaves", body, w.Admin, EmployeeRole.Admin, LeaveWorld.TenantA)
            : await host.PostAsync("/api/manager/leaves", body, w.Manager, EmployeeRole.Manager, LeaveWorld.TenantA);

        Assert.Equal(200, answer.Status);
        Assert.Equal(LeaveType.Rest, Assert.Single(w.AllLeaves()).Type);
    }

    // ─── the host is the API ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_host_these_tests_run_on_registers_mvc_and_its_json_exactly_as_program_does()
    {
        var program = RepoFile("src", "AttendanceQR.Api", "Program.cs");
        var host = RepoFile("tests", "AttendanceQR.Application.Tests", "Leaves", "LeaveHttpHost.cs");
        var mvc = Regex.Replace(LeaveHttpHost.ProgramJson, "\\s+", "");

        Assert.Contains(mvc, Regex.Replace(program, "\\s+", ""), StringComparison.Ordinal);
        Assert.Contains(mvc.TrimEnd(';'), Regex.Replace(host, "\\s+", ""), StringComparison.Ordinal);
        // Nothing else that would change what these tests see: no other JSON setting, no reshaped automatic 400.
        Assert.Single(Regex.Matches(program, "JsonSerializerOptions"));
        Assert.DoesNotContain("ConfigureApiBehaviorOptions", program, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidModelStateResponseFactory", program, StringComparison.Ordinal);
        Assert.DoesNotContain("AddProblemDetails", program, StringComparison.Ordinal);
        Assert.DoesNotContain("ConfigureHttpJsonOptions", program, StringComparison.Ordinal);
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AttendanceQR.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }
}
