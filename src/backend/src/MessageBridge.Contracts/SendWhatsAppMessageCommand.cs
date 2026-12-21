using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf.WellKnownTypes;

namespace MessageBridge.Contracts.V1;

// The generated MapField is getter-only. MassTransit JSON must explicitly restore its entries.
[JsonConverter(typeof(WhatsAppCommandJsonConverter))]
public sealed partial class SendWhatsAppMessageCommand;

public sealed class WhatsAppCommandJsonConverter : JsonConverter<SendWhatsAppMessageCommand>
{
    private sealed record WireMessage(string MessageId, string TenantId, string RecipientPhoneNumber,
        string TemplateName, string TemplateLanguage, Dictionary<string, string>? TemplateParameters,
        string? CorrelationId, Timestamp? RequestedAtUtc);

    public override SendWhatsAppMessageCommand Read(ref Utf8JsonReader reader, System.Type type, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize<WireMessage>(ref reader, options) ?? throw new JsonException();
        var command = new SendWhatsAppMessageCommand
        {
            MessageId = data.MessageId ?? string.Empty,
            TenantId = data.TenantId ?? string.Empty,
            RecipientPhoneNumber = data.RecipientPhoneNumber ?? string.Empty,
            TemplateName = data.TemplateName ?? string.Empty,
            TemplateLanguage = data.TemplateLanguage ?? string.Empty,
            CorrelationId = data.CorrelationId ?? string.Empty,
            RequestedAtUtc = data.RequestedAtUtc
        };
        if (data.TemplateParameters is not null)
        {
            command.TemplateParameters.Add(data.TemplateParameters);
        }

        return command;
    }

    public override void Write(Utf8JsonWriter writer, SendWhatsAppMessageCommand value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(value);
        JsonSerializer.Serialize(writer, new WireMessage(value.MessageId, value.TenantId, value.RecipientPhoneNumber,
            value.TemplateName, value.TemplateLanguage, [with(value.TemplateParameters)], value.CorrelationId,
            value.RequestedAtUtc), options);
    }
}
