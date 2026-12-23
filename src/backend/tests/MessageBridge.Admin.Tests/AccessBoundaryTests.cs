using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests;

public sealed class AccessBoundaryTests
{
    [Fact]
    public async Task Provider_outage_returns_a_catalog_error_and_keeps_the_operator_signed_in()
    {
        await using var host = new AdminHost();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CatalogSettings>().Sender.Mode = Infrastructure.Providers.WhatsAppMode.Disabled;
        await host.SeedOperatorsAsync();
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
        (await c.GetAsync("/v1/templates")).EnsureSuccessStatusCode();
        (await c.PostAsync(path, null)).EnsureSuccessStatusCode();
        var deduplicated = await c.GetFromJsonAsync<JsonElement>("/v1/session");
        deduplicated.GetProperty("idleExpires").GetDateTimeOffset().ShouldBe(active.GetProperty("idleExpires").GetDateTimeOffset());
        await host.UpdateAsync(async db => (await db.Set<OperatorSession>().SingleAsync()).LastSeen = last.AddMinutes(-2));
        (await c.PostAsync(path, null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Deployment_approval_does_not_issue_authority_until_protection_is_committed()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var c = host.Browser();
        var pending = await AdminHost.AuthenticateAsync(c, "new-test");
        pending.GetProperty("outcome").GetString().ShouldBe("pending");
        (await c.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        await using var scope = host.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<CatalogSettings>();
        var provisioning = scope.ServiceProvider.GetRequiredService<IdentityProvisioning>();
        var reference = pending.GetProperty("reference").GetString()!;
        await provisioning.RunAsync(["identity-approve", reference, "new-test", settings.Scope, "deployment-owner",
            "Synthetic independently verified operator"], TextWriter.Null, default);

        var staged = await AdminHost.AuthenticateAsync(c, "new-test");
        staged.GetProperty("outcome").GetString().ShouldBe("provisioning");
        (await c.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await CommitSignalAsync(host, "LinkEstablished");
        (await AdminHost.AuthenticateAsync(c, "new-test")).GetProperty("outcome").GetString().ShouldBe("provisioning");
        (await c.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await CommitSignalAsync(host, "ProtectedBusinessHistoryEstablished");
        await AdminHost.SignInAsync(c, "new-test");
        (await c.GetAsync("/v1/templates")).EnsureSuccessStatusCode();

        using var enabled = host.Browser();
        await AdminHost.SignInAsync(enabled, "alpha");
        await provisioning.RunAsync(["identity-disable", "alpha", settings.Scope, "deployment-owner",
            "Synthetic authority revoked"], TextWriter.Null, default);
        (await enabled.GetAsync("/v1/session")).IsSuccessStatusCode.ShouldBeFalse();
        (await AdminHost.AuthenticateAsync(enabled, "alpha")).GetProperty("outcome").GetString().ShouldBe("denied");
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
        var page = await c.GetFromJsonAsync<JsonElement>("/v1/provider-templates?approved=true");
        page.GetProperty("items")[0].GetProperty("id").GetString().ShouldBe(id);
        page.GetProperty("items")[0].GetProperty("status").GetString().ShouldBe("APPROVED");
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
    private static async Task CommitSignalAsync(AdminHost host, string type)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IdentityWorkStore>();
        var cycle = await store.ClaimAsync(default) ?? throw new InvalidOperationException("Missing durable cycle.");
        var signal = cycle.Signal ?? throw new InvalidOperationException("Missing protection signal.");
        signal.Type.ShouldBe(type);
        var client = scope.ServiceProvider.GetRequiredService<IProductIdentityClient>();
        var receipt = await client.SignalAsync(new Signal(signal.Id.ToString("D"), signal.Subject, signal.Type), default);
        await store.FinishSignalAsync(cycle, receipt, false, default);
        await store.ReleaseAsync(cycle, default);
    }

}
