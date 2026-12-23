using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBridge.Application.Templates;

namespace MessageBridge.Infrastructure.Catalog;

public static partial class AuthenticationTemplate
{
    internal static object Create(string name, Draft draft)
    {
        var options = draft.Authentication ?? throw new InvalidOperationException("Missing authentication settings.");
        var payload = new Dictionary<string, object>
        {
            ["name"] = name,
            ["language"] = draft.ProviderLocale,
            ["category"] = "AUTHENTICATION"
        };
        if (options.DeliverySeconds is int seconds)
        {
            payload["message_send_ttl_seconds"] = seconds;
        }
        var button = Button(options);
        if (options.LibraryTemplateName != null)
        {
            payload["library_template_name"] = options.LibraryTemplateName;
            payload["library_template_button_inputs"] = new[] { button };
            if (options.ExpirationMinutes is int expiry)
            {
                payload["library_template_body_inputs"] = new { code_expiration_minutes = expiry };
            }
            return payload;
        }
        var components = new List<object>
        {
            new { type = "BODY", add_security_recommendation = options.SecurityRecommendation }
        };
        if (options.ExpirationMinutes is int minutes)
        {
            components.Add(new { type = "FOOTER", code_expiration_minutes = minutes });
        }
        components.Add(new { type = "BUTTONS", buttons = new[] { button } });
        payload["components"] = components;
        return payload;
    }

    internal static Dictionary<string, object> Button(AuthenticationOptions options)
    {
        var button = new Dictionary<string, object> { ["type"] = "OTP", ["otp_type"] = options.OtpType };
        if (options.OtpType is "ONE_TAP" or "ZERO_TAP")
        {
            button["supported_apps"] = options.SupportedApps.Select(app =>
                new { package_name = app.PackageName, signature_hash = app.SignatureHash });
            if (options.OtpType == "ZERO_TAP")
            {
                button["zero_tap_terms_accepted"] = options.ZeroTapTermsAccepted;
            }
            if (options.AutofillText is { Length: > 0 } label)
            {
                button["autofill_text"] = label.Trim();
            }
        }
        if (options.CopyButtonText is { Length: > 0 } text)
        {
            button["text"] = text.Trim();
        }
        return button;
    }

    internal static bool Matches(ProviderTemplate observed, Draft draft)
    {
        var expected = draft.Authentication;
        var actual = ReadParts(observed.Components, expected?.LibraryTemplateName == null ? null : draft.Body);
        return observed.Format == "POSITIONAL" && actual != null && expected != null &&
            actual.OtpType == expected.OtpType && actual.ExpirationMinutes == expected.ExpirationMinutes &&
            (expected.DeliverySeconds == null || observed.DeliverySeconds == expected.DeliverySeconds) &&
            (expected.LibraryTemplateName != null || actual.SecurityRecommendation == expected.SecurityRecommendation) &&
            actual.SupportedApps.Length == expected.SupportedApps.Length &&
            actual.SupportedApps.ToHashSet().SetEquals(expected.SupportedApps) &&
            (string.IsNullOrEmpty(expected.AutofillText) || actual.AutofillText == expected.AutofillText.Trim()) &&
            (string.IsNullOrEmpty(expected.CopyButtonText) || actual.CopyButtonText == expected.CopyButtonText.Trim());
    }

    public static AuthenticationOptions? Read(JsonElement parts)
    {
        if (parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() > 0 && Field(parts[0], "text") == TemplateSchema.PurposeBody)
        {
            var purpose = ReadParts(parts, TemplateSchema.PurposeBody);
            return purpose == null ? null : purpose with
            {
                LibraryTemplateName = TemplateSchema.PurposeTemplate,
                CopyButtonText = null,
                AutofillText = null
            };
        }
        return ReadParts(parts, null);
    }

    // Inventory can contain either the OTP definition or a WhatsApp-generated URL button.
    private static AuthenticationOptions? ReadParts(JsonElement parts, string? libraryBody)
    {
        if (parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() is not (2 or 3) ||
            Field(parts[0], "type") != "BODY")
        {
            return null;
        }
        var last = parts[parts.GetArrayLength() - 1];
        if (Field(last, "type") != "BUTTONS" || !last.TryGetProperty("buttons", out var buttons) ||
            buttons.ValueKind != JsonValueKind.Array || buttons.GetArrayLength() != 1)
        {
            return null;
        }
        var button = buttons[0];
        var body = parts[0];
        var rendered = Field(body, "text");
        var url = Field(button, "url");
        var kind = Field(button, "type") switch
        {
            "OTP" => Field(button, "otp_type"),
            "URL" when CopyUrl().IsMatch(url) => "COPY_CODE",
            _ => ""
        };
        if (kind is not ("COPY_CODE" or "ONE_TAP" or "ZERO_TAP") ||
            (libraryBody != null ? rendered != libraryBody : (rendered.Length != 0 || Field(button, "type") == "URL") &&
                (!rendered.Contains("{{1}}", StringComparison.Ordinal) ||
                 rendered.Replace("{{1}}", "", StringComparison.Ordinal).Contains('{'))))
        {
            return null;
        }
        var security = body.TryGetProperty("add_security_recommendation", out var flag)
            ? flag.ValueKind == JsonValueKind.True : rendered.Contains("do not share", StringComparison.OrdinalIgnoreCase);
        var minutes = Expiry(parts);
        var urlMinutes = UrlExpiry().Match(url);
        if (minutes is < 1 or > 90 || urlMinutes.Success && urlMinutes.Groups[1].Value != minutes?.ToString(CultureInfo.InvariantCulture))
        {
            return null;
        }
        AndroidApp[] apps = button.TryGetProperty("supported_apps", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(a => new AndroidApp(Field(a, "package_name"), Field(a, "signature_hash")))] : [];
        if (kind == "COPY_CODE" ? apps.Length != 0 : apps.Length is < 1 or > 5)
        {
            return null;
        }
        return new(security, minutes)
        {
            OtpType = kind,
            SupportedApps = apps,
            CopyButtonText = Field(button, "text") is { Length: > 0 } label ? label : null,
            AutofillText = Field(button, "autofill_text") is { Length: > 0 } autofill ? autofill : null
        };
    }

    private static int? Expiry(JsonElement parts)
    {
        if (parts.GetArrayLength() == 2)
        {
            return null;
        }
        var footer = parts[1];
        if (Field(footer, "type") != "FOOTER")
        {
            return -1;
        }
        if (footer.TryGetProperty("code_expiration_minutes", out var value))
        {
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : -1;
        }
        var match = Minutes().Match(Field(footer, "text"));
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
    }

    private static string Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    [GeneratedRegex(@"\Ahttps://www\.whatsapp\.com/otp/code/\?otp_type=COPY_CODE&(?:code_expiration_minutes=\d{1,2}&)?code=otp\{\{1\}\}\z")]
    private static partial Regex CopyUrl();

    [GeneratedRegex(@"&code_expiration_minutes=(\d{1,2})&")]
    private static partial Regex UrlExpiry();

    [GeneratedRegex(@"\b([0-9]{1,2}) minutes?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Minutes();
}
