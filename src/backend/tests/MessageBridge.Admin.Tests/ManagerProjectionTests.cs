using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ManagerProjectionTests
{
    private const string Sensitive = "private evidence https://example.invalid/unsafe";

    [Fact]
    public async Task History_keeps_recognized_changes_and_local_authors_only()
    {
        await using var host = new AdminHost();
        using var manager = await ManagerCatalogTests.SignInAsync(host);
        var expected = new[]
        {
            "Created", "Edited", "Imported", "Create", "Sync", "Publish", "Withdraw", "Scheduled", "Activated",
            "Blocked at activation", "Pending", "Approved", "Rejected", "Reclassified", "Incompatible", "Paused",
            "Disabled", "Retired", "Unavailable"
        };
        var id = Guid.Empty;
        await host.UpdateAsync(async db =>
        {
            var revision = await db.Set<Revision>().FirstAsync();
            id = revision.Id;
            foreach (var action in expected.Append(Sensitive))
            {
                db.Add(new AuditEntry
                {
                    Scope = revision.Scope,
                    Actor = action == Sensitive ? Sensitive : "beta",
                    Action = action,
                    Reason = Sensitive,
                    At = DateTimeOffset.UtcNow.AddDays(1),
                    Version = 17,
                    RevisionId = revision.Id
                });
            }
        });
        var history = await manager.GetFromJsonAsync<JsonElement>($"/v1/template-revisions/{id}/history");
        history.GetRawText().ShouldNotContain(Sensitive);
        var edits = history.EnumerateArray().Where(x => x.GetProperty("version").ToString() == "17").ToArray();
        edits.Select(x => x.GetProperty("action").GetString()).Order().ShouldBe(expected.Append("Updated").Order());
        edits.Count(x => x.GetProperty("actor").GetString() == "beta").ShouldBe(expected.Length);
        foreach (var edit in edits)
        {
            ManagerCatalogTests.Only(edit, "actor action at version");
        }
    }

    [Theory]
    [InlineData("Rejected", "INCORRECT_CATEGORY", "template category")]
    [InlineData("Rejected", "INVALID_FORMAT", "format")]
    [InlineData("Rejected", "error_subcode 2388293", "variables")]
    [InlineData("Rejected", null, "examples")]
    [InlineData("Disabled", Sensitive, "restricted")]
    [InlineData("Paused", Sensitive, "restricted")]
    [InlineData("Incompatible", Sensitive, "approved category")]
    [InlineData("Reclassified", Sensitive, "approved category")]
    [InlineData("Unavailable", Sensitive, "refreshing")]
    public async Task Manager_receives_safe_actionable_provider_feedback(string status, string? reason, string advice)
    {
        await using var host = new AdminHost();
        using var manager = await ManagerCatalogTests.SignInAsync(host);
        var id = Guid.Empty;
        await host.UpdateAsync(async db =>
        {
            var revision = await db.Set<Revision>().FirstAsync();
            id = revision.Id;
            revision.Status = status;
            revision.Reason = reason;
            revision.ProviderId = Sensitive;
        });
        var result = await manager.GetFromJsonAsync<JsonElement>($"/v1/template-revisions/{id}");
        result.GetRawText().ShouldNotContain(Sensitive);
        result.GetProperty("revision").GetProperty("reason").GetString()!.ShouldContain(advice);
    }

    [Fact]
    public async Task Retry_and_uncertain_states_do_not_disclose_provider_error()
    {
        await using var host = new AdminHost();
        using var manager = await ManagerCatalogTests.SignInAsync(host);
        foreach (var (state, message) in new[] { ("RateLimited", "cooldown"), ("Uncertain", "unknown") })
        {
            var id = Guid.NewGuid();
            await host.UpdateAsync(async db =>
            {
                var revision = await db.Set<Revision>().FirstAsync();
                db.Add(new CatalogOperation { Id = id, RevisionId = revision.Id, State = state, Error = Sensitive, Kind = "Sync" });
            });
            var result = await manager.GetFromJsonAsync<JsonElement>("/v1/template-operations/" + id);
            result.GetProperty("error").GetString()!.ShouldContain(message);
            result.GetRawText().ShouldNotContain(Sensitive);
        }
    }

    [Fact]
    public async Task Team_cursors_cannot_cross_sessions_or_queries()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        await host.UpdateAsync(async db =>
        {
            var scope = (await db.Set<OperatorAccount>().FirstAsync()).Scope;
            for (var i = 0; i < 27; i++)
            {
                db.Add(new OperatorAccount { Login = $"colleague-{i}", Role = "TemplateManager", Scope = scope });
            }
            db.Add(new OperatorAccount { Login = "colleague-foreign", Role = "Admin", Scope = "Green" });
        });
        using var admin = host.Browser();
        using var peer = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        await AdminHost.SignInAsync(peer, "beta");
        const string path = "/v1/team?alias=colleague";
        var page = await admin.GetFromJsonAsync<JsonElement>(path);
        page.GetProperty("items").GetArrayLength().ShouldBe(25);
        var cursor = page.GetProperty("next").GetString();
        var next = path + "&cursor=" + cursor;
        var remainder = await admin.GetFromJsonAsync<JsonElement>(next);
        remainder.GetProperty("items").GetArrayLength().ShouldBe(2);
        remainder.GetRawText().ShouldNotContain("foreign");
        (await peer.GetAsync(next)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        foreach (var bad in new[] { next + "&state=Open", path + "&cursor=invalid", path + "&other=query", path + "&alias=x" })
        {
            (await admin.GetAsync(bad)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
    }
}
