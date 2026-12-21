using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ManagerSummaryTests
{
    private const string Path = "/v1/summaries/";
    private const string Scope = "local:Simulated:";
    private const string Private = "private-merchant-contact-and-amount";

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 1, 31, 18, 30, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ReportRow Row(string application, string? revision, string scope = Scope, long generation = 1) => new()
    {
        Scope = scope,
        Generation = generation,
        Dispatch = Guid.NewGuid(),
        Application = application,
        Tenant = Private,
        Correlation = Private,
        Market = Private,
        Day = new DateOnly(2026, 2, 1),
        Revision = revision,
        Processing = Private,
        Reason = Private,
        Status = "Blocked",
        Requested = 1,
        Blocked = 1,
        Estimate = 123.45m,
        Held = 3.14m,
        Detail = Private
    };

    private static async Task<JsonElement> ReadAsync(HttpClient browser, string query)
    {
        var raw = await browser.GetStringAsync(Path + query);
        raw.ShouldNotContain(Private);
        var data = JsonSerializer.Deserialize<JsonElement>(raw);
        ManagerCatalogTests.Only(data, "from to zone asOf stale rows next");
        data.GetProperty("zone").GetString().ShouldBe("Asia/Kolkata");
        return data;
    }

    [Fact]
    public async Task Scoped_summaries_project_only_the_permitted_aggregates_at_the_India_month_boundary()
    {
        var clock = new Clock();
        await using var host = new AdminHost { ReportClock = clock };
        using var browser = await ManagerCatalogTests.SignInAsync(host);
        (await browser.GetAsync(Path + "overview")).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await host.UpdateAsync(async db =>
        {
            var revision = (await db.Set<Revision>().FirstAsync(r => r.Key == "payment_received")).Id.ToString();
            db.AddRange(new Checkpoint { Scope = Scope, Generation = 1, AsOf = clock.Now.AddMinutes(-2) },
                Row("retail", revision), Row("retail", revision), Row("retail", revision, "green"),
                Row("garage", Private), Row(Private, revision, generation: 3));
        });
        var overview = await ReadAsync(browser, "overview?application=retail");
        overview.GetProperty("from").GetString().ShouldBe("2026-02-01");
        overview.GetProperty("to").GetString().ShouldBe("2026-02-28");
        overview.GetProperty("stale").GetBoolean().ShouldBeTrue();
        var counts = overview.GetProperty("rows")[0];
        ManagerCatalogTests.Only(counts, "application requested sent delivered read failed blocked");
        counts.GetProperty("requested").GetInt64().ShouldBe(2);
        var before = await ReadAsync(browser, "overview?from=2026-01-31");
        before.GetProperty("rows").GetArrayLength().ShouldBe(0);

        var usage = await ReadAsync(browser, "usage?template=payment_received&status=Blocked");
        usage.GetProperty("rows").GetArrayLength().ShouldBe(1);
        var entry = usage.GetProperty("rows")[0];
        ManagerCatalogTests.Only(entry, "application day template number status requested sent delivered read failed blocked");
        entry.GetProperty("template").GetString().ShouldBe("payment_received");
        entry.GetProperty("blocked").GetInt64().ShouldBe(2);
        var unknown = await ReadAsync(browser, "usage?application=garage");
        unknown.GetProperty("rows")[0].GetProperty("template").ValueKind.ShouldBe(JsonValueKind.Null);
        var exceptions = await ReadAsync(browser, "exceptions?application=retail");
        var item = exceptions.GetProperty("rows")[0];
        ManagerCatalogTests.Only(item, "application category count");
        item.GetProperty("category").GetString().ShouldBe("Blocked");
        item.GetProperty("count").GetInt64().ShouldBe(2);
    }

    [Fact]
    public async Task Registry_shows_paused_products_without_merchants_and_paging_binds_scope_session_area_and_filters()
    {
        var clock = new Clock();
        await using var host = new AdminHost { ReportClock = clock };
        using var manager = await ManagerCatalogTests.SignInAsync(host);
        using var admin = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        await host.UpdateAsync(async db =>
        {
            var app = await db.Set<Product>().SingleAsync(a => a.ApplicationId == "garage");
            app.Enabled = false;
            app.Tenants = [Private];
            db.Add(new Product { Scope = "green", ApplicationId = Private });
        });
        const string start = "applications?size=1";
        var first = await ReadAsync(manager, start);
        var app = first.GetProperty("rows")[0];
        ManagerCatalogTests.Only(app, "application enabled key locale variant number");
        app.GetProperty("application").GetString().ShouldBe("garage");
        app.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        app.GetProperty("number").ValueKind.ShouldBe(JsonValueKind.Null);
        var cursor = "&cursor=" + first.GetProperty("next").GetString();
        (await admin.GetAsync(Path + start + cursor)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await manager.GetAsync(Path + "usage?size=1" + cursor)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await manager.GetAsync(Path + start + cursor + "&application=retail")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var second = await ReadAsync(manager, start + cursor);
        second.GetProperty("rows")[0].GetProperty("application").GetString().ShouldBe("retail");
        clock.Now = clock.Now.AddMinutes(15);
        (await manager.GetAsync(Path + start + cursor)).StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task No_drill_down_query_parameters_duplicate_filters_unbounded_periods_or_arbitrary_areas()
    {
        await using var host = new AdminHost();
        using var browser = await ManagerCatalogTests.SignInAsync(host);
        string[] invalid =
        [
            "overview?from=2026-01-01&to=2026-04-04", "exceptions?merchant=shop", "usage?status=invalid", "applications?from=2026-01-01",
            "usage?tenant=shop", "overview?size=101", "overview?size=0", "usage?size=1&size=2", "applications?cursor=invalid",
            "usage?application=foo%0Abar", "usage?template=", "exceptions?status=Blocked", "usage?events=true"
        ];
        foreach (var query in invalid)
        {
            (await browser.GetAsync(Path + query)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, query);
        }
        (await browser.GetAsync(Path + "ledger")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
