using System.Text.Json;
using Sankrav.Identity.Contracts;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class IdentityEventSchemaTests
{
    [Theory]
    [InlineData("AccountEnabled", "revision")]
    [InlineData("AccountClosed", "revision")]
    [InlineData("AccountDisabled", "revision")]
    [InlineData("SecurityRevisionChanged", "revision")]
    [InlineData("ContactChanged", "contactVersion")]
    [InlineData("VerificationWithdrawn", "contactVersion")]
    [InlineData("ProfileChanged", "profileVersion")]
    public void Revision_payload_is_positive_typed_and_has_no_extra_fields(string type, string field)
    {
        var good = Event(type, "{\"" + field + "\":1}");
        IdentityEventFacts.Parse(good)!.Version.ShouldBe(1);
        foreach (var value in new[] { "0", "-1", "1.1", "9223372036854775808", "null", "\"1\"", "true", "{}", "1,\"other\":2" })
        {
            IdentityEventFacts.Parse(Event(type, "{\"" + field + "\":" + value + "}")).ShouldBeNull();
        }
        IdentityEventFacts.Parse(Event(type, "{\"wrong\":1}")).ShouldBeNull();
    }

    [Theory]
    [InlineData("SessionRevoked", "sid")]
    [InlineData("DeletionReviewRequested", "caseId")]
    public void Session_and_review_references_require_a_single_bounded_string(string type, string key)
    {
        foreach (var value in new object?[] { "", " ", new string('a', 129), 12, true, null })
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?> { [key] = value });
            IdentityEventFacts.Parse(Event(type, payload)).ShouldBeNull();
        }
        var item = Event(type, "{\"" + key + "\":\"opaque\"}");
        var parsed = IdentityEventFacts.Parse(item);
        parsed!.Reference.ShouldBe("opaque");
        IdentityEventFacts.Parse(item with { Type = "unsupported" }).ShouldBeNull();
        IdentityEventFacts.Parse(item with { Id = "bad" }).ShouldBeNull();
        IdentityEventFacts.Parse(item with { Id = Guid.Empty.ToString() }).ShouldBeNull();
        IdentityEventFacts.Parse(item with { Position = 0 }).ShouldBeNull();
        IdentityEventFacts.Parse(item with { Sub = "" }).ShouldBeNull();
        IdentityEventFacts.Parse(item with { Sub = new string('a', 129) }).ShouldBeNull();
        IdentityEventFacts.Parse(item with { PayloadVersion = 2 }).ShouldBeNull();
        IdentityEventFacts.Parse(item with { Payload = default }).ShouldBeNull();
    }

    private static LifecycleEvent Event(string type, string json) =>
        new(Guid.NewGuid().ToString(), 4, 1000, "synthetic", type, 1, JsonSerializer.Deserialize<JsonElement>(json));
}
