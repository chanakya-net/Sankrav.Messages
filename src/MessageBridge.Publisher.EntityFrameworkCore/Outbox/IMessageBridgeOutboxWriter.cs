namespace MessageBridge.Publisher.EntityFrameworkCore.Outbox;

public interface IMessageBridgeOutboxWriter
{
    Task<ErrorOr.ErrorOr<MessageBridgePublisherResult>> EnqueueWhatsAppAsync(
        Requests.SendWhatsAppMessageRequest request, CancellationToken cancellationToken = default);

    Task WriteAsync(MessageBridgeOutboxMessage message, CancellationToken cancellationToken = default);
}
