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
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class InvitationFlowTests
{
    private const string StartUrl = "/auth/identity/invitation";
    private const string CompleteUrl = "/auth/identity/complete";

    [Theory]
    [InlineData("legacy-header", HttpStatusCode.BadRequest)]
    [InlineData("missing-handoff", HttpStatusCode.BadRequest)]
    [InlineData("normal-start", HttpStatusCode.BadRequest)]
    [InlineData("wrong-origin", HttpStatusCode.BadRequest)]
    [InlineData("csrf", HttpStatusCode.Forbidden)]
    [InlineData("query", HttpStatusCode.BadRequest)]
    [InlineData("extra-field", HttpStatusCode.BadRequest)]
    [InlineData("signed-in", HttpStatusCode.Conflict)]
    [InlineData("oversized", HttpStatusCode.BadRequest)]
    [InlineData("malformed", HttpStatusCode.BadRequest)]
    [InlineData("other-scope", HttpStatusCode.BadRequest)]
    [InlineData("other-challenge", HttpStatusCode.BadRequest)]
    [InlineData("other-version", HttpStatusCode.BadRequest)]
    public async Task JoinRequiresAnExactInvitationIntentAndSignedOutBrowser(string issue, HttpStatusCode expected)
    {
        await using var host = new AdminHost();
        var handoff = await CreateAsync(host);
        using var browser = host.Browser(false);
        if (issue == "signed-in")
        {
            await AdminHost.SignInAsync(browser, "alpha");
        }
        if (issue != "csrf")
        {
            await AdminHost.TokenAsync(browser, "/auth/start");
        }
        var lookup = handoff.Invitation;
        var changed = issue switch
        {
            "other-scope" => lookup with { Offer = lookup.Offer with { Workspace = "different" } },
            "other-version" => lookup with { Offer = lookup.Offer with { Version = lookup.Offer.Version + 1 } },
            "other-challenge" => lookup with { ChallengeId = Guid.NewGuid() },
            _ => lookup
        };
        using var response = await StartAsync(browser, "tab", handoff with { Invitation = changed }, issue);
        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain(handoff.Token, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, host.Services.GetRequiredService<TestInvitationClient>().ResolutionCount);
        await host.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Set<IdentityEnrollment>().ToListAsync());
            Assert.False(await db.Set<IdentityAttempt>().AnyAsync(a => a.InvitationId != null));
            Assert.Equal("Open", (await db.Set<OperatorInvitation>().SingleAsync()).State);
        });
    }

    [Theory]
    [InlineData("recovery", "/sign-in?complete=1")]
    [InlineData("pwd", "/sign-in?error=mfa_enrollment")]
    public async Task InvitationRequiresFactorEvidence(string method, string redirect)
    {
        await using var host = new AdminHost();
        var credential = await CreateAsync(host);
        host.Services.GetRequiredService<FederatedTestProtocol>().Methods = ["mfa", method];
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        await StageAsync(browser, credential, expected: redirect);
        Assert.Equal(0, host.Services.GetRequiredService<TestInvitationClient>().ResolutionCount);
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
        await DrainReceiptsAsync(host);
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
            Assert.Null(invite.ProtectedMail);
            Assert.Equal(credential.Invitation.ChallengeId, invite.ChallengeId);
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

    private static async Task DrainReceiptsAsync(AdminHost host)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await host.Services.GetRequiredService<IdentityWorkWakeup>().WaitAsync(stop.Token);
        using var worker = new IdentityReconciliationWorker(host.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.DrainAsync(default);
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

    internal static async Task<InvitationHandoff> CreateAsync(AdminHost host)
    {
        await host.SeedOperatorsAsync();
        using var admin = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        using var created = await ProofBrowserHandler.SendJsonAsync(admin, "/v1/team/invitations",
            new { alias = "ravi", reason = "Template authoring", email = "ravi@sankrav.test" });
        created.EnsureSuccessStatusCode();
        return await TestInvitationClient.RegisterAsync(host);
    }

    internal static async Task<string> StageAsync(HttpClient browser, InvitationHandoff credential,
        string account = "recipient", string expected = "/sign-in?complete=1")
    {
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        using var start = await StartAsync(browser, secret, credential, "valid");
        start.EnsureSuccessStatusCode();
        var navigation = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("navigationUrl").GetString()!;
        Assert.DoesNotContain(credential.Token, navigation);
        Assert.DoesNotContain(credential.Encode(), navigation);
        Assert.DoesNotContain("ravi", navigation);
        var callback = QueryHelpers.AddQueryString("/auth/identity/callback", new Dictionary<string, string?>
        {
            ["state"] = QueryHelpers.ParseQuery(new Uri(navigation).Query)["state"].ToString(),
            ["iss"] = FederatedTestProtocol.Issuer,
            ["code"] = account
        });
        using var redirected = await browser.GetAsync(callback);
        Assert.Equal(expected, redirected.Headers.Location!.OriginalString);
        await AdminHost.TokenAsync(browser, "/auth/start");
        return secret;
    }

    internal static async Task<HttpResponseMessage> StartAsync(
        HttpClient browser, string secret, InvitationHandoff handoff, string issue)
    {
        var path = issue switch { "query" => StartUrl + "?query=1", "normal-start" => "/auth/identity/start", _ => StartUrl };
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        var body = new Dictionary<string, object>
        {
            ["tabDigest"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(secret)))
        };
        if (issue == "normal-start")
        {
            body.Add("returnPage", "/join");
            body.Add("forceFresh", false);
        }
        else if (issue != "missing-handoff")
        {
            body.Add("handoff", issue switch
            {
                "oversized" => new string('x', 1025),
                "malformed" => "invalid-handoff",
                _ => handoff.Encode()
            });
        }
        if (issue == "extra-field")
        {
            body.Add("role", "Admin");
        }
        if (issue == "legacy-header")
        {
            request.Headers.Add("X-Messaging-Invitation", "unsupported");
        }
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        request.Headers.Add("Origin", issue == "wrong-origin" ? "https://elsewhere.test" : FederatedTestProtocol.Origin);
        return await browser.SendAsync(request);
    }
}
