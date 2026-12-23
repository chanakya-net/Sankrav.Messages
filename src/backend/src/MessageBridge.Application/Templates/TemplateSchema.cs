using System.Globalization;
using System.Text.RegularExpressions;

namespace MessageBridge.Application.Templates;

public sealed record Variable(string Name, string Type, int Limit, string Example);
public sealed record ActionButton(int Index, string Type, string Label, string Prefix, string Example, int Limit);
public sealed record FieldValue(string Name, string Value);
public sealed record ButtonInput(int Index, string Type, string Value);
public sealed record Inputs(FieldValue[] Header, FieldValue[] Body, ButtonInput[] Buttons, string? Url);
public sealed record Draft(
    string Key, string Name, string Purpose, string Locale, string Variant, string Header, string Body, string Footer,
    bool Named, Variable[] HeaderFields, Variable[] BodyFields, ActionButton[] Buttons, string[] Proposed)
{
    // Older stored revisions have no category and were exclusively utility templates.
    public string Category { get; init; } = "UTILITY";
    public string? LibraryProof { get; init; }
    public AuthenticationOptions? Authentication { get; init; }
    public string ProviderLocale => Locale.Replace('-', '_');
    public string HeaderType => Variant switch
    {
        "Attachment" => "DOCUMENT",
        "Image" => "IMAGE",
        _ => Header.Length > 0 ? "TEXT" : "NONE"
    };
}

public sealed record Issue(string Field, string Message, bool BlocksSave = false);

public static partial class TemplateSchema
{
    public static List<Issue> Inspect(Draft d, string[] prefixes, bool sample)
    {
        ArgumentNullException.ThrowIfNull(d);
        var issues = new List<Issue>();
        if (!Key().IsMatch(d.Key) || d.Key.Length > 64)
        {
            issues.Add(new("key", "Use lowercase words separated by underscores, up to 64 characters.", true));
        }
        if (string.IsNullOrWhiteSpace(d.Name) || d.Name.Length > 100 || string.IsNullOrWhiteSpace(d.Purpose) || d.Purpose.Length > 240)
        {
            issues.Add(new("name", "Supply a friendly name (100) and message purpose (240).", true));
        }
        if (d.Category == "AUTHENTICATION")
        {
            InspectAuthentication(d, issues);
            return issues;
        }
        if (d.Category is not ("UTILITY" or "MARKETING") || d.Authentication != null)
        {
            issues.Add(new("category", "Choose Utility, Marketing or Authentication. Only authentication uses OTP settings.", true));
        }
        if (d.Variant is not ("Text" or "Attachment" or "SecureLink" or "Image"))
        {
            issues.Add(new("variant", "Choose a supported variant.", true));
        }
        if (d.Variant is "Attachment" or "Image")
        {
            if (d.Header.Length != 0 || d.HeaderFields.Length != 0)
            {
                issues.Add(new("header", "Media replaces a text header.", true));
            }
            if (!sample)
            {
                issues.Add(new("sample", "Supply a synthetic media sample."));
            }
        }
        if (string.IsNullOrWhiteSpace(d.Body) || d.Body.Length > 1024)
        {
            issues.Add(new("body", "Enter a message of 1–1024 characters."));
        }
        if (d.Header.Length > 60 || d.HeaderFields.Length > 1)
        {
            issues.Add(new("header", "Use at most 60 characters and one header variable."));
        }
        if (d.Footer.Length > 60 || d.Footer.Contains('{') || d.Footer.Contains('}'))
        {
            issues.Add(new("footer", "Use up to 60 characters of static text."));
        }
        CheckCopy(d, issues);
        CheckFields(d.Header, d.HeaderFields, "header", d.Named, issues);
        CheckFields(d.Body, d.BodyFields, "body", d.Named, issues);
        CheckButtons(d, prefixes, issues);
        return issues;
    }

    // Local submission guard for Meta 2388293. Existing provider templates can still be imported.
    public static Issue? BodyDensity(string body)
    {
        var count = Placeholder().Count(body);
        if (count == 0)
        {
            return null;
        }
        var words = FixedWord().Count(Placeholder().Replace(body, " "));
        var minimum = 2 * count + 1;
        return words < minimum
            ? new("body", $"Too many variables for this body. Use at least {minimum} fixed words (currently {words}) or remove variables.")
            : null;
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{M}\p{N}]*")]
    private static partial Regex FixedWord();

    private static void CheckFields(string text, Variable[] fields, string part, bool named, List<Issue> issues)
    {
        var names = Placeholder().Matches(text).Select(m => m.Groups[1].Value);
        var rest = Placeholder().Replace(text, "");
        if (rest.Contains('{') || rest.Contains('}') || !names.SequenceEqual(fields.Select(f => f.Name)))
        {
            issues.Add(new(part, "Match all placeholders and definitions in order."));
        }
        var seen = new HashSet<string>();
        foreach (var f in fields)
        {
            if (!seen.Add(f.Name) || (named ? !Name().IsMatch(f.Name) : f.Name != seen.Count.ToString(CultureInfo.InvariantCulture)))
            {
                issues.Add(new(part, "Use unique names or consecutive positions starting at 1.", true));
            }
            if (f.Limit is < 1 or > 1024 || f.Type is not ("Text" or "Amount" or "Date" or "Reference"))
            {
                issues.Add(new(part, "Select a supported type and length between 1 and 1024.", true));
                continue;
            }
            if (!Accepts(f, f.Example))
            {
                issues.Add(new(part, $"Provide a synthetic {f.Type} example up to {f.Limit} characters.", f.Example.Length != 0));
            }
        }
    }

    private static void CheckButtons(Draft d, string[] prefixes, List<Issue> issues)
    {
        var urls = d.Buttons.Count(b => b.Type == "URL");
        if (d.Buttons.Length > 10 || urls > 2 || (d.Variant == "SecureLink" && urls != 1))
        {
            issues.Add(new("buttons", "Use up to 10 buttons, at most two URLs and exactly one for a secure link."));
        }
        for (var i = 0; i < d.Buttons.Length; i++)
        {
            var b = d.Buttons[i];
            if (b.Index != i || b.Type is not ("URL" or "QUICK_REPLY") || b.Limit is < 1 or > 256 ||
                string.IsNullOrWhiteSpace(b.Label) || b.Label.Length > 25)
            {
                issues.Add(new("buttons", "Check button order starting at 0, type, label (25) and limit (1–256).", true));
            }
            if (b.Type == "URL" ? !Trusted(b.Prefix, prefixes) : b.Prefix.Length != 0)
            {
                issues.Add(new("buttons", "Use an approved HTTPS prefix for URL buttons only.", true));
            }
            if (!ButtonValid(b, b.Example))
            {
                issues.Add(new("buttons", $"Supply an opaque example of up to {b.Limit} characters.", b.Example.Length != 0));
            }
        }
    }

    public static bool Trusted(string prefix, string[] prefixes) => prefix != null && prefixes.Contains(prefix, StringComparer.Ordinal) &&
        Uri.TryCreate(prefix, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 && !uri.Host.Contains(".blob.", StringComparison.OrdinalIgnoreCase)
        && prefix.EndsWith('/') && uri.IsWellFormedOriginalString() && !prefix.Contains("..", StringComparison.Ordinal)
        && !prefix.Contains("%2e", StringComparison.OrdinalIgnoreCase);

    private static bool ButtonValid(ActionButton b, string value) => value.Length > 0 && value.Length <= b.Limit &&
        (b.Type == "QUICK_REPLY" ? Reference().IsMatch(value) : ValidSuffix(value));

    private static bool ValidSuffix(string value)
    {
        // Validate the original spelling. Components.Build takes the same substring, preserving escapes and query order.
        if (!Suffix().IsMatch(value) || value.Contains("://", StringComparison.Ordinal) ||
            value.Contains("sig=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var query = value.IndexOf('?');
        var path = query < 0 ? value : value[..query];
        if (query >= 0 && (query == value.Length - 1 || (query == 0 && value.IndexOf('=') <= 1)))
        {
            return false;
        }
        return !path.StartsWith('/') && !path.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            && !path.Replace("%2f", "/", StringComparison.OrdinalIgnoreCase).Split('/').Any(segment => segment is "." or "..");
    }

    public static string? Validate(Draft d, Inputs values, string[] prefixes)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(values);
        if (d.Category == "AUTHENTICATION")
        {
            return ValidAuthentication(d, values) ? null : "InvalidComponents";
        }
        if (d.Category is not ("UTILITY" or "MARKETING") || !Matches(d.HeaderFields, values.Header) || !Matches(d.BodyFields, values.Body))
        {
            return "InvalidComponents";
        }
        var pos = 0;
        foreach (var b in d.Buttons)
        {
            if (b.Type == "URL" && !Trusted(b.Prefix, prefixes))
            {
                return "InvalidButtonUrl";
            }
            if (b.Type == "URL" && d.Variant == "SecureLink")
            {
                if (values.Url == null || !values.Url.StartsWith(b.Prefix, StringComparison.Ordinal) ||
                    !ButtonValid(b, values.Url[b.Prefix.Length..]))
                {
                    return "InvalidButtonUrl";
                }
                continue;
            }
            if (pos >= values.Buttons.Length || values.Buttons[pos].Index != b.Index ||
                values.Buttons[pos].Type != b.Type || !ButtonValid(b, values.Buttons[pos++].Value))
            {
                return "InvalidComponents";
            }
        }
        return pos == values.Buttons.Length && (values.Url != null) == (d.Variant == "SecureLink") ? null : "InvalidComponents";
    }

    private static bool Matches(Variable[] fields, FieldValue[] values) => fields.Length == values.Length &&
        fields.Zip(values).All(x => x.First.Name == x.Second.Name && Accepts(x.First, x.Second.Value));

    private static bool Accepts(Variable f, string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= f.Limit &&
        !value.Any(char.IsControl) && !value.Contains("://", StringComparison.Ordinal) && f.Type switch
        {
            "Text" => !value.Contains('{') && !value.Contains('}') && !Authentication().IsMatch(value),
            "Amount" => Amount().IsMatch(value),
            "Date" => DateOnly.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "Reference" => value.Split('/').All(Reference().IsMatch),
            _ => false
        };

    // Display dates are sent unchanged. Never fall back to month-first parsing for numeric inputs.
    private static readonly string[] DateFormats =
    [
        "d/M/yyyy", "d-M-yyyy", "d.M.yyyy", "yyyy-MM-dd",
        "d MMM yyyy", "d MMMM yyyy", "d-MMM-yyyy", "d-MMMM-yyyy",
        "MMM d, yyyy", "MMMM d, yyyy", "MMM d yyyy", "MMMM d yyyy"
    ];

    public static string Preview(string text, Variable[] fields) => Placeholder().Replace(text, m =>
        fields.FirstOrDefault(f => f.Name == m.Groups[1].Value)?.Example is { Length: > 0 } example ? example : "⟨missing⟩");

    [GeneratedRegex(@"\A[a-z]+(?:_[a-z]+)*\z")]
    private static partial Regex Key();
    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,39}\z")]
    private static partial Regex Name();
    [GeneratedRegex(@"\{\{([a-z0-9_]+)\}\}")]
    private static partial Regex Placeholder();
    private const string AuthenticationPhrases =
        @"\b(otp|one[ -]?time (password|code|passcode)|verification code|login code|sign[ -]?in code)\b";
    [GeneratedRegex(AuthenticationPhrases, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Authentication();
    [GeneratedRegex(@"\b(special offers?|limited[ -]time offers?|sale now|buy now|upsell|" +
        @"promo codes?|discount[\s-]+codes?|free gift|use (?:your |this )?coupon|shop now|subscribe now|" +
        @"order now|claim (?:your |this )?offer|limited time only|buy one get one)\b|%\s*off",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Promotion();
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_:.\-]*\z")]
    private static partial Regex Reference();
    [GeneratedRegex(@"\A(?:[a-zA-Z0-9_~.!$&'()*+,;=:@/?\-]|%[0-9a-fA-F]{2})+\z")]
    private static partial Regex Suffix();
    [GeneratedRegex(@"\A(?:[A-Z]{3} |(?:Rs\.?|₹) ?|\$)?[0-9]+(?:,[0-9]{2,3})*(?:\.[0-9]{1,2})?\z")]
    private static partial Regex Amount();
}
