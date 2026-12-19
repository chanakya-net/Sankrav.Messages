using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests;

public sealed class DeliveryProjectionTests
{
    [Fact]
    public void Reordered_template_and_quarantine_objects_replay_as_one_event_each()
    {
        var settings = new CatalogSettings { Sender = new() { WabaId = "1", PhoneNumberId = "2" } };
        using var json = JsonDocument.Parse("""
            {"object":"whatsapp_business_account","entry":[{"id":"1","changes":[
              {"field":"message_template_status_update","value":{"message_template_id":1,"message_template_language":"en_US"}},
              {"value":{"message_template_language":"en_US", "message_template_id":1},"field":"message_template_status_update"},
              {"field":"unknown","value":[1,2]}, {"value":[1, 2], "field":"unknown"}]}]}
            """);
        var items = CallbackBatch.Parse(json.RootElement, settings, DateTimeOffset.UtcNow);
        items.Single(x => x.Match == "Refresh").TemplateLocale.ShouldBe("en_US");
        items.Count(x => x.Match == "Quarantined").ShouldBe(1);
    }

    [Fact]
    public void Authentication_covers_exact_bytes_and_rejects_multiple_values()
    {
        var signature = "sha256=" + Convert.ToHexString(HMACSHA256.HashData("test"u8, "{}"u8));
        CallbackBatch.Verify("{}"u8, signature, "test").ShouldBeTrue();
        CallbackBatch.Verify("{ }"u8, signature, "test").ShouldBeFalse();
        CallbackBatch.Verify("{}"u8, signature, "other").ShouldBeFalse();
        CallbackBatch.Verify("{}"u8, signature + "," + signature, "test").ShouldBeFalse();
        CallbackBatch.Verify("{}"u8, "", "test").ShouldBeFalse();
    }

    [Fact]
    public void Conflicts_are_stable_across_order_and_batch_replay()
    {
        var settings = new CatalogSettings { Sender = new() { WabaId = "1", PhoneNumberId = "2" } };
        using var json = JsonDocument.Parse("""
            {"object":"whatsapp_business_account","entry":[{"id":"1","changes":[
              {"field":"messages","value":{"metadata":{"phone_number_id":"2"},"statuses":[
                {"id":"m","status":"sent","timestamp":"10"},
                {"id":"m","status":"failed","timestamp":"12","errors":[{"code":131026}]},
                {"id":"m","status":"delivered","timestamp":"11"},
                {"id":"m","status":"delivered","timestamp":"11"}]}},
              {"field":"message_template_status_update","value":{"message_template_id":123}}]},
              {"id":"3","changes":[{"field":"messages","value":{"metadata":{"phone_number_id":"2"}}}]}]}
            """);
        var batch = CallbackBatch.Parse(json.RootElement, settings, DateTimeOffset.UtcNow);
        batch.Count(i => i.Match == "Quarantined").ShouldBe(1);
        batch.Single(i => i.Match == "Refresh").ProviderId.ShouldBe("123");
        var facts = batch.Where(i => i.Match == "Waiting").ToArray();
        facts.Length.ShouldBe(3);
        DeliveryProjection.Reduce("Held", facts).ShouldBe(("Delivered", true, "ConflictingEvidence"));
        DeliveryProjection.Reduce("Accepted", facts.Reverse().ToArray()).ShouldBe(("Delivered", true, "ConflictingEvidence"));
        DeliveryProjection.Reduce("Accepted", facts[..2]).ShouldBe(("Failed", false, "131026"));
        facts[2].Kind = "read";
        DeliveryProjection.Reduce("Accepted", facts).State.ShouldBe("Read");
        DeliveryProjection.Reduce("Held", []).State.ShouldBe("Unknown");
    }
}
