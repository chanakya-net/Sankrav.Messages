namespace MessageBridge.Application.Providers;

public interface IWhatsAppMessageSender
{
    Task<WhatsAppReceipt> SendAsync(WhatsAppMessage message, string tenantId, CancellationToken cancellationToken = default);
}

public sealed record WhatsAppMessage(
    string MessageId,
    string RecipientPhoneNumber,
    string TemplateName,
    string TemplateLanguage,
    IReadOnlyDictionary<string, string>? TemplateParameters,
    string? CorrelationId,
    DateTimeOffset RequestedAtUtc,
    Guid CallbackReference = default);

public enum WhatsAppOutcome { Blocked, Simulated, Accepted, Rejected, Held }

public sealed record WhatsAppReceipt(
    WhatsAppOutcome Outcome,
    string? ErrorCode = null,
    string? ProviderId = null,
    DateTimeOffset? AcceptedAt = null,
    string? ProviderStatus = null,
    int? ProviderCode = null,
    int? ProviderSubcode = null,
    string? TraceReference = null)
{
    public DateTimeOffset? RetryAfter { get; init; }
}
