using MessageBridge.Admin;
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
if (args is ["local-bootstrap"] or ["metatest-bootstrap"] or ["seed"] or ["account", _] or ["disable", _])
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<OperatorAccess>().ProvisionAsync(args, Console.In);
    return;
}
Hosting.Pipeline(app);
await app.RunAsync();
