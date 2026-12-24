using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ApplicationTests
{
    private const string Path = "/v1/applications/alerts/";
    private static ApplicationEdit Edit => new("Notifications", "Service alerts", true, "Connect service", 20, 50, 500)
    {
        Pricing = new(0.2m, 0.1357m, 1.0185m, 100m)
    };

    private sealed class Wrapper : IApplicationProtector
    {
        public string Master => "unit";
        public Task<byte[]> WrapAsync(byte[] material, CancellationToken ct) => Task.FromResult(SHA256.HashData(material));
        public Task<byte[]> UnwrapAsync(string master, byte[] ciphertext, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Only_a_verified_administrator_can_issue_credentials_and_they_are_never_listed()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        (await browser.PostAsJsonAsync(Path + "create", Edit)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await AdminHost.SignInAsync(browser, "alpha");
        using var response = await browser.PostAsJsonAsync(Path + "create", Edit);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var h = (await response.Content.ReadFromJsonAsync<Handoff>()).ShouldNotBeNull();
        h.Version.ShouldBe(1);
        h.App.ShouldBe("alerts");
        Convert.FromBase64String(h.EncryptionKey).Length.ShouldBe(32);
        (await browser.PostAsJsonAsync(Path + "create", Edit)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var list = await browser.GetStringAsync("/v1/applications");
        list.ShouldContain("Notifications");
        var history = await browser.GetStringAsync(Path + "activity");
        history.ShouldContain("Application create");
        foreach (var secret in new[] { h.EncryptionKey, h.BrokerPassword, h.ControlToken, h.ManifestToken })
        {
            list.ShouldNotContain(secret);
            history.ShouldNotContain(secret);
            h.ToString().ShouldNotContain(secret);
        }
        using var caller = host.Browser(false);
        caller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", h.ManifestToken);
        (await caller.GetStringAsync("/product/manifest")).ShouldBe("[]");
        (await caller.GetAsync("/product/status/" + Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var edit = Edit with { Version = 1, SettingsVersion = 1, Name = "New name", Prefixes = ["https://service.example.com/"] };
        (await browser.PostAsJsonAsync(Path + "edit", edit)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await browser.GetStringAsync("/v1/applications")).ShouldContain("New name");
        (await browser.PostAsJsonAsync(Path + "edit", edit)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var rotate = new CredentialChange(1, "Scheduled rotation");
        using var rotated = await browser.PostAsJsonAsync(Path + "rotate", rotate);
        var next = (await rotated.Content.ReadFromJsonAsync<Handoff>()).ShouldNotBeNull();
        next.Version.ShouldBe(2);
        next.EncryptionKey.ShouldNotBe(h.EncryptionKey);
        (await caller.GetAsync("/product/manifest")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await browser.PostAsJsonAsync(Path + "rotate", rotate)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var revoke = new CredentialChange(2, "Terminate service");
        (await browser.PostAsJsonAsync(Path + "revoke", revoke)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await caller.GetAsync("/product/manifest")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        caller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", next.ManifestToken);
        (await caller.GetAsync("/product/manifest")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await browser.PutAsJsonAsync(Path + "access", new { enabled = true, reason = "test" }))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_managed_application_registers_consent_with_its_control_token()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        using var response = await browser.PostAsJsonAsync(Path + "create", Edit);
        var h = (await response.Content.ReadFromJsonAsync<Handoff>()).ShouldNotBeNull();
        host.EnableContactTests();
        const string contact = "/product/contact";
        var effective = DateTimeOffset.UtcNow.AddMinutes(-1);
        var grant = new Contracts.V2.ContactUpdate("consent-1", "Grant", "", "job_received", "customer-1", effective)
        {
            Recipient = "+919876543210",
            Notice = "notice",
            Source = "staff",
            Until = effective.AddYears(100)
        };
        using var caller = host.Browser(false);
        foreach (var wrong in new[] { h.ManifestToken, h.EncryptionKey })
        {
            caller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrong);
            (await caller.PostAsJsonAsync(contact, grant)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        caller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", h.ControlToken);
        (await caller.PostAsJsonAsync(contact, grant)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await caller.PostAsJsonAsync(contact, grant)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await caller.PostAsJsonAsync(contact, grant with { Reference = "customer-2" })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        host.Services.GetRequiredService<CatalogSettings>().Rules.Enabled = false;
        (await caller.PostAsJsonAsync(contact, grant)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Restoring_sending_keeps_the_key_and_sets_a_cutoff_for_older_messages()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        const string access = Path + "access";
        var block = new BudgetApi.Access(false, "Investigate traffic");
        (await browser.PutAsJsonAsync(access, block)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await browser.PostAsJsonAsync(Path + "create", Edit)).EnsureSuccessStatusCode();
        foreach (var reason in new[] { " ", "line\nbreak", new string('a', 161) })
        {
            (await browser.PutAsJsonAsync(access, block with { Reason = reason })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        (await browser.PutAsJsonAsync(access, block)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using var scope = host.Services.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<TemplateCatalog>();
        (await catalog.Products.AnyAsync(p => p.ApplicationId == "alerts")).ShouldBeFalse();
        var before = DateTimeOffset.UtcNow;
        var restore = new BudgetApi.Access(true, "Traffic reviewed");
        (await browser.PutAsJsonAsync(access, restore)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var product = await catalog.Products.SingleAsync(p => p.ApplicationId == "alerts");
        product.AcceptAfter.ShouldNotBeNull().ShouldBeInRange(before, DateTimeOffset.UtcNow);
        product.CredentialVersion.ShouldBe(1);
        var history = await browser.GetStringAsync(Path + "activity");
        history.ShouldContain("Product disabled");
        history.ShouldContain("Product enabled");
    }

    [Fact]
    public async Task Status_by_message_id_only_returns_the_authenticated_application()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        var scope = host.Services.GetRequiredService<CatalogSettings>().Scope;
        using var caller = host.Browser(false);
        const string path = "/product/messages/order-1/status";
        (await caller.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        foreach (var app in new[] { "alerts", "orders" })
        {
            using var response = await browser.PostAsJsonAsync($"/v1/applications/{app}/create", Edit);
            var h = (await response.Content.ReadFromJsonAsync<Handoff>()).ShouldNotBeNull();
            caller.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", h.ManifestToken);
            (await caller.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            var id = Guid.NewGuid();
            await host.UpdateAsync(db =>
            {
                var record = new MessageProcessingRecord
                {
                    Id = Guid.NewGuid(),
                    DispatchScope = scope,
                    ApplicationId = app,
                    TenantId = "",
                    MessageId = "order-1",
                    MessageType = "SendUtilityCommand"
                };
                db.Add(record);
                db.Add(new WhatsAppDispatch
                {
                    Id = id,
                    ProcessingId = record.Id,
                    Scope = scope,
                    CredentialVersion = 1,
                    ApplicationId = app,
                    TenantId = "",
                    TransactionReference = "order-1",
                    TemplateRevision = "order:1",
                    Locale = "en-US",
                    Policy = "Simulated",
                    DestinationDigest = "hidden"
                });
                return Task.CompletedTask;
            });
            var status = await caller.GetFromJsonAsync<System.Text.Json.JsonElement>(path);
            status.GetProperty("id").GetGuid().ShouldBe(id);
            status.GetProperty("messageId").GetString().ShouldBe("order-1");
        }
    }

    [Theory]
    [InlineData("alerts", HttpStatusCode.OK)]
    [InlineData("other", HttpStatusCode.NotFound)]
    public async Task Managed_test_timeline_is_scoped_to_the_requesting_operator_and_application(
        string auditApplication, HttpStatusCode expected)
    {
        await using var host = new AdminHost(new TestMessageTests.Capture());
        using var client = await TestMessageTests.ConfigureAsync(host);
        var scope = host.Services.GetRequiredService<CatalogSettings>().Scope;
        var request = Guid.NewGuid();
        var id = Guid.NewGuid();
        await host.UpdateAsync(db =>
        {
            db.Add(new MessageProcessingRecord { Id = request, MessageId = request.ToString(), CreatedAt = DateTimeOffset.UtcNow });
            db.Add(new AuditEntry
            {
                Id = request,
                Scope = scope,
                Actor = "alpha",
                Action = TestMessages.Action,
                ApplicationId = auditApplication
            });
            db.Add(new WhatsAppDispatch
            {
                Id = id,
                ProcessingId = request,
                ApplicationId = "alerts",
                CredentialVersion = 1,
                TenantId = "",
                TransactionReference = request.ToString(),
                TemplateRevision = "alerts:1",
                Scope = scope,
                Policy = "MetaTest",
                DestinationDigest = "hidden",
                Locale = "en-US",
                State = "Queued"
            });
            return Task.CompletedTask;
        });
        var path = "/v1/deliveries/" + id;
        (await client.GetAsync(path)).StatusCode.ShouldBe(expected);
        await AdminHost.SignInAsync(client, "beta");
        (await client.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Missing_platform_protection_and_unknown_activity_fail_without_issuing_a_key()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        (await browser.PostAsJsonAsync(Path + "create", Edit)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await browser.GetAsync(Path + "activity")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reject_invalid_inputs_before_issuing_a_key()
    {
        await using var host = new AdminHost { Protector = new Wrapper() };
        await host.SeedAsync();
        using var browser = host.Browser();
        await AdminHost.SignInAsync(browser, "alpha");
        foreach (var input in new[]
        {
            Edit with { Description = null! }, Edit with { PerDay = 0 }, Edit with { PerDay = 501 }, Edit with { Name = " " },
            Edit with { PerSecond = -1 }, Edit with { PerSecond = 100001 }, Edit with { PerMonth = -12 },
            Edit with { Description = new string('a', 241) }, Edit with { Description = "line\nbreak" },
            Edit with { Name = new string('b', 81) }, Edit with { Name = "line\nbreak" },
            Edit with { Prefixes = Enumerable.Repeat("https://example.com/", 21).ToArray() },
            Edit with { Prefixes = ["http://example.org/"] }, Edit with { Reason = "https://example.org" }
        })
        {
            (await browser.PostAsJsonAsync(Path + "create", input)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        (await browser.PostAsJsonAsync("/v1/applications/retail/create", Edit)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
