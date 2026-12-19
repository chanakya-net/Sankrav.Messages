using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class AccessBoundaryTests
{
    [Fact]
    public async Task Provider_outage_returns_a_catalog_error_and_keeps_the_operator_signed_in()
    {
        await using var host = new AdminHost();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CatalogSettings>().Sender.Mode = Infrastructure.Providers.WhatsAppMode.Disabled;
        using var password = new StringReader(AdminHost.Password);
        await scope.ServiceProvider.GetRequiredService<OperatorAccess>().ProvisionAsync(["account", "alpha"], password);
        using var c = host.Browser();
        await AdminHost.SignInAsync(c, "alpha");
        var search = await c.GetAsync("/v1/provider-templates?name=sample");
        search.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await search.Content.ReadAsStringAsync()).ShouldContain("Meta");
        var import = await c.PostAsJsonAsync("/v1/template-imports", new Import("sample", "id", CatalogFixtures.Receipt));
        import.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await import.Content.ReadAsStringAsync()).ShouldContain("Meta");
        (await c.GetAsync("/v1/templates")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Only_authenticated_activity_extends_idle_expiry_and_absolute_deadline_stays_fixed()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var c = host.Browser();
        const string path = "/v1/session/activity";
        (await c.PostAsync(path, null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(c, "alpha");
        var last = DateTimeOffset.UtcNow.AddMinutes(-29);
        await host.UpdateAsync(async db => (await db.Set<OperatorSession>().SingleAsync()).LastSeen = last);
        var before = await c.GetFromJsonAsync<JsonElement>("/v1/session");
        (await c.GetAsync("/v1/templates")).EnsureSuccessStatusCode();
        c.DefaultRequestHeaders.Add("X-Activity", "user");
        c.DefaultRequestHeaders.Remove("X-CSRF");
        (await c.PostAsync(path, null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await AdminHost.TokenAsync(c, "/v1/session");
        var idle = await c.GetFromJsonAsync<JsonElement>("/v1/session");
        idle.GetProperty("idleExpires").GetDateTimeOffset().ShouldBe(last.AddMinutes(30));
        (await c.PostAsync(path, null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var active = await c.GetFromJsonAsync<JsonElement>("/v1/session");
        active.GetProperty("idleExpires").GetDateTimeOffset().ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(29));
        active.GetProperty("expires").GetDateTimeOffset().ShouldBe(before.GetProperty("expires").GetDateTimeOffset());
        await host.UpdateAsync(async db => (await db.Set<OperatorSession>().SingleAsync()).LastSeen = last.AddMinutes(-2));
        (await c.PostAsync(path, null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Provisioning_and_rotation_invalidates_old_sessions()
    {
        await using var host = new AdminHost();
        async Task RunAsync(string action, string login, string input)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var access = scope.ServiceProvider.GetRequiredService<OperatorAccess>();
            using var reader = new StringReader(input);
            await access.ProvisionAsync([action, login], reader);
        }
        await RunAsync("seed", "", "");
        await RunAsync("account", "new-test", AdminHost.Password);
        using var c = host.Browser();
        await AdminHost.SignInAsync(c, "new-test");
        await RunAsync("account", "new-test", AdminHost.Password);
        (await c.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(c, "new-test");
        await RunAsync("disable", "new-test", "");
        (await c.GetAsync("/v1/templates")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("disable", "unknown", ""));
        foreach (var login in new[] { "Bad", "system", "provider" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("account", login, AdminHost.Password));
        }
        foreach (var input in new[] { "", "short", new string('x', 257) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => RunAsync("account", "another", input));
        }
    }

    [Fact]
    public async Task Import_is_idempotent_and_bad_inputs_are_rejected()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var c = host.Browser();
        await AdminHost.SignInAsync(c, "alpha");
        var items = await c.GetFromJsonAsync<JsonElement>("/v1/provider-templates?name=sample");
        var id = items[0].GetProperty("id").GetString()!;
        var d = CatalogFixtures.Receipt with { Key = "external_receipt" };
        var import = new Import("sample_receipt", id, d);
        const string path = "/v1/template-imports";
        var one = await c.PostAsJsonAsync(path, import);
        one.EnsureSuccessStatusCode();
        var two = await c.PostAsJsonAsync(path, import);
        (await two.Content.ReadAsStringAsync()).ShouldBe(await one.Content.ReadAsStringAsync());
        (await c.PostAsJsonAsync(path, import with { Id = "unknown" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var edit = new DraftEdit(d with { Locale = "en-GB" });
        (await c.PostAsJsonAsync("/v1/templates/external_receipt/revisions", edit)).EnsureSuccessStatusCode();
        (await c.GetAsync("/v1/templates?search=absent&publication=Unpublished")).EnsureSuccessStatusCode();
        var badFile = new DraftEdit(d with { Key = "invalid_file" }, Sample: "!");
        (await c.PostAsJsonAsync("/v1/templates", badFile)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Errors_are_redacted_at_boundary()
    {
        await using var host = new AdminHost();
        var failures = new (Exception Error, int Status)[]
        {
            (new DbUpdateConcurrencyException("sensitive"), 409),
            (new DbUpdateException("sensitive"), 503),
            (new TimeoutException("sensitive"), 503),
            (new FormatException("sensitive"), 400)
        };
        foreach (var (error, status) in failures)
        {
            var c = new DefaultHttpContext { RequestServices = host.Services };
            await using var stream = new MemoryStream();
            c.Response.Body = stream;
            await Failures.RunAsync(c, _ => throw error);
            c.Response.StatusCode.ShouldBe(status);
            System.Text.Encoding.UTF8.GetString(stream.ToArray()).ShouldNotContain("sensitive");
        }
    }
}
