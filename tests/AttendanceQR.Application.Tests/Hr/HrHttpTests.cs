using System.Text.Json;
using AttendanceQR.Domain.Enums;
using Xunit;

namespace AttendanceQR.Application.Tests.Hr;

/// <summary>
/// The HR desk over HTTP, the whole way a client's request goes: who may call it, the company's switch, and the body as
/// the API's JSON settings bind it. The action's own rules are HrProfileEndpointTests'.
/// </summary>
public class HrHttpTests
{
    private static string List => "/api/admin/hr/employees";
    private static string CardOf(Guid id) => $"/api/admin/hr/employees/{id}";
    private static string PriorOf(Guid id) => $"/api/admin/hr/employees/{id}/prior-service";
    private static string HistoryOf(Guid id) => $"/api/admin/hr/employees/{id}/history";

    private static JsonElement Json(HrHttpHost.Answer answer) => JsonDocument.Parse(answer.Body).RootElement.Clone();

    private const string Valid =
        """{"priorService":{"years":3,"months":2,"days":1,"source":"WorkBook"},"reason":"Əmək kitabçası","version":0}""";

    [Fact]
    public async Task Off_by_default_every_endpoint_says_so_and_nothing_is_written()
    {
        using var w = new HrWorld();
        await using var host = await HrHttpHost.StartAsync(w);

        foreach (var (method, path, body) in new[]
                 {
                     (HttpMethod.Get, List, (string?)null), (HttpMethod.Get, CardOf(w.Staff), null),
                     (HttpMethod.Put, PriorOf(w.Staff), Valid), (HttpMethod.Get, HistoryOf(w.Staff), null),
                 })
        {
            var answer = await host.SendAsync(method, path, w.Admin, EmployeeRole.Admin, HrWorld.TenantA, body);
            Assert.Equal(403, answer.Status);
            Assert.Equal("FeatureDisabled", Json(answer).GetProperty("error").GetString());
            Assert.Equal("hr_leave", Json(answer).GetProperty("feature").GetString());
        }
        Assert.Empty(w.Cards());
        Assert.Empty(w.AuditRows());
    }

    [Fact]
    public async Task Nobody_signed_in_is_401_whatever_the_switch_says()
    {
        using var w = new HrWorld();
        await using var host = await HrHttpHost.StartAsync(w);
        Assert.Equal(401, (await host.SendAsync(HttpMethod.Get, List, null, EmployeeRole.Admin, HrWorld.TenantA)).Status);
        w.HrSwitch(HrWorld.TenantA, on: true);
        Assert.Equal(401, (await host.SendAsync(HttpMethod.Get, List, null, EmployeeRole.Admin, HrWorld.TenantA)).Status);
        Assert.Equal(401, (await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), null, EmployeeRole.Admin, HrWorld.TenantA, Valid)).Status);
    }

    [Fact]
    public async Task A_manager_and_an_employee_are_turned_away_with_the_switch_on()
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);

        foreach (var (who, role) in new[] { (w.Manager, EmployeeRole.Manager), (w.Staff, EmployeeRole.Employee) })
        {
            Assert.Equal(403, (await host.SendAsync(HttpMethod.Get, List, who, role, HrWorld.TenantA)).Status);
            Assert.Equal(403, (await host.SendAsync(HttpMethod.Get, CardOf(w.NoHire), who, role, HrWorld.TenantA)).Status);
            Assert.Equal(403, (await host.SendAsync(HttpMethod.Get, HistoryOf(w.NoHire), who, role, HrWorld.TenantA)).Status);
            Assert.Equal(403, (await host.SendAsync(HttpMethod.Put, PriorOf(w.NoHire), who, role, HrWorld.TenantA, Valid)).Status);
        }
        Assert.Empty(w.Cards());
        Assert.Empty(w.AuditRows());
    }

    [Fact]
    public async Task The_switch_is_each_companys_own()
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);

        Assert.Equal(200, (await host.SendAsync(HttpMethod.Get, List, w.Admin, EmployeeRole.Admin, HrWorld.TenantA)).Status);
        var b = await host.SendAsync(HttpMethod.Get, List, w.AdminB, EmployeeRole.Admin, HrWorld.TenantB);
        Assert.Equal(403, b.Status);
        Assert.Equal("FeatureDisabled", Json(b).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Switching_it_off_hides_the_cards_and_deletes_none_and_on_again_they_are_back()
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);
        var saved = await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA, Valid);
        Assert.Equal(200, saved.Status);

        w.HrSwitch(HrWorld.TenantA, on: false);
        Assert.Equal(403, (await host.SendAsync(HttpMethod.Get, CardOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA)).Status);
        Assert.Single(w.Cards());
        Assert.Single(w.AuditRows());

        w.HrSwitch(HrWorld.TenantA, on: true);
        var card = Json(await host.SendAsync(HttpMethod.Get, CardOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA));
        Assert.Equal(3, card.GetProperty("priorService").GetProperty("years").GetInt32());
        Assert.Equal("WorkBook", card.GetProperty("priorService").GetProperty("source").GetString());
        Assert.Equal("2026-12-29", card.GetProperty("asOf").GetString());
    }

    [Theory]
    // A comma list of documents would read as their bitwise OR — a document nobody named.
    [InlineData("""{"priorService":{"years":1,"months":0,"days":0,"source":"WorkBook, Emas"},"reason":"x","version":0}""")]
    [InlineData("""{"priorService":{"years":1,"months":0,"days":0,"source":"WorkBook\u002C Emas"},"reason":"x","version":0}""")]
    // All four are required: a year without its months is not a value.
    [InlineData("""{"priorService":{"years":1,"months":0,"source":"WorkBook"},"reason":"x","version":0}""")]
    [InlineData("""{"priorService":{"years":1,"months":0,"days":0},"reason":"x","version":0}""")]
    // The version the screen read is required: without it a stale screen could not be told from a fresh one.
    [InlineData("""{"priorService":{"years":1,"months":0,"days":0,"source":"WorkBook"},"reason":"x"}""")]
    [InlineData("""{"priorService":{"years":"one","months":0,"days":0,"source":"WorkBook"},"reason":"x","version":0}""")]
    [InlineData("""{"priorService":{"years":1,"months":0,"days":0,"source":"Passport"},"reason":"x","version":0}""")]
    public async Task A_body_the_api_cannot_read_is_400_and_writes_nothing(string json)
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);
        var answer = await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA, json);
        Assert.Equal(400, answer.Status);
        Assert.Empty(w.Cards());
        Assert.Empty(w.AuditRows());
    }

    [Fact]
    public async Task A_number_the_enum_does_not_name_reaches_the_action_and_is_refused_there()
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);
        var answer = await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA,
            """{"priorService":{"years":1,"months":0,"days":0,"source":7},"reason":"x","version":0}""");
        Assert.Equal(400, answer.Status);
        Assert.Equal("PriorServiceSourceInvalid", Json(answer).GetProperty("error").GetString());
        Assert.Empty(w.Cards());
    }

    [Fact]
    public async Task A_document_by_name_case_blind_or_by_number_is_read_as_the_api_reads_it()
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);

        var byName = await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA,
            """{"priorService":{"years":1,"months":0,"days":0,"source":"emas"},"reason":"ƏMAS çıxarışı","version":0}""");
        Assert.Equal(200, byName.Status);
        Assert.Equal("Emas", Json(byName).GetProperty("priorService").GetProperty("source").GetString());

        var byNumber = await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA,
            """{"priorService":{"years":1,"months":0,"days":0,"source":3},"reason":"Arayış","version":1}""");
        Assert.Equal(200, byNumber.Status);
        Assert.Equal(PriorServiceSource.OtherDocument, Assert.Single(w.Cards()).PriorServiceSource);

        // Null clears it: «not known» again.
        var cleared = await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA,
            """{"priorService":null,"reason":"Səhv daxil edilmişdi","version":2}""");
        Assert.Equal(200, cleared.Status);
        Assert.Equal(JsonValueKind.Null, Json(cleared).GetProperty("priorService").ValueKind);
        Assert.Equal(3, w.AuditRows().Count);
    }

    [Fact]
    public async Task A_stale_screen_gets_409_with_the_version_to_reload()
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);
        Assert.Equal(200, (await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.Admin, EmployeeRole.Admin, HrWorld.TenantA, Valid)).Status);

        var stale = await host.SendAsync(HttpMethod.Put, PriorOf(w.Staff), w.SecondAdmin, EmployeeRole.Admin, HrWorld.TenantA,
            Valid.Replace("\"years\":3", "\"years\":9"));
        Assert.Equal(409, stale.Status);
        Assert.Equal("VersionConflict", Json(stale).GetProperty("error").GetString());
        Assert.Equal(1, Json(stale).GetProperty("version").GetInt32());
        Assert.Equal((short?)3, Assert.Single(w.Cards()).PriorServiceYears);
    }

    [Fact]
    public async Task The_list_answers_in_the_shape_the_screen_reads()
    {
        using var w = new HrWorld();
        w.HrSwitch(HrWorld.TenantA, on: true);
        await using var host = await HrHttpHost.StartAsync(w);
        var answer = await host.SendAsync(HttpMethod.Get, List + "?gap=noHireDate&pageSize=2", w.Admin, EmployeeRole.Admin, HrWorld.TenantA);
        Assert.Equal(200, answer.Status);
        var list = Json(answer);
        Assert.Equal(3, list.GetProperty("total").GetInt32());
        Assert.Equal(2, list.GetProperty("items").GetArrayLength());
        Assert.Equal(2, list.GetProperty("pageSize").GetInt32());
        Assert.Equal(7, list.GetProperty("counts").GetProperty("all").GetInt32());
        var row = list.GetProperty("items")[0];
        foreach (var field in new[] { "id", "fullName", "position", "locationId", "locationName", "isActive", "hireDate",
                     "terminationDate", "state", "timeAtCompany", "workYear", "priorService", "gaps" })
            Assert.True(row.TryGetProperty(field, out _), field);
        Assert.Equal("NoHireDate", row.GetProperty("state").GetString());
    }
}
