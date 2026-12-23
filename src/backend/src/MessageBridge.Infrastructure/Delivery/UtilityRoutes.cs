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
        if (settings.Bindings.Count > 0 || services.Any(s => s.ServiceType == typeof(IApplicationProtector)))
        {
            services.AddHostedService<PreparationSweep>();
        }
    }

    private static bool CanonicalKey(string value)
    {
        Span<byte> bytes = stackalloc byte[32];
        return Convert.TryFromBase64String(value, bytes, out var length) && length == 32 && Convert.ToBase64String(bytes) == value;
    }

    internal static SendUtilityCommand Open(UtilityJob job, Binding binding)
    {
        var bytes = OpenBytes(new UtilityEnvelope(job.Ciphertext), job.Route, binding);
        return SendUtilityCommand.Parser.ParseFrom(bytes);
    }

    internal static byte[] OpenBytes(UtilityEnvelope envelope, string route, Binding binding)
    {
        return OpenBytes(envelope, route, binding, out _);
    }

    internal static byte[] OpenBytes(UtilityEnvelope envelope, string route, Binding binding, out int version)
    {
        foreach (var number in binding.Managed ? binding.Secrets.Keys.AsEnumerable() :
            binding.PreviousKeyVariables.Keys.Prepend(binding.KeyVersion))
        {
            version = number;
            if (binding.Secret(version) is not string key)
            {
                continue;
            }
            try
            {
                return UtilityWire.Unprotect(envelope, route, key);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // An in-flight envelope can still be authenticated by an explicitly overlapping version.
            }
        }
        throw new System.Security.Cryptography.CryptographicException("Unrecognized utility key");
    }

    private static bool ValidOverlap(Binding binding, HashSet<string> keys, string digest)
    {
        return binding.KeyVersion > 0 && binding.PreviousKeyVariables.All(pair => pair.Key > 0 && pair.Key < binding.KeyVersion &&
            Environment.GetEnvironmentVariable(pair.Value) is string old && old != digest && CanonicalKey(old) && keys.Add(old));
    }

    internal static void Configure(IRabbitMqBusFactoryConfigurator bus, IBusRegistrationContext context,
        CatalogSettings settings, string prefix)
    {
        if (settings.Rules.Enabled && (prefix != settings.Environment || !UtilityWire.ValidId(prefix)))
        {
            throw new InvalidOperationException("Governed ingress and status routes require the same environment");
        }
        ConfigureMigration(bus, context, settings, prefix);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (app, binding) in settings.Bindings)
        {
            if (!UtilityWire.ValidApp(app) || string.IsNullOrWhiteSpace(prefix) ||
                string.IsNullOrEmpty(binding.KeyVariable) || settings.Sender.DigestKey is not { Length: >= 32 } ||
                settings.Sender.Mode is not (Providers.WhatsAppMode.MetaTest or Providers.WhatsAppMode.Simulated or
                    Providers.WhatsAppMode.MetaLive) ||
                Environment.GetEnvironmentVariable(binding.KeyVariable) is not string key ||
                key == settings.Sender.DigestKey || !CanonicalKey(key) || !keys.Add(key) ||
                !ValidOverlap(binding, keys, settings.Sender.DigestKey))
            {
                throw new InvalidOperationException("Missing utility route or secret.");
            }
            var name = UtilityWire.Route(app);
            bus.ReceiveEndpoint($"{prefix}-{name}", e =>
            {
                e.ConfigureConsumeTopology = false;
                e.PublishFaults = !settings.Rules.Enabled;
                e.UseMessageRetry(r => r.Immediate(2));
                if (settings.Rules.Enabled)
                {
                    e.Handler<ContactEnvelope>(c => ControlAsync(c, context, settings, app, prefix));
                }
                e.Handler<UtilityEnvelope>(c => ConsumeAsync(c, context, settings, app, prefix));
            });
        }
    }

    internal static async Task ControlAsync(ConsumeContext<ContactEnvelope> c, IBusRegistrationContext context,
        CatalogSettings settings, string app, string prefix)
    {
        ValidateHeaders(app, prefix, c.Headers.GetAll(), c.ResponseAddress, c.FaultAddress);
        var route = prefix + ":" + UtilityWire.Route(app) + ":contact";
        using var scope = context.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Persistence.MessageBridgeDbContext>();
        var (plain, version, binding) = await ApplicationAccess.OpenEnvelopeAsync(db, settings, app,
            new UtilityEnvelope(c.Message.Payload), route, c.CancellationToken);
        var input = System.Text.Json.JsonSerializer.Deserialize<ContactUpdate>(plain)
            ?? throw new InvalidDataException("Invalid control envelope");
        await new Governance.ContactPolicy(db, settings).UpdateAsync(app, input, binding.Managed ? version : null);
    }

    internal static async Task ConsumeAsync(ConsumeContext<UtilityEnvelope> c, IBusRegistrationContext context,
        CatalogSettings settings, string app, string prefix)
    {
        if (settings.Rules.Enabled || settings.Runtime.ContainsKey(app))
        {
            ValidateHeaders(app, prefix, c.Headers.GetAll(), c.ResponseAddress, c.FaultAddress);
        }
        using var scope = context.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var job = new UtilityJob(app, prefix + ":" + UtilityWire.Route(app), c.Message.Payload);
        using var span = Reporting.OperationsMetrics.Receive(c.Headers.Get<string>("x-traceparent"));
        var outcome = await handler.InvokeAsync<ErrorOr<string>>(job, c.CancellationToken);
        if (outcome.IsError)
        {
            throw new InvalidDataException("Invalid utility envelope.");
        }
    }

    internal static void ValidateHeaders(string app, string prefix, IEnumerable<KeyValuePair<string, object>> headers,
        Uri? response, Uri? fault)
    {
        // Utility dispatch is one-way. No producer can nominate a destination for outcome or fault traffic.
        if (response != null || fault != null)
        {
            throw new InvalidDataException("Unexpected utility return address.");
        }
        foreach (var (key, value) in headers)
        {
            var expected = key.ToLowerInvariant() switch
            {
                "x-application-id" or "applicationid" or "x-application" or "application-id" => app,
                "x-environment" => prefix,
                "routing-key" => UtilityWire.Route(app),
                "reply-to" or "replyto" or "responseaddress" or "faultaddress" =>
                    throw new InvalidDataException("Unexpected utility return address."),
                _ => null
            };
            if (expected != null && !expected.Equals(value))
            {
                throw new InvalidDataException("Inconsistent utility route.");
            }
        }
    }

    private static void ConfigureMigration(IRabbitMqBusFactoryConfigurator bus, IBusRegistrationContext context,
        CatalogSettings settings, string prefix)
    {
        if (settings.Rules.MigrationApplication is string migration)
        {
            if (!settings.Rules.Enabled || !settings.Bindings.ContainsKey(migration))
            {
                throw new InvalidOperationException("A migration route requires a single governed application");
            }
            bus.ReceiveEndpoint($"{prefix}-migration-{migration}", endpoint =>
            {
                endpoint.ConfigureConsumeTopology = false;
                endpoint.PublishFaults = false;
                endpoint.Handler<Contracts.V1.SendWhatsAppMessageCommand>(async c =>
                {
                    using var scope = context.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<Persistence.MessageBridgeDbContext>();
                    await new Governance.LegacyIntake(db, settings).ReceiveAsync(migration, c.Message);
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
