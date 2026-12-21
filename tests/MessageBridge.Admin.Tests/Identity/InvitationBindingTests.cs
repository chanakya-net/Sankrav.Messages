using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static MessageBridge.Admin.Tests.Identity.InvitationFlowTests;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class InvitationBindingTests
{
    private const string CompleteUrl = "/auth/identity/complete";

    [Theory]
    [InlineData("subject")]
    [InlineData("session")]
    [InlineData("issuer")]
    [InlineData("challenge")]
    [InlineData("scope")]
    [InlineData("offer")]
    [InlineData("version")]
    [InlineData("expired")]
    [InlineData("security")]
    [InlineData("contact")]
    [InlineData("offline")]
    [InlineData("different-account")]
    [InlineData("bad-token")]
    public async Task OnlyMatchingBackChannelEvidenceCanCreateAMembership(string mismatch)
    {
        await using var host = new AdminHost();
        var handoff = await CreateAsync(host);
        var client = host.Services.GetRequiredService<TestInvitationClient>();
        var lookup = handoff.Invitation;
        client.Alter = evidence => mismatch switch
        {
            "subject" => evidence with { Subject = "other" },
            "session" => evidence with { Sid = "other" },
            "issuer" => evidence with { Issuer = "https://other.test" },
            "challenge" => evidence with { Invitation = lookup with { ChallengeId = Guid.NewGuid() } },
            "scope" => evidence with { Invitation = lookup with { Offer = lookup.Offer with { Workspace = "another" } } },
            "offer" => evidence with { Invitation = lookup with { Offer = lookup.Offer with { InvitationId = Guid.NewGuid() } } },
            "version" => evidence with { Invitation = lookup with { Offer = lookup.Offer with { Version = 42 } } },
            "expired" => evidence with { Expires = DateTimeOffset.UtcNow.AddSeconds(-1) },
            "security" => evidence with { SecurityRevision = evidence.SecurityRevision + 1 },
            "contact" => evidence with { ContactVersion = evidence.ContactVersion + 1 },
            _ => evidence
        };
        client.Offline = mismatch == "offline";
        if (mismatch == "bad-token")
        {
            handoff = handoff with { Token = new string('Y', 43) };
        }
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        var tab = await StageAsync(browser, handoff, mismatch == "different-account" ? "wrong" : "recipient");
        using var response = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = tab });
        Assert.Equal(1, client.ResolutionCount);
        if (mismatch != "offline")
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("denied", result.GetProperty("outcome").GetString());
            Assert.Equal("/join", result.GetProperty("returnPage").GetString());
        }
        else
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        await AssertUnclaimedAsync(host, browser);
    }

    [Fact]
    public async Task AForeignTabCannotUseTheCompletionAndTheOriginalResponseCannotBeReplayed()
    {
        await using var host = new AdminHost();
        var handoff = await CreateAsync(host);
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        var tab = await StageAsync(browser, handoff);
        using var wrong = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = new string('Z', 43) });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var client = host.Services.GetRequiredService<TestInvitationClient>();
        Assert.Equal(0, client.ResolutionCount);
        client.Offline = true;
        using var first = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = tab });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        client.Offline = false;
        using var replay = await ProofBrowserHandler.SendJsonAsync(browser, CompleteUrl, new { tabSecret = tab });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(1, client.ResolutionCount);
        await AssertUnclaimedAsync(host, browser);
    }

    private static async Task AssertUnclaimedAsync(AdminHost host, HttpClient browser)
    {
        using var session = await browser.GetAsync("/v1/session");
        Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        await host.UpdateAsync(async db =>
        {
            Assert.Equal("Open", (await db.Set<OperatorInvitation>().SingleAsync()).State);
            Assert.False(await db.Set<OperatorAccount>().AnyAsync(a => a.Role == "TemplateManager"));
            Assert.Empty(await db.Set<IdentityEnrollment>().ToListAsync());
            Assert.Empty(await db.Set<IdentitySignalWork>().ToListAsync());
        });
    }
}
