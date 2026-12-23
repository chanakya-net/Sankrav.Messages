using Microsoft.Extensions.Options;

namespace MessageBridge.Publisher.Internal;

internal sealed class MessageBridgePublisherOptionsValidator : IValidateOptions<MessageBridgePublisherOptions>
{
    public ValidateOptionsResult Validate(string? name, MessageBridgePublisherOptions options)
    {
        if (options.ApplicationOnly)
        {
            if (options.DefaultTenantId.Length > 0 || options.AllowedTenantIds.Count != 0 ||
                !Contracts.V2.UtilityWire.ValidApp(options.UtilityApplication) ||
                string.IsNullOrWhiteSpace(options.UtilityConnectionVariable) || string.IsNullOrWhiteSpace(options.UtilityKeyVariable))
            {
                return ValidateOptionsResult.Fail("Use a dedicated application route without tenant settings.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.DefaultTenantId))
        {
            return ValidateOptionsResult.Fail("DefaultTenantId cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(options.ExchangeName)
            || string.IsNullOrWhiteSpace(options.WhatsAppRoutingKey)
            || string.IsNullOrWhiteSpace(options.EmailRoutingKey))
        {
            return ValidateOptionsResult.Fail("Exchange and routing keys are required.");
        }

        var hasEmptyTenant = options.AllowedTenantIds.Any(t => string.IsNullOrWhiteSpace(t));
        return hasEmptyTenant
            ? ValidateOptionsResult.Fail("AllowedTenantIds cannot contain empty values.")
            : ValidateOptionsResult.Success;
    }
}
