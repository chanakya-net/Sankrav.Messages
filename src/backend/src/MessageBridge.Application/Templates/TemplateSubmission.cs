using System.Text.RegularExpressions;

namespace MessageBridge.Application.Templates;

public static partial class TemplateSchema
{
    // Creation rules do not invalidate a pre-existing provider template during import or dispatch.
    public static IEnumerable<Issue> SubmissionIssues(Draft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Category == "AUTHENTICATION")
        {
            yield break;
        }
        if (draft.Body.Length <= 1024)
        {
            if (BodyDensity(draft.Body) is { } density)
            {
                yield return density;
            }
            var body = draft.Body.Trim();
            if (body.StartsWith("{{", StringComparison.Ordinal) || body.EndsWith("}}", StringComparison.Ordinal))
            {
                yield return new("body", "Add fixed text before the first and after the last variable.");
            }
            if (Adjacent().IsMatch(body))
            {
                yield return new("body", "Separate adjacent variables with descriptive text.");
            }
        }
        if (draft.Named && draft.HeaderFields.Concat(draft.BodyFields).Any(f => f.Name.Any(char.IsDigit)))
        {
            yield return new("style", "Use lowercase letters and underscores in named variables, or choose numbered variables.");
        }
        if (draft.Body.Any(c => char.IsControl(c) && c is not ('\n' or '\r')) ||
            draft.Body.Contains("     ", StringComparison.Ordinal))
        {
            yield return new("body", "Remove tabs, control characters and runs of more than four spaces.");
        }
        if (draft.Header.Any(char.IsControl) || draft.Footer.Any(char.IsControl))
        {
            yield return new("header", "Keep header and footer on one line without tabs or control characters.");
        }
        if (SensitiveRequest().IsMatch(string.Join(" ", draft.Header, draft.Body, draft.Footer)))
        {
            yield return new("body", "Do not request full payment card, bank account or government identification numbers.");
        }
        foreach (var issue in ButtonIssues(draft.Buttons))
        {
            yield return issue;
        }
    }

    private static IEnumerable<Issue> ButtonIssues(ActionButton[] buttons)
    {
        if (buttons.Zip(buttons.Skip(1)).Count(pair => pair.First.Type != pair.Second.Type) > 1)
        {
            yield return new("buttons", "Group quick replies together and URL buttons together.");
        }
        if (buttons.Select(b => b.Label.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != buttons.Length)
        {
            yield return new("buttons", "Give each button a different label.");
        }
        if (buttons.Any(b => b.Label.Any(char.IsControl) || b.Label.Contains('{') || b.Label.Contains('}')))
        {
            yield return new("buttons", "Use single-line button labels without variables.");
        }
        if (buttons.Any(b => b.Type == "URL" && b.Prefix.Length + Math.Max(5, b.Limit) > 2000))
        {
            yield return new("buttons", "Keep the complete URL including its variable within 2,000 characters.");
        }
    }

    [GeneratedRegex(@"\}\}\s*\{\{")]
    private static partial Regex Adjacent();

    [GeneratedRegex(@"\b(send|share|provide|enter|reply with|confirm)\s+(?:your\s+)?(?:full\s+)?" +
        @"(?:(?:credit |debit |payment )?card|bank account|national id|passport|aadhaar|social security)\s+number\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveRequest();
}
