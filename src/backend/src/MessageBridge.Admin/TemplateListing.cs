using System.Text.Json;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class TemplateListing
{
    private sealed record Row(Guid Id, string Key, string Locale, string Variant, string Category, int Number,
        string Name, string State, DateTimeOffset? Observed, bool Stale, Dictionary<string, int> Active,
        DateTimeOffset Changed);

    internal static async Task<object> ReadAsync(Filters f, TemplateCatalog repo, CatalogSettings settings, HttpContext c)
    {
        var apps = await repo.Products.OrderBy(p => p.ApplicationId).Select(p => p.ApplicationId).ToListAsync();
        var candidates = Query(f, repo, CatalogViews.Admin(c))
            .OrderByDescending(r => repo.Revisions.Where(other => other.Key == r.Key &&
                other.Locale == r.Locale && other.Variant == r.Variant).Max(other => other.Changed))
            .ThenBy(r => r.Id);
        var rows = await PageAsync(candidates, f, repo, settings, CatalogViews.Admin(c));
        return new { Apps = apps, Rows = rows.Take(25), More = rows.Count > 25 };
    }

    private static IQueryable<Revision> Query(Filters f, TemplateCatalog repo, bool admin)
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
        var candidates = revisions.Where(r => !repo.Revisions.Any(other => other.Key == r.Key &&
            other.Locale == r.Locale && other.Variant == r.Variant && other.Number > r.Number));
        return Filter(candidates, f, repo, admin);
    }

    private static IQueryable<Revision> Filter(IQueryable<Revision> query, Filters f, TemplateCatalog repo, bool admin)
    {
        if (!string.IsNullOrEmpty(f.Status))
        {
            query = query.Where(x => (x.Stop ?? x.Status) == f.Status);
        }
        if (!string.IsNullOrEmpty(f.Application))
        {
            query = query.Where(x => repo.Grants.Any(g => g.ApplicationId == f.Application &&
                g.Key == x.Key && g.Locale == x.Locale && g.Variant == x.Variant &&
                g.Current != null && repo.Revisions.Any(r => r.Id == g.Current && r.Stop == null)));
        }
        if (!string.IsNullOrEmpty(f.Publication))
        {
            var published = f.Publication == "Published";
            query = query.Where(x => repo.Grants.Any(g => g.Key == x.Key &&
                g.Locale == x.Locale && g.Variant == x.Variant && g.Current != null &&
                repo.Revisions.Any(r => r.Id == g.Current && r.Stop == null)) == published);
        }
        if (!string.IsNullOrEmpty(f.Search))
        {
            var search = f.Search.ToLowerInvariant();
            query = query.Where(x => repo.Revisions.Any(r => r.Key == x.Key &&
                r.Locale == x.Locale && r.Variant == x.Variant &&
                (r.Key.ToLower().Contains(search) || r.Content.ToLower().Contains(search) ||
                    admin && r.ProviderName.ToLower().Contains(search))));
        }
        return query;
    }

    private static async Task<List<Row>> PageAsync(IOrderedQueryable<Revision> query, Filters f,
        TemplateCatalog repo, CatalogSettings settings, bool admin)
    {
        var rows = new List<Row>(26);
        var skipped = 0;
        var offset = 0;
        const int batchSize = 100;
        while (rows.Count < 26)
        {
            var batch = await query.Skip(offset).Take(batchSize).ToArrayAsync();
            if (batch.Length == 0)
            {
                break;
            }

            offset += batch.Length;
            var active = await AssignmentsAsync(repo, batch);
            foreach (var revision in batch)
            {
                var draft = JsonSerializer.Deserialize<Draft>(revision.Content)!;
                if (!await MatchesAsync(repo, f.Search, revision, draft.Name, admin))
                {
                    continue;
                }

                if (skipped++ < Math.Max(0, f.Cursor ?? 0))
                {
                    continue;
                }

                var assignments = active.Where(g => g.Key == revision.Key && g.Locale == revision.Locale &&
                    g.Variant == revision.Variant).ToDictionary(g => g.ApplicationId, g => g.Number);
                rows.Add(new Row(revision.Id, revision.Key, revision.Locale, revision.Variant, draft.Category,
                    revision.Number, draft.Name, revision.Stop ?? revision.Status, revision.Observed,
                    revision.Observed < DateTimeOffset.UtcNow.AddMinutes(-settings.FreshMinutes), assignments,
                    await repo.Revisions.Where(r => r.Key == revision.Key && r.Locale == revision.Locale &&
                        r.Variant == revision.Variant).MaxAsync(r => r.Changed)));
                if (rows.Count == 26)
                {
                    break;
                }
            }
            if (batch.Length < batchSize)
            {
                break;
            }
        }
        return rows;
    }

    private sealed record Assignment(string Key, string Locale, string Variant, string ApplicationId, int Number);

    private static Task<Assignment[]> AssignmentsAsync(TemplateCatalog repo, Revision[] batch)
    {
        var keys = batch.Select(x => x.Key).Distinct().ToArray();
        return (from g in repo.Grants
                join r in repo.Revisions on g.Current equals (Guid?)r.Id
                where keys.Contains(g.Key) && r.Stop == null
                select new Assignment(g.Key, g.Locale, g.Variant, g.ApplicationId, r.Number)).ToArrayAsync();
    }

    private static async Task<bool> MatchesAsync(TemplateCatalog repo, string? search, Revision revision,
        string name, bool admin)
    {
        if (string.IsNullOrEmpty(search) ||
            (revision.Key + " " + name).Contains(search, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!admin)
        {
            return false;
        }

        var needle = search.ToLowerInvariant();
        return await repo.Revisions.AnyAsync(r => r.Key == revision.Key && r.Locale == revision.Locale &&
            r.Variant == revision.Variant && r.ProviderName.ToLower().Contains(needle));
    }
}
