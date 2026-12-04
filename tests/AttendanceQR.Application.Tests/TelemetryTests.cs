using System.Security.Claims;
using System.Text.Json;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Multitenancy;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// What the phones send about their scans and errors (audit 03.12.2026, P1-5), and what the server keeps of it.
///
/// The owner's answer (04.12.2026) was «Bəli, adsız»: the row belongs to a company — every row here must — and to
/// nobody in it. Whatever the phone sends is cut to size or dropped; nothing in here can fail a scan.
/// </summary>
public class TelemetryTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000e1e1");
    private static readonly Guid EmployeeId = Guid.NewGuid();

    private sealed class World : IDisposable
    {
        public AppDbContext Db { get; }
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());

        public World()
        {
            var tenant = new TenantContext();
            tenant.Resolve(TenantId);
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"telemetry-{Guid.NewGuid()}").Options, tenant);
        }

        public TelemetryController Controller(Guid? employeeId = null) => new(Db, Cache)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", (employeeId ?? EmployeeId).ToString())], "test")),
                },
            },
        };

        public void Dispose()
        {
            Db.Dispose();
            Cache.Dispose();
        }
    }

    [Fact]
    public async Task A_scan_report_is_kept_with_its_company_and_without_its_person()
    {
        using var w = new World();

        var result = await w.Controller().Scan(new ScanTelemetryRequest(
            Build: "1796369917549", Platform: "android-app", Model: "23049PCD8G", OsVersion: "Android 15", MemoryGb: 4,
            Network: "wifi · 4g · rtt 150 ms", Outcome: "CheckIn", TotalMs: 2810, ServerMs: 41,
            Steps: new() { ["camera"] = 700, ["preview"] = 1100, ["answer"] = 74 }, Flags: "earlyCamera,lite", NoPhotoReason: null));

        Assert.IsType<AcceptedResult>(result);
        var row = await w.Db.ScanTelemetry.SingleAsync();
        Assert.Equal(TenantId, row.TenantId);
        Assert.Equal("scan", row.Kind);
        Assert.Equal("23049PCD8G", row.Model);
        Assert.Equal(2810, row.TotalMs);
        Assert.Equal(41, row.ServerMs);
        Assert.Equal(new Dictionary<string, int> { ["camera"] = 700, ["preview"] = 1100, ["answer"] = 74 },
            JsonSerializer.Deserialize<Dictionary<string, int>>(row.Steps!));
        // Anonymous by construction: there is no column that could name the person.
        Assert.DoesNotContain(typeof(ScanTelemetry).GetProperties(), p => p.Name.Contains("Employee"));
    }

    [Fact]
    public async Task What_does_not_fit_is_cut_or_dropped_never_refused()
    {
        using var w = new World();

        await w.Controller().Scan(new ScanTelemetryRequest(
            Model: new string('x', 500), Outcome: "  CheckOut  ", TotalMs: -3, ServerMs: int.MaxValue, MemoryGb: double.NaN,
            Steps: new() { ["camera"] = 900, ["whatever"] = 5, ["answer"] = -1, ["photo"] = null }));

        var row = await w.Db.ScanTelemetry.SingleAsync();
        Assert.Equal(64, row.Model!.Length);
        Assert.Equal("CheckOut", row.Outcome);
        Assert.Null(row.TotalMs);
        Assert.Null(row.ServerMs);
        Assert.Null(row.MemoryGb);
        Assert.Equal("{\"camera\":900}", row.Steps);
    }

    [Fact]
    public async Task An_error_keeps_the_screen_but_never_its_query_string()
    {
        using var w = new World();

        await w.Controller().Error(new ClientErrorRequest(
            Build: "b", Message: "TypeError: x is undefined", Stack: "at f (a.js:1:2)", Path: "/admin/employees/42?token=secret#tab"));

        var row = await w.Db.ScanTelemetry.SingleAsync();
        Assert.Equal("error", row.Kind);
        Assert.Equal("/admin/employees/42", row.Path);
        Assert.Equal("TypeError: x is undefined", row.Message);
    }

    [Fact]
    public async Task An_error_with_nothing_to_say_is_not_kept()
    {
        using var w = new World();

        Assert.IsType<AcceptedResult>(await w.Controller().Error(new ClientErrorRequest(Message: "   ")));

        Assert.Empty(w.Db.ScanTelemetry);
    }

    [Fact]
    public async Task One_account_cannot_fill_the_table_and_does_not_use_up_anybody_elses_hour()
    {
        using var w = new World();

        for (var i = 0; i < TelemetryController.PerHour + 10; i++)
            Assert.IsType<AcceptedResult>(await w.Controller().Scan(new ScanTelemetryRequest(Outcome: "CheckIn")));
        await w.Controller(Guid.NewGuid()).Scan(new ScanTelemetryRequest(Outcome: "CheckIn"));

        Assert.Equal(TelemetryController.PerHour + 1, await w.Db.ScanTelemetry.CountAsync());
    }

    [Theory]
    [InlineData(new[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 }, 50, 50)]
    [InlineData(new[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 }, 95, 100)]
    [InlineData(new[] { 7 }, 99, 7)]
    public void Percentiles_are_nearest_rank(int[] values, int p, int expected)
    {
        Assert.Equal(expected, SuperAdminController.Percentile(values, p));
    }

    [Fact]
    public void No_values_have_no_percentile()
    {
        Assert.Null(SuperAdminController.Percentile(Array.Empty<int>(), 50));
    }
}
