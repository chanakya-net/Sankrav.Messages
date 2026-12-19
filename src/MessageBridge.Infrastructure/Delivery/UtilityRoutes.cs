using ErrorOr;
using FluentValidation;
using MassTransit;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace MessageBridge.Infrastructure.Delivery;

internal static class UtilityRoutes
{
    internal static void Register(IServiceCollection services, CatalogSettings settings)
    {
        services.AddSingleton(settings);
        services.AddSingleton<IValidator<UtilityJob>, UtilityValidator>();
        services.AddScoped<TemplateCatalog>();
        services.AddHttpClient<CatalogClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddScoped<SubmitUtility>(sp => sp.GetRequiredService<Providers.MetaCloudApiSender>().SubmitAsync);
        services.AddScoped<UtilityDelivery>();
        services.AddSingleton<IUtilityDelivery, UtilityExecutor>();
        services.AddSingleton<IPrivateFiles, AzureFiles>();
        services.AddHttpClient<MediaClient>(c => c.Timeout = TimeSpan.FromSeconds(45))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
                new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        if (settings.Bindings.Count > 0)
        {
            services.AddHostedService<PreparationSweep>();
        }
    }

    private static bool CanonicalKey(string value)
    {
        Span<byte> bytes = stackalloc byte[32];
        return Convert.TryFromBase64String(value, bytes, out var length) && length == 32 && Convert.ToBase64String(bytes) == value;
    }

    internal static void Configure(IRabbitMqBusFactoryConfigurator bus, IBusRegistrationContext context,
        CatalogSettings settings, string prefix)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (app, binding) in settings.Bindings)
        {
            if (!UtilityWire.ValidApp(app) || string.IsNullOrWhiteSpace(prefix) ||
                string.IsNullOrEmpty(binding.KeyVariable) || settings.Sender.DigestKey is not { Length: >= 32 } ||
                settings.Sender.Mode is not (Providers.WhatsAppMode.MetaTest or Providers.WhatsAppMode.Simulated) ||
                Environment.GetEnvironmentVariable(binding.KeyVariable) is not string key ||
                key == settings.Sender.DigestKey || !CanonicalKey(key) || !keys.Add(key))
            {
                throw new InvalidOperationException("Missing utility test route or secret.");
            }
            var name = UtilityWire.Route(app);
            bus.ReceiveEndpoint($"{prefix}-{name}", e =>
            {
                e.ConfigureConsumeTopology = false;
                e.UseMessageRetry(r => r.Immediate(2));
                e.Handler<UtilityEnvelope>(async c =>
                {
                    using var scope = context.CreateScope();
                    var handler = scope.ServiceProvider.GetRequiredService<IMessageBus>();
                    var job = new UtilityJob(app, prefix + ":" + name, c.Message.Payload);
                    var outcome = await handler.InvokeAsync<ErrorOr<string>>(job, c.CancellationToken);
                    if (outcome.IsError)
                    {
                        throw new InvalidDataException("Invalid utility envelope.");
                    }
                });
            });
        }
    }
}

// Each Wolverine invocation owns a new unit of work, independent of the broker's retry scope.
public sealed class UtilityExecutor(IServiceScopeFactory factory) : IUtilityDelivery
{
    public async Task<string> DeliverAsync(UtilityJob job, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var scope = factory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UtilityDelivery>().DeliverAsync(job, token);
    }
}
