using MessageBridge.Application.Handlers;
using MessageBridge.Infrastructure;
using MessageBridge.Worker;
using MessageBridge.Worker.Observability;
using Wolverine;

if (args is ["--check-ready"])
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
    using var response = await client.GetAsync("http://127.0.0.1:8080/health/ready");
    Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    return;
}

var builder = WebApplication.CreateBuilder(args);

if (args is ["reconcile", "--rebuild", "--dry-run" or "--apply"])
{
    await Reconcile.RunAsync(builder.Configuration, args[2] == "--dry-run", rebuild: true);
    return;
}
if (args is ["reconcile", "--preview", var reference] && Guid.TryParse(reference, out var id))
{
    await Reconcile.RunAsync(builder.Configuration, true, id);
    return;
}
if (args is ["reconcile", "--dry-run"] or ["reconcile", "--apply"])
{
    await Reconcile.RunAsync(builder.Configuration, args[1] == "--dry-run");
    return;
}
if (args is ["reconcile", ..])
{
    throw new ArgumentException("Specify reconcile --dry-run, --preview DISPATCH_ID or --apply.");
}

if (args is ["reports", "--rebuild"])
{
    await using var pool = ReportingService.Pool(builder.Configuration);
    await ReportingService.RunAsync(pool, MessageBridge.Infrastructure.Catalog.CatalogSettings.Load(builder.Configuration),
        true, CancellationToken.None);
    return;
}
if (builder.Configuration.GetValue<bool>("Reporting:Enabled"))
{
    builder.Services.AddHostedService<ReportingService>();
}

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddMessageBridgeObservability(builder.Configuration);
builder.Services.AddWolverine(opts =>
{
    opts.Discovery.IncludeAssembly(typeof(SendWhatsAppMessageHandler).Assembly);
});

var observabilityOptions = new ObservabilityOptions();
builder.Configuration.GetSection(ObservabilityOptions.SectionName).Bind(observabilityOptions);
builder.Logging.AddMessageBridgeOpenTelemetryLogging(observabilityOptions);

var app = builder.Build();
app.Services.ValidateWorkerRuntimeDependencies();

app.MapMessageBridgeHealthAndMetrics();

app.Run();
