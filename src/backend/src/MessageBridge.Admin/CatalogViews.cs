using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

// Only the authenticated Admin session can receive the original operational representations.
// Keep the authoring projections explicit, including write replies and asynchronous operation polling.
internal static class CatalogViews
{
    private sealed record AuthorRevision(Guid Id, string Key, string Locale, string Variant, int Number, int Version,
        string Status, string? Stop, DateTimeOffset Changed, DateTimeOffset? Observed, DateTimeOffset? NextSync,
        string? Reason, string? SampleType, bool CanSync, bool Eligible, Draft Draft);
    private sealed record Progress(Guid Id, string Kind, DateTimeOffset Created, string State, string? Error, DateTimeOffset Due);
    private sealed record HistoryItem(string Actor, string Action, DateTimeOffset At, int? Version);
    private sealed record Assignment(string ApplicationId, int? Current, bool Eligible, bool Enabled);

    internal static bool Admin(HttpContext c) =>
        c.Items[typeof(OperatorSession)] is OperatorSession { Account.Role: "Admin" };

    internal static object RevisionView(HttpContext c, Revision r, CatalogSettings settings) =>
        Admin(c) ? r : new AuthorRevision(r.Id, r.Key, r.Locale, r.Variant, r.Number, r.Version, r.Status, r.Stop, r.Changed,
            r.Observed, r.NextSync, Reason(r), r.SampleType, r.ProviderId != null && r.Stop == null &&
            r.Status is not ("Draft" or "Submitting"), r.Eligible(DateTimeOffset.UtcNow, settings.FreshMinutes), r.Draft);

    private static string? Reason(Revision r) => r.Status switch
    {
        "Rejected" when r.Reason?.Contains("error_subcode 2388148", StringComparison.Ordinal) == true =>
            "Authentication requires exactly one OTP button. Create a corrected revision.",
        "Rejected" when r.Reason?.Contains("error_subcode 2388293", StringComparison.Ordinal) == true =>
            "Too many variables. Add fixed words or remove variables in a new draft.",
        "Rejected" when r.Reason == "INCORRECT_CATEGORY" => "Check the template category and purpose in a new draft.",
        "Rejected" when r.Reason == "INVALID_FORMAT" => "Correct the template format in a new draft.",
        "Rejected" => "Review the content and examples in a new draft before submitting again.",
        "Paused" or "Disabled" => "The provider has restricted this version. Refresh to check its current status.",
        "Incompatible" or "Reclassified" => "This version no longer matches the approved category or format.",
        "Unavailable" => "The provider status is unavailable. Try refreshing later.",
        _ => null
    };

    internal static object? Operation(HttpContext c, CatalogOperation? op) =>
        op == null || Admin(c) ? op : new Progress(op.Id, op.Kind, op.Created, op.State, op.State switch
        {
            "RateLimited" => "Submission will retry automatically after the cooldown.",
            "Uncertain" => "Outcome unknown. An automatic refresh is scheduled.",
            "Done" when op.Error != null => "Check the saved version for any required corrections.",
            _ => null
        }, op.Due);

    internal static async Task<object> HistoryAsync(Guid id, TemplateCatalog repo, HttpContext c, MessageBridgeDbContext db)
    {
        var scope = await repo.Revisions.Where(r => r.Id == id).Select(r => r.Scope).SingleOrDefaultAsync()
            ?? throw new CatalogError(404, "Unknown revision");
        var query = repo.History.Where(h => h.RevisionId == id || h.Before == id).OrderByDescending(h => h.At).Take(100);
        if (Admin(c))
        {
            return await query.ToArrayAsync();
        }
        // Historical rows can have a free-form actor string. Disclose only known scoped aliases.
        var aliases = db.Set<OperatorAccount>().Where(a => a.Scope == scope).Select(a => a.Login);
        var changes = await query.Select(h => new
        {
            Actor = h.Actor == "system" || h.Actor == "provider" || aliases.Contains(h.Actor) ? h.Actor : "Operator",
            h.Action,
            h.At,
            h.Version
        }).ToArrayAsync();
        return changes.Select(h => new HistoryItem(UtilityWire.ValidApp(h.Actor) ? h.Actor : "Operator",
            Action(h.Action), h.At, h.Version));
    }

    private static string Action(string value) => value switch
    {
        "Created" or "Edited" or "Imported" or "Create" or "Sync" or "Publish" or "Withdraw" or "Scheduled" or
        "Activated" or "Blocked at activation" or "Pending" or "Approved" or "Rejected" or "Reclassified" or
        "Incompatible" or "Paused" or "Disabled" or "Retired" or "Unavailable" => value,
        _ => "Updated"
    };

    internal static async Task<object> AssignmentsAsync(TemplateCatalog repo, Revision revision)
    {
        var published = await (from g in repo.Grants
                               join r in repo.Revisions on g.Current equals r.Id
                               where g.Key == revision.Key && g.Variant == revision.Variant && g.Locale == revision.Locale
                                   && r.Stop == null
                               select new { g.ApplicationId, r.Number }).ToDictionaryAsync(x => x.ApplicationId, x => (int?)x.Number);
        var apps = await repo.Registered.AsNoTracking().OrderBy(p => p.ApplicationId)
            .Select(p => new Product { Scope = p.Scope, ApplicationId = p.ApplicationId, Enabled = p.Enabled, Prefixes = p.Prefixes })
            .ToListAsync();
        return new
        {
            AsOf = DateTimeOffset.UtcNow,
            Rows = apps.Select(a => new Assignment(a.ApplicationId, published.GetValueOrDefault(a.ApplicationId),
                repo.Compatible(revision, a), a.Enabled))
        };
    }

    internal static async Task<object> InventoryAsync(
        string? name, bool? approved, string? after, CatalogClient client, CancellationToken ct)
    {
        if (approved == true)
        {
            var page = await client.ApprovedAsync(name, after, ct);
            return new { Items = InventoryRows(page.Items), page.After };
        }
        return InventoryRows(await client.SearchAsync(name ?? "", ct));
    }

    private static object[] InventoryRows(ProviderTemplate[] rows) =>
        [.. rows.Select(x => new
        {
            x.Id,
            x.Name,
            x.Language,
            x.Status,
            x.Category,
            Authentication = x.Category == "AUTHENTICATION" ? AuthenticationTemplate.Read(x.Components) : null,
            x.Format,
            Components = x.Components.EnumerateArray().Select(c => new
            {
                type = c.GetProperty("type").GetString(),
                format = c.TryGetProperty("format", out var format) ? format.GetString() : null,
                text = c.TryGetProperty("text", out var text) ? text.GetString() : null,
                buttons = c.TryGetProperty("buttons", out var buttons) ? buttons.EnumerateArray().Select(b => new
                {
                    type = b.GetProperty("type").GetString(),
                    text = b.TryGetProperty("text", out var label) ? label.GetString() : null,
                    url = b.TryGetProperty("url", out var url) && url.GetString()!.EndsWith("{{1}}", StringComparison.Ordinal)
                        ? url.GetString() : null
                }) : null
            })
        })];
}
