using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;

namespace MessageBridge.Admin;

internal sealed class ProductBootstrap(MessageBridgeDbContext db, CatalogSettings settings, IConfiguration config)
{
    internal async Task ProvisionAsync(string[] args)
    {
        if (args is ["metatest-bootstrap"] && TestMessages.Enabled(settings, config))
        {
            await new TemplateCatalog(db, settings).ProvisionProductAsync(TestMessages.Application);
            return;
        }
        if (args is ["local-bootstrap"] or ["seed"] && settings.Environment == "local" && settings.Simulation)
        {
            await CatalogFixtures.SeedAsync(db, settings);
            return;
        }
        throw new InvalidOperationException("Product bootstrap is restricted to its isolated environment.");
    }
}
