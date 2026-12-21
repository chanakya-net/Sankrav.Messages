using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Reporting;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ReportTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 1, 31, 18, 29, 59, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ReportRow Row(int i) => new()
    {
        Scope = "local:Simulated:",
        Generation = 1,
        Dispatch = Guid.NewGuid(),
        Application = "retail",
        Tenant = "demo",
        Day = new DateOnly(2026, 1, 1),
        Submitted = new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero).AddSeconds(i),
        Processing = "Accepted",
        Status = "Read",
        Requested = 1,
        Detail = "{}"
    };

    [Fact]
    public async Task History_rejects_invalid_filters_and_cross_endpoint_cursor_reuse()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        string[] queries =
        [
            "from=2026-02-01&to=2026-01-01",
            "size=0",
            "order=invalid",
            "tenant=shop%0Aname",
            "correlation=" + new string('x', 129),
            "cursor=invalid&snapshot=invalid"
        ];
        foreach (var query in queries)
        {
            (await client.GetAsync("/v1/messages?" + query)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        (await client.GetAsync("/v1/usage?cursor=invalid")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync($"/v1/messages/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var usage = await client.GetFromJsonAsync<JsonElement>("/v1/usage?from=2026-01-01&to=2026-01-31");
        var token = usage.GetProperty("metadata").GetProperty("snapshot").GetString();
        using var changed = await client.GetAsync("/v1/messages?from=2026-01-01&to=2026-02-01&snapshot=" + token);
        changed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Snapshot_keeps_ist_dates_allows_resorting_and_expires()
    {
        var clock = new Clock();
        await using var host = new AdminHost { ReportClock = clock };
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        var rows = new[] { Row(0), Row(1), Row(2) };
        await host.UpdateAsync(async db =>
        {
            db.Add(new Checkpoint { Scope = "local:Simulated:", Generation = 1, AsOf = clock.Now });
            db.AddRange(rows);
            await db.SaveChangesAsync();
        });
        var usage = await client.GetFromJsonAsync<JsonElement>("/v1/usage");
        var token = "snapshot=" + usage.GetProperty("metadata").GetProperty("snapshot").GetString();
        var first = await client.GetFromJsonAsync<JsonElement>("/v1/messages?size=1&order=asc&" + token);
        first.GetProperty("rows")[0].GetProperty("dispatch").GetGuid().ShouldBe(rows[0].Dispatch);
        var next = "/v1/messages?size=1&cursor=" + first.GetProperty("next").GetString();
        clock.Now = clock.Now.AddSeconds(2);
        (await client.GetAsync(next)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var second = await client.GetFromJsonAsync<JsonElement>(next + "&order=asc");
        second.GetProperty("rows")[0].GetProperty("dispatch").GetGuid().ShouldBe(rows[1].Dispatch);
        var last = await client.GetFromJsonAsync<JsonElement>("/v1/messages?" + token);
        last.GetProperty("rows")[0].GetProperty("dispatch").GetGuid().ShouldBe(rows[2].Dispatch);
        (await client.GetAsync("/v1/messages?from=2026-02-01&" + token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync("/v1/messages/export?" + token)).EnsureSuccessStatusCode();
        clock.Now = clock.Now.AddMinutes(15);
        (await client.GetAsync("/v1/usage?" + token)).StatusCode.ShouldBe(HttpStatusCode.Gone);
        (await client.GetAsync(next + "&order=asc")).StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Rejects_export_when_one_row_over_the_limit()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        await host.UpdateAsync(async db =>
        {
            db.Add(new Checkpoint { Scope = "local:Simulated:", Generation = 1, AsOf = DateTimeOffset.UtcNow });
            db.AddRange(Enumerable.Range(0, 10000).Select(Row));
            await db.SaveChangesAsync();
        });
        const string path = "/v1/messages/export?from=2026-01-01";
        var csv = await client.GetStringAsync(path);
        csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(10001);
        await host.UpdateAsync(async db =>
        {
            db.Add(Row(10000));
            await db.SaveChangesAsync();
        });
        using var response = await client.GetAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).ShouldContain("10,000");
        response.Content.Headers.ContentDisposition.ShouldBeNull();
    }

    [Theory]
    [InlineData("=SUM(A1)")]
    [InlineData(" \t+1")]
    [InlineData("@x")]
    [InlineData("\r-2")]
    public void Spreadsheet_formulas_are_quoted_as_data(string value) => ReportApi.Cell(value).ShouldBe("\"'" + value + "\"");

    [Fact]
    public async Task Snapshot_binds_actor_scope_export_and_stable_pages()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        using var other = host.Browser();
        (await client.GetAsync("/v1/messages")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(client, "alpha");
        await AdminHost.SignInAsync(other, "beta");
        await host.UpdateAsync(async db =>
        {
            db.Add(new Checkpoint { Scope = "local:Simulated:", Generation = 1, AsOf = DateTimeOffset.UtcNow });
            for (var i = 0; i < 4; i++)
            {
                db.Add(new ReportRow
                {
                    Scope = "local:Simulated:",
                    Generation = 1,
                    Dispatch = Guid.NewGuid(),
                    Application = "retail",
                    Tenant = "demo",
                    Correlation = " \t=1,\"x\"\n",
                    Day = new DateOnly(2026, 1, 1),
                    Processing = "Accepted",
                    Status = "Read",
                    Requested = 1,
                    Detail = "{}"
                });
            }
            await db.SaveChangesAsync();
        });
        const string path = "/v1/messages?from=2026-01-01&size=1";
        var result = await client.GetFromJsonAsync<JsonElement>(path);
        var cursor = "&cursor=" + result.GetProperty("next").GetString();
        (await other.GetAsync(path + cursor)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync(path + cursor + "&application=garage")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync(path + cursor + "bad")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var second = await client.GetFromJsonAsync<JsonElement>(path + cursor);
        second.GetProperty("rows")[0].GetProperty("dispatch").GetGuid()
            .ShouldNotBe(result.GetProperty("rows")[0].GetProperty("dispatch").GetGuid());
        var token = "&snapshot=" + result.GetProperty("metadata").GetProperty("snapshot").GetString();
        var first = result.GetProperty("rows")[0].GetProperty("dispatch").GetGuid();
        var detail = await client.GetFromJsonAsync<JsonElement>($"/v1/messages/{first}?from=2026-01-01&size=1" + token);
        detail.ToString().ShouldBe("{}");
        var csv = await client.GetStringAsync("/v1/messages/export?from=2026-01-01&size=1" + token);
        csv.ShouldContain("\"' \t=1,\"\"x\"\"\n\"");
        var usage = await client.GetFromJsonAsync<JsonElement>("/v1/usage?from=2026-01-01&size=1" + token);
        usage.GetProperty("rows")[0].GetProperty("requested").GetInt32().ShouldBe(4);
        (await client.GetAsync("/v1/messages?size=201")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync("/v1/messages?from=2026-01-01&to=2026-04-04")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Management_revalidates_access_and_rejects_invalid_imports_and_registration()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        foreach (var path in new[] { "applications", "audit", "statements", "messages?order=asc", "usage" })
        {
            using var result = await client.GetAsync("/v1/" + path);
            result.EnsureSuccessStatusCode();
        }
        using var bad = await client.PostAsJsonAsync("/v1/applications/unknown/register", new { reasonText = "test" });
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var invoice = new Invoice("123", "garage", new DateOnly(2026, 1, 1), 1, "INR", "synthetic", [new("item", 1)], 0, 0, 0, 1);
        foreach (var path in new[] { "statements", "statements/preview" })
        {
            using var denied = await client.PostAsJsonAsync("/v1/" + path, invoice);
            denied.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        client.DefaultRequestHeaders.Remove("X-CSRF");
        using var csrf = await client.PostAsJsonAsync("/v1/statements/1/release", new { reasonText = "test" });
        csrf.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await host.UpdateAsync(async db =>
        {
            var actor = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                db.Set<Infrastructure.Catalog.OperatorAccount>(), a => a.Login == "alpha");
            actor.Enabled = false;
        });
        foreach (var path in new[] { "applications", "audit", "messages/export", "usage", "messages", "statements" })
        {
            using var denied = await client.GetAsync("/v1/" + path);
            denied.IsSuccessStatusCode.ShouldBeFalse();
        }
    }
}
