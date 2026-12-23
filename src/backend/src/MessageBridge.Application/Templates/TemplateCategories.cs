using System.Text.RegularExpressions;

namespace MessageBridge.Application.Templates;

public sealed record AndroidApp(string PackageName, string SignatureHash);

public sealed record AuthenticationOptions(bool SecurityRecommendation, int? ExpirationMinutes)
{
    public string? LibraryTemplateName { get; init; }
    public string? FixedPurpose { get; init; }
    public string? CopyButtonText { get; init; }
    public string OtpType { get; init; } = "COPY_CODE";
    public AndroidApp[] SupportedApps { get; init; } = [];
    public bool ZeroTapTermsAccepted { get; init; }
    public string? AutofillText { get; init; }
    public int? DeliverySeconds { get; init; }
}

public static partial class TemplateSchema
{
    public const string PurposeTemplate = "verify_otp_usecase";
    public const string PurposeBody = "OTP Code: {{1}}. This is your OTP code for {{2}}. For your security, do not share this code.";

    private static bool FixedAuthentication(Draft d)
    {
        if (d.Variant != "Text" || d.Named || d.Header != "" || d.Footer != "" || d.HeaderFields.Length != 0 ||
            d.Buttons.Length != 0)
        {
            return false;
        }
        if (d.Authentication is { LibraryTemplateName: not null and not PurposeTemplate })
        {
            return LibraryShape(d);
        }
        if (d.LibraryProof != null || d.BodyFields is not [{ Name: "1", Type: "Text", Limit: 15 }, ..])
        {
            return false;
        }
        return d.Authentication switch
        {
            { LibraryTemplateName: null, FixedPurpose: null } => d.Body == "{{1}}" && d.BodyFields.Length == 1,
            {
                LibraryTemplateName: PurposeTemplate, SecurityRecommendation: true,
                CopyButtonText: null
            } options =>
                d.Locale is "en-US" or "en-GB" && d.Body == PurposeBody && d.BodyFields[0].Example == "123456" &&
                (options.FixedPurpose == null
                    ? d.BodyFields is [_, { Name: "2", Type: "Text", Limit: 60 }]
                    : d.BodyFields.Length == 1),
            _ => false
        };
    }

    public static string PreviewBody(Draft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return Preview(draft.Body, draft.Authentication?.FixedPurpose is { } purpose
            ? [.. draft.BodyFields, new("2", "Text", 60, purpose)] : draft.BodyFields);
    }

    private static void InspectAuthentication(Draft d, List<Issue> issues)
    {
        if (!FixedAuthentication(d))
        {
            issues.Add(new("category", "Use the selected OTP format with its preset wording and fields.", true));
        }
        else if (d.Authentication is { LibraryTemplateName: PurposeTemplate } options &&
            !ValidPurpose(options.FixedPurpose ?? d.BodyFields[1].Example))
        {
            issues.Add(new("otpPurpose", "Use 1–60 characters describing the action. Omit links, promotions and placeholders.", true));
        }
        else if (d.Authentication?.LibraryTemplateName == null && !ExampleCode().IsMatch(d.BodyFields[0].Example))
        {
            issues.Add(new("exampleReference", "Use up to 8 letters or digits before the sample code.", true));
        }
        if (d.Authentication is { } auth)
        {
            InspectOtpOptions(auth, issues);
        }
        if (d.Authentication?.CopyButtonText is { Length: > 0 } label && !ValidCopyLabel(label))
        {
            issues.Add(new("copyButtonText", "Use up to 40 characters of plain text without links, variables or promotions.", true));
        }
        if (d.Authentication is not { ExpirationMinutes: null or >= 1 and <= 90 })
        {
            issues.Add(new("expiration", "Choose 1–90 whole minutes or leave the expiry notice off.", true));
        }
    }

    private static bool ValidCopyLabel(string label) =>
        label.Length <= 40 && ValidPurpose(label);

    private static bool ValidPurpose(string label) =>
        label.Length is >= 1 and <= 60 && !string.IsNullOrWhiteSpace(label) &&
        !label.Contains("://", StringComparison.Ordinal) && !label.Contains("www.", StringComparison.OrdinalIgnoreCase) &&
        !SensitiveRequest().IsMatch(label) &&
        !Promotion().IsMatch(label) && !label.Contains('{') && !label.Contains('}') &&
        PlainLabel().IsMatch(label);

    [GeneratedRegex(@"\A[\p{L}\p{M}\p{N}\p{P}\p{Zs}]+\z")]
    private static partial Regex PlainLabel();

    [GeneratedRegex(@"\A(?:[A-Za-z0-9]{1,8}-)?123456\z")]
    private static partial Regex ExampleCode();

    private static bool ValidAuthentication(Draft d, Inputs values)
    {
        if (!FixedAuthentication(d) || d.Authentication is not { ExpirationMinutes: null or >= 1 and <= 90 } options ||
            values is not { Header.Length: 0, Buttons.Length: 0, Url: null } || values.Body.Length != d.BodyFields.Length ||
            !d.BodyFields.Select(f => f.Name).SequenceEqual(values.Body.Select(f => f.Name)))
        {
            return false;
        }
        if (options.LibraryTemplateName is not null and not PurposeTemplate)
        {
            return d.BodyFields.Zip(values.Body).All(pair => LibraryValue(pair.First, pair.Second.Value));
        }
        if (!ValidCode(values.Body[0].Value))
        {
            return false;
        }
        if (options.LibraryTemplateName == null)
        {
            return true;
        }
        return options.FixedPurpose is { } purpose ? ValidPurpose(purpose)
            : values.Body[1] is { Name: "2", Value: { } text } && ValidPurpose(text);
    }

    private static void CheckCopy(Draft draft, List<Issue> issues)
    {
        var visible = string.Join(" ", draft.Header, draft.Body, draft.Footer, string.Join(" ", draft.Buttons.Select(b => b.Label)));
        var copy = Placeholder().Replace(visible, " ");
        if (Authentication().IsMatch(copy) || CodeDelivery().IsMatch(draft.Body))
        {
            issues.Add(new("body", "Send one-time passwords and verification codes using Authentication (OTP)."));
        }
        if (copy.Contains("://", StringComparison.Ordinal))
        {
            issues.Add(new("body", "Use an approved website button for links."));
        }
        if (draft.Category == "UTILITY" && Promotion().IsMatch(copy))
        {
            issues.Add(new("body", "Use Marketing for promotions, even when combined with a transaction update."));
        }
    }

    // Language-dependent hints are advisory. Meta makes the classification decision.
    public static string? Advice(Draft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var text = Placeholder().Replace(string.Join(" ", draft.Header, draft.Body, draft.Footer), " ");
        return draft.Category switch
        {
            "UTILITY" or "MARKETING" when Authentication().IsMatch(draft.Name + " " + draft.Purpose) =>
                "If the customer receives a login or verification code, choose Authentication for this template.",
            "UTILITY" when Ambiguous().IsMatch(text) =>
                "Check the wording. An invitation or offer may be classified as Marketing even alongside a service update.",
            "MARKETING" when !OptOut().IsMatch(text + " " + string.Join(" ", draft.Buttons.Select(b => b.Label))) =>
                "Send only to opted-in recipients. Consider adding a clear way to stop promotions.",
            _ => null
        };
    }

    [GeneratedRegex(@"\b(?:your (?:security |access |login )?code(?: is)?\s*:?\s*\{\{|(?:login|verify|sign in) (?:with|using) code\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeDelivery();

    [GeneratedRegex(@"\b(offers?|deals?|save now|exclusive|limited time|sale|discover|explore|rewards?|promo\w*|coupon)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ambiguous();

    [GeneratedRegex(@"\b(stop|unsubscribe|opt[ -]?out|no thanks)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OptOut();
}
