using FluentAssertions;
using Google.Protobuf;
using MassTransit;
using MessageBridge.Contracts.V1;
using MessageBridge.Publisher.Internal;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MessageBridge.Publisher.Tests;

public sealed class TypedTransportTests
{
    private readonly MessageBridgePublisherOptions _options = new() { DefaultTenantId = "tenant" };

    private static MessageBridgePublisherEnvelope CreateEnvelope() =>
        new("messagebridge.commands", "whatsapp.send", "request", "correlation",
            new Dictionary<string, string> { ["MessageBridge-Command"] = nameof(SendWhatsAppMessageCommand) },
            new SendWhatsAppMessageCommand
            {
                MessageId = "request",
                CorrelationId = "correlation",
                TenantId = "tenant",
                TemplateParameters = { ["body"] = "example" }
            }.ToByteArray());

    [Theory]
    [InlineData("", "send-whats-app-message")]
    [InlineData("test", "test-send-whats-app-message")]
    public async Task Publishes_mandatory_messages_with_only_approved_headers(string prefix, string exchange)
    {
        _options.EnvironmentPrefix = prefix;
        var bus = Substitute.For<IBus>();
        var endpoint = Substitute.For<ISendEndpoint>();
        bus.GetSendEndpoint(new Uri($"exchange:{exchange}")).Returns(endpoint);
        var context = Substitute.For<SendContext<SendWhatsAppMessageCommand>>();
        var rabbit = Substitute.For<RabbitMqSendContext>();
        context.TryGetPayload(out Arg.Any<RabbitMqSendContext>()!).Returns(info =>
        {
            info[0] = rabbit;
            return true;
        });
        endpoint.Send(Arg.Any<SendWhatsAppMessageCommand>(), Arg.Any<IPipe<SendContext<SendWhatsAppMessageCommand>>>(),
            Arg.Any<CancellationToken>()).Returns(info => info.Arg<IPipe<SendContext<SendWhatsAppMessageCommand>>>().Send(context));

        var transport = new MassTransitMessageBridgeTransport(bus, Options.Create(_options));
        var envelope = CreateEnvelope();
        envelope.Headers["x-tenant-id"] = "tenant";
        envelope.Headers["unapproved"] = "private";
        await transport.PublishAsync(envelope, CancellationToken.None);

        rabbit.Mandatory.Should().BeTrue();
        rabbit.RoutingKey.Should().Be(envelope.RoutingKey);
        context.Headers.Received().Set("x-tenant-id", "tenant");
        context.Headers.Received().Set("message-id", envelope.MessageId);
        context.Headers.DidNotReceive().Set("unapproved", Arg.Any<string>());
    }

    [Theory]
    [InlineData("x-environment", "other")]
    [InlineData("x-tenant-id", "wrong")]
    [InlineData("MessageBridge-Command", "Unknown")]
    [InlineData("x-command-type", "Unknown")]
    [InlineData("MessageBridge-MessageUrn", "wrong")]
    public void Rejects_inconsistent_headers(string key, string value)
    {
        var envelope = CreateEnvelope();
        envelope.Headers[key] = value;
        Assert.Throws<InvalidDataException>(() => MassTransitMessageBridgeTransport.Decode(envelope, _options));
    }

    [Fact]
    public void Rejects_wrong_route_or_identity()
    {
        var envelope = CreateEnvelope();
        foreach (var row in new[]
        {
            envelope with { ExchangeName = "wrong" }, envelope with { RoutingKey = "wrong" },
            envelope with { MessageId = "wrong" }, envelope with { CorrelationId = "wrong" },
            envelope with { Headers = new Dictionary<string, string>() }
        })
        {
            Assert.Throws<InvalidDataException>(() => MassTransitMessageBridgeTransport.Decode(row, _options));
        }

        _options.AllowedTenantIds = ["another"];
        Assert.Throws<InvalidDataException>(() => MassTransitMessageBridgeTransport.Decode(envelope, _options));
    }

    [Fact]
    public void Reads_legacy_and_current_v1_rows()
    {
        var envelope = CreateEnvelope();
        _options.AllowedTenantIds = ["tenant"];
        MassTransitMessageBridgeTransport.Decode(envelope, _options).Should().BeOfType<SendWhatsAppMessageCommand>();
        envelope.Headers["x-environment"] = "";
        envelope.Headers["x-tenant-id"] = "tenant";
        envelope.Headers["MessageBridge-MessageUrn"] = "urn:message:MessageBridge.Contracts.V1:SendWhatsAppMessageCommand";
        envelope.Headers["x-command-type"] = nameof(SendWhatsAppMessageCommand);
        MassTransitMessageBridgeTransport.Decode(envelope, _options).ToByteArray().Should().Equal(envelope.Payload);

        var email = new SendEmailConfirmationCommand
        {
            MessageId = "request",
            CorrelationId = "correlation",
            TenantId = "tenant",
            RequestedAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow)
        };
        envelope.Headers.Clear();
        envelope.Headers["MessageBridge-Command"] = nameof(SendEmailConfirmationCommand);
        SendEmailConfirmationCommand Decode() => (SendEmailConfirmationCommand)MassTransitMessageBridgeTransport.Decode(
            envelope with { RoutingKey = _options.EmailRoutingKey, Payload = email.ToByteArray() }, _options);
        Decode().ExpiresAtUtc.Should().NotBeNull();
        email.ExpiresAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(15));
        Decode().Should().Be(email);
        _options.EmailRoutingKey = "other";
        Assert.Throws<InvalidDataException>(() => MassTransitMessageBridgeTransport.Decode(envelope, _options));
    }
}
