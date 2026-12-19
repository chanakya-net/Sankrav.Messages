using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

public static class CallbackBatch
{
    public static bool Verify(ReadOnlySpan<byte> bytes, string signature, string secret)
    {
        Span<byte> supplied = stackalloc byte[32];
        return !string.IsNullOrEmpty(secret) && signature is { Length: 71 } && signature.StartsWith("sha256=", StringComparison.Ordinal)
            && Convert.FromHexString(signature.AsSpan(7), supplied, out _, out var count) == System.Buffers.OperationStatus.Done
            && count == 32 && CryptographicOperations.FixedTimeEquals(supplied, HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bytes));
    }

    public static async Task StoreAsync(MessageBridgeDbContext db, IReadOnlyList<DeliveryItem> items, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(items);
        var data = JsonSerializer.Serialize(items);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO delivery_inbox ("Id","Scope","Sender","ProviderId","Reference","Kind","Code","ProviderTime",
                "Received","Match","Due","Alerted","TemplateLocale","Billable")
            SELECT "Id","Scope","Sender","ProviderId","Reference","Kind","Code","ProviderTime",
                "Received","Match","Due",false,"TemplateLocale","Billable"
            FROM jsonb_populate_recordset(NULL::delivery_inbox, {data}::jsonb)
            ORDER BY "Id" ON CONFLICT ("Id") DO NOTHING
            """, token);
    }

    public static async Task StoreVerifiedAsync(MessageBridgeDbContext db, CatalogSettings settings,
        JsonElement root, DeliveryItem[] items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.Rules.Enabled || Text(root, "object") != "whatsapp_business_account")
        {
            await StoreAsync(db, items, ct);
            return;
        }
        var contacts = new Governance.ContactPolicy(db, settings);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var changes = Children(root, "entry").Where(e => Text(e, "id") == settings.Sender.WabaId)
            .SelectMany(e => Children(e, "changes")).Where(c => Text(c, "field") == "messages")
            .Select(c => Field(c, "value")).Where(v => Text(Field(v, "metadata"), "phone_number_id") == settings.Sender.PhoneNumberId);
        foreach (var message in changes.SelectMany(v => Children(v, "messages"))
            .OrderBy(m => Text(m, "from"), StringComparer.Ordinal))
        {
            var phone = "+" + Text(message, "from");
            if (Text(message, "id") is { Length: > 0 and <= 512 } id && Governance.ContactPolicy.Phone(phone))
            {
                var button = Text(Field(message, "button"), "payload") ??
                    Text(Field(Field(message, "interactive"), "button_reply"), "id");
                await contacts.InboundAsync(id, phone, Text(Field(message, "text"), "body"), button);
            }
        }
        await StoreAsync(db, items, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public static DeliveryItem[] Parse(JsonElement root, CatalogSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var items = new List<DeliveryItem>();
        foreach (var entry in Children(root, "entry"))
        {
            var known = Text(root, "object") == "whatsapp_business_account" && Text(entry, "id") == settings.Sender.WabaId;
            var changes = Children(entry, "changes");
            if (changes.Length == 0)
            {
                items.Add(Quarantine(entry, settings.Scope, now));
            }
            foreach (var change in changes)
            {
                items.AddRange(ParseChange(change, settings, now, known));
            }
        }
        return items.Count == 0 ? throw new JsonException() : items.DistinctBy(i => i.Id).ToArray();
    }

    private static IEnumerable<DeliveryItem> ParseChange(JsonElement change, CatalogSettings settings, DateTimeOffset now, bool known)
    {
        var value = Field(change, "value");
        var field = Text(change, "field");
        var scope = settings.Scope;
        var sender = Text(Field(value, "metadata"), "phone_number_id");
        var statuses = Children(value, "statuses");
        var template = Field(value, "message_template_id");
        if (known && field is "message_template_status_update" or "template_category_update" &&
            template.ValueKind is JsonValueKind.String or JsonValueKind.Number &&
            long.TryParse(template.ToString(), CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            yield return new DeliveryItem
            {
                Id = Fingerprint(scope, Canonical(change)),
                Scope = scope,
                ProviderId = template.ToString(),
                TemplateLocale = Text(value, "message_template_language"),
                Kind = "Template",
                Received = now,
                Due = now,
                Match = "Refresh"
            };
            yield break;
        }
        if (known && field == "messages" && sender == settings.Sender.PhoneNumberId && settings.Rules.Enabled &&
            Children(value, "messages").Length > 0)
        {
            foreach (var message in Children(value, "messages"))
            {
                if (Text(message, "id") is not { Length: > 0 and <= 512 } inbound ||
                    !Governance.ContactPolicy.Phone("+" + Text(message, "from")))
                {
                    yield return Quarantine(message, scope, now);
                    continue;
                }
                yield return new DeliveryItem
                {
                    Id = Fingerprint(scope, sender, "contact", inbound),
                    Kind = "Contact",
                    Scope = scope,
                    Sender = sender,
                    Received = now,
                    Due = now,
                    Match = "Recorded"
                };
            }
            if (statuses.Length == 0)
            {
                yield break;
            }
        }
        if (!known || field != "messages" || sender != settings.Sender.PhoneNumberId || statuses.Length == 0)
        {
            yield return Quarantine(change, scope, now);
            yield break;
        }
        foreach (var status in statuses)
        {
            var errors = Children(status, "errors");
            foreach (var error in errors.Length == 0 ? new JsonElement[] { default } : errors)
            {
                yield return ParseStatus(status, error, scope, sender, now);
            }
        }
    }

    private static DeliveryItem ParseStatus(JsonElement status, JsonElement error, string scope, string sender, DateTimeOffset now)
    {
        var id = Text(status, "id");
        var kind = Text(status, "status");
        var opaque = Field(status, "biz_opaque_callback_data");
        var reference = Guid.TryParse(opaque.ToString(), out var parsed) ? parsed : (Guid?)null;
        if (id is not { Length: > 0 and <= 512 } || kind is not ("sent" or "read" or "delivered" or "failed") ||
            (opaque.ValueKind != JsonValueKind.Undefined && (reference == null || reference == Guid.Empty)) ||
            !long.TryParse(Text(status, "timestamp"), NumberStyles.None, CultureInfo.InvariantCulture, out var time) ||
            time is <= 0 or > 253402300799)
        {
            return Quarantine(status, scope, now);
        }
        var charge = Field(Field(status, "pricing"), "billable");
        bool? billable = charge.ValueKind is JsonValueKind.True or JsonValueKind.False ? charge.GetBoolean() : null;
        var code = Field(error, "code");
        int? number = code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var n) ? n : null;
        return new DeliveryItem
        {
            Id = billable.HasValue ? Fingerprint(scope, sender, id, kind, time, number, reference, billable)
                : Fingerprint(scope, sender, id, kind, time, number, reference),
            Billable = billable,
            Scope = scope,
            Sender = sender,
            ProviderId = id,
            Kind = kind,
            ProviderTime = DateTimeOffset.FromUnixTimeSeconds(time),
            Received = now,
            Due = now,
            Code = number,
            Reference = reference
        };
    }

    private static DeliveryItem Quarantine(JsonElement value, string scope, DateTimeOffset now) => new()
    {
        Id = Fingerprint(scope, "unsupported", Canonical(value)),
        Kind = "Unsupported",
        Scope = scope,
        Received = now,
        Due = now,
        Match = "Quarantined"
    };

    private static object? Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal)
            .Select(x => new { x.Name, Value = Canonical(x.Value) }).ToArray(),
        JsonValueKind.Array => value.EnumerateArray().Select(Canonical).ToArray(),
        _ => value
    };

    private static string Fingerprint(params object?[] values) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static JsonElement[] Children(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];
}
