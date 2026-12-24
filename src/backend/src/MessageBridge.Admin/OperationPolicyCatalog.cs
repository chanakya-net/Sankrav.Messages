using MessageBridge.Application;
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
    internal sealed record Entry(string Method, string Pattern, OperationPolicyKind Kind, Capability Capability)
    {
        internal TemplateMatcher Matcher { get; } = new(TemplateParser.Parse(Pattern), []);
    }

    private const OperationPolicyKind Read = OperationPolicyKind.CachedRead;
    private const OperationPolicyKind Online = OperationPolicyKind.Online;
    private const OperationPolicyKind Proof = OperationPolicyKind.FreshProof;

    internal static IReadOnlyList<Entry> Entries { get; } =
    [
        new("GET", "/v1/summaries/{area}", Read, Capability.Summaries),
        new("GET", "/v1/team", Proof, Capability.People),
        new("POST", "/v1/team/invitations", Proof, Capability.People),
        new("POST", "/v1/team/invitations/{id:guid}/replace", Proof, Capability.People),
        new("POST", "/v1/team/invitations/{id:guid}/revoke", Proof, Capability.People),
        new("POST", "/v1/team/managers/{id:guid}/disable", Proof, Capability.People),
        new("POST", "/v1/team/managers/{id:guid}/restore", Proof, Capability.People),
        new("GET", "/v1/session", Read, Capability.Session),
        new("POST", "/v1/session/activity", Read, Capability.Session),
        new("POST", "/v1/session/proofs", Online, Capability.Session),
        new("GET", "/v1/templates", Read, Capability.Templates),
        new("GET", "/v1/templates/{key}/revisions", Read, Capability.Templates),
        new("GET", "/v1/template-operations/{id:guid}", Read, Capability.Templates),
        new("GET", "/v1/template-library", Online, Capability.Author),
        new("GET", "/v1/provider-templates", Online, Capability.Provider),
        new("POST", "/v1/template-preview", Online, Capability.Author),
        new("POST", "/v1/templates", Online, Capability.Author),
        new("POST", "/v1/templates/{key}/revisions", Online, Capability.Author),
        new("POST", "/v1/template-imports", Proof, Capability.Provider),
        new("GET", "/v1/template-revisions/{id:guid}", Online, Capability.Templates),
        new("GET", "/v1/template-revisions/{id:guid}/impact", Online, Capability.Templates),
        new("GET", "/v1/template-revisions/{id:guid}/history", Proof, Capability.Templates),
        new("PUT", "/v1/template-revisions/{id:guid}", Online, Capability.Author),
        new("POST", "/v1/template-revisions/{id:guid}/submit", Proof, Capability.Review),
        new("POST", "/v1/template-revisions/{id:guid}/sync", Online, Capability.Review),
        new("POST", "/v1/template-revisions/{id:guid}/disable", Proof, Capability.Publication),
        new("POST", "/v1/template-revisions/{id:guid}/retire", Proof, Capability.Publication),
        new("GET", "/v1/applications", Read, Capability.Administration),
        new("POST", "/v1/applications/{app}/register", Proof, Capability.Administration),
        new("POST", "/v1/applications/{app}/create", Proof, Capability.Administration),
        new("POST", "/v1/applications/{app}/edit", Proof, Capability.Administration),
        new("POST", "/v1/applications/{app}/rotate", Proof, Capability.Administration),
        new("POST", "/v1/applications/{app}/revoke", Proof, Capability.Administration),
        new("GET", "/v1/applications/{app}/activity", Proof, Capability.Administration),
        new("PUT", "/v1/applications/{app}/access", Proof, Capability.Administration),
        new("PUT", "/v1/applications/{app}/template-grants/{key}/{locale}", Proof, Capability.Publication),
        new("GET", "/v1/applications/{app}/budget", Proof, Capability.Finance),
        new("PUT", "/v1/applications/{app}/budget", Proof, Capability.Finance),
        new("POST", "/v1/applications/{app}/adjustments", Proof, Capability.Finance),
        new("POST", "/v1/applications/{app}/review/{id:guid}", Proof, Capability.Finance),
        new("GET", "/v1/applications/{app}/ledger", Proof, Capability.Finance),
        new("GET", "/v1/meta-rates", Read, Capability.Finance),
        new("POST", "/v1/meta-rates", Proof, Capability.Finance),
        new("GET", "/v1/statements", Proof, Capability.Finance),
        new("POST", "/v1/statements/preview", Proof, Capability.Finance),
        new("POST", "/v1/statements", Proof, Capability.Finance),
        new("POST", "/v1/statements/{id:long}/release", Proof, Capability.Finance),
        new("GET", "/v1/deliveries", Read, Capability.Delivery),
        new("GET", "/v1/deliveries/{id:guid}", Proof, Capability.Delivery),
        new("POST", "/v1/deliveries/{id:guid}/preview", Online, Capability.Delivery),
        new("POST", "/v1/deliveries/{id:guid}/resend", Proof, Capability.Delivery),
        new("POST", "/v1/deliveries/{id:guid}/repair", Proof, Capability.Delivery),
        new("POST", "/v1/deliveries/{id:guid}/review", Proof, Capability.Delivery),
        new("POST", "/v1/deliveries/resume", Proof, Capability.Delivery),
        new("POST", "/v1/test-messages", Proof, Capability.Test),
        new("GET", "/v1/test-messages/{id:guid}", Proof, Capability.Test),
        new("GET", "/v1/messages", Read, Capability.Reports),
        new("GET", "/v1/usage", Read, Capability.Reports),
        new("GET", "/v1/messages/{id:guid}", Proof, Capability.Reports),
        new("GET", "/v1/messages/export", Proof, Capability.Reports),
        new("GET", "/v1/audit", Proof, Capability.Reports),
        new("POST", "/v1/identity/rotate", Proof, Capability.Administration)
    ];

    internal static Entry? Classify(HttpContext context)
    {
        var pattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        return pattern is null ? null : Classify(context.Request.Method, pattern);
    }

    internal static Entry? Classify(string method, string pattern) => Entries
        .SingleOrDefault(entry => string.Equals(entry.Method, method, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.Pattern.Trim('/'), pattern.Trim('/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>Find the policy of a concrete, same-origin operation requested for proof.</summary>
    internal static Entry? Resolve(string method, string target)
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
                return entry;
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
