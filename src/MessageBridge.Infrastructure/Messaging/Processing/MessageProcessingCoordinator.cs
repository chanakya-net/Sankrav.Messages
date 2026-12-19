using MessageBridge.Application.Persistence;
using MessageBridge.Domain.Privacy;
using MessageBridge.Domain.Processing;

namespace MessageBridge.Infrastructure.Messaging.Processing;

public sealed class MessageProcessingCoordinator(IMessageProcessingStore processingStore)
{
    public async Task<bool> ProcessAsync(
        CreateMessageProcessingRequest createRequest,
        Func<CancellationToken, Task> dispatchAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dispatchAsync);
        ArgumentNullException.ThrowIfNull(createRequest);
        var messageId = createRequest.MessageId;
        var messageType = createRequest.MessageType;
        var createResult = await processingStore.CreateAsync(createRequest, cancellationToken);
        if (createResult.Outcome == CreateMessageProcessingOutcome.Duplicate)
        {
            return false;
        }

        await processingStore.UpdateStatusAsync(
            messageId,
            messageType,
            ProcessingStatus.Processing,
            cancellationToken: cancellationToken);

        try
        {
            await dispatchAsync(cancellationToken);
            await processingStore.UpdateStatusAsync(
                messageId,
                messageType,
                ProcessingStatus.Completed,
                cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception exception)
        {
            await processingStore.UpdateStatusAsync(
                messageId,
                messageType,
                ProcessingStatus.Failed,
                ErrorSanitizer.Sanitize(exception.Message),
                cancellationToken);
            throw;
        }
    }
}
