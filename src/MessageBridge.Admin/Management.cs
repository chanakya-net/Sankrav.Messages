using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class Management
{
    internal sealed record Reason(string ReasonText);

    internal static void Map(RouteGroupBuilder api)
    {
        ReportApi.Map(api);
        TeamApi.Map(api);
        api.MapGet("/applications", ApplicationsAsync);
        api.MapPost("/applications/{app}/register", async (string app, Reason input, TemplateCatalog repo, HttpContext c) =>
        {
            if (string.IsNullOrWhiteSpace(input.ReasonText) || input.ReasonText.Length > 160 ||
                input.ReasonText.Any(char.IsControl) || input.ReasonText.Contains("://", StringComparison.Ordinal))
            {
                throw new CatalogError(400, "Provide a short reason");
            }
            await repo.ProvisionProductAsync(app, c.User.Identity!.Name!, input.ReasonText);
            return Results.NoContent();
        });
        api.MapGet("/audit", AuditAsync);
        api.MapGet("/statements", async (MonthlyClose close) => await close.History.AsNoTracking()
            .OrderByDescending(s => s.Frozen).ThenByDescending(s => s.Id).Take(100).ToListAsync());
        api.MapPost("/statements/preview", (MonthlyClose close, Invoice input, HttpContext c) =>
            close.ImportAsync(input, c.User.Identity!.Name!, true));
        api.MapPost("/statements", (MonthlyClose close, Invoice input, HttpContext c) =>
            close.ImportAsync(input, c.User.Identity!.Name!, false));
        api.MapPost("/statements/{id:long}/release", (long id, MonthlyClose close, Reason input, HttpContext c) =>
            close.ReleaseAsync(id, c.User.Identity!.Name!, input.ReasonText));
    }

    internal static async Task<object> AuditAsync(TemplateCatalog repo, Accounts accounts, CatalogSettings settings,
        MessageBridgeDbContext db) => new
        {
            Access = await db.Set<Infrastructure.Identity.AccessEvent>().AsNoTracking().Where(e => e.Scope == settings.Scope)
                .OrderByDescending(e => e.At).ThenBy(e => e.Id).Take(100)
                .Select(e => new
                {
                    e.Actor,
                    e.ActorId,
                    e.TargetId,
                    TargetAlias = db.Set<OperatorAccount>().Where(a => a.Scope == settings.Scope && a.Id == e.TargetId)
                        .Select(a => a.Login).FirstOrDefault() ??
                        db.Set<Infrastructure.Identity.OperatorInvitation>().Where(i => i.Scope == settings.Scope && i.Id == e.InvitationId)
                            .Select(i => i.Alias).FirstOrDefault(),
                    e.InvitationId,
                    e.Role,
                    e.At,
                    e.Previous,
                    e.State,
                    e.Reason,
                    e.OperationId
                })
                .ToListAsync(),
            History = await repo.History.OrderByDescending(x => x.At).Take(100).ToListAsync(),
            Contacts = await accounts.ContactHistoryAsync(),
            Paused = await repo.Revisions.Where(r => r.Stop != null || r.Status == "Paused")
                .Select(r => new { r.Key, r.Number, r.Stop, r.Status, r.Changed }).Take(100).ToListAsync(),
            Reviews = await db.Set<DeliveryReview>().Where(r => db.Set<WhatsAppDispatch>()
                .Any(d => d.Scope == settings.Scope && d.Id == r.DispatchId))
                .OrderByDescending(r => r.At).Take(100).ToListAsync()
        };

    private static async Task<object> ApplicationsAsync(TemplateCatalog repo, CatalogSettings settings, MessageBridgeDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var balances = await db.Set<Allocation>().AsNoTracking().Where(p => p.Scope == settings.Scope &&
            p.Start <= now && now < p.End).ToListAsync();
        return new
        {
            AsOf = now,
            Configured = settings.Bindings.Keys,
            Products = await repo.Registered.OrderBy(p => p.ApplicationId)
                .Select(p => new { p.ApplicationId, p.Enabled, p.Tenants }).ToListAsync(),
            Grants = await repo.Grants.AsNoTracking().ToListAsync(),
            Balances = balances,
            Periods = await db.Set<Allocation>().Where(p => p.Scope == settings.Scope)
                .OrderByDescending(p => p.Start).Take(200).ToListAsync(),
            Freezes = await db.Set<Statement>().Where(s => s.Scope == settings.Scope && s.Frozen)
                .Select(s => s.Application).Distinct().ToListAsync()
        };
    }
}
