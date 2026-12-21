using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class DeliveryApiTests
{
    [Fact]
    public async Task Verified_repair_rebuilds_a_stale_view_once_without_submitting()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        var scope = host.Services.GetRequiredService<CatalogSettings>().Scope;
        var id = Guid.NewGuid();
        var path = "/v1/deliveries/" + id;
        await host.UpdateAsync(db =>
        {
            var processing = Guid.NewGuid();
            db.Add(new MessageProcessingRecord { Id = processing, MessageId = "repair", CreatedAt = DateTimeOffset.UtcNow });
            db.Add(new WhatsAppDispatch
            {
                Id = id,
                ProcessingId = processing,
                ApplicationId = "retail",
                TenantId = "shop",
                Policy = "Simulated",
                TransactionReference = "transaction",
                Scope = scope,
                TemplateRevision = "invoice:1",
                Locale = "en-US",
                DestinationDigest = "hidden",
                State = "Held"
            });
            db.Add(new DeliveryView { DispatchId = id, State = "Unknown", Revision = 1, Version = 1, SourceVersion = 1 });
            db.Add(new DeliveryItem { Id = "fact", Scope = scope, Kind = "delivered", DispatchId = id, Match = "Matched" });
            return Task.CompletedTask;
        });
        using var preview = await client.PostAsJsonAsync(path + "/preview", new { });
        var data = await preview.Content.ReadFromJsonAsync<JsonElement>();
        data.GetProperty("decision").GetProperty("canRepair").GetBoolean().ShouldBeTrue();
        var body = new DeliveryApi.Confirmation(data.GetProperty("previewId").GetGuid(), "Rechecked");
        (await client.PostAsJsonAsync(path + "/repair", body)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(path + "/repair", body)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var detail = await client.GetStringAsync(path);
        detail.ShouldContain("Delivered");
        detail.ShouldNotContain("Preview");
        await host.UpdateAsync(async db =>
        {
            (await db.Set<DeliveryEvent>().SingleAsync()).Version.ShouldBe(2);
            (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(0);
        });
    }

    [Fact]
    public async Task Cursor_orders_equal_request_times_and_keeps_each_dispatch_on_one_page()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        var scope = host.Services.GetRequiredService<CatalogSettings>().Scope;
        var now = DateTimeOffset.UtcNow;
        await host.UpdateAsync(db =>
        {
            for (var i = 0; i < 26; i++)
            {
                var processing = Guid.NewGuid();
                db.Add(new MessageProcessingRecord { Id = processing, MessageId = processing.ToString(), CreatedAt = now });
                db.Add(new WhatsAppDispatch
                {
                    Id = Guid.NewGuid(),
                    ProcessingId = processing,
                    ApplicationId = "retail",
                    TenantId = "shop",
                    Policy = "Simulated",
                    TransactionReference = "test",
                    Scope = scope,
                    TemplateRevision = "invoice:1",
                    Locale = "en-US",
                    DestinationDigest = "hidden",
                    State = "Held"
                });
            }
            return Task.CompletedTask;
        });
        var first = await client.GetFromJsonAsync<JsonElement>("/v1/deliveries");
        var cursor = first.GetProperty("next").GetString();
        var second = await client.GetFromJsonAsync<JsonElement>("/v1/deliveries?cursor=" + cursor);
        first.GetProperty("rows").GetArrayLength().ShouldBe(25);
        var final = second.GetProperty("rows").EnumerateArray().Single();
        first.ToString().ShouldNotContain(final.GetProperty("id").GetString()!);
        final.GetProperty("state").GetString().ShouldBe("Unknown");
        second.GetProperty("more").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Filters_reject_oversize_repeated_and_invalid_cursor_values()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        string[] invalid = ["merchant=" + new string('x', 257), "request=a&request=b", "cursor=x", "cursor=1.no",
            "cursor=-1.x", "cursor=9223372036854775807.x", "cursor=no.id"];
        foreach (var query in invalid)
        {
            (await client.GetAsync("/v1/deliveries?" + query)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        (await client.GetAsync("/v1/deliveries?cursor=1." + Guid.NewGuid())).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Protected_delivery_reads_and_reviews_are_scoped_redacted_and_stale_safe()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        var scope = host.Services.GetRequiredService<CatalogSettings>().Scope;
        using var client = host.Browser();
        var id = Guid.NewGuid();
        var path = "/v1/deliveries/" + id;
        (await client.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(client, "alpha");
        await host.UpdateAsync(db =>
        {
            var processing = Guid.NewGuid();
            db.Add(new MessageProcessingRecord { Id = processing, MessageId = "request-17", CreatedAt = DateTimeOffset.UtcNow });
            db.Add(new WhatsAppDispatch
            {
                Id = id,
                ProcessingId = processing,
                ApplicationId = "retail",
                TenantId = "shop",
                Policy = "Simulated",
                TransactionReference = "transaction",
                Scope = scope,
                TemplateRevision = "invoice:1",
                Locale = "en-US",
                DestinationDigest = "hidden-digest",
                State = "Held"
            });
            db.Add(new DeliveryView { DispatchId = id, State = "Unknown", Revision = 1, Version = 1, SourceVersion = 1 });
            return Task.CompletedTask;
        });
        var list = await client.GetStringAsync("/v1/deliveries?exceptions=true&merchant=shop");
        list.ShouldContain("request-17");
        var filtered = "/v1/deliveries?application=retail&state=Unknown&template=invoice:1&request=request-17&page=0";
        (await client.GetStringAsync(filtered + "&date=" + DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"))).ShouldContain("request-17");
        (await client.GetStringAsync(filtered + "&date=2000-01-01")).ShouldNotContain("request-17");
        (await client.GetStringAsync(filtered + "&conflict=true")).ShouldNotContain("request-17");
        list.ShouldNotContain("hidden-digest");
        (await client.GetStringAsync("/v1/deliveries?merchant=other")).ShouldNotContain("request-17");
        (await client.GetStringAsync(path)).ShouldContain("Unknown");
        using var preview = await client.PostAsJsonAsync(path + "/preview", new { });
        var key = (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("previewId").GetGuid();
        var body = new DeliveryApi.Confirmation(key, "Investigated");
        foreach (var reason in new[] { "", "a\nb", "https://example.test", new string('a', 161) })
        {
            var invalid = await client.PostAsJsonAsync(path + "/review", body with { Reason = reason });
            invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        var missing = await client.PostAsJsonAsync(path + "/review", body with { PreviewId = Guid.NewGuid() });
        missing.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(path + "/review", body)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(path + "/review", body)).EnsureSuccessStatusCode();
        var changed = await client.PostAsJsonAsync(path + "/review", body with { Reason = "Changed reason" });
        changed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await host.UpdateAsync(async db =>
        {
            (await db.Set<DeliveryReview>().SingleAsync(x => x.Action == "Preview")).At = DateTimeOffset.UtcNow.AddMinutes(-6);
        });
        (await client.PostAsJsonAsync(path + "/review", body)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await host.UpdateAsync(async db =>
        {
            (await db.Set<DeliveryReview>().SingleAsync(x => x.Action == "Preview")).At = DateTimeOffset.UtcNow;
            (await db.Set<DeliveryReview>().CountAsync()).ShouldBe(2);
            (await db.Set<DeliveryView>().SingleAsync()).Revision++;
        });
        (await client.PostAsJsonAsync(path + "/review", body)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await host.UpdateAsync(async db => (await db.Set<WhatsAppDispatch>().SingleAsync()).Version++);
        (await client.PostAsJsonAsync(path + "/preview", new { })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await host.UpdateAsync(async db => (await db.Set<WhatsAppDispatch>().SingleAsync()).Scope = "other");
        (await client.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
