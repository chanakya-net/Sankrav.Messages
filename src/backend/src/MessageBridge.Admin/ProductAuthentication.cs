using System.Security.Cryptography;
using System.Text;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using MessageBridge.Infrastructure.Catalog;

namespace MessageBridge.Admin;

internal static class ProductAuthentication
{
    internal static async Task<IResult> StatusAsync(HttpContext c, string messageId, CatalogSettings settings,
        TemplateCatalog catalog, MessageBridgeDbContext db)
    {
        var app = await AuthenticateAsync(c, settings, false);
        if (app == null)
        {
            return Results.Unauthorized();
        }
        var id = await (from r in db.MessageProcessingRecords
                        join d in db.Set<WhatsAppDispatch>() on r.Id equals d.ProcessingId
                        where r.DispatchScope == settings.Scope && r.ApplicationId == app && r.TenantId == "" &&
                            r.MessageId == messageId && r.MessageType == nameof(Contracts.V2.SendUtilityCommand) &&
                            d.CredentialVersion != null
                        select d.Id).SingleOrDefaultAsync();
        if (id == Guid.Empty || !await catalog.Registered.AnyAsync(p => p.ApplicationId == app && p.CredentialVersion > 0))
        {
            return Results.NotFound();
        }
        var status = await CatalogApi.ProductStatusQuery(db, settings.Scope, app, "", id).SingleOrDefaultAsync();
        return status == null ? Results.NotFound() : Results.Ok(status);
    }

    internal static async Task<string?> AuthenticateAsync(HttpContext c, CatalogSettings settings, bool register)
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
        if (matched != null || !auth.StartsWith("Bearer ", StringComparison.Ordinal) || auth.Length != 51)
        {
            return matched;
        }
        return await c.RequestServices.GetRequiredService<TemplateCatalog>().IdentifyAsync(auth[7..], register);
    }
}
