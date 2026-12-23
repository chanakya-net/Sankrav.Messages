using System.Globalization;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;

namespace MessageBridge.Infrastructure.Delivery;

public static class Components
{
    internal static bool MatchesRequest(SendUtilityCommand c, Revision revision)
    {
        if (UtilityWire.Category(c) != revision.Category)
        {
            return false;
        }
        if (revision.Category != "AUTHENTICATION")
        {
            return true;
        }
        var maximum = TimeSpan.FromMinutes(revision.Draft.Authentication?.ExpirationMinutes ?? 90);
        return c.ExpiresAtUtc.ToDateTimeOffset() - c.RequestedAtUtc.ToDateTimeOffset() <= maximum;
    }

    public static Inputs Map(SendUtilityCommand c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new Inputs(
            [.. c.HeaderParameters.Select(f => new FieldValue(f.Name, f.Value))],
            [.. c.BodyParameters.Select(f => new FieldValue(f.Name, f.Value))],
            [.. c.Buttons.Select(b => new ButtonInput(b.Index, b.Type, b.Value))],
            c.Document is { HasUrl: true } d ? d.Url : null);
    }

    public static object Build(Revision revision, Inputs values, string? media, string? filename)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(values);
        var schema = revision.Draft;
        var components = new List<object>();
        if (schema.Variant is "Attachment" or "Image")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(media);
            object parameter = schema.Variant == "Image" ? new { type = "image", image = new { id = media } } :
                new { type = "document", document = new { id = media, filename } };
            components.Add(new { type = "header", parameters = new[] { parameter } });
        }
        AddText("header", values.Header);
        AddText("body", schema.Authentication?.FixedPurpose is { } purpose
            ? [.. values.Body, new("2", purpose)] : values.Body);
        if (schema.Category == "AUTHENTICATION")
        {
            // Library codes can appear after other body fields. Never copy a purpose or reference into the button.
            var codeIndex = schema.Authentication?.LibraryTemplateName is null or TemplateSchema.PurposeTemplate
                ? 0 : Array.FindIndex(schema.BodyFields, f => f.Type is "Code" or "NumericCode");
            components.Add(new
            {
                type = "button",
                sub_type = "url",
                index = "0",
                parameters = new[] { new { type = "text", text = values.Body[codeIndex].Value } }
            });
        }
        foreach (var b in schema.Buttons)
        {
            var value = b.Type == "URL" && values.Url != null
                ? values.Url[b.Prefix.Length..] : values.Buttons.Single(x => x.Index == b.Index).Value;
            object parameter = b.Type == "URL" ? new { type = "text", text = value } : new { type = "payload", payload = value };
            components.Add(new
            {
                type = "button",
                sub_type = b.Type.ToLowerInvariant(),
                index = b.Index.ToString(CultureInfo.InvariantCulture),
                parameters = new[] { parameter }
            });
        }
        var name = revision.ProviderName;
        var language = new { code = schema.ProviderLocale };
        return components.Count == 0 ? new { name, language } : new { name, language, components };

        void AddText(string type, FieldValue[] fields)
        {
            if (fields.Length != 0)
            {
                var parameters = fields.Select<FieldValue, object>(v => schema.Named
                    ? new { type = "text", parameter_name = v.Name, text = v.Value }
                    : new { type = "text", text = v.Value });
                components.Add(new { type, parameters });
            }
        }
    }
}
