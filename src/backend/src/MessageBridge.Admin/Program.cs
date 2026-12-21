using MessageBridge.Admin;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Catalog;

var builder = WebApplication.CreateBuilder(args);
Hosting.Register(builder);
var app = builder.Build();
if (args is ["product", ..])
{
    if (args.Length != 2)
    {
        throw new ArgumentException("Specify one product identifier.");
    }
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<TemplateCatalog>().ProvisionProductAsync(args[1]);
    return;
}
if (args.Length > 0 && args[0].StartsWith("identity-", StringComparison.Ordinal))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<IdentityProvisioning>().RunAsync(args, Console.Out, CancellationToken.None);
    return;
}
if (args is ["account", ..] or ["disable", ..])
{
    throw new InvalidOperationException("Legacy account commands have been retired.");
}
if (args is ["local-bootstrap"] or ["metatest-bootstrap"] or ["seed"])
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ProductBootstrap>().ProvisionAsync(args);
    return;
}
Hosting.Pipeline(app);
await app.RunAsync();
