using Google.Protobuf.WellKnownTypes;
using MessageBridge.Contracts.V2;
using Shouldly;

namespace MessageBridge.Contracts.Tests;

public sealed class UtilityWireTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static SendUtilityCommand Command() => new()
    {
        ApplicationId = "garage",
        MessageId = "message",
        CorrelationId = "trace",
        TenantId = "tenant",
        TransactionRef = "order",
        ConsentRef = "yes",
        TemplateId = "service_update",
        LanguageCode = "en-GB",
        PhoneNumber = "+12025550123",
        RequestedAtUtc = Timestamp.FromDateTimeOffset(Now),
        ExpiresAtUtc = Timestamp.FromDateTimeOffset(Now.AddHours(1))
    };

    [Fact]
    public void Invalid_identity_deadline_or_fields_never_cross_wire_boundary()
    {
        Action<SendUtilityCommand>[] invalid =
        [
            x => x.ApplicationId = "Not Safe", x => x.TenantId = "", x => x.MessageId = "", x => x.CorrelationId = "",
            x => x.TransactionRef = "", x => x.ConsentRef = "", x => x.TemplateId = "", x => x.LanguageCode = "",
            x => x.PhoneNumber = "123", x => x.TemplateRevision = 0, x => x.RequestedAtUtc = null, x => x.ExpiresAtUtc = null,
            x => x.RequestedAtUtc.Seconds += 400, x => x.ExpiresAtUtc.Seconds = 1, x => x.ExpiresAtUtc.Seconds += 86400,
            x => x.ExpiresAtUtc.Nanos = -1, x => x.RequestedAtUtc.Seconds = x.ExpiresAtUtc.Seconds,
            x => x.HeaderParameters.Add(new ComponentValue { Name = "bad!" }),
            x => x.HeaderParameters.Add(new ComponentValue { Name = "name", Value = "" }),
            x => x.BodyParameters.Add(new ComponentValue { Name = "x", Value = new string('z', 2048) }),
            x => x.BodyParameters.Add(new ComponentValue { Name = "x", Value = new string('z', 65536) }),
            x => x.BodyParameters.Add(new ComponentValue { Name = "x", Value = "bad\ntext" }),
            x => x.BodyParameters.Add(new ComponentValue { Name = "x", Value = "https://host" }),
            x => x.Buttons.Add(new ButtonValue()), x => x.Buttons.Add(new ButtonValue { Index = -1 }),
            x => x.Buttons.Add(new ButtonValue { Index = 10 }), x => x.Buttons.Add(new ButtonValue { Index = 0, Type = "OTHER" }),
            x => x.Buttons.Add(new ButtonValue { Index = 0, Type = "URL" })
        ];
        foreach (var mutation in invalid)
        {
            var c = Command();
            mutation(c);
            UtilityWire.Valid(c, Now).ShouldBeFalse();
        }
        var command = Command();
        command.TemplateRevision = 1;
        command.Buttons.Add(new ButtonValue { Index = 0, Type = "QUICK_REPLY", Value = "ack" });
        UtilityWire.Valid(command, Now).ShouldBeTrue();
        command.Buttons.Add(command.Buttons[0].Clone());
        UtilityWire.Valid(command, Now).ShouldBeFalse();
        UtilityWire.ValidId(null).ShouldBeFalse();
        UtilityWire.ValidApp(null).ShouldBeFalse();
    }

    [Fact]
    public void Document_forms_are_exclusive()
    {
        Document[] invalid =
        [
            new(), new() { DeliveryMode = "other" }, new() { ObjectRef = "id", Url = "https://bad" },
            new() { ObjectRef = "id", Filename = "../unsafe" }, new() { DeliveryMode = "SecureLink", ObjectRef = "id" },
            new() { DeliveryMode = "SecureLink", Filename = "file" }, new() { DeliveryMode = "SecureLink", Url = new string('x', 2049) },
            new() { DeliveryMode = "SecureLink", Url = "https://user@site" },
            new() { DeliveryMode = "SecureLink", Url = "https://example.blob.core.windows.net/invoice" },
            new() { DeliveryMode = "SecureLink", Url = "https://site/?sig=token" }
        ];
        var c = Command();
        foreach (var doc in invalid)
        {
            c.Document = doc;
            UtilityWire.Valid(c, Now).ShouldBeFalse();
        }
        c.Document = new Document { DeliveryMode = "Image", ObjectRef = "logo", Filename = "logo.png" };
        UtilityWire.Valid(c, Now).ShouldBeTrue();
    }
}
