using MessageBridge.Application.Providers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MessageBridge.Infrastructure.Providers;

public sealed class PlaceholderWhatsAppMessageSender(
    IOptions<ProviderOptions> options,
    ILogger<PlaceholderWhatsAppMessageSender> logger)
    : IWhatsAppMessageSender
{
    public Task<WhatsAppReceipt> SendAsync(
        WhatsAppMessage message,
        string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var metadata = options.Value.BuildWhatsAppMetadata(message, tenantId);
        using var _ = logger.BeginScope(metadata);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Simulated WhatsApp delivery acknowledgement for message {MessageId} through {Provider}; " +
                "no provider delivery was attempted.",
                message.MessageId,
                metadata[RecipientMetadataKeys.ProviderKey]);
        }
        return Task.FromResult(new WhatsAppReceipt(WhatsAppOutcome.Simulated));
    }

    private static class RecipientMetadataKeys
    {
        public const string ProviderKey = "provider";
    }
}
