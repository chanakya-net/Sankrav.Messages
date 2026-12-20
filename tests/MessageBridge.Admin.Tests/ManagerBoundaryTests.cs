using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Application;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ManagerBoundaryTests
{
    [Fact]
    public async Task Manager_cannot_open_broad_reports_or_obtain_administrator_proofs()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "beta")).Role = "TemplateManager");
        using var client = host.Browser(false);
        await AdminHost.SignInAsync(client, "beta");
        (await client.GetAsync("/v1/applications")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/session");
        session.GetProperty("role").GetString().ShouldBe("TemplateManager");
        session.TryGetProperty("testRecipient", out _).ShouldBeFalse();
        session.TryGetProperty("testMedia", out _).ShouldBeFalse();
        foreach (var path in new[] { "/v1/messages", "/v1/deliveries", "/v1/usage", "/v1/team", "/v1/provider-templates", "/v1/audit" })
        {
            (await client.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        foreach (var path in new[] { "/v1/team", "/v1/messages/export", "/V1/AUDIT/?page=1", "/v1/applications/retail/budget" })
        {
            var response = await client.PostAsJsonAsync("/v1/session/proofs",
                new { method = "GET", target = path, body = (string?)null, requestId = Guid.NewGuid() });
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        await host.UpdateAsync(async db => (await db.Set<IdentityProof>().CountAsync()).ShouldBe(0));
        (await client.GetAsync("/v1/templates")).EnsureSuccessStatusCode();
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "beta")).AccessVersion++);
        (await client.GetAsync("/v1/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
    [Fact]
    public async Task Every_mapped_admin_action_is_denied_before_binding_or_proof_issue()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        await host.UpdateAsync(async db => (await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "beta")).Role = "TemplateManager");
        using var client = host.Browser(false);
        await AdminHost.SignInAsync(client, "beta");
        foreach (var entry in OperationPolicyCatalog.Entries)
        {
            var path = entry.Pattern.Replace("{id:guid}", Guid.NewGuid().ToString("D"), StringComparison.Ordinal)
                .Replace("{id:long}", "13", StringComparison.Ordinal).Replace("{app}", "retail", StringComparison.Ordinal)
                .Replace("{key}", "receipt", StringComparison.Ordinal).Replace("{locale}", "en-US", StringComparison.Ordinal)
                .Replace("{area}", "overview", StringComparison.Ordinal);
            OperationPolicyCatalog.Resolve(entry.Method, path + "/?foo=bar").ShouldBe(entry);
            OperatorPermissions.Allows("Admin", entry.Capability).ShouldBeTrue();
            OperatorPermissions.Allows(null, entry.Capability).ShouldBeFalse();
            OperatorPermissions.Allows("unknown", entry.Capability).ShouldBeFalse();
            var allowed = entry.Pattern.StartsWith("/v1/session", StringComparison.Ordinal)
                || entry.Pattern.StartsWith("/v1/summaries/", StringComparison.Ordinal)
                || entry.Pattern.StartsWith("/v1/template", StringComparison.Ordinal) && !entry.Pattern.EndsWith("/retire",
                    StringComparison.Ordinal) && !entry.Pattern.EndsWith("/disable", StringComparison.Ordinal)
                && entry.Pattern != "/v1/template-imports";
            OperatorPermissions.Allows("TemplateManager", entry.Capability).ShouldBe(allowed, path);
            if (allowed)
            {
                continue;
            }
            using var request = new HttpRequestMessage(new HttpMethod(entry.Method), path);
            (await client.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, path);
            if (entry.Kind == OperationPolicyKind.FreshProof)
            {
                var proof = new { entry.Method, target = path, body = (string?)null, requestId = Guid.NewGuid() };
                (await client.PostAsJsonAsync("/v1/session/proofs", proof)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, path);
            }
        }
        OperatorPermissions.Allows("Admin", (Capability)999).ShouldBeFalse();
        await host.UpdateAsync(async db =>
        {
            (await db.Set<IdentityProof>().CountAsync()).ShouldBe(0);
            (await db.Set<OperatorInvitation>().CountAsync()).ShouldBe(0);
            (await db.Set<CatalogOperation>().CountAsync()).ShouldBe(0);
        });
    }
}
