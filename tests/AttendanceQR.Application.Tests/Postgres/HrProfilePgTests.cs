using System.Text.Json;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Hr;
using AttendanceQR.Application.Tests.Hr;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>
/// The HR card (HR Faza 1A) on a real PostgreSQL, for what only the database decides: two admins saving one card at the
/// same moment, the check constraint behind the card's rules, the foreign keys when a person or a confirmer is deleted,
/// the company filter, and the HR list as SQL — the Azerbaijani collation, the search fold, the subqueries — which the
/// in-memory store runs as C# and so never translates.
/// </summary>
public class HrProfilePgTests
{
    private static HrPriorServiceRequest Put(int years, int version, string reason = "Əmək kitabçası") =>
        new(new HrPriorService(years, 0, 0, PriorServiceSource.WorkBook), reason, version);

    private static int Status(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).StatusCode ?? 200;

    private static int RowsFor(HrWorld w, Guid person) =>
        w.AuditRows().Count(r => r.EmployeeId == person && r.EventType == AuditEventType.EmployeeHrProfileChanged);

    /// <summary>Runs <paramref name="other"/> just before this context's first save: the other admin's whole save lands
    /// between this one's read of the card and its write.</summary>
    private sealed class BeforeFirstSave(Func<Task> other) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!_done)
            {
                _done = true;
                await other();
            }
            return result;
        }
    }

    /// <summary>Requests released at the same moment — none starts before all are ready.</summary>
    private static async Task<T[]> TogetherAsync<T>(params Func<Task<T>>[] requests)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = requests.Select(r => Task.Run(async () => { await gate.Task; return await r(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(running);
    }

    // ---- two admins, one card ---------------------------------------------------------------------------------------

    [PgFact]
    public async Task A_save_that_lands_between_anothers_read_and_write_wins_and_the_other_is_told_and_writes_nothing()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        Assert.Equal(200, Status(await w.Desk().SetPriorService(w.Staff, Put(1, version: 0))));

        // Both screens hold version 1. The first admin's save lands after the second's read, before its write: the
        // second's UPDATE ... WHERE "Version" = 1 finds no row.
        IActionResult? first = null;
        var second = await w.Desk(w.SecondAdmin, interceptor: new BeforeFirstSave(async () =>
                first = await w.Desk().SetPriorService(w.Staff, Put(5, version: 1))))
            .SetPriorService(w.Staff, Put(9, version: 1));

        Assert.Equal(200, Status(first!));
        Assert.Equal(409, Status(second));
        Assert.Equal("VersionConflict", HrWorld.Error(second));
        var card = Assert.Single(w.Cards());
        Assert.Equal((short?)5, card.PriorServiceYears);
        Assert.Equal(2, card.Version);
        Assert.Equal(w.Admin, card.UpdatedById);
        // The loser's row went with its save: the first value and the winner's change, nothing else.
        Assert.Equal(2, RowsFor(w, w.Staff));
        Assert.DoesNotContain(w.AuditRows(), r => HrProfileAudit.Parse(r.Reason)!.To?.Years == 9);
    }

    [PgFact]
    public async Task Two_admins_making_the_same_new_card_one_makes_it_and_the_other_is_told_not_a_server_error()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        IActionResult? first = null;
        var second = await w.Desk(w.SecondAdmin, interceptor: new BeforeFirstSave(async () =>
                first = await w.Desk().SetPriorService(w.NoHire, Put(2, version: 0))))
            .SetPriorService(w.NoHire, Put(7, version: 0));

        Assert.Equal(200, Status(first!));
        // The key refused the second card (23505) — the same answer as a stale screen.
        Assert.Equal(409, Status(second));
        Assert.Equal("VersionConflict", HrWorld.Error(second));
        var card = Assert.Single(w.Cards());
        Assert.Equal((short?)2, card.PriorServiceYears);
        Assert.Equal(1, card.Version);
        Assert.Equal(1, RowsFor(w, w.NoHire));
    }

    [PgFact]
    public async Task Released_together_exactly_one_of_two_saves_lands_every_time_and_the_rows_match_the_card()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        var people = new[] { w.Staff, w.NoHire, w.Leaver, w.SwitchedOff, w.StaffA2, w.Manager };
        for (var round = 0; round < people.Length; round++)
        {
            var person = people[round];
            // Every other round the card already exists, so both paths race: the version and the key.
            var version = 0;
            if (round % 2 == 1)
            {
                Assert.Equal(200, Status(await w.Desk().SetPriorService(person, Put(1, version: 0))));
                version = 1;
            }
            var a = w.Desk();
            var b = w.Desk(w.SecondAdmin);
            var answers = await TogetherAsync(
                () => a.SetPriorService(person, Put(10 + round, version)),
                () => b.SetPriorService(person, Put(30 + round, version)));

            Assert.Equal([200, 409], answers.Select(Status).Order().ToArray());
            var card = Assert.Single(w.Cards(), c => c.EmployeeId == person);
            Assert.Equal(version + 1, card.Version);
            Assert.Equal(version + 1, RowsFor(w, person));
            var winner = Status(answers[0]) == 200 ? 10 + round : 30 + round;
            Assert.Equal((short?)winner, card.PriorServiceYears);
        }
    }

    // ---- the database's own rules -----------------------------------------------------------------------------------

    private static string Insert(Guid person, Guid tenant, string years, string months, string days, string source,
        string confirmedAt, string confirmedBy = "NULL") =>
        $"""
         INSERT INTO "EmployeeHrProfiles" ("EmployeeId", "TenantId", "PriorServiceYears", "PriorServiceMonths",
             "PriorServiceDays", "PriorServiceSource", "PriorServiceConfirmedById", "PriorServiceConfirmedAtUtc",
             "UpdatedById", "UpdatedAtUtc", "Version")
         VALUES ('{person}', '{tenant}', {years}, {months}, {days}, {source}, {confirmedBy}, {confirmedAt}, NULL, now(), 1)
         """;

    [PgFact]
    public async Task The_database_refuses_a_card_the_rules_do_not_allow_whoever_writes_it()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        var admin = $"'{w.Admin}'";
        var refused = new[]
        {
            // Part of a value. A CHECK passes on NULL, and «NULL BETWEEN 0 AND 11» is NULL: these four passed until the
            // constraint said IS NOT NULL outright.
            Insert(w.Staff, HrWorld.TenantA, "1", "NULL", "0", "1", "now()"),
            Insert(w.Staff, HrWorld.TenantA, "NULL", "0", "0", "1", "now()"),
            Insert(w.Staff, HrWorld.TenantA, "1", "0", "NULL", "1", "now()"),
            Insert(w.Staff, HrWorld.TenantA, "1", "0", "0", "NULL", "now()"),
            Insert(w.Staff, HrWorld.TenantA, "61", "0", "0", "1", "now()"),       // past a working life
            Insert(w.Staff, HrWorld.TenantA, "-1", "0", "0", "1", "now()"),
            Insert(w.Staff, HrWorld.TenantA, "0", "12", "0", "1", "now()"),       // twelve months is a year
            Insert(w.Staff, HrWorld.TenantA, "0", "0", "31", "1", "now()"),
            Insert(w.Staff, HrWorld.TenantA, "1", "0", "0", "7", "now()"),        // a document nobody named
            Insert(w.Staff, HrWorld.TenantA, "1", "0", "0", "3", "NULL"),         // known, but never confirmed
            Insert(w.Staff, HrWorld.TenantA, "NULL", "NULL", "NULL", "NULL", "NULL", admin), // unknown, «confirmed»
        };
        await using var db = w.Context(HrWorld.TenantA);
        foreach (var sql in refused)
        {
            var refusal = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refusal.SqlState);
            Assert.Equal("CK_EmployeeHrProfiles_PriorService", refusal.ConstraintName);
        }

        // Not known at all; and a known zero whose confirmer has since been deleted (the key set to null).
        await db.Database.ExecuteSqlRawAsync(Insert(w.Staff, HrWorld.TenantA, "NULL", "NULL", "NULL", "NULL", "NULL"));
        await db.Database.ExecuteSqlRawAsync(Insert(w.NoHire, HrWorld.TenantA, "0", "0", "0", "1", "now()"));
        await db.Database.ExecuteSqlRawAsync(Insert(w.Leaver, HrWorld.TenantA, "60", "11", "30", "3", "now()", admin));
        Assert.Equal(3, w.Cards().Count);

        // One card per person.
        var twice = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync(Insert(w.Staff, HrWorld.TenantA, "NULL", "NULL", "NULL", "NULL", "NULL")));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, twice.SqlState);
    }

    [PgFact]
    public async Task Deleting_a_person_takes_their_card_and_keeps_the_audit_row_without_the_link()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        Assert.Equal(200, Status(await w.Desk().SetPriorService(w.Staff, Put(4, version: 0))));

        await using (var db = w.Context(HrWorld.TenantA))
        {
            db.Employees.Remove(await db.Employees.SingleAsync(e => e.Id == w.Staff));
            await db.SaveChangesAsync();
        }

        Assert.Empty(w.Cards());
        var row = Assert.Single(w.AuditRows(), r => r.EventType == AuditEventType.EmployeeHrProfileChanged);
        Assert.Null(row.EmployeeId);
        // The row still says whose card it was and what changed.
        Assert.Equal(w.Staff, HrProfileAudit.Parse(row.Reason)!.Target);
    }

    [PgFact]
    public async Task Deleting_the_confirmer_keeps_the_card_and_its_value()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        Assert.Equal(200, Status(await w.Desk(w.SecondAdmin).SetPriorService(w.Staff, Put(4, version: 0))));

        await using (var db = w.Context(HrWorld.TenantA))
        {
            db.Employees.Remove(await db.Employees.SingleAsync(e => e.Id == w.SecondAdmin));
            await db.SaveChangesAsync();
        }

        var card = Assert.Single(w.Cards());
        Assert.Equal((short?)4, card.PriorServiceYears);
        Assert.Null(card.PriorServiceConfirmedById);
        Assert.Null(card.UpdatedById);
        Assert.NotNull(card.PriorServiceConfirmedAtUtc);
        var shown = HrWorld.Body(await w.Desk().Card(w.Staff), 200);
        Assert.Equal(4, shown.GetProperty("priorService").GetProperty("years").GetInt32());
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("confirmedByName").ValueKind);
    }

    // ---- one company, never another's ----------------------------------------------------------------------------------

    [PgFact]
    public async Task On_the_real_database_a_company_neither_reads_nor_writes_anothers_cards()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        Assert.Equal(200, Status(await w.Desk(w.AdminB, HrWorld.TenantB).SetPriorService(w.StaffB, Put(6, version: 0))));
        Assert.Equal(200, Status(await w.Desk().SetPriorService(w.Staff, Put(2, version: 0))));

        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk().Card(w.StaffB)));
        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk().SetPriorService(w.StaffB, Put(1, version: 1))));
        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk().History(w.StaffB)));
        Assert.Equal("EmployeeNotFound", HrWorld.Error(await w.Desk(w.AdminB, HrWorld.TenantB).Card(w.Staff)));

        // Each card carries its person's company, and each company's filter shows only its own.
        Assert.Equal(HrWorld.TenantB, w.Cards().Single(c => c.EmployeeId == w.StaffB).TenantId);
        Assert.Equal(HrWorld.TenantA, w.Cards().Single(c => c.EmployeeId == w.Staff).TenantId);
        await using var a = w.Context(HrWorld.TenantA);
        Assert.Equal([w.Staff], await a.EmployeeHrProfiles.Select(c => c.EmployeeId).ToListAsync());
        await using var b = w.Context(HrWorld.TenantB);
        Assert.Equal([w.StaffB], await b.EmployeeHrProfiles.Select(c => c.EmployeeId).ToListAsync());

        // The list's «incomplete» subquery is filtered too: B's card does not complete anybody in A.
        var list = HrWorld.Body(await w.Desk().List(gap: "incomplete"), 200);
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == w.StaffB);
        Assert.Equal(6, list.GetProperty("total").GetInt32());
    }

    // ---- the list, as SQL -------------------------------------------------------------------------------------------

    private static List<string> Names(JsonElement list) =>
        list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("fullName").GetString()!).ToList();

    [PgFact]
    public async Task The_list_runs_in_the_database_in_Azerbaijani_order_with_every_filter()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        Assert.Equal(200, Status(await w.Desk().SetPriorService(w.Staff, Put(2, version: 0))));
        Assert.Equal(200, Status(await w.Desk().SetPriorService(w.StaffA2, Put(0, version: 0))));

        // Ç after C, Ə after E, İ after I — not after Z, where an ordinal sort puts them.
        Assert.Equal(
            ["Admin Əliyev", "Babayev Elçin", "Çələbiyev Orxan", "İkinci Admin", "İsmayılov Vüsal", "Menecer Həsənov", "Sahil İşçisi"],
            Names(HrWorld.Body(await w.Desk().List(), 200)));

        // The search fold, in SQL: dotted capital İ and dotless ı both found from plain letters.
        Assert.Equal(["İsmayılov Vüsal"], Names(HrWorld.Body(await w.Desk().List(search: "ismayilov"), 200)));
        Assert.Equal(["İsmayılov Vüsal"], Names(HrWorld.Body(await w.Desk().List(search: "İSMAYILOV"), 200)));
        Assert.Equal(["İsmayılov Vüsal"], Names(HrWorld.Body(await w.Desk().List(search: "operator"), 200)));
        Assert.Equal(["Sahil İşçisi"], Names(HrWorld.Body(await w.Desk().List(locationId: w.BranchA2), 200)));
        Assert.Equal(["Deaktiv Kamran"], Names(HrWorld.Body(await w.Desk().List(status: "inactive"), 200)));

        var all = HrWorld.Body(await w.Desk().List(), 200);
        Assert.Equal(7, all.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(3, all.GetProperty("counts").GetProperty("noHireDate").GetInt32());
        Assert.Equal(5, all.GetProperty("counts").GetProperty("incomplete").GetInt32());
        Assert.Equal(["Babayev Elçin", "İkinci Admin", "Menecer Həsənov"],
            Names(HrWorld.Body(await w.Desk().List(gap: "noHireDate"), 200)));
        Assert.Equal(["Admin Əliyev", "Babayev Elçin", "Çələbiyev Orxan", "İkinci Admin", "Menecer Həsənov"],
            Names(HrWorld.Body(await w.Desk().List(gap: "incomplete"), 200)));

        // The card's subquery comes back on its row.
        var staff = HrWorld.Body(await w.Desk().List(search: "ismayilov"), 200).GetProperty("items")[0];
        Assert.Equal(2, staff.GetProperty("priorService").GetProperty("years").GetInt32());
        Assert.Equal("WorkBook", staff.GetProperty("priorService").GetProperty("source").GetString());
        var zero = HrWorld.Body(await w.Desk().List(locationId: w.BranchA2), 200).GetProperty("items")[0];
        Assert.Equal(0, zero.GetProperty("priorService").GetProperty("years").GetInt32());

        // Pages in the same order.
        var page2 = HrWorld.Body(await w.Desk().List(page: 2, pageSize: 3), 200);
        Assert.Equal(["İkinci Admin", "İsmayılov Vüsal", "Menecer Həsənov"], Names(page2));
    }

    [PgFact]
    public async Task The_history_reads_back_newest_first_from_the_real_rows()
    {
        await using var w = await HrWorld.OnPostgresAsync();
        Assert.Equal(200, Status(await w.Desk().SetPriorService(w.Staff, Put(1, version: 0))));
        Assert.Equal(200, Status(await w.Desk(w.SecondAdmin).SetPriorService(w.Staff, Put(2, version: 1, reason: "Düzəliş"))));
        var history = HrWorld.Body(await w.Desk().History(w.Staff), 200).EnumerateArray().ToList();
        Assert.Equal(2, history.Count);
        Assert.Equal("İkinci Admin", history[0].GetProperty("byName").GetString());
        Assert.Equal("Düzəliş", history[0].GetProperty("reason").GetString());
        Assert.Equal(1, history[0].GetProperty("from").GetProperty("years").GetInt32());
        Assert.Equal("Admin Əliyev", history[1].GetProperty("byName").GetString());
    }
}
