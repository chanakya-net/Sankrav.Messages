using System.Text.Json;
using MessageBridge.Application.Templates;

namespace MessageBridge.Infrastructure.Catalog;

public static class ProviderSchema
{
    public static object Create(Revision r, string? handle)
    {
        ArgumentNullException.ThrowIfNull(r);
        var d = r.Draft;
        if (d.Category == "AUTHENTICATION")
        {
            return AuthenticationTemplate.Create(r.ProviderName, d);
        }
        var components = new List<object>();
        if (d.HeaderType is "DOCUMENT" or "IMAGE")
        {
            ArgumentException.ThrowIfNullOrEmpty(handle);
            components.Add(new { type = "HEADER", format = d.HeaderType, example = new { header_handle = new[] { handle } } });
        }
        else if (d.HeaderType == "TEXT")
        {
            components.Add(Text("HEADER", d.Header, d.HeaderFields, d.Named));
        }
        components.Add(Text("BODY", d.Body, d.BodyFields, d.Named));
        if (!string.IsNullOrWhiteSpace(d.Footer))
        {
            components.Add(new { type = "FOOTER", text = d.Footer });
        }
        if (d.Buttons.Length > 0)
        {
            components.Add(new
            {
                type = "BUTTONS",
                buttons = d.Buttons.Select<ActionButton, object>(b => b.Type == "URL"
                    ? new { type = b.Type, text = b.Label, url = b.Prefix + "{{1}}", example = new[] { b.Prefix + b.Example } }
                    : new { type = b.Type, text = b.Label })
            });
        }
        return new
        {
            name = r.ProviderName,
            language = d.ProviderLocale,
            category = d.Category,
            parameter_format = d.Named ? "NAMED" : "POSITIONAL",
            components
        };
    }

    private static Dictionary<string, object> Text(string type, string text, Variable[] fields, bool named)
    {
        var component = new Dictionary<string, object> { ["type"] = type, ["text"] = text };
        var header = type == "HEADER";
        if (header)
        {
            component["format"] = "TEXT";
        }
        if (fields.Length > 0)
        {
            var samples = fields.Select(f => f.Example).ToArray();
            var key = header ? "header_text" : "body_text";
            component["example"] = named
                ? NamedExamples(key, fields)
                : new Dictionary<string, object> { [key] = header ? samples : new[] { samples } };
        }
        return component;
    }

    private static Dictionary<string, object> NamedExamples(string key, Variable[] fields) => new()
    {
        [key + "_named_params"] = fields.Select(f => new { param_name = f.Name, example = f.Example })
    };

    internal static bool Matches(Revision r, ProviderTemplate observed)
    {
        if (r.Draft.Category != observed.Category)
        {
            return false;
        }
        if (observed.Category == "AUTHENTICATION")
        {
            return AuthenticationTemplate.Matches(observed, r.Draft);
        }
        var expected = JsonSerializer.SerializeToElement(Create(r, "synthetic")).GetProperty("components");
        return observed.Components.ValueKind == JsonValueKind.Array &&
            observed.Format == (r.Draft.Named ? "NAMED" : "POSITIONAL") && Same(expected, observed.Components);
    }

    private static bool Same(JsonElement expected, JsonElement actual)
    {
        if (actual.ValueKind != JsonValueKind.Array || expected.GetArrayLength() != actual.GetArrayLength())
        {
            return false;
        }
        for (var i = 0; i < expected.GetArrayLength(); i++)
        {
            var x = expected[i];
            var y = actual[i];
            if (!Equal(x, y, "type") || !Equal(x, y, "text") || !Equal(x, y, "format") || !Equal(x, y, "url") ||
                (x.TryGetProperty("buttons", out var buttons) &&
                    (!y.TryGetProperty("buttons", out var list) || !Same(buttons, list))))
            {
                return false;
            }
        }
        return true;
    }

    private static bool Equal(JsonElement x, JsonElement y, string key) =>
        x.TryGetProperty(key, out var a) ? y.TryGetProperty(key, out var b) && a.GetString() == b.GetString()
            : !y.TryGetProperty(key, out _);
}

public sealed record ProviderTemplate(string Id, string Name, string Language, string Status, string Category,
    string Format, JsonElement Components, string? Reason, int? DeliverySeconds = null);
