using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class BudgetApi
{
    internal sealed record Review(string Reason);
    private sealed record Page(long After, long Through);

    internal static void Map(RouteGroupBuilder api)
    {
        var group = api.MapGroup("/applications/{app}");
        group.MapGet("/budget", (string app, Accounts accounts) => accounts.SummaryAsync(app));
        group.MapPut("/budget", (string app, BudgetChange body, Accounts accounts, HttpContext context) =>
            body.Kind == "Limit" ? accounts.ChangeAsync(app, body, context.User.Identity!.Name!) :
                throw new CatalogError(400, "Expected a limit"));
        group.MapPost("/adjustments", (string app, BudgetChange body, Accounts accounts, HttpContext context) =>
            body.Kind != "Limit" && Guid.TryParse(context.Request.Headers["Idempotency-Key"], out var id) && body.OperationId == id
                ? accounts.ChangeAsync(app, body, context.User.Identity!.Name!) : throw new CatalogError(400, "Check adjustment key"));
        group.MapPost("/review/{id:guid}", (string app, Guid id, Review body, Accounts accounts, HttpContext context) =>
            accounts.ReviewAsync(app, id, context.User.Identity!.Name!, body.Reason));
        group.MapGet("/ledger", LedgerAsync);
        group.MapPut("/access", ChangeAccessAsync);
        api.MapGet("/meta-rates", (MetaRates rates) => rates.ListAsync());
        api.MapPost("/meta-rates", async (MetaRateEdit body, MetaRates rates, HttpContext c) =>
        {
            await rates.AddAsync(body, c.User.Identity!.Name!);
            return Results.NoContent();
        });
    }

    internal sealed record Access(bool Enabled, string Reason);

    private static async Task<IResult> ChangeAccessAsync(string app, Access body, HttpContext c,
        TemplateCatalog catalog, CatalogSettings settings, MessageBridgeDbContext db)
    {
        if (string.IsNullOrWhiteSpace(body.Reason) || body.Reason.Length > 160 || body.Reason.Any(char.IsControl))
        {
            throw new CatalogError(400, "Reason required");
        }
        await using var tx = await catalog.LockAsync();
        var product = await db.Set<Product>().SingleOrDefaultAsync(p => p.Scope == settings.Scope && p.ApplicationId == app)
            ?? throw new CatalogError(404, "Unknown application");
        if (product.CredentialVersion > 0 && body.Enabled && !product.Enabled)
        {
            if (!await catalog.Credentials.AnyAsync(k => k.ApplicationId == app && !k.Revoked && k.Until == null))
            {
                throw new CatalogError(409, "Issue a new key before allowing sending.");
            }
            product.AcceptAfter = DateTimeOffset.UtcNow;
        }
        product.Enabled = body.Enabled;
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = c.User.Identity!.Name!,
            ApplicationId = app,
            Action = body.Enabled ? "Product enabled" : "Product disabled",
            Reason = body.Reason
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.NoContent();
    }

    internal sealed record Query(string App, Guid Period, string? Cursor);

    private static async Task<object> LedgerAsync([AsParameters] Query query, Accounts accounts, MessageBridgeDbContext db,
        CatalogSettings settings, IDataProtectionProvider provider)
    {
        var protector = provider.CreateProtector("budget.cursor", settings.Scope, query.App, query.Period.ToString("N"));
        Page page;
        if (query.Cursor == null)
        {
            var through = await db.Set<Posting>().Where(p => p.Period == query.Period).MaxAsync(p => (long?)p.Id);
            page = new Page(0, through ?? 0);
        }
        else
        {
            try
            {
                page = JsonSerializer.Deserialize<Page>(protector.Unprotect(query.Cursor))!;
            }
            catch (CryptographicException)
            {
                throw new CatalogError(400, "Invalid ledger cursor");
            }
        }
        var rows = await accounts.HistoryAsync(query.App, query.Period, page.After, page.Through);
        var next = rows.Count > 50 ? protector.Protect(JsonSerializer.Serialize(page with { After = rows[49].Id })) : null;
        return new { Entries = rows.Take(50), Next = next };
    }
}
