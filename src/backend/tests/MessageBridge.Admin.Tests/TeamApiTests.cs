using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class TeamApiTests
{
    private const string Create = "/v1/team/invitations";
    private const string Email = "ravi@sankrav.test";
    private const string Reason = "Prepare winter templates";

    [Fact]
    public async Task Creation_replacement_and_revoke_never_redisplay_credentials()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        var input = new { alias = "ravi", reason = Reason, email = Email };
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        var response = await client.PostAsJsonAsync(Create, input);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("delivery").GetString().ShouldBe("Queued");
        result.TryGetProperty("link", out _).ShouldBeFalse();
        result.TryGetProperty("code", out _).ShouldBeFalse();
        result.GetRawText().ShouldNotContain(Email);
        var handoff = await TestInvitationClient.RegisterAsync(host);
        handoff.Invitation.Offer.InvitationId.ShouldBe(result.GetProperty("id").GetGuid());
        var retry = await client.PostAsJsonAsync(Create, input);
        retry.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await retry.Content.ReadAsStringAsync()).ShouldNotContain(Email);
        (await client.PostAsJsonAsync(Create, input with { alias = "otra" })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        (await client.PostAsJsonAsync(Create, input)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var page = await client.GetFromJsonAsync<JsonElement>("/v1/team?state=Open&alias=rav");
        page.GetRawText().ShouldNotContain(Email);
        page.GetRawText().ShouldNotContain(handoff.Token);
        var item = page.GetProperty("items").EnumerateArray().Single();
        item.GetProperty("maskedEmail").GetString().ShouldBe(TestInvitationClient.Mask);
        item.GetProperty("creator").GetString().ShouldBe("alpha");
        var change = new { version = 1, reason = Reason };
        var path = Create + "/" + item.GetProperty("id").GetGuid();
        var second = await client.PostAsJsonAsync(path + "/replace", new { change.version, change.reason, email = Email });
        second.StatusCode.ShouldBe(HttpStatusCode.Created);
        var replacement = await second.Content.ReadFromJsonAsync<JsonElement>();
        replacement.TryGetProperty("link", out _).ShouldBeFalse();
        var secondHandoff = await TestInvitationClient.RegisterAsync(host);
        secondHandoff.Invitation.ChallengeId.ShouldNotBe(handoff.Invitation.ChallengeId);
        (await client.PostAsJsonAsync(path + "/revoke", change)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var revoke = Create + "/" + replacement.GetProperty("id").GetGuid() + "/revoke";
        (await client.PostAsJsonAsync(revoke, change)).EnsureSuccessStatusCode();
        await host.UpdateAsync(async db =>
        {
            (await db.Set<OperatorInvitation>().CountAsync(i => i.ProtectedMail != null)).ShouldBe(0);
            (await db.Set<AccessEvent>().CountAsync(e => e.Actor == "alpha")).ShouldBe(4);
        });
    }

    [Theory]
    [InlineData("A")]
    [InlineData("local-admin")]
    [InlineData("provider")]
    [InlineData("system")]
    [InlineData("x\n")]
    [InlineData("bad alias")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Rejects_unsafe_aliases_and_inputs(string alias)
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        (await client.PostAsJsonAsync(Create, new { alias, reason = Reason, email = Email }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Create, new { alias = "someone", reason = Reason, email = Email, role = "Admin" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Create, new { alias = "someone", reason = "bad@test.invalid", email = Email }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Create, new { alias = "disabled", reason = Reason, email = Email }))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await host.UpdateAsync(async db => (await db.Set<OperatorInvitation>().CountAsync()).ShouldBe(0));
    }

    [Fact]
    public async Task Disable_and_restore_preserve_binding_but_retire_sessions_proofs_and_old_versions()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "beta")).Role = "TemplateManager");
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        using var first = host.Browser(false);
        using var second = host.Browser(false);
        await AdminHost.SignInAsync(first, "beta");
        await AdminHost.SignInAsync(second, "beta");
        var request = new
        {
            method = "GET",
            target = "/v1/template-revisions/" + Guid.NewGuid() + "/history",
            body = (string?)null,
            requestId = Guid.NewGuid()
        };
        (await first.PostAsJsonAsync("/v1/session/proofs", request)).EnsureSuccessStatusCode();
        var page = await client.GetFromJsonAsync<JsonElement>("/v1/team");
        var rows = page.GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("alias").GetString()!);
        var path = "/v1/team/managers/" + rows["beta"].GetProperty("id").GetGuid();
        var input = new { version = 1, reason = Reason };
        (await client.PostAsJsonAsync("/v1/team/managers/" + rows["alpha"].GetProperty("id").GetGuid() + "/disable", input))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(path + "/disable", input)).EnsureSuccessStatusCode();
        (await first.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(path + "/restore", input)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(path + "/restore", input with { version = 2 })).EnsureSuccessStatusCode();
        (await second.GetAsync("/v1/templates")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(second, "beta");
        await host.UpdateAsync(async db =>
        {
            var ids = db.Set<OperatorSession>().Where(s => s.Account.Login == "beta").Select(s => s.Id);
            (await db.Set<IdentityProof>().CountAsync(p => ids.Contains(p.SessionId) && p.Consumed == null)).ShouldBe(0);
            (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "beta")).AccessVersion.ShouldBe(3);
            (await db.Set<OperatorSession>().CountAsync(s => s.Account.Login == "beta" && s.Revoked)).ShouldBe(2);
        });
    }

    [Fact]
    public async Task Unauthenticated_and_forged_team_requests_are_audited_without_input()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        using var browser = host.Browser(false);
        (await browser.GetAsync("/v1/team")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(browser, "alpha");
        browser.DefaultRequestHeaders.Remove("X-CSRF");
        (await browser.PostAsJsonAsync(Create, new { alias = "someone", reason = Reason, email = Email }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await host.UpdateAsync(async db =>
        {
            var denied = await db.Set<AuditEntry>().Where(e => e.Action.StartsWith("Denied")).ToArrayAsync();
            denied.Length.ShouldBe(2);
            denied.Select(e => e.Actor).ShouldContain("alpha");
            denied.Select(e => e.Actor).ShouldContain("unverified");
            denied.All(e => e.Reason == null).ShouldBeTrue();
            (await db.Set<OperatorInvitation>().CountAsync()).ShouldBe(0);
        });
    }
}
