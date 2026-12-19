using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests;

public sealed class CallbackInputTests
{
    private static CatalogSettings Settings => new() { Sender = new() { WabaId = "1", PhoneNumberId = "2" } };

    [Fact]
    public void Unusable_individual_statuses_do_not_discard_the_valid_neighbor()
    {
        var reference = Guid.NewGuid();
        var statuses = new List<object>
        {
            new { status = "read", id = "valid", timestamp = "1", biz_opaque_callback_data = reference.ToString("N") },
            new { status = "read", timestamp = "1" },
            new { status = "read", id = "", timestamp = "1" },
            new { status = "read", id = new string('x', 513), timestamp = "1" },
            new { status = "deleted", id = "m", timestamp = "1" },
            new { status = "sent", id = "m", timestamp = "x" },
            new { status = "sent", id = "m", timestamp = "0" },
            new { status = "sent", id = "m", timestamp = "253402300800" },
            new { status = "sent", id = "m", timestamp = "1", biz_opaque_callback_data = "not-an-id" },
            new { status = "sent", id = "m", timestamp = "1", biz_opaque_callback_data = Guid.Empty }
        };
        var change = new { field = "messages", value = new { metadata = new { phone_number_id = "2" }, statuses } };
        var root = new { @object = "whatsapp_business_account", entry = new[] { new { id = "1", changes = new[] { change } } } };
        var facts = CallbackBatch.Parse(JsonSerializer.SerializeToElement(root), Settings, DateTimeOffset.UtcNow);
        facts.Single(i => i.Match == "Waiting").Reference.ShouldBe(reference);
        facts.Count(i => i.Match == "Quarantined").ShouldBe(statuses.Count - 1);
    }

    [Theory]
    [InlineData("""{"entry":[{}]}""")]
    [InlineData("""{"object":"wrong","entry":[{"id":"1","changes":[{}]}]}""")]
    [InlineData("""{"object":"whatsapp_business_account","entry":[{"id":"1","changes":[{"field":"template_category_update"}]}]}""")]
    public void Unsupported_change_is_sanitized(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var item = CallbackBatch.Parse(doc.RootElement, Settings, DateTimeOffset.UtcNow).Single();
        item.Match.ShouldBe("Quarantined");
        item.ProviderId.ShouldBeNull();
    }

    [Fact]
    public void Reject_envelope_without_entries()
    {
        using var doc = JsonDocument.Parse("{}");
        Should.Throw<JsonException>(() => CallbackBatch.Parse(doc.RootElement, Settings, DateTimeOffset.UtcNow));
    }
}
