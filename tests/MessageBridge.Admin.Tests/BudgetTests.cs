using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class BudgetTests
{
    private const string Root = "/v1/applications/retail";
    private const string Path = Root + "/budget";
    private static BudgetChange Change() => new(Guid.NewGuid(), 0, DateTimeOffset.UtcNow.AddDays(-1),
        DateTimeOffset.UtcNow.AddDays(1), "100", "Approved spending");

    [Fact]
    public async Task Product_can_get_a_scoped_renewal_reference_without_access_to_the_contact_store()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        host.EnableContactTests();
        using var product = host.Browser();
        var lookup = new ContactPolicy.Lookup("shop-demo", "invoice_ready", "+12025550123");
        const string route = "/product/contact/renewal";
        (await product.PostAsJsonAsync(route, lookup)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        product.DefaultRequestHeaders.Authorization = new("Bearer", AdminHost.Token + "-files");
        var grant = new Contracts.V2.ContactUpdate("grant", "Grant", lookup.Tenant, lookup.Purpose,
            "permission", DateTimeOffset.UtcNow.AddMinutes(-1))
        {
            Recipient = lookup.Recipient,
            Notice = "notice",
            Source = "checkout",
            Until = DateTimeOffset.UtcNow.AddDays(1)
        };
        (await product.PostAsJsonAsync("/product/contact", grant)).EnsureSuccessStatusCode();
        var stop = grant with { EventId = "stop", Kind = "Withdraw", Reference = "withdrawal" };
        (await product.PostAsJsonAsync("/product/contact", stop)).EnsureSuccessStatusCode();
        var response = await product.PostAsJsonAsync(route, lookup);
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("barrier").GetProperty("renewal").GetString();
        token.ShouldNotBeNull().Length.ShouldBe(64);
        body.ToString().ShouldNotContain(lookup.Recipient);
        (await product.PostAsJsonAsync(route, lookup with { Purpose = "other" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var renew = grant with
        {
            Reference = "fresh",
            EventId = "renew",
            Effective = DateTimeOffset.UtcNow,
            Renewal = token
        };
        (await product.PostAsJsonAsync("/product/contact", renew)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Identity_rotation_audits_the_operator_and_attributes_denials_to_known_sessions()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        host.EnableContactTests();
        using var client = host.Browser();
        const string rotate = "/v1/identity/rotate";
        client.DefaultRequestHeaders.Add("X-Operation-Proof", "invalid");
        (await client.PostAsync(rotate, null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Remove("X-Operation-Proof");
        await AdminHost.SignInAsync(client, "alpha");
        (await client.PostAsync(rotate, null)).EnsureSuccessStatusCode();
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "alpha")).Enabled = false);
        client.DefaultRequestHeaders.Add("X-Operation-Proof", "invalid");
        (await client.PostAsync(rotate, null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await host.UpdateAsync(async db =>
        {
            var audit = db.Set<AuditEntry>();
            (await audit.SingleAsync(a => a.Action == "Identity key verified")).Actor.ShouldBe("alpha");
            var denied = await audit.Where(a => a.Action == "Denied identity rotation").Select(a => a.Actor).ToListAsync();
            denied.ShouldBe(["alpha", "unverified"], ignoreOrder: true);
        });
    }

    [Fact]
    public async Task Management_requires_session_csrf_and_enabled_actor()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var c = host.Browser();
        var input = Change();
        c.DefaultRequestHeaders.Authorization = new("Bearer", AdminHost.Token);
        (await c.GetAsync(Path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await c.PutAsJsonAsync(Path, input)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        c.DefaultRequestHeaders.Authorization = null;
        await AdminHost.SignInAsync(c, "alpha");
        c.DefaultRequestHeaders.Remove("X-CSRF");
        (await c.PutAsJsonAsync(Path, input)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await AdminHost.TokenAsync(c, "/v1/session");
        (await c.PutAsJsonAsync(Path, input)).EnsureSuccessStatusCode();
        var budget = await c.GetFromJsonAsync<JsonElement>(Path);
        budget.GetProperty("currency").GetString().ShouldBe("INR");
        budget.GetProperty("period").GetProperty("available").GetDecimal().ShouldBe(100m);
        var period = budget.GetProperty("period").GetProperty("id").GetGuid();
        var credit = input with { Kind = "Credit", Amount = "10", ExpectedVersion = 1, OperationId = Guid.NewGuid() };
        (await c.PostAsJsonAsync(Root + "/adjustments", credit)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        c.DefaultRequestHeaders.Add("Idempotency-Key", credit.OperationId.ToString());
        (await c.PostAsJsonAsync(Root + "/adjustments", credit)).EnsureSuccessStatusCode();
        (await c.PostAsJsonAsync(Root + "/adjustments", credit)).EnsureSuccessStatusCode();
        var ledger = await c.GetFromJsonAsync<JsonElement>($"{Root}/ledger?period={period}");
        ledger.GetProperty("entries").GetArrayLength().ShouldBe(2);
        (await c.GetAsync($"/v1/applications/garage/ledger?period={period}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "alpha")).Enabled = false);
        (await c.GetAsync(Path)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public void Product_status_projects_the_public_state_in_postgresql_without_loading_dispatch_details()
    {
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql().Options;
        using var db = new MessageBridgeDbContext(options);
        var sql = CatalogApi.ProductStatusQuery(db, "synthetic", "retail", "shop-demo", Guid.NewGuid()).ToQueryString();
        sql.ShouldNotContain(nameof(WhatsAppDispatch.DestinationDigest));
        sql.ShouldNotContain(nameof(WhatsAppDispatch.RequestDigest));
        sql.ShouldNotContain(nameof(WhatsAppDispatch.TransactionReference));
        sql.ShouldContain("'Suppressed'");
        sql.ShouldContain("'Expired'");
    }

    [Fact]
    public async Task Product_cannot_cross_application_or_merchant_and_operator_can_disable_access()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var c = host.Browser();
        await AdminHost.SignInAsync(c, "alpha");
        var id = Guid.NewGuid();
        await host.UpdateAsync(db =>
        {
            var scope = db.Set<Product>().First(p => p.ApplicationId == "retail").Scope;
            var record = new MessageProcessingRecord { Id = Guid.NewGuid(), MessageId = "sale" };
            db.Add(record);
            db.Add(new WhatsAppDispatch
            {
                Id = id,
                Scope = scope,
                ApplicationId = "retail",
                TenantId = "shop-demo",
                ProcessingId = record.Id,
                TransactionReference = "sale",
                DestinationDigest = "masked",
                TemplateRevision = "1",
                Locale = "en",
                Policy = "Simulated"
            });
            db.Add(new DeliveryView
            {
                DispatchId = id,
                State = "Pending",
                NextEligibleAt = DateTimeOffset.UnixEpoch
            });
            return Task.CompletedTask;
        });
        using var product = host.Browser();
        var url = "/product/status/shop-demo/" + id;
        (await product.GetAsync(url)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        product.DefaultRequestHeaders.Authorization = new("Bearer", AdminHost.Token);
        var projected = await product.GetFromJsonAsync<JsonElement>(url);
        projected.GetProperty("nextEligibleAt").GetDateTimeOffset().ShouldBe(DateTimeOffset.UnixEpoch);
        projected.GetProperty("state").GetString().ShouldBe("Pending");
        (await product.GetAsync("/product/status/shop-other/" + id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await c.PutAsJsonAsync(Root + "/access", new { enabled = false, reason = "incident" })).EnsureSuccessStatusCode();
        (await product.GetAsync(url)).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync(Path, Change())).EnsureSuccessStatusCode();
        (await c.GetAsync("/v1/applications/unknown/budget")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await host.UpdateAsync(async db =>
        {
            var view = await db.Set<DeliveryView>().SingleAsync();
            db.Remove(view);
            (await db.Set<WhatsAppDispatch>().SingleAsync()).State = "Queued";
        });
        (await product.GetFromJsonAsync<JsonElement>(url)).GetProperty("state").GetString().ShouldBe("Queued");
        await VerifyFallbackAsync(host, product, url);
        await host.UpdateAsync(async db =>
            (await db.Set<WhatsAppDispatch>().SingleAsync()).ApplicationId = "garage");
        (await product.GetAsync(url)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await c.PutAsJsonAsync(Root + "/access", new { enabled = false, reason = "incident" })).EnsureSuccessStatusCode();
        (await product.GetAsync(url)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static async Task VerifyFallbackAsync(AdminHost host, HttpClient product, string url)
    {
        foreach (var (state, reason, expected) in new[]
        {
            ("Preparing", "", "Pending"), ("Blocked", "", "Suppressed"),
            ("Held", "", "Unknown"), ("Blocked", "RequestExpired", "Expired"),
            ("RetryScheduled", "", "Pending"), ("Parked", "", "Failed")
        })
        {
            await host.UpdateAsync(async db =>
            {
                var d = await db.Set<WhatsAppDispatch>().SingleAsync();
                d.State = state;
                d.Reason = reason;
            });
            (await product.GetFromJsonAsync<JsonElement>(url)).GetProperty("state").GetString().ShouldBe(expected);
        }
    }

    [Fact]
    public async Task Ledger_cursor_stays_in_one_snapshot_and_rejects_cross_application_reuse()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var c = host.Browser();
        await AdminHost.SignInAsync(c, "alpha");
        var change = Change();
        var response = await c.PutAsJsonAsync(Path, change);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        async Task CreditAsync(int version)
        {
            var next = change with { ExpectedVersion = version, Kind = "Credit", OperationId = Guid.NewGuid() };
            c.DefaultRequestHeaders.Remove("Idempotency-Key");
            c.DefaultRequestHeaders.Add("Idempotency-Key", next.OperationId.ToString());
            (await c.PostAsJsonAsync(Root + "/adjustments", next)).EnsureSuccessStatusCode();
        }
        for (var i = 1; i <= 50; i++)
        {
            await CreditAsync(i);
        }
        var url = $"{Root}/ledger?period={id}";
        var page = await c.GetFromJsonAsync<JsonElement>(url);
        page.GetProperty("entries").GetArrayLength().ShouldBe(50);
        var cursor = page.GetProperty("next").GetString();
        await CreditAsync(51);
        var next = await c.GetFromJsonAsync<JsonElement>($"{url}&cursor={cursor}");
        next.GetProperty("entries").GetArrayLength().ShouldBe(1);
        (await c.GetAsync($"/v1/applications/garage/ledger?period={id}&cursor={cursor}")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("0.000000001")]
    [InlineData("1e4")]
    [InlineData("1000000000000")]
    [InlineData("1,000")]
    public async Task Invalid_money_is_rejected_before_mutation(string amount)
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var c = host.Browser();
        await AdminHost.SignInAsync(c, "alpha");
        (await c.PutAsJsonAsync(Path, Change() with { Amount = amount })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await c.PutAsJsonAsync(Path, Change() with { Currency = "USD" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await c.PutAsJsonAsync(Path, Change() with { Reason = "" })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
