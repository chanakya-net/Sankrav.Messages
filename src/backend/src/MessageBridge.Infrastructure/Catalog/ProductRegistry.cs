using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Catalog;

public sealed partial class TemplateCatalog
{
    // Provision only from server-side bindings.
    public async Task ProvisionProductAsync(string app, string actor = "system", string? reason = null)
    {
        if (settings.Sender.Mode is not (WhatsAppMode.MetaTest or WhatsAppMode.Simulated or WhatsAppMode.MetaLive) ||
            !UtilityWire.ValidId(settings.Environment) || !UtilityWire.ValidApp(app) ||
            !settings.Bindings.TryGetValue(app, out var binding))
        {
            throw new ArgumentException("Specify a configured application in this environment.");
        }
        var tenants = binding.Tenants.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var prefixes = binding.Prefixes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (tenants.Length == 0 || !tenants.All(UtilityWire.ValidId) || prefixes.Any(p => !TemplateSchema.Trusted(p, prefixes)))
        {
            throw new ArgumentException("Supply explicit tenant identifiers and approved HTTPS prefixes for this product.");
        }
        await using var tx = await LockAsync();
        var existing = await db.Set<Product>().SingleOrDefaultAsync(p => p.Scope == settings.Scope && p.ApplicationId == app);
        if (existing == null)
        {
            db.Add(new Product { Scope = settings.Scope, ApplicationId = app, Tenants = tenants, Prefixes = prefixes });
        }
        else
        {
            if (existing.CredentialVersion > 0 || !existing.Enabled || existing.Tenants.Except(tenants, StringComparer.Ordinal).Any() ||
                !prefixes.SequenceEqual(existing.Prefixes.Order(StringComparer.Ordinal)))
            {
                throw new InvalidOperationException(
                    "Only enabled products can add shops. Keep all existing tenants and the same approved prefixes.");
            }
            if (tenants.Length == existing.Tenants.Length)
            {
                return;
            }
            existing.Tenants = tenants;
        }
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = actor,
            Reason = reason,
            ApplicationId = app,
            Action = existing == null ? "Product provisioned" : "Product tenants added"
        });
        await CommitAsync(tx);
    }
}
