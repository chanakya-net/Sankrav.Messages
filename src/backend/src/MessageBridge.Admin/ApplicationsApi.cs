using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class ApplicationsApi
{
    internal static void Map(RouteGroupBuilder api)
    {
        foreach (var action in new[] { "create", "edit" })
        {
            api.MapPost("/applications/{app}/" + action, (string app, ApplicationEdit body, HttpContext c, TemplateCatalog catalog) =>
                ChangeAsync(catalog, app, action, body, c));
        }
        foreach (var action in new[] { "rotate", "revoke" })
        {
            api.MapPost("/applications/{app}/" + action, (string app, CredentialChange body, HttpContext c, TemplateCatalog catalog) =>
                ChangeAsync(catalog, app, action, new ApplicationEdit("", "", false, body.Reason, Version: body.Version), c));
        }
        api.MapGet("/applications/{app}/activity", ActivityAsync);
    }

    private static async Task<IResult> ChangeAsync(TemplateCatalog catalog, string app, string action,
        ApplicationEdit body, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var protector = context.RequestServices.GetService<IApplicationProtector>() ??
            throw new CatalogError(503, "Application key protection is unavailable in this environment.");
        try
        {
            var result = await catalog.ManageAsync(app, body, action, context.User.Identity!.Name!, protector, context.RequestAborted);
            return result == null ? Results.NoContent() : Results.Ok(result);
        }
        catch (Exception e) when (e is Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException
            or System.Security.Cryptography.CryptographicException or IOException)
        {
            throw new CatalogError(503, "Could not protect the application key. Check the wrapping service.", cause: e);
        }
    }

    private static async Task<object> ActivityAsync(string app, TemplateCatalog catalog, MessageBridgeDbContext db,
        CatalogSettings settings)
    {
        if (!await catalog.Registered.AnyAsync(p => p.ApplicationId == app))
        {
            throw new CatalogError(404, "Unknown application.");
        }
        var rows = db.Set<WhatsAppDispatch>().Where(d => d.Scope == settings.Scope && d.ApplicationId == app);
        return new
        {
            Changes = await catalog.History.Where(a => a.ApplicationId == app).OrderByDescending(a => a.At)
                .Select(a => new { a.Action, a.Actor, a.Reason, a.At }).Take(30).ToListAsync(),
            Messages = await (from d in rows
                              join r in db.MessageProcessingRecords on d.ProcessingId equals r.Id
                              orderby r.CreatedAt descending
                              select new { d.Id, d.Purpose, d.State, d.Reason, r.CreatedAt }).Take(30).ToListAsync()
        };
    }

    internal static async Task<object[]> ListAsync(TemplateCatalog catalog, MessageBridgeDbContext db, CatalogSettings settings)
    {
        var now = DateTimeOffset.UtcNow;
        var start = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var usage = from a in db.Set<WhatsAppAttempt>()
                    join d in db.Set<WhatsAppDispatch>() on a.DispatchId equals d.Id
                    where d.Scope == settings.Scope && a.StartedAt >= start
                    group a by d.ApplicationId into bucket
                    select new { Id = bucket.Key, Count = bucket.Count(), Last = bucket.Max(x => x.StartedAt) };
        var totals = await usage.ToDictionaryAsync(x => x.Id);
        var keys = await catalog.Credentials.Where(k => k.Until == null).Select(k =>
            new { k.ApplicationId, k.Version, k.Created, k.Revoked, k.Ready, k.Issue, k.BrokerUser })
            .ToDictionaryAsync(k => (k.ApplicationId, k.Version));
        var products = await catalog.Registered.AsNoTracking().OrderBy(p => p.ApplicationId).ToListAsync();
        return [.. products.Select(p =>
        {
            var key = keys.GetValueOrDefault((p.ApplicationId, p.CredentialVersion));
            var total = totals.GetValueOrDefault(p.ApplicationId);
            return new
            {
                p.ApplicationId,
                p.DisplayName,
                p.Description,
                p.Enabled,
                p.Tenants,
                p.Prefixes,
                p.PerSecond,
                p.PerDay,
                p.PerMonth,
                Pricing = p.Priced ? new { p.UtilityPrice, p.AuthenticationPrice, p.MarketingPrice } : null,
                p.CredentialVersion,
                p.SettingsVersion,
                Credential = key,
                ThisMonth = total?.Count ?? 0,
                LastAttempt = total?.Last
            };
        })];
    }
}
