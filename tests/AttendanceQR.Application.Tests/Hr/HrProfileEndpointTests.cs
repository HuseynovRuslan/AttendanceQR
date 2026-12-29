using System.Text.Json;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Api.Hr;
using AttendanceQR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AttendanceQR.Application.Tests.Hr;

/// <summary>
/// The HR card and list (HR Faza 1A), as the owner decided them on 29.12.2026: dates never made up, an account switched
/// off is not a person who left, zero is not «unknown», nobody edits their own card, panel-only accounts are not HR's,
/// every change carries a reason and one audit row in its own save, a stale screen cannot overwrite a newer card, and
/// one company never sees another's people.
/// </summary>
public class HrProfileEndpointTests
{
    private static HrPriorServiceRequest Put(int y, int m, int d, PriorServiceSource source = PriorServiceSource.WorkBook,
        string? reason = "Əmək kitabçası yoxlanıldı", int version = 0) =>
        new(new HrPriorService(y, m, d, source), reason, version);

    private static HrPriorServiceRequest Clear(string? reason, int version) => new(null, reason, version);

    private static List<string> Gaps(JsonElement card) =>
        card.GetProperty("gaps").EnumerateArray().Select(g => g.GetString()!).ToList();

    private static (int, int, int) Span(JsonElement span) =>
        (span.GetProperty("years").GetInt32(), span.GetProperty("months").GetInt32(), span.GetProperty("days").GetInt32());

    // ---- what the card says ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_card_without_a_hire_date_says_so_and_computes_nothing()
    {
        using var w = new HrWorld();
        var card = HrWorld.Body(await w.Desk().Card(w.NoHire), 200);

        Assert.Equal("NoHireDate", card.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, card.GetProperty("timeAtCompany").ValueKind);
        Assert.Equal(JsonValueKind.Null, card.GetProperty("workYear").ValueKind);
        Assert.Equal(["HireDate", "PriorService"], Gaps(card));
        // Nothing was written by looking.
        Assert.Empty(w.Cards());
        Assert.Empty(w.AuditRows());
    }

    [Fact]
    public async Task The_card_counts_in_the_companys_calendar_not_the_servers()
    {
        // 28.12 20:30 UTC is 29.12 in Baku: counted by the server's date, the days would be 14.
        using var w = new HrWorld();
        var card = HrWorld.Body(await w.Desk().Card(w.Staff), 200);

        Assert.Equal("2026-12-29", card.GetProperty("asOf").GetString());
        Assert.Equal("Working", card.GetProperty("state").GetString());
        Assert.Equal((5, 9, 15), Span(card.GetProperty("timeAtCompany")));
        var year = card.GetProperty("workYear");
        Assert.Equal(6, year.GetProperty("number").GetInt32());
        Assert.Equal("2026-03-15", year.GetProperty("start").GetString());
        Assert.Equal("2027-03-14", year.GetProperty("end").GetString());
        Assert.False(year.GetProperty("endsAtTermination").GetBoolean());
        // The dates themselves are the other card's; this one does not repeat them.
        Assert.False(card.TryGetProperty("hireDate", out _));
        Assert.False(card.TryGetProperty("terminationDate", out _));
    }

    [Fact]
    public async Task The_time_at_the_company_stops_on_the_leaving_day()
    {
        using var w = new HrWorld();
        var card = HrWorld.Body(await w.Desk().Card(w.Leaver), 200);

        Assert.Equal("Left", card.GetProperty("state").GetString());
        Assert.Equal((5, 6, 0), Span(card.GetProperty("timeAtCompany")));
        Assert.Equal("2025-06-30", card.GetProperty("workYear").GetProperty("end").GetString());
        Assert.True(card.GetProperty("workYear").GetProperty("endsAtTermination").GetBoolean());
    }

    [Fact]
    public async Task A_switched_off_account_is_not_a_person_who_left()
    {
        using var w = new HrWorld();
        var card = HrWorld.Body(await w.Desk().Card(w.SwitchedOff), 200);

        Assert.False(card.GetProperty("isActive").GetBoolean());
        Assert.Equal("Working", card.GetProperty("state").GetString());
        Assert.Equal((4, 7, 20), Span(card.GetProperty("timeAtCompany"))); // 10.05.2022 → 29.12.2026, both days
    }

    // ---- prior service: zero, unknown, and where it came from -------------------------------------------------------------

    [Fact]
    public async Task Zero_prior_service_is_a_value_and_not_known_is_another()
    {
        using var w = new HrWorld();
        var before = HrWorld.Body(await w.Desk().Card(w.Staff), 200);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("priorService").ValueKind);
        Assert.Contains("PriorService", Gaps(before));

        var after = HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Put(0, 0, 0)), 200);
        var prior = after.GetProperty("priorService");
        Assert.Equal((0, 0, 0), Span(prior));
        Assert.Equal("WorkBook", prior.GetProperty("source").GetString());
        Assert.DoesNotContain("PriorService", Gaps(after));

        var card = Assert.Single(w.Cards());
        Assert.Equal(((short?)0, (short?)0, (short?)0), (card.PriorServiceYears, card.PriorServiceMonths, card.PriorServiceDays));
    }

    [Fact]
    public async Task A_saved_prior_service_carries_its_document_who_confirmed_it_and_when()
    {
        using var w = new HrWorld();
        var card = HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Put(7, 2, 10, PriorServiceSource.Emas)), 200);

        Assert.Equal((7, 2, 10), Span(card.GetProperty("priorService")));
        Assert.Equal("Emas", card.GetProperty("priorService").GetProperty("source").GetString());
        Assert.Equal("Admin Əliyev", card.GetProperty("confirmedByName").GetString());
        Assert.Equal(HrWorld.Now.UtcDateTime, card.GetProperty("confirmedAtUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(1, card.GetProperty("version").GetInt32());

        var stored = Assert.Single(w.Cards());
        Assert.Equal(HrWorld.TenantA, stored.TenantId);
        Assert.Equal(PriorServiceSource.Emas, stored.PriorServiceSource);
        Assert.Equal(w.Admin, stored.PriorServiceConfirmedById);
        Assert.Equal(w.Admin, stored.UpdatedById);
    }

    // ---- the audit --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_change_writes_one_audit_row_before_and_after_with_the_reason_and_no_names()
    {
        using var w = new HrWorld();
        await w.Desk().SetPriorService(w.Staff, Put(7, 2, 10));
        await w.Desk().SetPriorService(w.Staff, Put(7, 3, 0, PriorServiceSource.OtherDocument, "Arxiv arayışı gəldi", version: 1));

        var rows = w.AuditRows();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(AuditEventType.EmployeeHrProfileChanged, r.EventType);
            Assert.Equal(60, (int)r.EventType);
            Assert.Equal(w.Staff, r.EmployeeId);
            Assert.Equal(HrWorld.TenantA, r.TenantId);
            Assert.Equal("10.0.0.9", r.IpAddress);
            // Ids, numbers and the reason — never the person's name or phone.
            Assert.DoesNotContain("İsmayılov", r.Reason!);
            Assert.DoesNotContain("+99450", r.Reason!);
        });

        var second = HrProfileAudit.Parse(rows[1].Reason)!;
        Assert.Equal(new HrProfileAudit.Prior(7, 2, 10, PriorServiceSource.WorkBook), second.From);
        Assert.Equal(new HrProfileAudit.Prior(7, 3, 0, PriorServiceSource.OtherDocument), second.To);
        Assert.Equal("Arxiv arayışı gəldi", second.Reason);
        Assert.Equal(w.Admin, second.By);
        Assert.Null(second.Operator);
        Assert.Equal(w.Staff, second.Target);
        Assert.StartsWith("PUT /api/admin/hr/employees/{id}/prior-service", second.Via);
        Assert.Null(HrProfileAudit.Parse(rows[0].Reason)!.From);
    }

    [Fact]
    public async Task Saving_the_same_value_writes_nothing_and_asks_no_reason()
    {
        using var w = new HrWorld();
        await w.Desk().SetPriorService(w.Staff, Put(3, 0, 0));

        var again = HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Put(3, 0, 0, reason: null, version: 1)), 200);

        Assert.Equal(1, again.GetProperty("version").GetInt32());
        Assert.Single(w.AuditRows());
        // Clearing what is not there is no change either.
        Assert.Equal(200, (await w.Desk().SetPriorService(w.NoHire, Clear(null, 0)) as ObjectResult)!.StatusCode);
        Assert.Single(w.Cards());
    }

    [Fact]
    public async Task A_change_needs_a_reason_of_at_most_300_characters()
    {
        using var w = new HrWorld();
        Assert.Equal("ReasonRequired", HrWorld.Error(await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0, reason: null))));
        Assert.Equal("ReasonRequired", HrWorld.Error(await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0, reason: "   "))));
        Assert.Equal("ReasonTooLong", HrWorld.Error(await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0, reason: new string('a', 301)))));
        Assert.Empty(w.Cards());
        Assert.Empty(w.AuditRows());

        HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0, reason: "  " + new string('a', 300) + "  ")), 200);
        Assert.Equal(new string('a', 300), HrProfileAudit.Parse(Assert.Single(w.AuditRows()).Reason)!.Reason);
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(61, 0, 0)]
    [InlineData(0, 12, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, 0, 31)]
    [InlineData(0, 0, -1)]
    public async Task Out_of_range_prior_service_is_refused_and_nothing_is_saved(int y, int m, int d)
    {
        using var w = new HrWorld();
        var answer = await w.Desk().SetPriorService(w.Staff, Put(y, m, d));
        Assert.Equal(400, (answer as ObjectResult)!.StatusCode);
        Assert.Equal("PriorServiceOutOfRange", HrWorld.Error(answer));
        Assert.Empty(w.Cards());
        Assert.Empty(w.AuditRows());
    }

    [Fact]
    public async Task The_edges_of_the_range_are_accepted()
    {
        using var w = new HrWorld();
        HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Put(60, 11, 30)), 200);
    }

    [Fact]
    public async Task A_source_the_enum_does_not_name_is_refused()
    {
        using var w = new HrWorld();
        var answer = await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0, (PriorServiceSource)7));
        Assert.Equal("PriorServiceSourceInvalid", HrWorld.Error(answer));
        Assert.Empty(w.Cards());
    }

    // ---- who may ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Nobody_edits_their_own_card()
    {
        using var w = new HrWorld();
        var own = HrWorld.Body(await w.Desk().Card(w.Admin), 200);
        Assert.True(own.GetProperty("isSelf").GetBoolean());
        Assert.False(own.GetProperty("canEdit").GetBoolean());

        var answer = await w.Desk().SetPriorService(w.Admin, Put(30, 0, 0));
        Assert.Equal(403, (answer as ObjectResult)!.StatusCode);
        Assert.Equal("OwnHrProfile", HrWorld.Error(answer));
        Assert.Empty(w.Cards());

        // Another admin may.
        HrWorld.Body(await w.Desk(w.SecondAdmin).SetPriorService(w.Admin, Put(3, 0, 0)), 200);
        Assert.True(HrWorld.Body(await w.Desk(w.SecondAdmin).Card(w.Admin), 200).GetProperty("canEdit").GetBoolean());
    }

    [Fact]
    public async Task Nor_inside_a_support_session_on_the_borrowed_account()
    {
        using var w = new HrWorld();
        var answer = await w.Desk(w.Admin, supportOperator: Guid.NewGuid()).SetPriorService(w.Admin, Put(30, 0, 0));
        Assert.Equal("OwnHrProfile", HrWorld.Error(answer));
    }

    [Fact]
    public async Task A_panel_only_account_is_not_HRs()
    {
        using var w = new HrWorld();
        var card = HrWorld.Body(await w.Desk().Card(w.Panel), 200);
        Assert.False(card.GetProperty("tracked").GetBoolean());
        Assert.False(card.GetProperty("canEdit").GetBoolean());
        Assert.Equal(JsonValueKind.Null, card.GetProperty("timeAtCompany").ValueKind);
        Assert.Empty(Gaps(card));

        Assert.Equal("PanelOnlyAccount", HrWorld.Error(await w.Desk().SetPriorService(w.Panel, Put(1, 0, 0))));
        Assert.Empty(w.Cards());
    }

    [Fact]
    public async Task A_switched_off_persons_card_is_edited_like_anyone_elses_with_a_reason_and_a_row()
    {
        using var w = new HrWorld();
        Assert.Equal("ReasonRequired", HrWorld.Error(await w.Desk().SetPriorService(w.SwitchedOff, Put(2, 0, 0, reason: ""))));
        HrWorld.Body(await w.Desk().SetPriorService(w.SwitchedOff, Put(2, 0, 0)), 200);
        Assert.Equal(w.SwitchedOff, Assert.Single(w.AuditRows()).EmployeeId);
    }

    // ---- two screens, one card --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_card_saved_by_somebody_else_since_is_refused_with_the_current_version()
    {
        using var w = new HrWorld();
        HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Put(5, 0, 0)), 200);

        // The second admin's screen still holds version 0.
        var late = await w.Desk(w.SecondAdmin).SetPriorService(w.Staff, Put(9, 0, 0, version: 0));
        Assert.Equal(409, (late as ObjectResult)!.StatusCode);
        var body = HrWorld.Body(late, 409);
        Assert.Equal("VersionConflict", body.GetProperty("error").GetString());
        Assert.Equal(1, body.GetProperty("version").GetInt32());

        Assert.Equal((short?)5, Assert.Single(w.Cards()).PriorServiceYears);
        Assert.Single(w.AuditRows());

        // A version from the future is no better.
        Assert.Equal("VersionConflict", HrWorld.Error(await w.Desk().SetPriorService(w.Staff, Put(9, 0, 0, version: 7))));
    }

    [Fact]
    public async Task Clearing_prior_service_makes_it_unknown_again_and_is_audited()
    {
        using var w = new HrWorld();
        await w.Desk().SetPriorService(w.Staff, Put(4, 1, 1));

        Assert.Equal("ReasonRequired", HrWorld.Error(await w.Desk().SetPriorService(w.Staff, Clear(null, 1))));
        var card = HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Clear("Səhv işçiyə yazılmışdı", 1)), 200);

        Assert.Equal(JsonValueKind.Null, card.GetProperty("priorService").ValueKind);
        Assert.Equal(JsonValueKind.Null, card.GetProperty("confirmedByName").ValueKind);
        Assert.Contains("PriorService", Gaps(card));
        var stored = Assert.Single(w.Cards());
        Assert.Null(stored.PriorServiceSource);
        Assert.Null(stored.PriorServiceConfirmedById);
        Assert.Null(stored.PriorServiceConfirmedAtUtc);
        Assert.Equal(2, stored.Version);

        var last = HrProfileAudit.Parse(w.AuditRows()[^1].Reason)!;
        Assert.Equal(new HrProfileAudit.Prior(4, 1, 1, PriorServiceSource.WorkBook), last.From);
        Assert.Null(last.To);
    }

    // ---- one company, never another's --------------------------------------------------------------------------------

    [Fact]
    public async Task Another_companys_person_does_not_exist_here()
    {
        using var w = new HrWorld();
        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk().Card(w.StaffB)));
        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk().SetPriorService(w.StaffB, Put(1, 0, 0))));
        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk().History(w.StaffB)));
        Assert.Empty(w.Cards());

        var list = HrWorld.Body(await w.Desk().List(status: "all", pageSize: 200), 200);
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("id").GetGuid() == w.StaffB);

        // And B's own admin sees B's person, not A's cards.
        HrWorld.Body(await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0)), 200);
        var fromB = HrWorld.Body(await w.Desk(w.AdminB, HrWorld.TenantB).List(status: "all"), 200);
        Assert.Equal([w.StaffB], fromB.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList()
            .Where(id => id != w.AdminB).ToList());
        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk(w.AdminB, HrWorld.TenantB).Card(w.Staff)));
    }

    // ---- the list -----------------------------------------------------------------------------------------------------------

    private static List<Guid> Ids(JsonElement list) =>
        list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

    [Fact]
    public async Task The_list_leaves_out_panel_only_and_platform_accounts_and_filters_by_the_account_not_by_leaving()
    {
        using var w = new HrWorld();
        var active = Ids(HrWorld.Body(await w.Desk().List(), 200));
        Assert.DoesNotContain(w.Panel, active);
        Assert.DoesNotContain(w.Platform, active);
        Assert.DoesNotContain(w.SwitchedOff, active);
        // Left, account still on: on the active list — the account is what this filter is about.
        Assert.Contains(w.Leaver, active);
        Assert.Contains(w.Manager, active);

        Assert.Equal([w.SwitchedOff], Ids(HrWorld.Body(await w.Desk().List(status: "inactive"), 200)));
        var all = Ids(HrWorld.Body(await w.Desk().List(status: "all", pageSize: 200), 200));
        Assert.Equal(active.Count + 1, all.Count);
        Assert.DoesNotContain(w.Panel, all);
    }

    [Fact]
    public async Task The_list_narrows_by_branch_search_and_gap_and_counts_each_gap()
    {
        using var w = new HrWorld();
        await w.Desk().SetPriorService(w.Staff, Put(2, 0, 0));
        await w.Desk().SetPriorService(w.StaffA2, Put(0, 0, 0));

        Assert.Equal([w.StaffA2], Ids(HrWorld.Body(await w.Desk().List(locationId: w.BranchA2), 200)));
        // Azerbaijani-safe search, by name or job title.
        Assert.Equal([w.Staff], Ids(HrWorld.Body(await w.Desk().List(search: "ismayılov"), 200)));
        Assert.Equal([w.Staff], Ids(HrWorld.Body(await w.Desk().List(search: "operator"), 200)));

        var all = HrWorld.Body(await w.Desk().List(), 200);
        var counts = all.GetProperty("counts");
        // Active, not panel-only, not the platform: Admin, SecondAdmin, Manager, Staff, NoHire, Leaver, StaffA2.
        Assert.Equal(7, counts.GetProperty("all").GetInt32());
        // No hire date: SecondAdmin, Manager, NoHire.
        Assert.Equal(3, counts.GetProperty("noHireDate").GetInt32());
        // Anything missing: all but Staff and StaffA2, whose prior service is known (StaffA2's is a known zero).
        Assert.Equal(5, counts.GetProperty("incomplete").GetInt32());

        var noHire = HrWorld.Body(await w.Desk().List(gap: "noHireDate"), 200);
        Assert.Equal(3, noHire.GetProperty("total").GetInt32());
        Assert.All(noHire.GetProperty("items").EnumerateArray(), i => Assert.Contains("HireDate", Gaps(i)));
        var incomplete = Ids(HrWorld.Body(await w.Desk().List(gap: "incomplete"), 200));
        Assert.Equal(5, incomplete.Count);
        Assert.DoesNotContain(w.Staff, incomplete);
        Assert.DoesNotContain(w.StaffA2, incomplete);

        // A row carries what the card would say.
        var staff = HrWorld.Body(await w.Desk().List(search: "İsmayılov"), 200).GetProperty("items")[0];
        Assert.Equal("Mərkəz", staff.GetProperty("locationName").GetString());
        Assert.Equal("2021-03-15", staff.GetProperty("hireDate").GetString());
        Assert.Equal((5, 9, 15), Span(staff.GetProperty("timeAtCompany")));
        Assert.Equal((2, 0, 0), Span(staff.GetProperty("priorService")));
        Assert.Empty(Gaps(staff));
    }

    [Fact]
    public async Task The_list_pages_in_name_order()
    {
        using var w = new HrWorld();
        var first = HrWorld.Body(await w.Desk().List(page: 1, pageSize: 3), 200);
        var second = HrWorld.Body(await w.Desk().List(page: 2, pageSize: 3), 200);
        var ids = Ids(first).Concat(Ids(second)).ToList();
        Assert.Equal(6, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(7, first.GetProperty("total").GetInt32());
    }

    // ---- the history ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_history_names_who_changed_it_newest_first_and_says_when_it_was_support()
    {
        using var w = new HrWorld();
        await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0));
        await w.Desk(w.SecondAdmin, supportOperator: Guid.NewGuid()).SetPriorService(w.Staff, Put(2, 0, 0, version: 1));

        var history = HrWorld.Body(await w.Desk().History(w.Staff), 200).EnumerateArray().ToList();
        Assert.Equal(2, history.Count);
        Assert.True(history[0].GetProperty("bySupport").GetBoolean());
        Assert.Equal(2, history[0].GetProperty("to").GetProperty("years").GetInt32());
        Assert.False(history[1].GetProperty("bySupport").GetBoolean());
        Assert.Equal("Admin Əliyev", history[1].GetProperty("byName").GetString());
        Assert.Equal(JsonValueKind.Null, history[1].GetProperty("from").ValueKind);
    }

    [Fact]
    public async Task An_audit_row_always_fits_its_column_and_never_loses_the_numbers_or_who()
    {
        // A row that does not fit fails the save it rides in — the change with it. The longest rows: a change (both
        // halves set) made in a support session, with a reason that grows when written as JSON.
        using var w = new HrWorld();
        var op = Guid.NewGuid();
        await w.Desk().SetPriorService(w.Staff, Put(1, 0, 0));

        // 300 quotes: 600 characters as JSON. The screen half of «via» goes; the reason stays whole.
        HrWorld.Body(await w.Desk(w.SecondAdmin, supportOperator: op)
            .SetPriorService(w.Staff, Put(2, 0, 0, reason: new string('"', 300), version: 1)), 200);
        // 300 control characters: 1800 as JSON. The reason is cut too, and says so.
        HrWorld.Body(await w.Desk(w.SecondAdmin, supportOperator: op)
            .SetPriorService(w.Staff, Put(3, 0, 0, reason: new string('\u0001', 300), version: 2)), 200);

        var rows = w.AuditRows();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.True(r.Reason!.Length <= 1000, $"{r.Reason!.Length} characters"));

        var quotes = HrProfileAudit.Parse(rows[1].Reason)!;
        Assert.Equal(new string('"', 300), quotes.Reason);
        Assert.Equal("PUT /api/admin/hr/employees/{id}/prior-service", quotes.Via);
        Assert.Equal(new HrProfileAudit.Prior(1, 0, 0, PriorServiceSource.WorkBook), quotes.From);
        Assert.Equal(new HrProfileAudit.Prior(2, 0, 0, PriorServiceSource.WorkBook), quotes.To);
        Assert.Equal((w.SecondAdmin, op), (quotes.By!.Value, quotes.Operator!.Value));

        var control = HrProfileAudit.Parse(rows[2].Reason)!;
        Assert.EndsWith("…", control.Reason);
        Assert.True(control.Reason.Length < 300);
        Assert.Equal(new HrProfileAudit.Prior(2, 0, 0, PriorServiceSource.WorkBook), control.From);
        Assert.Equal(new HrProfileAudit.Prior(3, 0, 0, PriorServiceSource.WorkBook), control.To);
        Assert.Equal((w.SecondAdmin, op), (control.By!.Value, control.Operator!.Value));
    }
}
