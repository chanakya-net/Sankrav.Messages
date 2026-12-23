using System.ComponentModel.DataAnnotations;

namespace MessageBridge.Publisher;

public sealed class MessageBridgePublisherOptions
{
    [RegularExpression("^[a-z0-9_-]*$")]
    public string EnvironmentPrefix { get; set; } = string.Empty;

    public string UtilityApplication { get; set; } = "";
    public string UtilityConnectionVariable { get; set; } = "";
    public string UtilityKeyVariable { get; set; } = "";

    public bool ApplicationOnly { get; set; }
    public string DefaultTenantId { get; set; } = string.Empty;

    public IReadOnlyCollection<string> AllowedTenantIds { get; set; } = Array.Empty<string>();

    [Required]
    public string ExchangeName { get; set; } = "messagebridge.commands";

    [Required]
    public string WhatsAppRoutingKey { get; set; } = "whatsapp.send";

    [Required]
    public string EmailRoutingKey { get; set; } = "email.confirmation";
}
