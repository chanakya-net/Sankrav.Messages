using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class FederatedBoundaryTests
{
    [Fact]
    public async Task Sensitive_read_requires_a_current_one_time_proof_bound_to_exact_target()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser(false);
        await AdminHost.SignInAsync(browser, "alpha");

        (await browser.GetAsync("/v1/templates")).EnsureSuccessStatusCode();
        (await browser.GetAsync("/v1/audit")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var requestId = Guid.NewGuid();
        var grant = await ProofAsync(browser, "GET", "/v1/audit", null, requestId);
        (await CallAsync(browser, "GET", "/v1/messages/export", null, requestId, grant)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await CallAsync(browser, "GET", "/v1/audit", null, Guid.NewGuid(), grant)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await CallAsync(browser, "GET", "/v1/audit", null, requestId, grant)).EnsureSuccessStatusCode();
        (await CallAsync(browser, "GET", "/v1/audit", null, requestId, grant)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Changed_mutation_body_is_refused_and_valid_proof_is_consumed_at_commit()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser(false);
        await AdminHost.SignInAsync(browser, "alpha");
        const string target = "/v1/applications/retail/access";
        const string body = "{\"enabled\":false,\"reason\":\"Synthetic access change\"}";
        const string changed = "{\"enabled\":false,\"reason\":\"Altered review\"}";
        var request = Guid.NewGuid();
        var grant = await ProofAsync(browser, "PUT", target, body, request);
        (await CallAsync(browser, "PUT", target, changed, request, grant)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await host.UpdateAsync(async db =>
            (await db.Set<Product>().SingleAsync(p => p.ApplicationId == "retail")).Enabled.ShouldBeTrue());
        (await CallAsync(browser, "PUT", target, body, request, grant)).EnsureSuccessStatusCode();
        (await CallAsync(browser, "PUT", target, body, request, grant)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await host.UpdateAsync(async db =>
        {
            (await db.Set<Product>().SingleAsync(p => p.ApplicationId == "retail")).Enabled.ShouldBeFalse();
            (await db.Set<AuditEntry>().CountAsync(a => a.Action == "Product disabled")).ShouldBe(1);
        });
    }

    [Theory]
    [InlineData(29)]
    [InlineData(1)]
    public async Task Proof_expires_at_two_minutes_or_the_mfa_boundary_whichever_comes_first(int age)
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser(false);
        await AdminHost.SignInAsync(browser, "alpha");
        var authenticated = DateTimeOffset.UtcNow.AddMinutes(-age);
        await host.UpdateAsync(async db =>
        {
            var session = await db.Set<OperatorSession>().SingleAsync();
            db.Entry(session).Property(s => s.AuthTime).CurrentValue = authenticated;
        });
        using var response = await ProofBrowserHandler.SendJsonAsync(browser, "/v1/session/proofs", new
        {
            method = "GET",
            target = "/v1/audit",
            body = (string?)null,
            requestId = Guid.NewGuid()
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var expires = result.GetProperty("expires").GetDateTimeOffset();
        if (age == 29)
        {
            expires.ShouldBe(authenticated.AddMinutes(30));
        }
        else
        {
            expires.ShouldBeInRange(authenticated.AddMinutes(age).AddSeconds(120), DateTimeOffset.UtcNow.AddSeconds(120));
        }
    }

    [Fact]
    public async Task Stale_mfa_denies_preparation_and_does_not_mutate_business_state()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser(false);
        await AdminHost.SignInAsync(browser, "alpha");
        await host.UpdateAsync(async db =>
        {
            var session = await db.Set<OperatorSession>().SingleAsync();
            db.Entry(session).Property(s => s.AuthTime).CurrentValue = DateTimeOffset.UtcNow.AddMinutes(-31);
        });
        using var denied = await ProofBrowserHandler.SendJsonAsync(browser, "/v1/session/proofs", new
        {
            method = "GET",
            target = "/v1/audit",
            body = (string?)null,
            requestId = Guid.NewGuid()
        });
        denied.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe("ReauthenticationRequired");
        (await browser.GetAsync("/v1/templates")).EnsureSuccessStatusCode();
        (await browser.GetAsync("/v1/audit")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Reading_a_revision_with_older_mfa_checks_identity_online_and_history_stays_protected()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser(false);
        await AdminHost.SignInAsync(browser, "alpha");
        await host.UpdateAsync(async db =>
        {
            var session = await db.Set<OperatorSession>().SingleAsync();
            db.Entry(session).Property(s => s.AuthTime).CurrentValue = DateTimeOffset.UtcNow.AddMinutes(-31);
        });
        var catalog = await browser.GetFromJsonAsync<JsonElement>("/v1/templates");
        var url = "/v1/template-revisions/" + catalog.GetProperty("rows")[0].GetProperty("id").GetGuid();
        (await browser.GetAsync(url)).EnsureSuccessStatusCode();
        (await browser.GetAsync(url + "/impact")).EnsureSuccessStatusCode();
        (await browser.GetAsync(url + "/history")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await browser.PostAsJsonAsync(url + "/submit", new Change(1))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        host.Services.GetRequiredService<FederatedTestProtocol>().FailStatus = true;
        (await browser.GetAsync(url)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await browser.GetAsync(url + "/impact")).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Callback_requires_original_tab_and_strict_state_and_cannot_be_replayed()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser(false);
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var digest = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        var data = new { tabDigest = digest, returnPage = "/templates", forceFresh = false };
        (await ProofBrowserHandler.SendJsonAsync(browser, "/auth/identity/start", data)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await AdminHost.TokenAsync(browser, "/auth/start");
        using var start = await ProofBrowserHandler.SendJsonAsync(browser, "/auth/identity/start", data);
        start.EnsureSuccessStatusCode();
        var body = await start.Content.ReadFromJsonAsync<JsonElement>();
        var state = QueryHelpers.ParseQuery(new Uri(body.GetProperty("navigationUrl").GetString()!).Query)["state"].ToString();
        var callback = QueryHelpers.AddQueryString("/auth/identity/callback", new Dictionary<string, string?>
        {
            ["state"] = state,
            ["iss"] = FederatedTestProtocol.Issuer,
            ["code"] = "alpha"
        });
        using var redirected = await browser.GetAsync(callback);
        redirected.Headers.Location!.OriginalString.ShouldBe("/sign-in?complete=1");
        await AdminHost.TokenAsync(browser, "/auth/start");
        var wrong = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        using var foreign = await ProofBrowserHandler.SendJsonAsync(browser, "/auth/identity/complete", new { tabSecret = wrong });
        foreign.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await browser.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProofBrowserHandler.SendJsonAsync(browser, "/auth/identity/complete", new { tabSecret = secret }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ProofBrowserHandler.SendJsonAsync(browser, "/auth/identity/complete", new { tabSecret = secret }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Explicit_logout_retry_bootstraps_local_csrf_even_when_provider_status_is_unavailable()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser(false);
        await AdminHost.SignInAsync(browser, "alpha");
        await host.UpdateAsync(async db =>
            (await db.Set<OperatorSession>().SingleAsync()).StatusVerifiedAt = DateTimeOffset.UtcNow.AddMinutes(-6));
        host.Services.GetRequiredService<FederatedTestProtocol>().FailStatus = true;
        (await browser.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        browser.DefaultRequestHeaders.Remove("X-CSRF");
        (await browser.PostAsJsonAsync("/auth/sign-out", new { })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await AdminHost.TokenAsync(browser, "/auth/logout-start");
        using var logout = await browser.PostAsJsonAsync("/auth/sign-out", new { });
        logout.EnsureSuccessStatusCode();
        (await logout.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pending").GetBoolean().ShouldBeTrue();
        (await browser.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await host.UpdateAsync(async db =>
        {
            (await db.Set<OperatorSession>().SingleAsync()).Revoked.ShouldBeTrue();
            (await db.Set<IdentityTerminationWork>().CountAsync(w => w.State == "pending")).ShouldBe(1);
        });
    }

    private static async Task<string> ProofAsync(HttpClient browser, string method, string target, string? body, Guid requestId)
    {
        using var response = await ProofBrowserHandler.SendJsonAsync(browser, "/v1/session/proofs",
            new { method, target, body, requestId });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("grant").GetString()!;
    }

    private static async Task<HttpResponseMessage> CallAsync(
        HttpClient browser, string method, string target, string? body, Guid requestId, string grant)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        request.Headers.Add("X-Operation-Proof", grant);
        request.Headers.Add("X-Operation-Id", requestId.ToString("D"));
        request.Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");
        return await browser.SendAsync(request);
    }
}
