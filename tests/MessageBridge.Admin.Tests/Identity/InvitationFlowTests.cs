using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class InvitationFlowTests
{
    private const string StartUrl = "/auth/identity/start";
    private const string CompleteUrl = "/auth/identity/complete";

    [Theory]
    [InlineData("missing-header", HttpStatusCode.BadRequest)]
    [InlineData("normal-start", HttpStatusCode.BadRequest)]
    [InlineData("no-fresh", HttpStatusCode.BadRequest)]
    [InlineData("wrong-origin", HttpStatusCode.Forbidden)]
    [InlineData("csrf", HttpStatusCode.Forbidden)]
    [InlineData("query", HttpStatusCode.BadRequest)]
    [InlineData("extra-field", HttpStatusCode.BadRequest)]
    [InlineData("signed-in", HttpStatusCode.Conflict)]
    [InlineData("oversized", HttpStatusCode.BadRequest)]
    [InlineData("other-route", HttpStatusCode.BadRequest)]
    public async Task JoinRequiresExplicitSignedOutFreshIntentBeforeCheckingCredentials(string issue, HttpStatusCode expected)
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        using var browser = host.Browser(false);
        if (issue == "signed-in")
        {
            await AdminHost.SignInAsync(browser, "alpha");
        }
        if (issue != "csrf")
        {
            await AdminHost.TokenAsync(browser, "/auth/start");
        }
        var value = issue == "oversized" ? new string('x', 129) : "placeholder";
        using var response = await StartAsync(browser, "tab", value, issue);
        Assert.Equal(expected, response.StatusCode);
        await host.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Set<InvitationFailure>().ToListAsync());
            Assert.False(await db.Set<IdentityAttempt>().AnyAsync(a => a.InvitationId != null));
        });
    }

    [Fact]
    public async Task ValidInvitationUsesPinnedAdapterAndBothReceiptsWithoutApproval()
    {
        await using var host = new AdminHost();
        var credential = await CreateAsync(host);
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        var secret = await StageAsync(browser, credential);
        var completion = ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = secret });
        await host.Services.GetRequiredService<IdentityWorkWakeup>().WaitAsync(default);
        using var worker = new IdentityReconciliationWorker(host.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.DrainAsync(default);
        using var response = await completion;
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("authenticated", result.GetProperty("outcome").GetString());
        Assert.Equal("/templates", result.GetProperty("returnPage").GetString());
        var session = await browser.GetFromJsonAsync<JsonElement>("/v1/session");
        Assert.Equal("TemplateManager", session.GetProperty("role").GetString());
        Assert.Equal("ravi", session.GetProperty("login").GetString());
        await host.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Set<IdentityEnrollment>().ToListAsync());
            var invite = await db.Set<OperatorInvitation>().SingleAsync();
            Assert.Equal("Accepted", invite.State);
            Assert.Null(invite.Verifier);
            var link = await db.Set<OperatorIdentityLink>().SingleAsync(l => l.AccountId == invite.AccountId);
            Assert.Equal(FederatedTestProtocol.Subject("recipient"), link.Subject);
            Assert.NotNull(link.LinkedAt);
            Assert.NotNull(link.ProtectedAt);
            Assert.Equal(2, await db.Set<IdentitySignalWork>().CountAsync(w => w.State == "committed"));
        });
        using var replay = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = secret });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using var fresh = host.Browser(false);
        await AdminHost.SignInAsync(fresh, "recipient");
        var another = await fresh.GetFromJsonAsync<JsonElement>("/v1/session");
        Assert.Equal("TemplateManager", another.GetProperty("role").GetString());
    }

    [Fact]
    public async Task TechnicalDelayKeepsMembershipAndOrdinarySignInRecoversEvenAfterLocalDisableDuringSetup()
    {
        await using var host = new AdminHost();
        var credential = await CreateAsync(host);
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        var secret = await StageAsync(browser, credential);
        using var response = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = secret });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("provisioning", result.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("reference").ValueKind);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/v1/session")).StatusCode);
        await host.UpdateAsync(async db =>
        {
            var account = await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "ravi");
            account.Enabled = false;
            account.AccessVersion++;
        });
        using var worker = new IdentityReconciliationWorker(host.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.DrainAsync(default);
        var denied = await AdminHost.AuthenticateAsync(browser, "recipient");
        Assert.Equal("denied", denied.GetProperty("outcome").GetString());
        await host.UpdateAsync(async db =>
        {
            var account = await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "ravi");
            Assert.Equal(2, await db.Set<IdentitySignalWork>().CountAsync(w => w.State == "committed"));
            Assert.Empty(await db.Set<IdentityEnrollment>().ToListAsync());
            account.Enabled = true;
            account.AccessVersion++;
            account.EligibleAfter = DateTimeOffset.UtcNow;
        });
        await AdminHost.SignInAsync(browser, "recipient");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureBetweenStartAndCompletionCannotCreateEnrollment(bool offline)
    {
        await using var host = new AdminHost();
        var credential = await CreateAsync(host);
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        var secret = await StageAsync(browser, credential);
        if (offline)
        {
            host.Services.GetRequiredService<FederatedTestProtocol>().FailStatus = true;
        }
        else
        {
            await host.UpdateAsync(async db =>
            {
                var invitation = await db.Set<OperatorInvitation>().SingleAsync();
                invitation.State = "Replaced";
                invitation.Version++;
                invitation.Verifier = null;
            });
        }
        using var response = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = secret });
        Assert.Equal(offline ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, response.StatusCode);
        await host.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Set<IdentityEnrollment>().ToListAsync());
            Assert.False(await db.Set<OperatorAccount>().AnyAsync(a => a.Login == "ravi"));
            Assert.Empty(await db.Set<IdentitySignalWork>().ToListAsync());
            if (offline)
            {
                Assert.Equal("Open", (await db.Set<OperatorInvitation>().SingleAsync()).State);
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleCookieDoesNotBlockJoinOrRequireManualLogout(bool onlineDenial)
    {
        await using var host = new AdminHost();
        var credential = await CreateAsync(host);
        using var browser = host.Browser(false);
        await AdminHost.SignInAsync(browser, "beta");
        await host.UpdateAsync(async db =>
        {
            var stale = await db.Set<OperatorSession>().SingleAsync(s => s.Account.Login == "beta");
            if (onlineDenial)
            {
                stale.StatusVerifiedAt = null;
                var protocol = host.Services.GetRequiredService<FederatedTestProtocol>();
                await protocol.TerminateAsync(new(stale.ProviderSubject!, stale.ProviderSid!), default);
            }
            else
            {
                stale.Revoked = true;
            }
        });
        if (onlineDenial)
        {
            using var denied = await browser.GetAsync("/v1/session");
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Contains(denied.Headers.GetValues("Set-Cookie"), h => h.StartsWith("__Host-mb-session=;", StringComparison.Ordinal));
        }
        await AdminHost.TokenAsync(browser, "/auth/start");
        await StageAsync(browser, credential);
        await host.UpdateAsync(async db => Assert.Equal("Open", (await db.Set<OperatorInvitation>().SingleAsync()).State));
    }

    private static async Task<string> CreateAsync(AdminHost host)
    {
        await host.SeedOperatorsAsync();
        using var admin = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        using var created = await ProofBrowserHandler.SendJsonAsync(admin, "/v1/team/invitations",
            new { alias = "ravi", reason = "Template authoring" });
        created.EnsureSuccessStatusCode();
        var invite = await created.Content.ReadFromJsonAsync<JsonElement>();
        var fragment = new Uri(invite.GetProperty("link").GetString()!).Fragment[1..];
        return fragment + "." + invite.GetProperty("code").GetString();
    }

    private static async Task<string> StageAsync(HttpClient browser, string credential)
    {
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        using var start = await StartAsync(browser, secret, credential, "valid");
        start.EnsureSuccessStatusCode();
        var navigation = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("navigationUrl").GetString()!;
        Assert.DoesNotContain(credential.Split('.'), value => navigation.Contains(value, StringComparison.Ordinal));
        var callback = QueryHelpers.AddQueryString("/auth/identity/callback", new Dictionary<string, string?>
        {
            ["state"] = QueryHelpers.ParseQuery(new Uri(navigation).Query)["state"].ToString(),
            ["iss"] = FederatedTestProtocol.Issuer,
            ["code"] = "recipient"
        });
        using var redirected = await browser.GetAsync(callback);
        Assert.Equal("/sign-in?complete=1", redirected.Headers.Location!.OriginalString);
        await AdminHost.TokenAsync(browser, "/auth/start");
        return secret;
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient browser, string secret, string credential, string issue)
    {
        var path = issue switch { "query" => StartUrl + "?query=1", "other-route" => CompleteUrl, _ => StartUrl };
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        var body = new Dictionary<string, object>
        {
            ["tabDigest"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(secret))),
            ["returnPage"] = issue == "normal-start" ? "/templates" : "/join",
            ["forceFresh"] = issue != "no-fresh"
        };
        if (issue == "extra-field")
        {
            body.Add("role", "Admin");
        }
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        request.Headers.Add("Origin", issue == "wrong-origin" ? "https://elsewhere.test" : FederatedTestProtocol.Origin);
        if (issue != "missing-header")
        {
            request.Headers.Add("X-Messaging-Invitation", credential);
        }
        return await browser.SendAsync(request);
    }
}
