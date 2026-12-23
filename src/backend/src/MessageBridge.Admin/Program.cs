using MessageBridge.Admin;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Catalog;

var builder = WebApplication.CreateBuilder(args);
Hosting.Register(builder);
await using var app = builder.Build();
_ = app.Services.GetService<System.Security.Cryptography.X509Certificates.X509Certificate2>();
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
    if (args[0] is "identity-reconcile" or "identity-approve-test" && scope.ServiceProvider.GetService<AssignedIdentity>() is { } assigned)
    {
        await assigned.RefreshAsync(CancellationToken.None);
    }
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
