using System.Text.Json;
using MessageBridge.Contracts.V1;
using Shouldly;

namespace MessageBridge.Contracts.Tests;

public sealed class WhatsAppJsonTests
{
    [Fact]
    public void Json_round_trip_preserves_map_and_legacy_defaults()
    {
        var legacy = JsonSerializer.Deserialize<SendWhatsAppMessageCommand>("{}")!;
        legacy.TemplateParameters.ShouldBeEmpty();
        legacy.MessageId.ShouldBeEmpty();
        var command = new SendWhatsAppMessageCommand
        {
            MessageId = "id",
            TenantId = "tenant",
            TemplateName = "invoice",
            TemplateLanguage = "en-US",
            RecipientPhoneNumber = "+15555555555",
            CorrelationId = "correlation",
            TemplateParameters = { ["body"] = "order", ["amount"] = "42" },
            RequestedAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow)
        };
        var json = JsonSerializer.Serialize(command, JsonSerializerOptions.Web);
        JsonSerializer.Deserialize<SendWhatsAppMessageCommand>(json, JsonSerializerOptions.Web).ShouldBe(command);
    }
}
