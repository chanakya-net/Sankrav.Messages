using System.Security.Cryptography;
using System.Text.Json;
using RabbitMQ.Client;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using MassTransit;
using MessageBridge.Contracts.V2;
using MessageBridge.Publisher.Internal;
using MessageBridge.Publisher.Validation;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MessageBridge.Publisher.Tests;

public sealed class UtilityPublisherTests
{
    private readonly MessageBridgePublisherOptions _options = new()
    {
        UtilityApplication = "retail",
        UtilityKeyVariable = "MB_TEST_" + Guid.NewGuid().ToString("N"),
        EnvironmentPrefix = "sandbox",
        DefaultTenantId = "demo",
        AllowedTenantIds = ["demo"]
    };

    private static SendUtilityCommand Command() => new()
    {
        MessageId = "order-42",
        ApplicationId = "retail",
        TemplateId = "invoice_ready",
        TransactionRef = "order-42",
        ConsentRef = "consent-11",
        PhoneNumber = " +12025550123 ",
        LanguageCode = "en-US",
        ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddHours(1)),
        Document = new Document { ObjectRef = "file-17" }
    };

    private DirectMessageBridgePublisher Publisher(IMessageBridgePublisherTransport transport) =>
        new(Options.Create(_options), new SendWhatsAppMessageRequestValidator(), new SendEmailConfirmationRequestValidator(), transport);

    [Fact]
    public async Task Restricted_transport_publishes_encrypted_messages_on_confirmed_channels_and_reconnects()
    {
        var broker = Substitute.For<IConnection>();
        var channel = Substitute.For<IChannel>();
        broker.IsOpen.Returns(true);
        broker.CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>()).Returns(channel);
        var attempts = 0;
        _options.UtilityConnectionVariable = _options.UtilityKeyVariable + "_uri";
        var options = Options.Create(_options);
        using var producer = new RestrictedProducer(options, (factory, _) =>
        {
            Assert.Equal("sandbox.invalid", factory.HostName);
            Assert.False(factory.AutomaticRecoveryEnabled);
            attempts++;
            return Task.FromResult(broker);
        });
        var update = new ContactUpdate("event", "Withdraw", "*", "*", "stop", DateTimeOffset.UtcNow)
        { Recipient = "+12025550123" };
        await Assert.ThrowsAsync<InvalidDataException>(() => producer.PublishAsync(update with { Tenant = "other" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => producer.PublishAsync(update with { Kind = "Grant" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => producer.PublishAsync(update));
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Environment.SetEnvironmentVariable(_options.UtilityKeyVariable, key);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => producer.PublishAsync(update));
            Environment.SetEnvironmentVariable(_options.UtilityConnectionVariable, "amqps://sandbox.invalid/");
            await producer.PublishAsync(update);
            var transport = new MassTransitMessageBridgeTransport(options, producer: producer);
            var command = Command();
            command.MessageId = Guid.NewGuid().ToString();
            command.CorrelationId = Guid.NewGuid().ToString();
            var publisher = Publisher(transport);
            Assert.False((await publisher.PublishUtilityAsync(command)).IsError);
            Assert.Equal(1, attempts);
            broker.IsOpen.Returns(false);
            await producer.PublishAsync(update with { Tenant = "demo" });
            Assert.Equal(2, attempts);
            CheckPublished(channel, key, update, command);
            _options.EnvironmentPrefix = "";
            await Assert.ThrowsAsync<InvalidOperationException>(() => producer.PublishAsync(update));
        }
        finally
        {
            Environment.SetEnvironmentVariable(_options.UtilityConnectionVariable, null);
            Environment.SetEnvironmentVariable(_options.UtilityKeyVariable, null);
        }
    }

    private static void CheckPublished(IChannel channel, string key, ContactUpdate update, SendUtilityCommand command)
    {
        var calls = channel.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "BasicPublishAsync")
            .Select(c => c.GetArguments()).ToList();
        Assert.Equal(3, calls.Count);
        foreach (var call in calls)
        {
            Assert.Equal("sandbox-utility-v2-retail", call[0]);
            Assert.Equal("utility-v2-retail", call[1]);
            Assert.Equal(true, call[2]);
            Assert.True(Assert.IsType<BasicProperties>(call[3]).Persistent);
        }
        using var control = JsonDocument.Parse(Assert.IsType<ReadOnlyMemory<byte>>(calls[0][4]));
        var data = control.RootElement.GetProperty("message").Deserialize<ContactEnvelope>()!;
        var plain = UtilityWire.Unprotect(new UtilityEnvelope(data.Payload), "sandbox:utility-v2-retail:contact", key);
        Assert.Equal(update, JsonSerializer.Deserialize<ContactUpdate>(plain));
        using var message = JsonDocument.Parse(Assert.IsType<ReadOnlyMemory<byte>>(calls[1][4]));
        var headers = message.RootElement.GetProperty("headers");
        Assert.Equal(command.MessageId, headers.GetProperty("message-id").GetString());
        Assert.Equal(command.CorrelationId, headers.GetProperty("correlation-id").GetString());
        Assert.Equal("demo", headers.GetProperty("x-tenant-id").GetString());
        var envelope = message.RootElement.GetProperty("message").Deserialize<UtilityEnvelope>()!;
        Assert.Equal(command.MessageId, UtilityWire.Open(envelope, "sandbox:utility-v2-retail", key).MessageId);
    }

    [Fact]
    public async Task Dedicated_route_authenticates_payload_and_preserves_order()
    {
        var bus = Substitute.For<IBus>();
        var endpoint = Substitute.For<ISendEndpoint>();
        bus.GetSendEndpoint(new Uri("exchange:sandbox-utility-v2-retail")).Returns(endpoint);
        var transport = new MassTransitMessageBridgeTransport(bus, Options.Create(_options));
        var publisher = Publisher(transport);
        var command = Command();
        command.BodyParameters.Add(new ComponentValue { Name = "first", Value = "Store" });
        command.BodyParameters.Add(new ComponentValue { Name = "second", Value = "R-17" });
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Environment.SetEnvironmentVariable(_options.UtilityKeyVariable, secret);
        try
        {
            Assert.False((await publisher.PublishUtilityAsync(command)).IsError);
            var sent = (UtilityEnvelope)endpoint.ReceivedCalls().Single().GetArguments()[0]!;
            var restored = UtilityWire.Open(sent, "sandbox:utility-v2-retail", secret);
            Assert.Equal("+12025550123", restored.PhoneNumber);
            Assert.Equal("Attachment", restored.Document.DeliveryMode);
            Assert.Equal("demo", restored.TenantId);
            Assert.Equal(command.BodyParameters, restored.BodyParameters);
            Assert.ThrowsAny<CryptographicException>(() => UtilityWire.Open(sent, "sandbox:utility-v2-garage", secret));
            Assert.Throws<InvalidDataException>(() => UtilityWire.Open(new UtilityEnvelope([]), "other", secret));
        }
        finally
        {
            Environment.SetEnvironmentVariable(_options.UtilityKeyVariable, null);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => publisher.PublishUtilityAsync(command));
    }

    [Fact]
    public async Task Rejects_unbound_incomplete_and_inconsistent_requests()
    {
        var publisher = Publisher(Substitute.For<IMessageBridgePublisherTransport>());
        var command = Command();
        var row = publisher.PrepareUtility(command).Value;
        var payload = SendUtilityCommand.Parser.ParseFrom(row.Payload);
        payload.ApplicationId = "garage";
        Assert.Throws<InvalidDataException>(() =>
            MassTransitMessageBridgeTransport.Decode(row with { Payload = payload.ToByteArray() }, _options));
        _options.EnvironmentPrefix = "";
        Assert.True(publisher.PrepareUtility(command).IsError);
        var local = row with { Headers = new Dictionary<string, string>(row.Headers) { ["x-environment"] = "" } };
        Assert.Throws<InvalidDataException>(() => MassTransitMessageBridgeTransport.Decode(local, _options));
        _options.EnvironmentPrefix = "sandbox";
        _options.UtilityKeyVariable = "";
        Assert.Throws<InvalidDataException>(() => MassTransitMessageBridgeTransport.Decode(row, _options));
        Assert.True(publisher.PrepareUtility(command).IsError);
        _options.UtilityKeyVariable = "not-set";
        command.TenantId = "unknown";
        Assert.True(publisher.PrepareUtility(command).IsError);
        command.TenantId = "demo";
        command.ApplicationId = "garage";
        Assert.True(publisher.PrepareUtility(command).IsError);
        command.ApplicationId = "retail";
        command.Document = null;
        Assert.False(publisher.PrepareUtility(command).IsError);
        command.Document = new Document { DeliveryMode = "SecureLink", Url = "http://example.com" };
        Assert.True((await publisher.PublishUtilityAsync(command)).IsError);
        Assert.True(publisher.PrepareUtility(null!).IsError);
    }
}
