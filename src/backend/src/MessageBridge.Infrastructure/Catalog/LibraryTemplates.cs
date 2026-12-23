using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBridge.Application.Templates;
using Microsoft.AspNetCore.DataProtection;

namespace MessageBridge.Infrastructure.Catalog;

public sealed record LibraryButton(string Type, string Label);
public sealed record LibraryItem(string Name, string Category, string Topic, string UseCase, string[] Industries,
    string Header, string Body, string Footer, LibraryButton[] Buttons, Draft? Draft);

public sealed partial class CatalogClient
{
    public async Task<LibraryItem[]> LibraryAsync(string locale, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(locale);
        if (!settings.Locales.Contains(locale))
        {
            throw new CatalogError(400, "Choose a configured language.");
        }
        var language = locale.Replace('-', '_');
        if (settings.Simulation)
        {
            return LibraryTemplates.Examples(locale, keys, settings.Scope);
        }
        var path = $"message_template_library?language={Uri.EscapeDataString(language)}&limit=250";
        var items = new List<LibraryItem>();
        try
        {
            string? cursor = null;
            for (var page = 0; page < 8; page++)
            {
                using var request = Request(HttpMethod.Get, cursor == null ? path : path + "&after=" + Uri.EscapeDataString(cursor));
                var root = await SendAsync(request, token);
                foreach (var row in root.GetProperty("data").EnumerateArray())
                {
                    if (LibraryTemplates.Parse(row, locale, keys, settings.Scope) is { } item)
                    {
                        items.Add(item);
                    }
                }
                if (!root.TryGetProperty("paging", out var paging) || !paging.TryGetProperty("next", out _))
                {
                    return [.. items.DistinctBy(i => (i.Category, i.Name))];
                }
                // Never follow a provider-supplied URL with the catalog bearer token.
                cursor = paging.GetProperty("cursors").GetProperty("after").GetString();
                if (string.IsNullOrWhiteSpace(cursor))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            throw new CatalogError(502, "Meta library unavailable. Retry the lookup.");
        }
        throw new CatalogError(502, "Meta returned an incomplete library. Retry the lookup.");
    }
}

internal static partial class LibraryTemplates
{
    private static string Snapshot(Draft d) =>
        JsonSerializer.Serialize(new
        {
            d.Locale,
            d.Body,
            d.BodyFields,
            // Only provider-defined values belong to the proof. Preserve the original v1 snapshot format.
            Authentication = new
            {
                d.Authentication!.SecurityRecommendation,
                ExpirationMinutes = (int?)null,
                d.Authentication.LibraryTemplateName,
                FixedPurpose = (string?)null,
                CopyButtonText = (string?)null
            }
        });

    internal static bool Verified(Draft d, IDataProtectionProvider? keys, string scope)
    {
        if (d.Authentication?.LibraryTemplateName is null or TemplateSchema.PurposeTemplate)
        {
            return d.LibraryProof == null;
        }
        if (keys == null || d.LibraryProof is not { Length: > 0 and <= 8192 } proof)
        {
            return false;
        }
        try
        {
            return keys.CreateProtector("catalog.library.otp.v1", scope).Unprotect(proof) == Snapshot(d);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static LibraryItem? Parse(JsonElement row, string locale, IDataProtectionProvider keys, string scope)
    {
        var category = Read(row, "category");
        var name = Read(row, "name");
        var body = Read(row, "body");
        if (Read(row, "language") != locale.Replace('-', '_') || category is not ("UTILITY" or "AUTHENTICATION") ||
            string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(body))
        {
            return null;
        }
        var header = Read(row, "header");
        var footer = Read(row, "footer");
        LibraryButton[] buttons = row.TryGetProperty("buttons", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(b => new LibraryButton(Read(b, "type"), Read(b, "text")))] : [];
        var auth = category == "AUTHENTICATION";
        var title = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('_', ' '));
        var draft = new Draft("", title, "", locale, "Text", header, body, footer, false,
            Fields(header, Strings(row, "header_params"), [], null),
            Fields(body, Strings(row, "body_params"), Strings(row, "body_param_types"), auth ? name : null),
            [.. buttons.Where(b => b.Type is "QUICK_REPLY" or "URL").Select((b, i) =>
                new ActionButton(i, b.Type, b.Label, "",
                    b.Type == "URL" ? "demo" : "reply_" + i.ToString(CultureInfo.InvariantCulture), 128))],
            [])
        { Category = category };
        return new(name, category, Read(row, "topic"), Read(row, "usecase"), Strings(row, "industry"),
            TemplateSchema.Preview(header, draft.HeaderFields), TemplateSchema.PreviewBody(draft), footer, buttons,
            auth ? Authentication(draft, name, buttons, keys, scope) : draft);
    }

    private static Draft? Authentication(Draft d, string name, LibraryButton[] buttons, IDataProtectionProvider keys, string scope)
    {
        if (buttons.Length != 0 || d.Header.Length != 0 || d.Footer.Length != 0)
        {
            return null;
        }
        var preset = d with
        {
            Authentication = new(d.Body.Contains("do not share", StringComparison.OrdinalIgnoreCase), null)
            {
                LibraryTemplateName = name
            }
        };
        if (name != TemplateSchema.PurposeTemplate)
        {
            preset = preset with { LibraryProof = keys.CreateProtector("catalog.library.otp.v1", scope).Protect(Snapshot(preset)) };
        }
        var check = preset with { Key = "library", Purpose = "Example" };
        return TemplateSchema.Inspect(check, [], false).Count == 0 ? preset : null;
    }

    private static Variable[] Fields(string text, string[] examples, string[] types, string? auth) =>
        [.. Slots().Matches(text).Select((match, i) =>
        {
            var name = match.Groups[1].Value;
            var example = examples.ElementAtOrDefault(i) ?? "";
            var type = types.ElementAtOrDefault(i);
            if (auth == null)
            {
                return new Variable(name, type == "AMOUNT" ? "Amount" : "Text", Math.Clamp(example.Length, 128, 1024), example);
            }
            if (auth == TemplateSchema.PurposeTemplate)
            {
                return name == "1" ? new Variable(name, "Text", 15, "123456") : new Variable(name, "Text", 60, example);
            }
            return (type, auth) switch
            {
                ("CODE", _) or (_, "temporary_password") => new Variable(name, "Code", 15, "123456"),
                ("NUMBER", "verify_account" or "verify_account_2") => new Variable(name, "NumericCode", 15, "123456"),
                ("NUMBER", "verify_transaction_4") or ("CARD_NUMBER", _) => new Variable(name, "LastFour", 4, "1234"),
                ("NUMBER", _) => new Variable(name, "Number", 12, example),
                ("DATE", _) => new Variable(name, "DateTime", 60, example),
                ("AMOUNT", _) => new Variable(name, "Amount", 30, example),
                ("PHONE_NUMBER", _) => new Variable(name, "Phone", 24, example),
                ("TEXT", _) => new Variable(name, "Text", 60, example),
                _ => new Variable(name, "Unsupported", 0, example)
            };
        })];

    private static string Read(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string[] Strings(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? [.. v.EnumerateArray().Select(s => s.ToString())] : [];

    [GeneratedRegex(@"\{\{(\d+)\}\}")]
    private static partial Regex Slots();

    internal static LibraryItem[] Examples(string locale, IDataProtectionProvider keys, string scope)
    {
        var language = locale.Replace('-', '_');
        object[] rows =
        [
            new { name = "sample_reminder", language, category = "UTILITY", body = "Your service is scheduled for {{1}}.",
                body_params = new[] { "Monday" } },
            new { name = TemplateSchema.PurposeTemplate, language, category = "AUTHENTICATION", body = TemplateSchema.PurposeBody,
                body_params = new[] { "123456", "Vehicle pickup" }, industry = new[] { "FINANCIAL_SERVICES" } }
        ];
        return [.. rows.Select(r => Parse(JsonSerializer.SerializeToElement(r), locale, keys, scope)!)];
    }
}
