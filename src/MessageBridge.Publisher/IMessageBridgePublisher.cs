using System.Threading;
using ErrorOr;
using MessageBridge.Publisher.Requests;

namespace MessageBridge.Publisher;

public interface IMessageBridgePublisher
{
    Task<ErrorOr.ErrorOr<MessageBridgePublisherResult>> PublishUtilityAsync(
        Contracts.V2.SendUtilityCommand request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Upgrade the publisher and outbox pair for utility templates.");

    Task<ErrorOr<MessageBridgePublisherResult>> PublishWhatsAppMessageAsync(
        SendWhatsAppMessageRequest request,
        CancellationToken cancellationToken = default);

    Task<ErrorOr<MessageBridgePublisherResult>> PublishEmailConfirmationAsync(
        SendEmailConfirmationRequest request,
        CancellationToken cancellationToken = default);
}
