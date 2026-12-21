using System.Security.Cryptography;
using System.Text;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed record Change(int Version, string Reason = "");
internal sealed record Import(string Name, string Id, Draft Draft);
internal sealed record Filters(string? Search, string? Locale, string? Variant, string? Status, string? Publication,
    string? Application, int? Cursor);

internal static class CatalogApi
{
    internal static void MapCatalog(this WebApplication app)
    {
        app.MapGet("/product/manifest", Manifest);
        app.MapPost("/product/files", RegisterAsync);
        var api = app.MapGroup("/v1").AddEndpointFilter(AccessRoutes.Protect);
        TestMessages.Map(api);
        DeliveryApi.Map(api);
        BudgetApi.Map(api);
        Management.Map(api);
        app.MapPost("/product/contact", ContactAsync);
        app.MapPost("/product/contact/renewal", RenewalAsync);
        api.MapPost("/identity/rotate", async (HttpContext c, Infrastructure.Governance.ContactPolicy policy) =>
        {
            await policy.RotateAsync(c.User.Identity!.Name!);
            return Results.NoContent();
        });
        app.MapGet("/product/status/{tenant}/{id:guid}", ProductStatusAsync);
        MapReads(api);
        MapWrites(api);
    }

    private static void MapReads(RouteGroupBuilder api)
    {
        api.MapGet("/templates", ListAsync);
        api.MapGet("/templates/{key}/revisions", async (string key, TemplateCatalog repo) =>
            await repo.Revisions.Where(r => r.Key == key).OrderByDescending(r => r.Changed)
                .Select(r => new { r.Id, r.Number, r.Locale, r.Variant, r.Status, r.Stop }).Take(200).ToArrayAsync());
        api.MapGet("/template-operations/{id:guid}", async (Guid id, TemplateCatalog repo, HttpContext c) =>
            CatalogViews.Operation(c, await repo.Operations.SingleOrDefaultAsync(x => x.Id == id))
                ?? throw new CatalogError(404, "Operation not found"));
        api.MapGet("/provider-templates", InventoryAsync);
    }

    private static void MapWrites(RouteGroupBuilder api)
    {
        api.MapPost("/template-imports", ImportAsync);
        api.MapPost("/template-preview", PreviewAsync);
        api.MapPost("/templates", async (DraftEdit edit, TemplateCatalog repo, HttpContext c, IDataProtectionProvider keys,
            CatalogSettings settings) => CatalogViews.RevisionView(c, await repo.SaveAsync(edit, Actor(c), keys), settings));
        api.MapPost("/templates/{key}/revisions",
            async (string key, DraftEdit edit, TemplateCatalog repo, HttpContext c, IDataProtectionProvider keys,
                CatalogSettings settings) => CatalogViews.RevisionView(c, await repo.SaveAsync(edit, Actor(c), keys, key), settings));
        api.MapPut("/applications/{app}/template-grants/{key}/{locale}",
            (string app, string key, string locale, Decision change, HttpContext c, TemplateCatalog repo) =>
                repo.PublishAsync(app, key, locale, change, Actor(c)));
        MapRevision(api.MapGroup("/template-revisions/{id:guid}"));
    }

    private static void MapRevision(RouteGroupBuilder group)
    {
        group.MapGet("", async (Guid id, TemplateCatalog repo, HttpContext c, CatalogSettings settings) =>
        {
            var r = await repo.FindAsync(id);
            return new
            {
                Revision = CatalogViews.RevisionView(c, r, settings),
                Issues = await repo.InspectAsync(r.Draft, r.SampleType != null, forSubmission: r.Status == "Draft"),
                Operation = CatalogViews.Operation(c, await repo.Operations.Where(x => x.RevisionId == id)
                    .OrderByDescending(x => x.Created).FirstOrDefaultAsync())
            };
        });
        group.MapGet("/impact", ImpactAsync);
        group.MapGet("/history", CatalogViews.HistoryAsync);
        group.MapPut("", async (Guid id, DraftEdit edit, TemplateCatalog repo, HttpContext c, IDataProtectionProvider keys,
            CatalogSettings settings) => CatalogViews.RevisionView(c, await repo.SaveAsync(edit, Actor(c), keys, id: id), settings));
        foreach (var action in new[] { "submit", "sync" })
        {
            group.MapPost("/" + action, async (Guid id, Change change, TemplateCatalog repo, HttpContext c) =>
                Results.Accepted(value: CatalogViews.Operation(c,
                    await repo.QueueAsync(id, change.Version, action == "submit", Actor(c)))));
        }
        foreach (var action in new[] { "disable", "retire" })
        {
            group.MapPost("/" + action, (Guid id, Change change, TemplateCatalog repo, HttpContext c) =>
                repo.StopAsync(id, change.Version, Actor(c), change.Reason, action == "retire"));
        }
    }

    private static string Actor(HttpContext context) => context.User.Identity!.Name!;

    private static async Task<object> PreviewAsync(Draft draft, TemplateCatalog repo) => new
    {
        Issues = await repo.InspectAsync(draft, false),
        Header = TemplateSchema.Preview(draft.Header, draft.HeaderFields),
        Body = TemplateSchema.Preview(draft.Body, draft.BodyFields),
        draft.Footer,
        draft.Buttons
    };

    private static async Task<object[]> InventoryAsync(string name, CatalogClient client, CancellationToken ct)
    {
        var rows = await client.SearchAsync(name, ct);
        return [.. rows.Select(x => new
        {
            x.Id,
            x.Name,
            x.Language,
            x.Status,
            x.Category,
            x.Format,
            Components = x.Components.EnumerateArray().Select(c => new
            {
                type = c.GetProperty("type").GetString(),
                format = c.TryGetProperty("format", out var format) ? format.GetString() : null,
                text = c.TryGetProperty("text", out var text) ? text.GetString() : null,
                buttons = c.TryGetProperty("buttons", out var buttons) ? buttons.EnumerateArray().Select(b => new
                {
                    type = b.GetProperty("type").GetString(),
                    text = b.GetProperty("text").GetString(),
                    url = b.TryGetProperty("url", out var url) && url.GetString()!.EndsWith("{{1}}", StringComparison.Ordinal)
                        ? url.GetString() : null
                }) : null
            })
        })];
    }

    private static async Task<Revision> ImportAsync(Import input, CatalogClient client, TemplateCatalog repo, HttpContext c)
    {
        var inventory = await client.SearchAsync(input.Name, c.RequestAborted);
        var record = inventory.SingleOrDefault(t => t.Id == input.Id && t.Name == input.Name);
        return await repo.ImportAsync(input.Draft, record ?? throw new CatalogError(404, "Mapping unavailable"), Actor(c));
    }

    private static async Task<IResult> Manifest(HttpContext c, CatalogSettings settings, TemplateCatalog repo)
    {
        var app = Authenticate(c, settings, false);
        return app == null ? Results.Unauthorized() : Results.Ok(await repo.ManifestAsync(app));
    }

    private static async Task<IResult> RegisterAsync(HttpContext c, CatalogSettings settings, TemplateCatalog repo, FileRegistration file)
    {
        var app = Authenticate(c, settings, true);
        if (app == null)
        {
            return Results.Unauthorized();
        }
        await repo.RegisterAsync(app, file);
        return Results.NoContent();
    }

    private static async Task<IResult> ProductStatusAsync(HttpContext c, string tenant, Guid id,
        CatalogSettings settings, TemplateCatalog catalog, MessageBridgeDbContext db)
    {
        var app = Authenticate(c, settings, false);
        if (app == null)
        {
            return Results.Unauthorized();
        }
        var product = await catalog.Registered.SingleOrDefaultAsync(x => x.ApplicationId == app);
        if (product == null || !product.Tenants.Contains(tenant))
        {
            return Results.NotFound();
        }
        var result = await ProductStatusQuery(db, settings.Scope, app, tenant, id).SingleOrDefaultAsync();
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    internal sealed record ProductStatus(Guid Id, string MessageId, string MessageType, DateTimeOffset? NextEligibleAt,
        string State, string? Reason, int Version, bool Conflict);

    internal static IQueryable<ProductStatus> ProductStatusQuery(MessageBridgeDbContext db, string scope,
        string app, string tenant, Guid id) =>
        from entry in DeliveryApi.WithFallback(db.Set<WhatsAppDispatch>())
        let d = entry.Dispatch
        join r in db.MessageProcessingRecords on d.ProcessingId equals r.Id
        join view in db.Set<DeliveryView>() on d.Id equals view.DispatchId into views
        from v in views.DefaultIfEmpty()
        where d.Scope == scope && d.Id == id && !d.Legacy && d.ApplicationId == app && d.TenantId == tenant
        select new ProductStatus(d.Id, r.MessageId, r.MessageType,
            v == null ? d.NextEligibleAt : v.NextEligibleAt,
            v == null ? entry.Fallback : v.State,
            v == null ? d.Reason : v.Reason, v == null ? 0 : v.Version, v != null && v.Conflict);

    private static async Task<IResult> RenewalAsync(HttpContext c, CatalogSettings settings,
        Infrastructure.Governance.ContactPolicy policy, Infrastructure.Governance.ContactPolicy.Lookup query)
    {
        var app = Authenticate(c, settings, true);
        return app == null ? Results.Unauthorized() : Results.Ok(new { barrier = await policy.RenewalAsync(app, query) });
    }

    private static async Task<IResult> ContactAsync(HttpContext c, CatalogSettings settings,
        Infrastructure.Governance.ContactPolicy policy, Contracts.V2.ContactUpdate input)
    {
        var app = Authenticate(c, settings, true);
        if (app == null)
        {
            return Results.Unauthorized();
        }
        await policy.UpdateAsync(app, input);
        return Results.NoContent();
    }

    private static string? Authenticate(HttpContext c, CatalogSettings settings, bool register)
    {
        var auth = c.Request.Headers.Authorization.ToString();
        string? matched = null;
        foreach (var (app, binding) in settings.Bindings)
        {
            var variable = register ? binding.RegistrationKeyVariable : binding.ManifestKeyVariable;
            if (variable.Length > 0 &&
                Environment.GetEnvironmentVariable(variable) is { Length: >= 32 } key &&
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth), Encoding.UTF8.GetBytes("Bearer " + key)))
            {
                if (matched != null)
                {
                    return null;
                }
                matched = app;
            }
        }
        return matched;
    }

    private static async Task<object> ImpactAsync(Guid id, TemplateCatalog repo, MessageBridgeDbContext db, HttpContext c)
    {
        var r = await repo.FindAsync(id);
        if (!CatalogViews.Admin(c))
        {
            return await CatalogViews.AssignmentsAsync(repo, r);
        }
        var grants = await repo.Grants.Where(g => g.Key == r.Key && g.Variant == r.Variant && g.Locale == r.Locale).ToListAsync();
        var ids = grants.Select(g => g.Current).ToArray();
        var current = await repo.Revisions.Where(x => ids.Contains(x.Id)).ToListAsync();
        var waiting = await db.Set<WhatsAppDispatch>().Where(d => d.Scope == r.Scope && d.State == "Preparing")
            .GroupBy(d => d.GrantId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var apps = await repo.Products.OrderBy(a => a.ApplicationId).ToListAsync();
        return new
        {
            AsOf = DateTimeOffset.UtcNow,
            Usage = await db.Set<WhatsAppDispatch>().Where(d => d.Scope == r.Scope && d.RevisionId == r.Id)
                .GroupBy(d => new { d.ApplicationId, d.State })
                .Select(g => new { g.Key.ApplicationId, g.Key.State, Count = g.Count() }).ToListAsync(),
            Rows = apps.Select(a =>
            {
                var grant = grants.SingleOrDefault(g => g.ApplicationId == a.ApplicationId);
                var prior = current.SingleOrDefault(x => x.Id == grant?.Current);
                return new
                {
                    a.ApplicationId,
                    Grant = grant,
                    Current = prior?.Number,
                    Previous = prior?.Draft,
                    Waiting = waiting.FirstOrDefault(w => w.Key == grant?.Id)?.Count ?? 0
                };
            })
        };
    }

    private static async Task<object> ListAsync([AsParameters] Filters f, TemplateCatalog repo, CatalogSettings settings, HttpContext c)
    {
        var admin = CatalogViews.Admin(c);
        var apps = await repo.Products.OrderBy(p => p.ApplicationId).Select(p => p.ApplicationId).ToListAsync();
        var grants = await repo.Grants.Where(g => g.Current != null &&
            repo.Revisions.Any(r => r.Id == g.Current && r.Stop == null)).ToListAsync();
        var revisions = repo.Revisions.AsNoTracking();
        if (!string.IsNullOrEmpty(f.Locale))
        {
            revisions = revisions.Where(x => x.Locale == f.Locale);
        }
        if (!string.IsNullOrEmpty(f.Variant))
        {
            revisions = revisions.Where(x => x.Variant == f.Variant);
        }
        var all = await revisions.Select(r => new
        {
            r.Key,
            r.Locale,
            r.Variant,
            r.Id,
            r.Number,
            r.Status,
            r.Stop,
            ProviderName = admin ? r.ProviderName : "",
            r.Content,
            r.Observed,
            r.Changed
        }).ToListAsync();
        var rows = all.GroupBy(x => (x.Key, x.Locale, x.Variant)).Select(group =>
        {
            var latest = group.MaxBy(x => x.Number)!;
            var active = grants.Where(g => group.Any(r => r.Id == g.Current))
                .ToDictionary(g => g.ApplicationId, g => group.Single(x => x.Id == g.Current).Number);
            var name = System.Text.Json.JsonSerializer.Deserialize<Draft>(latest.Content)!.Name;
            return new
            {
                latest.Id,
                latest.Key,
                latest.Locale,
                latest.Variant,
                latest.Number,
                Name = name,
                State = latest.Stop ?? latest.Status,
                latest.Observed,
                Stale = latest.Observed < DateTimeOffset.UtcNow.AddMinutes(-settings.FreshMinutes),
                Active = active,
                Changed = group.Max(r => r.Changed),
                Match = string.IsNullOrEmpty(f.Search) || group.Any(x =>
                    (x.Key + " " + name + " " + x.ProviderName).Contains(f.Search, StringComparison.OrdinalIgnoreCase))
            };
        }).Where(x => x.Match && (string.IsNullOrEmpty(f.Status) || x.State == f.Status) &&
            (string.IsNullOrEmpty(f.Application) || x.Active.ContainsKey(f.Application)) &&
            (string.IsNullOrEmpty(f.Publication) || (x.Active.Count > 0) == (f.Publication == "Published")))
            .OrderByDescending(x => x.Changed).ThenBy(x => x.Id).Skip(Math.Max(0, f.Cursor ?? 0)).Take(26).ToArray();
        return new { Apps = apps, Rows = rows.Take(25), More = rows.Length > 25 };
    }
}
