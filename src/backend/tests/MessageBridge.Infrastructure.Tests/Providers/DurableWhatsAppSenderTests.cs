using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Net;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V1;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Providers;

public sealed class DurableWhatsAppSenderTests
{
    [Fact]
    public async Task Worker_key_ring_survives_a_new_service_provider_and_preserves_purpose_isolation()
    {
        var directory = Directory.CreateTempSubdirectory("mb-worker-keys-");
        using var config = new ConfigurationManager { ["Delivery:KeyDirectory"] = directory.FullName };
        try
        {
            byte[] protectedValue;
            await using (var original = new ServiceCollection().AddInfrastructure(config).BuildServiceProvider())
            {
                var keys = original.GetRequiredService<IDataProtectionProvider>();
                protectedValue = keys.CreateProtector("MessageBridge.Retry.v1", "dispatch-a").Protect("synthetic"u8.ToArray());
            }
            await using var restarted = new ServiceCollection().AddInfrastructure(config).BuildServiceProvider();
            var ring = restarted.GetRequiredService<IDataProtectionProvider>();
            var recovered = ring.CreateProtector("MessageBridge.Retry.v1", "dispatch-a").Unprotect(protectedValue);
            recovered.ShouldBe("synthetic"u8.ToArray());
            Should.Throw<System.Security.Cryptography.CryptographicException>(() =>
                ring.CreateProtector("MessageBridge.Retry.v1", "dispatch-b").Unprotect(protectedValue));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(WhatsAppMode.Disabled, WhatsAppOutcome.Blocked)]
    [InlineData(WhatsAppMode.Simulated, WhatsAppOutcome.Simulated)]
    [InlineData(WhatsAppMode.MetaTest, WhatsAppOutcome.Accepted)]
    public async Task Claim_is_durable_before_provider_and_survives_restart(WhatsAppMode mode, WhatsAppOutcome expected)
    {
        var id = Guid.NewGuid().ToString("N");
        var factory = new TestDbFactory(id);
        await using var db = factory.CreateDbContext();
        db.Add(new MessageProcessingRecord
        {
            MessageId = id,
            MessageType = nameof(SendWhatsAppMessageCommand),
            ApplicationId = "test",
            TenantId = "tenant"
        });
        await db.SaveChangesAsync();
        var settings = Options.Create(new WhatsAppOptions
        {
            Mode = mode,
            PhoneNumberId = "123456",
            AllowedTestSenderId = "123456",
            WabaId = "654321",
            GraphVersion = "v25.0",
            TokenEnvironmentVariable = id,
            DigestKeyEnvironmentVariable = id + "_key",
            AllowedTestRecipient = "+14155552671"
        });
        var request = new WhatsAppMessage(id, "+14155552671", "hello_world", "en-US", null, null, DateTimeOffset.UtcNow);
        using var handler = new InspectClaim(db);
        using var client = new HttpClient(handler);
        DurableWhatsAppSender Create() => new(factory, new EphemeralDataProtectionProvider(), settings,
            () => new MetaCloudApiSender(client, settings));

        Environment.SetEnvironmentVariable(id, new string('a', 40));
        Environment.SetEnvironmentVariable(id + "_key", new string('b', 40));
        try
        {
            var receipt = await Create().SendAsync(request, "tenant");
            receipt.Outcome.ShouldBe(expected);
            (await Create().SendAsync(request, "tenant")).ShouldBe(receipt);
            (await db.Set<ProtectedWhatsAppPayload>().CountAsync()).ShouldBe(0);
            var attempt = await db.Set<WhatsAppAttempt>().SingleAsync();
            attempt.Result.ShouldBe(expected.ToString());
            attempt.Result = "Submitting";
            await db.SaveChangesAsync();
            (await Create().SendAsync(request, "tenant")).Outcome.ShouldBe(WhatsAppOutcome.Held);
            handler.Calls.ShouldBe(mode == WhatsAppMode.MetaTest ? 1 : 0);
        }
        finally
        {
            Environment.SetEnvironmentVariable(id, null);
            Environment.SetEnvironmentVariable(id + "_key", null);
        }
    }

    [Fact]
    public async Task Ordinary_paused_greeting_preserves_the_reason_on_redelivery_without_an_attempt_or_payload()
    {
        var id = Guid.NewGuid().ToString("N");
        var factory = new TestDbFactory(id);
        await using var db = factory.CreateDbContext();
        var catalog = new Catalog.CatalogSettings
        {
            Sender = new WhatsAppOptions { Mode = WhatsAppMode.MetaTest, PhoneNumberId = "123456", DigestKeyEnvironmentVariable = id }
        };
        var incident = new SenderIncident { Scope = catalog.Scope, Sender = catalog.Sender.PhoneNumberId };
        db.Add(incident);
        db.Add(new MessageProcessingRecord
        {
            MessageId = id,
            MessageType = nameof(SendWhatsAppMessageCommand),
            ApplicationId = "phase1-test",
            TenantId = "tenant"
        });
        await db.SaveChangesAsync();
        var sender = new DurableWhatsAppSender(factory, new EphemeralDataProtectionProvider(), Options.Create(catalog.Sender),
            () => throw new InvalidOperationException("Provider should not be called"), catalog);
        var request = new WhatsAppMessage(id, "+14155552671", "hello_world", "en-US", null, null, DateTimeOffset.UtcNow);
        Environment.SetEnvironmentVariable(id, new string('b', 40));
        try
        {
            var blocked = await sender.SendAsync(request, "tenant");
            blocked.Outcome.ShouldBe(WhatsAppOutcome.Blocked);
            blocked.ErrorCode.ShouldBe("WhatsApp.SenderPaused");
            incident.Resumed = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            (await sender.SendAsync(request, "tenant")).ShouldBe(blocked);
            (await db.Set<WhatsAppDispatch>().SingleAsync()).Reason.ShouldBe("SenderPaused");
            (await db.Set<WhatsAppAttempt>().AnyAsync()).ShouldBeFalse();
            (await db.Set<ProtectedWhatsAppPayload>().AnyAsync()).ShouldBeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(id, null);
        }
    }

    private sealed class TestDbFactory(string name) : IDbContextFactory<MessageBridgeDbContext>
    {
        public MessageBridgeDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<MessageBridgeDbContext>().UseInMemoryDatabase(name)
                .ReplaceService<IModelCustomizer, TestModel>().Options);
    }

    private sealed class TestModel(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            // JSONB is PostgreSQL-specific and unused by the sender.
            modelBuilder.Entity<MessageProcessingRecord>().Ignore(x => x.ProviderMetadata);
        }
    }

    private sealed class InspectClaim(MessageBridgeDbContext db) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            (await db.Set<WhatsAppAttempt>().AsNoTracking().SingleAsync(token)).Result.ShouldBe("Submitting");
            var payload = await db.Set<ProtectedWhatsAppPayload>().AsNoTracking().SingleAsync(token);
            System.Text.Encoding.UTF8.GetString(payload.Ciphertext).ShouldNotContain("14155552671");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"messages":[{"id":"opaque"}]}""") };
        }
    }
}
