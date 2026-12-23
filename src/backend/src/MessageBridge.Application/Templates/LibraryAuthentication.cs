using System.Text.RegularExpressions;

namespace MessageBridge.Application.Templates;

public static partial class TemplateSchema
{
    private static bool ValidCode(string value) =>
        value.Length is >= 1 and <= 15 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // The catalog additionally verifies the provider snapshot before saving and submitting.
    private static bool LibraryShape(Draft d) =>
        d.Authentication is { CopyButtonText: null, FixedPurpose: null } &&
        d.LibraryProof is { Length: > 0 and <= 8192 } &&
        d.BodyFields.Count(f => f.Type is "Code" or "NumericCode") == 1 &&
        Placeholder().Matches(d.Body).Select(m => m.Groups[1].Value).SequenceEqual(d.BodyFields.Select(f => f.Name)) &&
        d.BodyFields.All(f => LibraryValue(f, f.Example));

    private static bool LibraryValue(Variable field, string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= field.Limit && field.Type switch
        {
            "Code" => ValidCode(value),
            "NumericCode" => ValidCode(value) && value.All(char.IsAsciiDigit),
            "Text" => ValidPurpose(value),
            "Amount" => Amount().IsMatch(value),
            "LastFour" => value.Length == 4 && value.All(char.IsAsciiDigit),
            "Number" => value.All(char.IsAsciiDigit),
            "DateTime" => ValidPurpose(value) && value.Any(char.IsDigit),
            "Phone" => Phone().IsMatch(value) && value.Count(char.IsAsciiDigit) is >= 7 and <= 15,
            _ => false
        };

    [GeneratedRegex(@"\A\+?[0-9 ()-]+\z")]
    private static partial Regex Phone();
}
