using MassTransit;
using MessageBridge.Contracts.V1;
using Microsoft.Extensions.Options;

namespace MessageBridge.Publisher.Internal;

internal sealed class MassTransitMessageBridgeTransport(
    IBus bus, IOptions<MessageBridgePublisherOptions> options) : IMessageBridgePublisherTransport
{
    public Task PublishAsync(MessageBridgePublisherEnvelope envelope, CancellationToken cancellationToken)
    {
        var command = Decode(envelope, options.Value);
        return command switch
        {
            SendWhatsAppMessageCommand whatsapp => SendAsync(whatsapp, "send-whats-app-message", envelope, cancellationToken),
            SendEmailConfirmationCommand email => SendAsync(email, "send-email-confirmation", envelope, cancellationToken),
            _ => throw new InvalidDataException("Unsupported command.")
        };
    }

    internal static Google.Protobuf.IMessage Decode(MessageBridgePublisherEnvelope envelope,
        MessageBridgePublisherOptions settings)
    {
        var headers = envelope.Headers;
        if (envelope.ExchangeName != settings.ExchangeName ||
            (headers.TryGetValue("x-environment", out var prefix) && prefix != settings.EnvironmentPrefix) ||
            !headers.TryGetValue("MessageBridge-Command", out var name) ||
            (headers.TryGetValue("x-command-type", out var type) && type != name) ||
            (headers.TryGetValue("MessageBridge-MessageUrn", out var urn) &&
                urn != $"urn:message:MessageBridge.Contracts.V1:{name}"))
        {
            throw new InvalidDataException("Invalid command metadata.");
        }

        switch (name)
        {
            case nameof(SendWhatsAppMessageCommand) when envelope.RoutingKey == settings.WhatsAppRoutingKey:
                var whatsapp = SendWhatsAppMessageCommand.Parser.ParseFrom(envelope.Payload);
                Validate(whatsapp.MessageId, whatsapp.CorrelationId, whatsapp.TenantId);
                return whatsapp;
            case nameof(SendEmailConfirmationCommand) when envelope.RoutingKey == settings.EmailRoutingKey:
                var email = SendEmailConfirmationCommand.Parser.ParseFrom(envelope.Payload);
                Validate(email.MessageId, email.CorrelationId, email.TenantId);
                // Older v1 publishers omitted expiry.
                email.ExpiresAtUtc ??= Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(
                    email.RequestedAtUtc.ToDateTimeOffset().AddHours(1));
                return email;
            default:
                throw new InvalidDataException("Unknown command or route.");
        }

        void Validate(string id, string correlation, string tenant)
        {
            if (id != envelope.MessageId || correlation != envelope.CorrelationId ||
                (headers.TryGetValue("x-tenant-id", out var expected) && tenant != expected) ||
                (settings.AllowedTenantIds.Count > 0 && !settings.AllowedTenantIds.Contains(tenant)))
            {
                throw new InvalidDataException("Command identity mismatch.");
            }
        }
    }

    private static readonly string[] ForwardedHeaders =
        ["x-environment", "x-tenant-id", "x-traceparent", "MessageBridge-Command", "MessageBridge-MessageUrn", "x-command-type"];

    private async Task SendAsync<T>(T command, string route, MessageBridgePublisherEnvelope envelope,
        CancellationToken cancellationToken) where T : class
    {
        var prefix = options.Value.EnvironmentPrefix;
        var exchange = prefix.Length == 0 ? route : $"{prefix}-{route}";
        var endpoint = await bus.GetSendEndpoint(new Uri($"exchange:{exchange}"));
        await endpoint.Send(command, context =>
        {
            context.GetPayload<RabbitMqSendContext>().Mandatory = true;
            context.SetRoutingKey(envelope.RoutingKey);
            context.Headers.Set("exchange", envelope.ExchangeName);
            context.Headers.Set("routing-key", envelope.RoutingKey);
            context.Headers.Set("message-id", envelope.MessageId);
            context.Headers.Set("correlation-id", envelope.CorrelationId);
            if (Guid.TryParse(envelope.CorrelationId, out var correlation))
            {
                context.CorrelationId = correlation;
            }

            if (Guid.TryParse(envelope.MessageId, out var id))
            {
                context.MessageId = id;
            }

            foreach (var key in ForwardedHeaders)
            {
                if (envelope.Headers.TryGetValue(key, out var value))
                {
                    context.Headers.Set(key, value);
                }
            }
        }, cancellationToken);
    }
}
