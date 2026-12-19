namespace MessageBridge.Publisher.EntityFrameworkCore.Outbox;

public interface IMessageBridgeOutboxWriter
{
    Task<ErrorOr.ErrorOr<MessageBridgePublisherResult>> EnqueueUtilityAsync(
        Contracts.V2.SendUtilityCommand request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Upgrade the publisher and outbox pair for utility templates.");

    Task<ErrorOr.ErrorOr<MessageBridgePublisherResult>> EnqueueWhatsAppAsync(
        Requests.SendWhatsAppMessageRequest request, CancellationToken cancellationToken = default);

    Task WriteAsync(MessageBridgeOutboxMessage message, CancellationToken cancellationToken = default);
}
