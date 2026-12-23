using System.Security.Cryptography;
using Google.Protobuf.WellKnownTypes;
using MassTransit;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Messaging;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.Publisher;
using MessageBridge.Publisher.EntityFrameworkCore;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class UtilityRouteTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Worker_sweeps_across_database_page_boundaries()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var prefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        var variable = "MB_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable(variable + "_digest", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        try
        {
            using var host = new UtilityHost(fixture).Configure("retail", prefix, variable, db.Database.GetConnectionString()!);
            var settings = host.Services.GetRequiredService<CatalogSettings>();
            await using var scope = host.Services.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<OutboxTestDbContext>();
            await outbox.Database.ExecuteSqlRawAsync(outbox.Database.GenerateCreateScript());
            var record = new MessageProcessingRecord { Id = Guid.NewGuid(), MessageId = "blocked", Status = ProcessingStatus.Rejected };
            db.Add(record);
            var dispatch = new WhatsAppDispatch
            {
                Id = Guid.NewGuid(),
                Scope = settings.Scope,
                ProcessingId = record.Id,
                State = "Blocked",
                ApplicationId = "retail",
                TenantId = "test",
                TransactionReference = "fixture",
                DestinationDigest = "digest",
                TemplateRevision = "test",
                Locale = "en-US",
                Policy = "Simulated"
            };
            db.Add(dispatch);
            for (var i = 0; i < 101; i++)
            {
                db.Add(new MediaPreparation
                {
                    Sender = settings.Sender.PhoneNumberId,
                    DispatchId = dispatch.Id,
                    Digest = "digest",
                    MediaId = Guid.NewGuid().ToString("N"),
                    State = "Cleanup"
                });
            }
            await db.SaveChangesAsync();
            await host.StartAsync();
            try
            {
                await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
                    await db.Set<MediaPreparation>().CountAsync(m => m.State == "Deleted") == 101 ? dispatch : null,
                    "Expected all 101 simulated receipts to be deleted in one pass");
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(variable + "_digest", null);
        }
    }

    [Theory]
    [InlineData("retail")]
    [InlineData("garage")]
    public async Task Encrypted_link_survives_restart_and_direct_replay(string app)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var connection = db.Database.GetConnectionString()!;
        var prefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        var variable = "MB_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable(variable + "_digest", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        try
        {
            var command = Link(app);
            using (var first = new UtilityHost(fixture).Configure(app, prefix, variable, connection))
            {
                await PrepareAsync(first.Services, db, app);
                await EnqueueAsync(first.Services, command);
            }

            using var restarted = new UtilityHost(fixture).Configure(app, prefix, variable, connection);
            await restarted.StartAsync();
            try
            {
                await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
                    await db.MessageProcessingRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Status == ProcessingStatus.Completed),
                    "Expected v2 outbox dispatch");
                var publisher = restarted.Services.GetRequiredService<IMessageBridgePublisher>();
                (await publisher.PublishUtilityAsync(command)).IsError.ShouldBeFalse();
                command.Document.Url += "changed";
                (await publisher.PublishUtilityAsync(command)).IsError.ShouldBeFalse();
                var dispatch = await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
                    await db.Set<WhatsAppDispatch>().AsNoTracking().SingleOrDefaultAsync(d => d.Conflicts == 1),
                    "Expected replay conflict");
                dispatch.ApplicationId.ShouldBe(app);
                dispatch.State.ShouldBe("Simulated");
                (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(1);
                (await db.Set<MediaPreparation>().CountAsync()).ShouldBe(0);
            }
            finally
            {
                await restarted.StopAsync();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(variable + "_digest", null);
        }
    }

    private static async Task EnqueueAsync(IServiceProvider services, SendUtilityCommand command)
    {
        await using var scope = services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<OutboxTestDbContext>();
        await outbox.Database.ExecuteSqlRawAsync(outbox.Database.GenerateCreateScript());
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        await using (var tx = await outbox.Database.BeginTransactionAsync())
        {
            (await writer.EnqueueUtilityAsync(command)).IsError.ShouldBeFalse();
            await outbox.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        outbox.ChangeTracker.Clear();
        (await outbox.Set<MessageBridgeOutboxMessage>().AnyAsync()).ShouldBeFalse();
        (await writer.EnqueueUtilityAsync(command)).IsError.ShouldBeFalse();
        await outbox.SaveChangesAsync();
        var row = await outbox.Set<MessageBridgeOutboxMessage>().SingleAsync();
        row.PublishedAtUtc.ShouldBeNull();
        row.DispatchScope.ShouldNotBeNull().ShouldContain(UtilityWire.Route(command.ApplicationId));
        row.DispatchScope.ShouldContain(command.TenantId);
        System.Text.Encoding.UTF8.GetString(row.Payload).ShouldNotContain("demo%2Fvalue");
    }

    internal static SendUtilityCommand Link(string app)
    {
        var command = new SendUtilityCommand
        {
            MessageId = Guid.NewGuid().ToString("N"),
            TemplateId = "invoice_ready",
            TenantId = "shop-demo",
            ApplicationId = app,
            PhoneNumber = "+12025550123",
            LanguageCode = "en-US",
            ConsentRef = "consent-7",
            TransactionRef = "invoice-1042",
            ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddHours(1)),
            Document = new Document { DeliveryMode = "SecureLink", Url = $"https://{app}.example.com/invoices/2026/1042?token=demo%2Fvalue&v=1" }
        };
        var draft = CatalogFixtures.Examples().First(d => d.Variant == "SecureLink");
        command.BodyParameters.AddRange(draft.BodyFields.Select(f => new ComponentValue { Name = f.Name, Value = f.Example }));
        return command;
    }

    internal static async Task PrepareAsync(IServiceProvider services, MessageBridgeDbContext db, string app)
    {
        var settings = services.GetRequiredService<CatalogSettings>();
        await CatalogFixtures.SeedAsync(db, settings);
        var repo = new TemplateCatalog(db, settings);
        var r = (await repo.Revisions.Where(r => r.Variant == "SecureLink").ToListAsync()).Single(r => r.Draft.Proposed.Contains(app));
        var op = await repo.QueueAsync(r.Id, 1, true, "alpha");
        (await repo.QueueAsync(r.Id, 1, true, "alpha")).Id.ShouldBe(op.Id);
        using var http = new HttpClient();
        var client = new CatalogClient(http, settings, new EphemeralDataProtectionProvider());
        (await repo.ProcessAsync(client, default)).ShouldBeTrue();
        var decision = new Decision(r.Id, r.Variant, 0, "Publish", "test", null);
        await repo.PublishAsync(app, r.Key, r.Locale, decision, "beta");
        (await repo.ManifestAsync(app)).Length.ShouldBe(1);
        (await repo.ManifestAsync("unassigned")).Length.ShouldBe(0);
        var error = await Assert.ThrowsAsync<CatalogError>(() => repo.PublishAsync(app, r.Key, r.Locale, decision, "alpha"));
        error.Status.ShouldBe(409);
    }

}

internal sealed class UtilityHost(IntegrationEnvironmentFixture fixture)
{
    internal IHost Configure(string app, string prefix, string variable, string connection, bool governed = false)
    {
        var builder = Host.CreateApplicationBuilder();
        var values = IntegrationEnvironmentFixture.CreateDatabaseSettings(connection);
        values.Add("RabbitMq:ConnectionString", fixture.GetRabbitMqConnectionString());
        values.Add("MessageBridge:Topology:EnvironmentPrefix", prefix);
        values.Add("MessageBridge:WhatsApp:Mode", "Simulated");
        values.Add("MessageBridge:WhatsApp:DigestKeyEnvironmentVariable", variable + "_digest");
        if (app == "")
        {
            fixture.ConfigureManagement(values);
            values.Add("Applications:LocalKeyFile", Path.Combine(Path.GetTempPath(), variable));
        }
        else
        {
            values.Add($"Utility:Bindings:{app}:KeyVariable", variable);
            values.Add($"Utility:Bindings:{app}:Policy", "Allow");
        }
        if (governed)
        {
            values.Add("Utility:Environment", prefix);
            values.Add("Utility:Rules:Enabled", "true");
            builder.Services.AddHostedService<Infrastructure.Delivery.DeliveryWorker>();
        }
        builder.Configuration.AddInMemoryCollection(values);
        var services = builder.Services;
        services.AddMessageBridgeMassTransit(builder.Configuration);
        services.AddOptions<MassTransitHostOptions>().Configure(o => o.WaitUntilStarted = true);
        services.AddMessageBridgePublisher(o =>
        {
            o.DefaultTenantId = "shop-demo";
            o.EnvironmentPrefix = prefix;
            o.UtilityApplication = app;
            o.UtilityKeyVariable = variable;
        });
        services.AddOptions<WhatsAppOptions>().Configure(o => o.Mode = WhatsAppMode.Simulated);
        services.AddHttpClient<MetaCloudApiSender>();
        services.AddDbContextFactory<MessageBridgeDbContext>(o => o.UseNpgsql(connection));
        services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseNpgsql(connection));
        services.AddMessageBridgeOutboxPublisher<OutboxTestDbContext>(o => o.PollIntervalMilliseconds = 100);
        services.AddWolverine(o => o.Discovery.IncludeAssembly(typeof(UtilityHandler).Assembly));
        return builder.Build();
    }
}
