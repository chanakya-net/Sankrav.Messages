using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.Publisher.EntityFrameworkCore;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using MessageBridge.Publisher;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsRoutes(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Restricted_publisher_rejects_unroutable_utilities_and_controls()
    {
        var prefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        var uri = new Uri(fixture.GetRabbitMqConnectionString());
        await using var admin = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync();
        await using var topology = await admin.CreateChannelAsync();
        var exchange = prefix + "-utility-v2-retail";
        await topology.ExchangeDeclareAsync(exchange, ExchangeType.Fanout);
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        await using var producer = await ProducerAsync(prefix, uri, scenario.DbContext.Database.GetConnectionString()!);
        try
        {
            var publisher = producer.GetRequiredService<IMessageBridgePublisher>();
            var controls = producer.GetRequiredService<IContactPublisher>();
            var command = UtilityRouteTests.Link("retail");
            var cancel = new Contracts.V2.ContactUpdate("cancel-1", "Cancel", "shop-demo", "reminder", "occ-1", DateTimeOffset.UtcNow);
            var utilityError = await Record.ExceptionAsync(() => publisher.PublishUtilityAsync(command));
            var contactError = await Record.ExceptionAsync(() => controls.PublishAsync(cancel));
            utilityError.ShouldBeOfType<PublishException>().IsReturn.ShouldBeTrue();
            contactError.ShouldBeOfType<PublishException>().IsReturn.ShouldBeTrue();
            await VerifyRetentionAsync(producer);
            await VerifyHeadersAsync(topology, exchange, publisher);
            var withdraw = cancel with { Kind = "Withdraw", Tenant = "*", Purpose = "*", Recipient = command.PhoneNumber };
            await controls.PublishAsync(withdraw);
            await Should.ThrowAsync<InvalidDataException>(() => controls.PublishAsync(withdraw with { Purpose = "invoice_ready" }));
            await Should.ThrowAsync<InvalidDataException>(() => controls.PublishAsync(cancel with { Tenant = "outside" }));
            await Should.ThrowAsync<InvalidDataException>(() => controls.PublishAsync(withdraw with { Kind = "Grant" }));
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "_key", null);
            Environment.SetEnvironmentVariable(prefix + "_uri", null);
        }
    }

    private static async Task VerifyRetentionAsync(IServiceProvider producer)
    {
        await using var scope = producer.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OutboxTestDbContext>();
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        (await writer.EnqueueUtilityAsync(UtilityRouteTests.Link("retail"))).IsError.ShouldBeFalse();
        await db.SaveChangesAsync();
        var messages = db.Set<MessageBridgeOutboxMessage>().AsNoTracking();
        var row = await messages.SingleAsync();
        row.Payload.ShouldNotBeEmpty();
        var dispatcher = producer.GetRequiredService<IHostedService>();
        await dispatcher.StartAsync(default);
        try
        {
            var retained = await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
                await messages.SingleOrDefaultAsync(m => m.NextAttemptUtc != null), "Expected retry for returned message");
            retained.PublishedAtUtc.ShouldBeNull();
            retained.Payload.ShouldBe(row.Payload);
        }
        finally
        {
            await dispatcher.StopAsync(default);
        }
    }

    private static async Task VerifyHeadersAsync(IChannel topology, string exchange, IMessageBridgePublisher publisher)
    {
        var queue = (await topology.QueueDeclareAsync()).QueueName;
        await topology.QueueBindAsync(queue, exchange, "");
        using var trace = new Activity("test");
        trace.SetIdFormat(ActivityIdFormat.W3C).Start();
        var command = UtilityRouteTests.Link("retail");
        command.CorrelationId = Guid.NewGuid().ToString("N");
        (await publisher.PublishUtilityAsync(command)).IsError.ShouldBeFalse();
        var message = (await topology.BasicGetAsync(queue, true)).ShouldNotBeNull();
        using var json = JsonDocument.Parse(message.Body);
        var headers = json.RootElement.GetProperty("headers");
        void Check(string name, string value)
        {
            headers.GetProperty(name).GetString().ShouldBe(value);
            Encoding.UTF8.GetString((byte[])message.BasicProperties.Headers![name]!).ShouldBe(value);
        }
        Check("x-tenant-id", command.TenantId);
        Check("x-traceparent", trace.Id!);
        Check("correlation-id", command.CorrelationId);
        Check("message-id", command.MessageId);
    }

    private async Task<ServiceProvider> ProducerAsync(string prefix, Uri uri, string database)
    {
        var user = prefix + "-restricted";
        var password = Guid.NewGuid().ToString("N");
        await fixture.AddProducerAsync(user, password, prefix, "retail");
        var connection = new UriBuilder(uri) { UserName = user, Password = password };
        Environment.SetEnvironmentVariable(prefix + "_key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable(prefix + "_uri", connection.Uri.AbsoluteUri);
        return new ServiceCollection().AddMessageBridgePublisher(o =>
        {
            o.DefaultTenantId = "shop-demo";
            o.AllowedTenantIds = ["shop-demo"];
            o.EnvironmentPrefix = prefix;
            o.UtilityApplication = "retail";
            o.UtilityConnectionVariable = prefix + "_uri";
            o.UtilityKeyVariable = prefix + "_key";
        }).AddDbContextFactory<OutboxTestDbContext>(o => o.UseNpgsql(database))
            .AddMessageBridgeOutboxDispatcher<OutboxTestDbContext>(o =>
            {
                o.MaxRetryAttempts = 0;
                o.PollIntervalMilliseconds = 100;
                o.RetryDelayMilliseconds = 1000;
            }).BuildServiceProvider();
    }

    [Theory]
    [InlineData("retail", "garage")]
    [InlineData("garage", "retail")]
    public async Task Product_can_only_publish_and_consume_in_its_scope(string app, string other)
    {
        var prefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        var user = prefix + "-producer";
        var password = Guid.NewGuid().ToString("N");
        await fixture.AddProducerAsync(user, password, prefix, app);
        var uri = new Uri(fixture.GetRabbitMqConnectionString());
        await using var admin = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync();
        await using var topology = await admin.CreateChannelAsync();
        var own = prefix + "-utility-v2-" + app;
        var foreign = prefix + "-utility-v2-" + other;
        var queue = prefix + "-delivery-" + app;
        await topology.ExchangeDeclareAsync(own, ExchangeType.Fanout);
        await topology.ExchangeDeclareAsync(foreign, ExchangeType.Fanout);
        await topology.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
        await topology.QueueDeclareAsync(prefix + "-delivery-" + other, durable: true, exclusive: false, autoDelete: false);
        await topology.QueueBindAsync(queue, own, "");
        var producer = new ConnectionFactory { Uri = uri, UserName = user, Password = password, AutomaticRecoveryEnabled = false };
        await using var connection = await producer.CreateConnectionAsync();
        await using var allowed = await connection.CreateChannelAsync();
        await allowed.BasicPublishAsync(own, "", new byte[] { 7 });
        (await allowed.BasicGetAsync(queue, true)).ShouldNotBeNull();
        foreach (var exchange in new[] { foreign, "", "other-" + own, prefix + "-worker" })
        {
            await using var channel = await connection.CreateChannelAsync();
            var closed = new TaskCompletionSource<ushort>(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.ChannelShutdownAsync += (_, e) => { closed.TrySetResult(e.ReplyCode); return Task.CompletedTask; };
            await channel.BasicPublishAsync(exchange, queue, new byte[] { 9 });
            (await closed.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe((ushort)403);
        }
        var denied = await Should.ThrowAsync<OperationInterruptedException>(() =>
            allowed.BasicGetAsync(prefix + "-delivery-" + other, true));
        denied.ShutdownReason!.ReplyCode.ShouldBe((ushort)403);
    }
}
