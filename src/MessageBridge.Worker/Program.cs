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

public partial class Program;
