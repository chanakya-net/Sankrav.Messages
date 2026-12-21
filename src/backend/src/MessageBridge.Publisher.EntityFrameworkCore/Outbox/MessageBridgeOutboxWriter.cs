using MessageBridge.Publisher.Internal;
using System.Text.Json;
using ErrorOr;
using MessageBridge.Publisher.Requests;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Publisher.EntityFrameworkCore.Outbox;

public sealed class MessageBridgeOutboxWriter(DbContext context) : IMessageBridgeOutboxWriter
{
    private readonly DirectMessageBridgePublisher? _publisher;
    private readonly IDataProtectionProvider? _protection;

    internal MessageBridgeOutboxWriter(DbContext context, DirectMessageBridgePublisher publisher,
        IDataProtectionProvider protection) : this(context)
    {
        _publisher = publisher;
        _protection = protection;
    }

    internal static IDataProtector Protector(IDataProtectionProvider provider, MessageBridgeOutboxMessage row) =>
        provider.CreateProtector("MessageBridge.Outbox.v1", row.Id, row.Headers);

    public async Task<ErrorOr<MessageBridgePublisherResult>> EnqueueWhatsAppAsync(
        SendWhatsAppMessageRequest request, CancellationToken cancellationToken = default)
    {
        if (_publisher is null || _protection is null)
        {
            throw new InvalidOperationException("Resolve the typed outbox writer through AddMessageBridgeOutboxPublisher.");
        }

        if (string.IsNullOrWhiteSpace(request?.MessageId))
        {
            return Error.Validation("publisher.id", "Supply a stable business message ID for the outbox.");
        }

        var prepared = await _publisher.PrepareWhatsAppAsync(request, cancellationToken);
        if (prepared.IsError)
        {
            return prepared.Errors;
        }

        return await StoreAsync(prepared.Value, cancellationToken);
    }

    public async Task<ErrorOr<MessageBridgePublisherResult>> EnqueueUtilityAsync(
        Contracts.V2.SendUtilityCommand request, CancellationToken cancellationToken = default)
    {
        if (_publisher == null || _protection == null)
        {
            throw new InvalidOperationException("Resolve through AddMessageBridgeOutboxPublisher.");
        }
        var result = _publisher.PrepareUtility(request);
        if (result.IsError)
        {
            return result.Errors;
        }
        return await StoreAsync(result.Value, cancellationToken);
    }

    private async Task<MessageBridgePublisherResult> StoreAsync(MessageBridgePublisherEnvelope envelope, CancellationToken token)
    {
        var row = new MessageBridgeOutboxMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            MessageId = envelope.MessageId,
            DispatchScope = envelope.Headers["x-command-type"] == nameof(Contracts.V2.SendUtilityCommand)
                ? JsonSerializer.Serialize(new[] { envelope.Headers["x-environment"], envelope.RoutingKey,
                    envelope.Headers["x-tenant-id"], envelope.Headers["x-command-type"] }) : null,
            CorrelationId = envelope.CorrelationId,
            ExchangeName = envelope.ExchangeName,
            RoutingKey = envelope.RoutingKey,
            Headers = JsonSerializer.Serialize(envelope.Headers),
            CreatedAtUtc = DateTime.UtcNow,
            ProtectionVersion = 1
        };
        row.Payload = Protector(_protection!, row).Protect(envelope.Payload);
        await WriteAsync(row, token);
        return new MessageBridgePublisherResult(row.MessageId, row.CorrelationId, envelope.Headers["x-tenant-id"]);
    }

    public Task WriteAsync(MessageBridgeOutboxMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.Set<MessageBridgeOutboxMessage>().Add(message);
        return Task.CompletedTask;
    }
}
