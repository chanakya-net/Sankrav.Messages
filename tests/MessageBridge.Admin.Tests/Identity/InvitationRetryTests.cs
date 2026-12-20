using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static MessageBridge.Admin.Tests.Identity.InvitationFlowTests;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class InvitationRetryTests
{
    private const string CompleteUrl = "/auth/identity/complete";

    [Fact]
    public async Task MfaEnrollmentCanResumeOnlyInTheOriginalBrowserAndTabWithoutResendingLink()
    {
        await using var host = new AdminHost();
        var credential = await CreateAsync(host);
        using var browser = host.Browser(false);
        var tab = Secret();
        await AdminHost.TokenAsync(browser, "/auth/start");
        using var first = await StartAsync(browser, tab, credential, "valid");
        first.EnsureSuccessStatusCode();
        var cookie = first.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("__Host-mb-session-join=", StringComparison.Ordinal));
        Assert.True(cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase));
        Assert.True(cookie.Contains("; httponly", StringComparison.OrdinalIgnoreCase));
        Assert.True(cookie.Contains("; samesite=strict", StringComparison.OrdinalIgnoreCase));
        Assert.True(cookie.Contains("; path=/", StringComparison.OrdinalIgnoreCase));
        Assert.False(cookie.Contains(credential.Split('.')[1], StringComparison.Ordinal));
        using var failed = await CallbackAsync(browser, first, "recipient", true);
        Assert.Equal("/sign-in?error=mfa_enrollment", failed.Headers.Location!.OriginalString);
        Assert.True(await CanResumeAsync(browser));
        using var other = host.Browser(false);
        await AdminHost.TokenAsync(other, "/auth/start");
        other.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        Assert.False(await CanResumeAsync(other));
        using var wrongBrowser = await StartAsync(other, tab, "resume", "valid");
        Assert.False(wrongBrowser.IsSuccessStatusCode);
        using var wrongTab = await StartAsync(browser, Secret(), "resume", "valid");
        Assert.Equal(HttpStatusCode.BadRequest, wrongTab.StatusCode);
        using var retry = await StartAsync(browser, tab, "resume", "valid");
        retry.EnsureSuccessStatusCode();
        using var callback = await CallbackAsync(browser, retry, "recipient");
        Assert.Equal("/sign-in?complete=1", callback.Headers.Location!.OriginalString);
        await AdminHost.TokenAsync(browser, "/auth/start");
        await FinishAsync(host, browser, tab);
        Assert.False(await CanResumeAsync(browser));
    }

    private static async Task FinishAsync(AdminHost host, HttpClient browser, string tab)
    {
        var completion = ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = tab });
        await host.Services.GetRequiredService<IdentityWorkWakeup>().WaitAsync(default);
        using var worker = new IdentityReconciliationWorker(host.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.DrainAsync(default);
        using var response = await completion;
        response.EnsureSuccessStatusCode();
        Assert.Equal("authenticated", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        await host.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Set<IdentityEnrollment>().ToListAsync());
            Assert.Single(await db.Set<OperatorAccount>().Where(a => a.Role == "TemplateManager").ToListAsync());
            Assert.Equal("Accepted", (await db.Set<OperatorInvitation>().SingleAsync()).State);
        });
    }

    [Fact]
    public async Task ATemporaryStatusOutageRetainsRetryUntilOriginalDeadlineWithoutSliding()
    {
        var clock = new ReconciliationFixture.Clock();
        await using var host = new AdminHost { ReportClock = clock };
        var credential = await CreateAsync(host);
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        var tab = await StageAsync(browser, credential);
        host.Services.GetRequiredService<FederatedTestProtocol>().FailStatus = true;
        using var failed = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = tab });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        host.Services.GetRequiredService<FederatedTestProtocol>().FailStatus = false;
        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.True(await CanResumeAsync(browser));
        using var resumed = await StartAsync(browser, tab, "resume", "valid");
        resumed.EnsureSuccessStatusCode();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await CanResumeAsync(browser));
        using var expired = await StartAsync(browser, tab, "resume", "valid");
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        using var original = await StartAsync(browser, Secret(), credential, "valid");
        original.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task StartingAnotherInvitationCannotResumeItFromAnOlderTab()
    {
        await using var host = new AdminHost();
        var first = await CreateAsync(host);
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        var firstTab = Secret();
        using var start = await StartAsync(browser, firstTab, first, "valid");
        start.EnsureSuccessStatusCode();
        using var admin = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        using var created = await ProofBrowserHandler.SendJsonAsync(admin, "/v1/team/invitations",
            new { alias = "leela", reason = "New author", email = "leela@sankrav.test" });
        created.EnsureSuccessStatusCode();
        var second = new Uri((await TestMailbox.DeliverAsync(host)).Link).Fragment[1..];
        var secondTab = Secret();
        using var next = await StartAsync(browser, secondTab, second, "valid");
        next.EnsureSuccessStatusCode();
        using var stale = await StartAsync(browser, firstTab, "resume", "valid");
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        var config = host.Services.GetRequiredService<IConfiguration>();
        config["OperatorAccess:RedemptionEnabled"] = "false";
        Assert.False(await CanResumeAsync(browser));
        using var paused = await StartAsync(browser, secondTab, "resume", "valid");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, paused.StatusCode);
        config["OperatorAccess:RedemptionEnabled"] = "true";
        using var resumed = await StartAsync(browser, secondTab, "resume", "valid");
        resumed.EnsureSuccessStatusCode();
        await host.UpdateAsync(async db =>
        {
            var id = (await db.Set<OperatorInvitation>().SingleAsync(i => i.Alias == "leela")).Id;
            Assert.Equal(2, await db.Set<IdentityAttempt>().CountAsync(a => a.InvitationId == id));
            Assert.False(await db.Set<OperatorInvitation>().AnyAsync(i => i.State != "Open"));
        });
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("sign-out")]
    [InlineData("denied")]
    [InlineData("issuer-disabled")]
    [InlineData("revoked")]
    [InlineData("version")]
    public async Task TerminalOrSupersededIntentCannotResume(string scenario)
    {
        await using var host = new AdminHost();
        var credential = await CreateAsync(host);
        using var browser = host.Browser(false);
        var tab = Secret();
        await AdminHost.TokenAsync(browser, "/auth/start");
        using var start = await StartAsync(browser, tab, credential, "valid");
        start.EnsureSuccessStatusCode();
        Assert.True(await CanResumeAsync(browser));
        if (scenario == "ordinary")
        {
            using var ordinary = await ProofBrowserHandler.SendJsonAsync(browser, "/auth/identity/start",
                new { tabDigest = Secret(), returnPage = "/templates" });
            ordinary.EnsureSuccessStatusCode();
        }
        else if (scenario == "sign-out")
        {
            using var logout = await ProofBrowserHandler.SendJsonAsync(browser, "/auth/sign-out", new { });
            logout.EnsureSuccessStatusCode();
        }
        else if (scenario == "denied")
        {
            using var callback = await CallbackAsync(browser, start, "alpha");
            await AdminHost.TokenAsync(browser, "/auth/start");
            using var denied = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = tab });
            Assert.Equal("denied", (await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        }
        else
        {
            await host.UpdateAsync(async db =>
            {
                var invite = await db.Set<OperatorInvitation>().SingleAsync();
                if (scenario == "issuer-disabled")
                {
                    (await db.Set<OperatorAccount>().SingleAsync(a => a.Id == invite.CreatorId)).Enabled = false;
                }
                else if (scenario == "version")
                {
                    invite.Version++;
                }
                else
                {
                    invite.State = "Revoked";
                    invite.Verifier = null;
                    invite.Closed = DateTimeOffset.UtcNow;
                }
            });
        }
        Assert.False(await CanResumeAsync(browser));
        using var retry = await StartAsync(browser, tab, "resume", "valid");
        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        await host.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Set<IdentityEnrollment>().ToListAsync());
            Assert.False(await db.Set<OperatorAccount>().AnyAsync(a => a.Role == "TemplateManager"));
        });
    }

    private static string Secret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static async Task<bool> CanResumeAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<JsonElement>("/auth/start")).GetProperty("resumeInvitation").GetBoolean();

    private static async Task<HttpResponseMessage> CallbackAsync(
        HttpClient browser, HttpResponseMessage start, string user, bool mfa = false)
    {
        var navigation = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("navigationUrl").GetString()!;
        var callback = QueryHelpers.AddQueryString("/auth/identity/callback", new Dictionary<string, string?>
        {
            ["state"] = QueryHelpers.ParseQuery(new Uri(navigation).Query)["state"].ToString(),
            ["iss"] = FederatedTestProtocol.Issuer,
            [mfa ? "error" : "code"] = mfa ? "unmet_authentication_requirements" : user
        });
        return await browser.GetAsync(callback);
    }
}
