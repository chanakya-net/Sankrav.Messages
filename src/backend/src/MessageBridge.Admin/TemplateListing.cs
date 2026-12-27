using System.Text.Json;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class TemplateListing
{
    internal sealed record Projection(Guid Id, string Key, string Locale, string Variant, int Number, string Name,
        string Content, string Status, string? Stop, DateTimeOffset? Observed, DateTimeOffset Changed);
    private sealed record Row(Guid Id, string Key, string Locale, string Variant, string Category, int Number,
        string Name, string State, DateTimeOffset? Observed, bool Stale, Dictionary<string, int> Active,
        DateTimeOffset Changed);
    private sealed record Assignment(string Key, string Locale, string Variant, string ApplicationId, int Number);

    internal static async Task<object> ReadAsync(Filters f, TemplateCatalog repo, CatalogSettings settings, HttpContext c)
    {
        var apps = await repo.Products.OrderBy(p => p.ApplicationId).Select(p => p.ApplicationId).ToListAsync();
        var page = await Query(f, repo, CatalogViews.Admin(c)).ToArrayAsync();
        var active = await AssignmentsAsync(repo, page);
        var staleAt = DateTimeOffset.UtcNow.AddMinutes(-settings.FreshMinutes);
        var rows = page.Select(r =>
        {
            var draft = JsonSerializer.Deserialize<Draft>(r.Content)!;
            var assignments = active.Where(g => g.Key == r.Key && g.Locale == r.Locale && g.Variant == r.Variant)
                .ToDictionary(g => g.ApplicationId, g => g.Number);
            return new Row(r.Id, r.Key, r.Locale, r.Variant, draft.Category, r.Number, r.Name,
                r.Stop ?? r.Status, r.Observed, r.Observed < staleAt, assignments, r.Changed);
        }).ToArray();
        return new { Apps = apps, Rows = rows.Take(25), More = rows.Length > 25 };
    }

    internal static IQueryable<Projection> Query(Filters f, TemplateCatalog repo, bool admin)
    {
        var revisions = repo.Revisions.AsNoTracking();
        if (!string.IsNullOrEmpty(f.Locale))
        {
            revisions = revisions.Where(r => r.Locale == f.Locale);
        }
        if (!string.IsNullOrEmpty(f.Variant))
        {
            revisions = revisions.Where(r => r.Variant == f.Variant);
        }
        var latest = revisions.Where(r => !repo.Revisions.Any(other => other.Key == r.Key &&
            other.Locale == r.Locale && other.Variant == r.Variant && other.Number > r.Number));
        latest = Filter(latest, f, repo, admin);
        return latest.OrderByDescending(r => repo.Revisions.Where(other => other.Key == r.Key &&
                other.Locale == r.Locale && other.Variant == r.Variant).Max(other => other.Changed))
            .ThenBy(r => r.Id)
            .Skip(Math.Max(0, f.Cursor ?? 0)).Take(26)
            .Select(r => new Projection(r.Id, r.Key, r.Locale, r.Variant, r.Number, r.Name, r.Content,
                r.Status, r.Stop, r.Observed, repo.Revisions.Where(other => other.Key == r.Key &&
                    other.Locale == r.Locale && other.Variant == r.Variant).Max(other => other.Changed)));
    }

    private static IQueryable<Revision> Filter(IQueryable<Revision> query, Filters f, TemplateCatalog repo, bool admin)
    {
        if (!string.IsNullOrEmpty(f.Status))
        {
            query = query.Where(r => (r.Stop ?? r.Status) == f.Status);
        }
        if (!string.IsNullOrEmpty(f.Application))
        {
            query = query.Where(r => repo.Grants.Any(g => g.ApplicationId == f.Application &&
                g.Key == r.Key && g.Locale == r.Locale && g.Variant == r.Variant &&
                g.Current != null && repo.Revisions.Any(current => current.Id == g.Current && current.Stop == null)));
        }
        if (!string.IsNullOrEmpty(f.Publication))
        {
            var published = f.Publication == "Published";
            query = query.Where(r => repo.Grants.Any(g => g.Key == r.Key && g.Locale == r.Locale &&
                g.Variant == r.Variant && g.Current != null &&
                repo.Revisions.Any(current => current.Id == g.Current && current.Stop == null)) == published);
        }
        if (!string.IsNullOrEmpty(f.Search))
        {
            var search = f.Search.ToLowerInvariant();
            query = query.Where(r => repo.Revisions.Any(member => member.Key == r.Key &&
                member.Locale == r.Locale && member.Variant == r.Variant &&
                (member.Key + " " + r.Name + " " + (admin ? member.ProviderName : "")).ToLower().Contains(search)));
        }
        return query;
    }

    private static Task<Assignment[]> AssignmentsAsync(TemplateCatalog repo, Projection[] page)
    {
        var keys = page.Select(r => r.Key).Distinct().ToArray();
        return (from grant in repo.Grants
                join revision in repo.Revisions on grant.Current equals (Guid?)revision.Id
                where keys.Contains(grant.Key) && revision.Stop == null
                select new Assignment(grant.Key, grant.Locale, grant.Variant, grant.ApplicationId, revision.Number))
            .ToArrayAsync();
    }
}
