using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class OperatorTests
{
    [Fact]
    public async Task Independent_local_identities_and_protected_mutations()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var alpha = host.Browser();
        using var beta = host.Browser();
        const string path = "/v1/templates";
        (await alpha.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await alpha.GetAsync("/templates")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await alpha.GetAsync("http://localhost/sign-in")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var edit = new DraftEdit(CatalogFixtures.Receipt with { Key = "other" });
        (await alpha.PostAsJsonAsync(path, edit)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(alpha, "alpha");
        await AdminHost.SignInAsync(beta, "beta");
        alpha.DefaultRequestHeaders.Remove("X-CSRF");
        (await alpha.PostAsJsonAsync(path, edit)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await alpha.PostAsJsonAsync("/auth/sign-out", new { })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await AdminHost.TokenAsync(alpha, "/v1/session");
        alpha.DefaultRequestHeaders.Add("X-Activity", "user");
        var draft = await ReadAsync(await alpha.PostAsJsonAsync(path, edit));
        var id = draft.GetProperty("id").GetGuid();
        var url = "/v1/template-revisions/" + id;
        var change = edit with { Version = 1 };
        (await beta.PutAsJsonAsync(url, change)).EnsureSuccessStatusCode();
        (await alpha.PutAsJsonAsync(url, change)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var history = await beta.GetFromJsonAsync<JsonElement>(url + "/history");
        history[0].GetProperty("actor").GetString().ShouldBe("beta");
        history[1].GetProperty("actor").GetString().ShouldBe("alpha");
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(x => x.Login == "alpha")).Enabled = false);
        (await alpha.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await alpha.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await beta.GetAsync(path)).EnsureSuccessStatusCode();
        (await beta.PostAsJsonAsync("/auth/sign-out", new { })).EnsureSuccessStatusCode();
        (await beta.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await beta.PostAsJsonAsync("/auth/sign-out", new { })).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("absolute")]
    [InlineData("revoked")]
    public async Task Session_loss_stops_read_and_write(string reason)
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        await host.UpdateAsync(async db =>
        {
            var s = await db.Set<OperatorSession>().SingleAsync();
            s.LastSeen = reason == "idle" ? DateTimeOffset.UtcNow.AddHours(-1) : s.LastSeen;
            db.Entry(s).Property(x => x.Expires).CurrentValue = reason == "absolute" ? DateTimeOffset.UtcNow.AddSeconds(-1) : s.Expires;
            s.Revoked = reason == "revoked";
        });
        var edit = new DraftEdit(CatalogFixtures.Receipt);
        (await browser.PostAsJsonAsync("/v1/templates", edit)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await browser.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Disabled_unknown_and_rate_limited_accounts()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser();
        const string login = "/auth/sign-in";
        (await browser.PostAsJsonAsync(login, new Login("alpha", AdminHost.Password))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await AdminHost.TokenAsync(browser, "/auth/start");
        foreach (var name in new[] { "unknown", "disabled" })
        {
            (await browser.PostAsJsonAsync(login, new Login(name, AdminHost.Password))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        for (var i = 0; i < 5; i++)
        {
            (await browser.PostAsJsonAsync(login, new Login("alpha", "invalid"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        (await browser.PostAsJsonAsync(login, new Login("alpha", AdminHost.Password))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Submit_approve_publish_and_withdraw_with_product_boundary()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        const string query = "/v1/templates?search=payment_received&locale=en-US&variant=Text&status=Draft";
        var rows = await browser.GetFromJsonAsync<JsonElement>(query);
        var id = rows.GetProperty("rows")[0].GetProperty("id").GetGuid();
        var url = "/v1/template-revisions/" + id;
        (await browser.GetAsync("/v1/templates/payment_received/revisions")).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync("/v1/template-preview", CatalogFixtures.Receipt)).EnsureSuccessStatusCode();
        var op = await ReadAsync(await browser.PostAsJsonAsync(url + "/submit", new Change(1)));
        var opId = op.GetProperty("id").GetGuid();
        await host.ProcessAsync();
        (await browser.GetAsync("/v1/template-operations/" + opId)).EnsureSuccessStatusCode();
        (await browser.GetAsync(url + "/impact")).EnsureSuccessStatusCode();
        var result = await browser.GetFromJsonAsync<JsonElement>(url);
        result.GetProperty("revision").GetProperty("status").GetString().ShouldBe("Approved");
        var publish = new Decision(id, "Text", 0, "Publish", "test", null);
        const string grant = "/v1/applications/retail/template-grants/payment_received/en-US";
        (await browser.PutAsJsonAsync(grant, publish)).EnsureSuccessStatusCode();
        (await browser.GetAsync(url + "/impact")).EnsureSuccessStatusCode();
        (await browser.GetAsync("/v1/templates?application=retail&publication=Published")).EnsureSuccessStatusCode();
        (await browser.GetAsync("/product/manifest")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var product = host.Browser();
        product.DefaultRequestHeaders.Authorization = new("Bearer", AdminHost.Token);
        (await product.GetFromJsonAsync<JsonElement>("/product/manifest")).GetArrayLength().ShouldBe(1);
        (await product.GetAsync(url)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var file = new FileRegistration("shop-demo", "ref", "tag", "application/pdf", 1200, "a.pdf",
            new string('a', 64), DateTimeOffset.UtcNow.AddMinutes(20), true);
        (await product.PostAsJsonAsync("/product/files", file)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        product.DefaultRequestHeaders.Authorization = new("Bearer", AdminHost.Token + "-files");
        (await product.PostAsJsonAsync("/product/files", file)).EnsureSuccessStatusCode();
        (await browser.PutAsJsonAsync(grant, publish with { Action = "Withdraw", Version = 1 })).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync(url + "/disable", new Change(3, "review"))).EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
