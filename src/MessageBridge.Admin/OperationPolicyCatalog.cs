using Microsoft.AspNetCore.Routing.Template;

namespace MessageBridge.Admin;

internal enum OperationPolicyKind
{
    CachedRead,
    Online,
    FreshProof
}

/// <summary>Explicit operator endpoint policy. Machine routes never use this catalog.</summary>
internal static class OperationPolicyCatalog
{
    internal sealed record Entry(string Method, string Pattern, OperationPolicyKind Kind)
    {
        internal TemplateMatcher Matcher { get; } = new(TemplateParser.Parse(Pattern), []);
    }

    private const OperationPolicyKind Read = OperationPolicyKind.CachedRead;
    private const OperationPolicyKind Online = OperationPolicyKind.Online;
    private const OperationPolicyKind Proof = OperationPolicyKind.FreshProof;

    internal static IReadOnlyList<Entry> Entries { get; } =
    [
        new("GET", "/v1/session", Read),
        new("POST", "/v1/session/activity", Read),
        new("POST", "/v1/session/proofs", Online),
        new("GET", "/v1/templates", Read),
        new("GET", "/v1/templates/{key}/revisions", Read),
        new("GET", "/v1/template-operations/{id:guid}", Read),
        new("GET", "/v1/provider-templates", Online),
        new("POST", "/v1/template-preview", Online),
        new("POST", "/v1/templates", Online),
        new("POST", "/v1/templates/{key}/revisions", Online),
        new("POST", "/v1/template-imports", Proof),
        new("GET", "/v1/template-revisions/{id:guid}", Proof),
        new("GET", "/v1/template-revisions/{id:guid}/impact", Proof),
        new("GET", "/v1/template-revisions/{id:guid}/history", Proof),
        new("PUT", "/v1/template-revisions/{id:guid}", Online),
        new("POST", "/v1/template-revisions/{id:guid}/submit", Proof),
        new("POST", "/v1/template-revisions/{id:guid}/sync", Online),
        new("POST", "/v1/template-revisions/{id:guid}/disable", Proof),
        new("POST", "/v1/template-revisions/{id:guid}/retire", Proof),
        new("GET", "/v1/applications", Read),
        new("POST", "/v1/applications/{app}/register", Proof),
        new("PUT", "/v1/applications/{app}/access", Proof),
        new("PUT", "/v1/applications/{app}/template-grants/{key}/{locale}", Proof),
        new("GET", "/v1/applications/{app}/budget", Proof),
        new("PUT", "/v1/applications/{app}/budget", Proof),
        new("POST", "/v1/applications/{app}/adjustments", Proof),
        new("POST", "/v1/applications/{app}/review/{id:guid}", Proof),
        new("GET", "/v1/applications/{app}/ledger", Proof),
        new("GET", "/v1/statements", Proof),
        new("POST", "/v1/statements/preview", Proof),
        new("POST", "/v1/statements", Proof),
        new("POST", "/v1/statements/{id:long}/release", Proof),
        new("GET", "/v1/deliveries", Read),
        new("GET", "/v1/deliveries/{id:guid}", Proof),
        new("POST", "/v1/deliveries/{id:guid}/preview", Online),
        new("POST", "/v1/deliveries/{id:guid}/resend", Proof),
        new("POST", "/v1/deliveries/{id:guid}/repair", Proof),
        new("POST", "/v1/deliveries/{id:guid}/review", Proof),
        new("POST", "/v1/deliveries/resume", Proof),
        new("POST", "/v1/test-messages", Proof),
        new("GET", "/v1/test-messages/{id:guid}", Proof),
        new("GET", "/v1/messages", Read),
        new("GET", "/v1/usage", Read),
        new("GET", "/v1/messages/{id:guid}", Proof),
        new("GET", "/v1/messages/export", Proof),
        new("GET", "/v1/audit", Proof),
        new("POST", "/v1/identity/rotate", Proof)
    ];

    internal static OperationPolicyKind? Classify(HttpContext context)
    {
        var pattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        return pattern is null ? null : Classify(context.Request.Method, pattern);
    }

    internal static OperationPolicyKind? Classify(string method, string pattern) => Entries
        .FirstOrDefault(entry => string.Equals(entry.Method, method, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.Pattern.Trim('/'), pattern.Trim('/'), StringComparison.OrdinalIgnoreCase))?.Kind;

    /// <summary>Find the policy of a concrete, same-origin operation requested for proof.</summary>
    internal static OperationPolicyKind? Resolve(string method, string target)
    {
        if (string.IsNullOrWhiteSpace(target) || !target.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)
            || target.Contains('#') || target.Contains('\\') || target.Any(char.IsControl))
        {
            return null;
        }

        var path = PathString.FromUriComponent(target.Split('?', 2)[0]);
        foreach (var entry in Entries.Where(e => string.Equals(e.Method, method, StringComparison.OrdinalIgnoreCase)))
        {
            RouteValueDictionary values = [];
            if (entry.Matcher.TryMatch(path, values) && ValidConstraints(entry.Pattern, values))
            {
                return entry.Kind;
            }
        }
        return null;
    }

    private static bool ValidConstraints(string pattern, RouteValueDictionary values)
    {
        if (pattern.Contains("{id:guid}", StringComparison.Ordinal))
        {
            return Guid.TryParse(values["id"]?.ToString(), out _);
        }

        return !pattern.Contains("{id:long}", StringComparison.Ordinal) || long.TryParse(values["id"]?.ToString(), out _);
    }
}
