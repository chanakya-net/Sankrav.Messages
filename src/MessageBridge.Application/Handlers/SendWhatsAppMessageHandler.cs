using ErrorOr;
using MessageBridge.Application.Abstractions;
using MessageBridge.Application.Messages;
using MessageBridge.Application.Providers;

namespace MessageBridge.Application.Handlers;

public sealed class SendWhatsAppMessageHandler
{
    private readonly IWhatsAppMessageSender _sender;
    private readonly ITenantConfigurationProvider _tenantConfigProvider;
    private readonly IProviderRateLimiter _rateLimiter;

    public SendWhatsAppMessageHandler(
        IWhatsAppMessageSender sender,
        ITenantConfigurationProvider tenantConfigProvider,
        IProviderRateLimiter rateLimiter)
    {
        _sender = sender;
        _tenantConfigProvider = tenantConfigProvider;
        _rateLimiter = rateLimiter;
    }

    public async Task<ErrorOr<Success>> Handle(SendWhatsAppMessage command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var tenantConfigResult = await _tenantConfigProvider.GetTenantConfigAsync(command.TenantId);
        if (tenantConfigResult.IsError)
        {
            return tenantConfigResult.Errors;
        }

        var rateLimitResult = await _rateLimiter.CheckRateLimitAsync(command.TenantId, "whatsapp");
        if (rateLimitResult.IsError)
        {
            return rateLimitResult.Errors;
        }

        var message = new WhatsAppMessage(
            MessageId: command.MessageId,
            RecipientPhoneNumber: command.RecipientPhoneNumber,
            TemplateName: command.TemplateName,
            TemplateLanguage: command.TemplateLanguage,
            TemplateParameters: command.TemplateParameters,
            CorrelationId: command.CorrelationId,
            RequestedAtUtc: command.RequestedAtUtc);

        var receipt = await _sender.SendAsync(message, command.TenantId, cancellationToken);
        return receipt.Outcome switch
        {
            WhatsAppOutcome.Accepted or WhatsAppOutcome.Simulated => new Success(),
            WhatsAppOutcome.Held => Error.Failure("WhatsApp.Held", "Operator review required."),
            _ => Error.Validation(receipt.ErrorCode ?? "WhatsApp.Rejected", "WhatsApp request rejected.")
        };
    }
}
