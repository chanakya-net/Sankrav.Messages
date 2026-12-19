using System.Net;
using System.Text.Json;
using FluentAssertions;
using MassTransit;
using MessageBridge.Application.Handlers;
using MessageBridge.Application.Providers;
using MessageBridge.Infrastructure;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.Publisher;
using MessageBridge.Publisher.Requests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class WhatsAppEvidenceTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Restart_holds_expired_submission_without_calling_provider_or_deleting_evidence()
    {
        await using var database = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = database.DbContext;
        var now = DateTimeOffset.UtcNow;
        var record = await SeedInterruptedAttemptAsync(db, now);
        using var http = new FixtureHandler("accept");
        var builder = CreateRecoveryHost(db, http);
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            await IntegrationEnvironmentFixture.PollUntilAssertedAsync(() =>
                db.Set<WhatsAppAttempt>().AnyAsync(a => a.Result == "Held" && a.ErrorCode == "WhatsApp.Interrupted"));
            var sender = host.Services.GetRequiredService<IWhatsAppMessageSender>();
            var receipt = await sender.SendAsync(new WhatsAppMessage(record.MessageId, "+14155552671",
                "hello_world", "en-US", null, null, now), "test");
            receipt.Outcome.Should().Be(WhatsAppOutcome.Held);
            http.Count.Should().Be(0);
            (await db.Set<WhatsAppAttempt>().CountAsync()).Should().Be(1);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private HostApplicationBuilder CreateRecoveryHost(MessageBridgeDbContext db, FixtureHandler http)
    {
        var builder = Host.CreateApplicationBuilder();
        var config = IntegrationEnvironmentFixture.CreateDatabaseSettings(db.Database.GetConnectionString()!);
        config["RabbitMq:ConnectionString"] = fixture.GetRabbitMqConnectionString();
        config["MessageBridge:Topology:EnvironmentPrefix"] = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        config["MessageBridge:Tenants:AllowedTenantIds"] = "test";
        builder.Configuration.AddInMemoryCollection(config);
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddWolverine(o => o.Discovery.IncludeAssembly(typeof(SendWhatsAppMessageHandler).Assembly));
        builder.Services.AddHttpClient<MetaCloudApiSender>().ConfigurePrimaryHttpMessageHandler(() => http);
        return builder;
    }

    private static async Task<MessageProcessingRecord> SeedInterruptedAttemptAsync(MessageBridgeDbContext db, DateTimeOffset now)
    {
        var record = new MessageProcessingRecord
        {
            Id = Guid.NewGuid(),
            TenantId = "test",
            ApplicationId = "phase1-test",
            MessageId = "interrupted",
            MessageType = "SendWhatsAppMessageCommand",
            Status = MessageBridge.Domain.Processing.ProcessingStatus.Processing,
            CreatedAt = now.AddHours(-2),
            UpdatedAt = now.AddHours(-2)
        };
        var dispatch = new WhatsAppDispatch
        {
            Id = Guid.NewGuid(),
            ProcessingId = record.Id,
            TenantId = "test",
            ApplicationId = "phase1-test",
            TransactionReference = record.MessageId,
            DestinationDigest = "withheld",
            TemplateRevision = "hello_world:1",
            Locale = "en-US",
            Policy = "MetaTest",
            ExpiresAt = now.AddHours(22)
        };
        db.Add(record);
        db.Add(dispatch);
        db.Add(new WhatsAppAttempt
        {
            DispatchId = dispatch.Id,
            Number = 1,
            CallbackReference = Guid.NewGuid(),
            SenderId = "123456",
            StartedAt = now.AddHours(-2),
            LeaseUntil = now.AddHours(-1)
        });
        await db.SaveChangesAsync();
        return record;
    }

    [Theory]
    [InlineData("order", "Accepted", null)]
    [InlineData("accept", "Accepted", null)]
    [InlineData("reject", "Rejected", "WhatsApp.Rejected")]
    [InlineData("missing", "Held", "WhatsApp.MissingId")]
    [InlineData("timeout", "Held", "WhatsApp.Timeout")]
    [InlineData("write", "Held", "WhatsApp.ReceiptWriteFailed")]
    [InlineData("simulated", "Simulated", null)]
    [InlineData("disabled", "Blocked", "WhatsApp.Policy")]
    [InlineData("unlisted", "Blocked", "WhatsApp.Policy")]
    public async Task Production_pipeline_records_one_durable_outcome(string scenario, string outcome, string? code)
    {
        await using var database = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = database.DbContext;
        if (scenario == "write")
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE whatsapp_attempt ADD CONSTRAINT fail_receipt CHECK ("ProviderId" IS NULL)
                """);
        }

        var prefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        using var http = new FixtureHandler(scenario);
        var builder = ConfigureHost(db.Database.GetConnectionString()!, prefix, scenario, http);
        Environment.SetEnvironmentVariable(prefix, new string('a', 40));
        Environment.SetEnvironmentVariable(prefix + "_key", new string('b', 40));
        using var host = builder.Build();
        var started = false;
        try
        {
            await host.StartAsync();
            started = true;
            var request = new SendWhatsAppMessageRequest
            {
                PhoneNumber = scenario == "unlisted" ? "+14155552672" : "+14155552671",
                MessageId = Guid.NewGuid().ToString("N"),
                TemplateId = scenario == "order" ? "jaspers_market_order_confirmation_v1" : "hello_world",
                TestOrderDeliveryDate = scenario == "order" ? new DateOnly(2026, 12, 18) : null
            };
            var publisher = host.Services.GetRequiredService<IMessageBridgePublisher>();
            (await publisher.PublishWhatsAppMessageAsync(request)).IsError.Should().BeFalse();
            await IntegrationEnvironmentFixture.PollUntilAssertedAsync(() =>
                db.MessageProcessingRecords.AnyAsync(r => r.ProcessedAt != null));
            var attempt = await AssertOutcomeAsync(db, scenario, outcome, code);

            await AssertReplayAsync(host, request, outcome, http, scenario, attempt);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix, null);
            Environment.SetEnvironmentVariable(prefix + "_key", null);
            if (started)
            {
                await host.StopAsync();
            }
        }
    }

    private static async Task AssertReplayAsync(
        IHost host, SendWhatsAppMessageRequest request, string outcome, FixtureHandler http, string scenario, WhatsAppAttempt attempt)
    {
        // Exercise the durable guard even if a redelivery bypasses consumer deduplication.
        var sender = host.Services.GetRequiredService<IWhatsAppMessageSender>();
        ArgumentNullException.ThrowIfNull(request.MessageId);
        var replay = await sender.SendAsync(new WhatsAppMessage(request.MessageId, request.PhoneNumber,
            request.TemplateId, "en-US", request.TestOrderDeliveryDate is { } date
                ? MessageBridge.Contracts.V1.OrderConfirmationTestTemplate.Parameters(date) : null,
            null, DateTimeOffset.UtcNow), "test");
        replay.Outcome.ToString().Should().Be(outcome);
        http.Count.Should().Be(scenario is "disabled" or "simulated" or "unlisted" ? 0 : 1);
        if (http.Count == 1)
        {
            http.Callback.Should().Be(attempt.CallbackReference.ToString("N"));
        }
    }

    private static async Task<WhatsAppAttempt> AssertOutcomeAsync(
        MessageBridgeDbContext db, string scenario, string outcome, string? code)
    {
        var attempt = await db.Set<WhatsAppAttempt>().AsNoTracking().SingleAsync();
        attempt.Result.Should().Be(outcome);
        attempt.ErrorCode.Should().Be(code);
        (await db.Set<WhatsAppDispatch>().SingleAsync()).State.Should().Be(outcome);
        if (scenario is "accept" or "order")
        {
            attempt.ProviderId.Should().Be("opaque-id");
            attempt.ProviderStatus.Should().Be("held_for_quality_assessment");
            attempt.AcceptedAt.Should().NotBeNull();
        }
        else
        {
            attempt.ProviderId.Should().BeNull();
            attempt.AcceptedAt.Should().BeNull();
        }
        if (scenario == "reject")
        {
            attempt.ProviderCode.Should().Be(131030);
            attempt.ProviderSubcode.Should().Be(2);
            attempt.TraceReference.Should().Be("safe-trace");
        }
        return attempt;
    }

    internal HostApplicationBuilder ConfigureHost(string connectionString, string prefix, string scenario, HttpMessageHandler http)
    {
        var config = IntegrationEnvironmentFixture.CreateDatabaseSettings(connectionString);
        config["RabbitMq:ConnectionString"] = fixture.GetRabbitMqConnectionString();
        config["MessageBridge:Topology:EnvironmentPrefix"] = prefix;
        config["MessageBridge:Tenants:AllowedTenantIds"] = "test";
        if (scenario == "load")
        {
            config["MessageBridge:RateLimiting:WhatsAppPermitsPerWindow"] = "1200";
            config["MessageBridge:WhatsApp:Mode"] = "MetaTest";
            config["MessageBridge:WhatsApp:WabaId"] = "987654";
            config["MessageBridge:WhatsApp:PhoneNumberId"] = "123456";
            config["Delivery:Enabled"] = "true";
            config["Delivery:Publish"] = "true";
            config["Utility:Environment"] = prefix;
            config["MessageBridge:WhatsApp:DigestKeyEnvironmentVariable"] = prefix + "_key";
            config["Utility:Bindings:phase1-test:KeyVariable"] = prefix + "_route";
        }
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(config);
        var services = builder.Services;
        services.AddInfrastructure(builder.Configuration);
        services.AddHttpClient<MetaCloudApiSender>().ConfigurePrimaryHttpMessageHandler(() => http);
        services.Configure<MassTransitHostOptions>(o => o.WaitUntilStarted = true);
        services.AddMessageBridgePublisher(o => { o.DefaultTenantId = "test"; o.EnvironmentPrefix = prefix; });
        services.AddWolverine(o => o.Discovery.IncludeAssembly(typeof(SendWhatsAppMessageHandler).Assembly));
        services.Configure<WhatsAppOptions>(o =>
        {
            o.Mode = scenario switch
            {
                "disabled" => WhatsAppMode.Disabled,
                "simulated" => WhatsAppMode.Simulated,
                _ => WhatsAppMode.MetaTest
            };
            o.TokenEnvironmentVariable = prefix;
            o.DigestKeyEnvironmentVariable = prefix + "_key";
            o.PhoneNumberId = o.AllowedTestSenderId = "123456";
            o.WabaId = "987654";
            o.GraphVersion = "v25.0";
            o.AllowedTestRecipient = "+14155552671";
        });

        return builder;
    }

    private sealed class FixtureHandler(string scenario) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public string? Callback { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.AbsoluteUri.Should().Be("https://graph.facebook.com/v25.0/123456/messages");
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization.Parameter.Should().Be(new string('a', 40));
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = document.RootElement;
            root.GetProperty("messaging_product").GetString().Should().Be("whatsapp");
            root.GetProperty("to").GetString().Should().Be("14155552671");
            root.GetProperty("type").GetString().Should().Be("template");
            var template = root.GetProperty("template");
            template.GetProperty("language").GetProperty("code").GetString().Should().Be("en_US");
            if (scenario == "order")
            {
                template.GetProperty("name").GetString().Should().Be("jaspers_market_order_confirmation_v1");
                var component = template.GetProperty("components").EnumerateArray().Single();
                component.GetProperty("type").GetString().Should().Be("body");
                var parameters = component.GetProperty("parameters").EnumerateArray().ToArray();
                parameters.Select(p => p.GetProperty("type").GetString()).Should().Equal("text", "text", "text");
                parameters.Select(p => p.GetProperty("text").GetString()).Should().Equal("John Doe", "123456", "Dec 18, 2026");
            }
            else
            {
                template.GetProperty("name").GetString().Should().Be("hello_world");
                template.TryGetProperty("components", out _).Should().BeFalse();
            }
            Callback = root.GetProperty("biz_opaque_callback_data").GetString();
            if (scenario == "timeout")
            {
                throw new TaskCanceledException();
            }

            var body = scenario switch
            {
                "reject" => """{"error":{"code":131030,"error_subcode":2,"fbtrace_id":"safe-trace","message":"private"}}""",
                "missing" => """{"messages":[{}]}""",
                _ => """{"messages":[{"id":"opaque-id","message_status":"held_for_quality_assessment"}]}"""
            };
            return new HttpResponseMessage(scenario == "reject" ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            };
        }
    }
}
