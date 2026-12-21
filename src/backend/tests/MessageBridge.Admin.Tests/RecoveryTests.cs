using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class RecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_original_actor_can_authorize_one_linked_request_unless_evidence_changes(bool delivered)
    {
        var publisher = new TestMessageTests.Capture();
        await using var host = new AdminHost(publisher);
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        settings.Sender.WabaId = "654321";
        using var client = await TestMessageTests.ConfigureAsync(host);
        var variable = Guid.NewGuid().ToString("N");
        try
        {
            var id = await SeedAsync(host, settings, variable);
            var path = "/v1/deliveries/" + id;
            var preview = await client.PostAsJsonAsync(path + "/preview", new { });
            var data = await preview.Content.ReadFromJsonAsync<JsonElement>();
            data.GetProperty("resend").GetBoolean().ShouldBeTrue();
            var body = new DeliveryApi.Resend(data.GetProperty("previewId").GetGuid(), "Verified test", true);
            var refused = await client.PostAsJsonAsync(path + "/resend", body with { Acknowledge = false });
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            if (delivered)
            {
                await host.UpdateAsync(async db => (await db.Set<DeliveryView>().SingleAsync()).State = "Delivered");
            }
            var result = await client.PostAsJsonAsync(path + "/resend", body);
            result.StatusCode.ShouldBe(delivered ? HttpStatusCode.Conflict : HttpStatusCode.Accepted);
            var replay = await client.PostAsJsonAsync(path + "/resend", body);
            replay.StatusCode.ShouldBe(delivered ? HttpStatusCode.Conflict : HttpStatusCode.OK);
            await host.UpdateAsync(async db => (await db.Set<DeliveryLink>().CountAsync()).ShouldBe(delivered ? 0 : 1));
            publisher.Count.ShouldBe(0);
            var conflict = await client.PostAsJsonAsync(path + "/resend", body with { Reason = "Changed reason" });
            conflict.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            host.Services.GetRequiredService<IConfiguration>()["Delivery:Resend"] = "false";
            (await client.PostAsJsonAsync(path + "/resend", body)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            host.Services.GetRequiredService<IConfiguration>()["Delivery:Resend"] = "true";
            await AdminHost.SignInAsync(client, "beta");
            (await client.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await client.PostAsJsonAsync(path + "/resend", body)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(variable + "_key", null);
        }
    }

    [Fact]
    public async Task Resume_requires_confirmation_and_an_open_incident()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser();
        await AdminHost.SignInAsync(client, "alpha");
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        var id = Guid.NewGuid();
        await host.UpdateAsync(db =>
        {
            db.Add(new SenderIncident { Id = id, Scope = settings.Scope, Sender = settings.Sender.PhoneNumberId, Code = 190 });
            return Task.CompletedTask;
        });
        const string path = "/v1/deliveries/resume";
        var body = new DeliveryApi.Resume(id, "Credential rotated", true);
        foreach (var reason in new[] { "", "a\nb", "https://example.test", new string('a', 161) })
        {
            (await client.PostAsJsonAsync(path, body with { Reason = reason })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        (await client.PostAsJsonAsync(path, body with { CanaryVerified = false })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(path, body)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(path, body)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await host.UpdateAsync(async db =>
        {
            var item = await db.Set<SenderIncident>().SingleAsync();
            item.Actor.ShouldBe("alpha");
            item.Resumed.ShouldNotBeNull();
            item.Reason.ShouldBe(body.Reason);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publisher_rechecks_late_evidence_and_does_not_duplicate_the_intent(bool late)
    {
        var publisher = new TestMessageTests.Capture();
        await using var host = new AdminHost(publisher);
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        settings.Sender.WabaId = "654321";
        using var client = await TestMessageTests.ConfigureAsync(host);
        var variable = Guid.NewGuid().ToString("N");
        try
        {
            var id = await SeedAsync(host, settings, variable);
            var path = "/v1/deliveries/" + id;
            var preview = await client.PostAsJsonAsync(path + "/preview", new { });
            var data = await preview.Content.ReadFromJsonAsync<JsonElement>();
            var body = new DeliveryApi.Resend(data.GetProperty("previewId").GetGuid(), "Verify recovery", true);
            (await client.PostAsJsonAsync(path + "/resend", body)).EnsureSuccessStatusCode();
            if (late)
            {
                await host.UpdateAsync(async db => (await db.Set<DeliveryView>().SingleAsync()).State = "Read");
            }
            using var worker = ActivatorUtilities.CreateInstance<LinkedPublisher>(host.Services);
            await host.UpdateAsync(async db =>
            {
                await worker.ProcessAsync(db, publisher);
                await worker.ProcessAsync(db, publisher);
                var link = await db.Set<DeliveryLink>().SingleAsync();
                link.State.ShouldBe(late ? "Blocked" : "Queued");
            });
            publisher.Count.ShouldBe(late ? 0 : 1);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(variable + "_key", null);
        }
    }

    [Fact]
    public async Task Recovery_rejects_changes_to_any_part_of_the_original_authorization()
    {
        await using var host = new AdminHost(new TestMessageTests.Capture());
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        settings.Sender.WabaId = "654321";
        using var client = await TestMessageTests.ConfigureAsync(host);
        var variable = Guid.NewGuid().ToString("N");
        try
        {
            await SeedAsync(host, settings, variable);
            await host.UpdateAsync(async db =>
            {
                var parents = db.Set<WhatsAppDispatch>().AsNoTracking();
                var original = await parents.SingleAsync();
                (await RecoveryGate.EligibleAsync(db, settings, original, 1, "alpha")).ShouldBeTrue();
                Action<WhatsAppDispatch>[] changes =
                [
                    x => x.Scope = "other",
                    x => x.Policy = "Simulated",
                    x => x.State = "Accepted",
                    x => x.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                    x => x.TenantId = "other",
                    x => x.TemplateRevision = "invoice:1",
                    x => x.Variant = "Attachment",
                    x => x.ApplicationId = "other",
                    x => x.Locale = "en-IN",
                    x => x.Conflicts++,
                    x => x.DestinationDigest = "other",
                    x => x.TransactionReference = Guid.NewGuid().ToString(),
                    x => x.Version++
                ];
                foreach (var change in changes)
                {
                    var copy = await parents.SingleAsync();
                    change(copy);
                    (await RecoveryGate.EligibleAsync(db, settings, copy, 1, "alpha")).ShouldBeFalse();
                }
                (await RecoveryGate.EligibleAsync(db, settings, original, 1, "disabled")).ShouldBeFalse();
                (await RecoveryGate.EligibleAsync(db, settings, original, 2, "alpha")).ShouldBeFalse();
                var binding = settings.Bindings["metatest"];
                binding.Policy = "Deny";
                (await RecoveryGate.EligibleAsync(db, settings, original, 1, "alpha")).ShouldBeFalse();
                binding.Policy = "Allow";
                settings.Bindings.Clear();
                (await RecoveryGate.EligibleAsync(db, settings, original, 1, "alpha")).ShouldBeFalse();
                settings.Sender.AllowedTestSenderId = "other";
                (await RecoveryGate.EligibleAsync(db, settings, original, 1, "alpha")).ShouldBeFalse();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(variable + "_key", null);
        }
    }

    [Fact]
    public async Task Status_and_timeline_agree_and_mask_only_the_verified_destination()
    {
        await using var host = new AdminHost(new TestMessageTests.Capture());
        var settings = host.Services.GetRequiredService<CatalogSettings>();
        settings.Sender.WabaId = "654321";
        using var client = await TestMessageTests.ConfigureAsync(host);
        var variable = Guid.NewGuid().ToString("N");
        try
        {
            var id = await SeedAsync(host, settings, variable);
            var path = "/v1/deliveries/" + id;
            var status = "/v1/test-messages/";
            await host.UpdateAsync(async db => status += (await db.Set<WhatsAppDispatch>().SingleAsync()).TransactionReference);
            (await client.GetFromJsonAsync<TestResult>(status))!.DispatchId.ShouldBe(id);
            var timeline = await client.GetFromJsonAsync<JsonElement>(path);
            timeline.GetProperty("destination").GetString().ShouldBe("••••0123");
            timeline.ToString().ShouldNotContain(settings.Sender.AllowedTestRecipient);
            settings.Sender.AllowedTestRecipient = "+12025550129";
            var maskedDetail = await client.GetFromJsonAsync<JsonElement>(path);
            maskedDetail.GetProperty("destination").ValueKind.ShouldBe(JsonValueKind.Null);
            settings.Sender.DigestKeyEnvironmentVariable = variable + "_missing";
            maskedDetail = await client.GetFromJsonAsync<JsonElement>(path);
            maskedDetail.GetProperty("destination").ValueKind.ShouldBe(JsonValueKind.Null);
            settings.Sender.DigestKeyEnvironmentVariable = "";
            await host.UpdateAsync(async db =>
            {
                db.Remove(await db.Set<DeliveryView>().SingleAsync());
                var d = await db.Set<WhatsAppDispatch>().SingleAsync();
                d.State = "Blocked";
                d.Reason = "RequestExpired";
            });
            (await client.GetFromJsonAsync<TestResult>(status))!.State.ShouldBe("Expired");
            (await client.GetStringAsync(path)).ShouldContain("Expired");
            await host.UpdateAsync(async db => (await db.Set<WhatsAppDispatch>().SingleAsync()).Scope = null);
            (await client.GetFromJsonAsync<TestResult>(status))!.DispatchId.ShouldBeNull();
            host.Services.GetRequiredService<IConfiguration>()["Admin:TestMessages"] = "false";
            (await client.GetAsync(status)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await client.GetStringAsync("/v1/deliveries")).ShouldNotContain(id.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(variable + "_key", null);
        }
    }

    private static async Task<Guid> SeedAsync(AdminHost host, CatalogSettings settings, string variable)
    {
        var key = new string('x', 40);
        Environment.SetEnvironmentVariable(variable, new string('y', 40));
        Environment.SetEnvironmentVariable(variable + "_key", key);
        host.Services.GetRequiredService<IConfiguration>()["Delivery:Resend"] = "true";
        settings.Bindings["metatest"].Policy = "Allow";
        var sender = settings.Sender;
        sender.TokenEnvironmentVariable = variable;
        sender.DigestKeyEnvironmentVariable = variable + "_key";
        sender.PhoneNumberId = sender.AllowedTestSenderId = "123456";
        sender.GraphVersion = "v25.0";
        var id = Guid.NewGuid();
        var request = Guid.NewGuid();
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(sender.AllowedTestRecipient));
        await host.UpdateAsync(db =>
        {
            db.Add(new MessageProcessingRecord { Id = request, MessageId = request.ToString(), CreatedAt = DateTimeOffset.UtcNow });
            db.Add(new AuditEntry { Id = request, Scope = settings.Scope, Actor = "alpha", Action = TestMessages.Action });
            db.Add(new WhatsAppDispatch
            {
                Id = id,
                ProcessingId = request,
                ApplicationId = "phase1-test",
                TenantId = "test-shop",
                Policy = "MetaTest",
                State = "Held",
                Scope = settings.Scope,
                TransactionReference = request.ToString(),
                TemplateRevision = "hello_world:1",
                DestinationDigest = "v1:" + Convert.ToHexString(digest),
                Locale = "en-US",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            });
            db.Add(new WhatsAppAttempt
            {
                DispatchId = id,
                Number = 1,
                Result = "Held",
                SenderId = sender.PhoneNumberId,
                CallbackReference = Guid.NewGuid()
            });
            db.Add(new DeliveryView { DispatchId = id, State = "Unknown", Version = 1, Revision = 1, SourceVersion = 1 });
            return Task.CompletedTask;
        });
        return id;
    }
}
