using MassTransit;
using MessageBridge.Contracts.V2;
using Google.Protobuf.WellKnownTypes;
using MessageBridge.Contracts.V1;
using MessageBridge.Publisher;
using MessageBridge.Publisher.EntityFrameworkCore;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using MessageBridge.Publisher.Requests;
using MessageBridge.SampleClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MessageBridge.SampleClient;

internal static class SamplePublisher
{
    internal static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMassTransit(bus => bus.UsingRabbitMq((_, cfg) =>
            cfg.Host("127.0.0.1", ushort.Parse(Environment.GetEnvironmentVariable("RABBITMQ_PORT") ?? "5672"), "/", h =>
            {
                h.Username(Environment.GetEnvironmentVariable("RABBITMQ_USERNAME") ?? "bridge");
                h.Password(Environment.GetEnvironmentVariable("RABBITMQ_PASSWORD") ?? "bridge-local");
                h.PublisherConfirmation = true;
            })));
        services.AddMessageBridgePublisher(o =>
        {
            o.UtilityApplication = Environment.GetEnvironmentVariable("BRIDGE_APP") ?? "retail";
            o.UtilityKeyVariable = "BRIDGE_UTILITY_KEY";
            o.DefaultTenantId = "local-test";
            o.EnvironmentPrefix = Environment.GetEnvironmentVariable("BRIDGE_PREFIX") ?? "local";
        });
        services.AddDbContextFactory<SampleDbContext>(o => o.UseInMemoryDatabase("sample"));
        services.AddMessageBridgeOutboxPublisher<SampleDbContext>(_ => { });

        return services.BuildServiceProvider(validateScopes: true);
    }

    internal static SendUtilityCommand Receipt(SendWhatsAppMessageRequest request) => new()
    {
        ApplicationId = Environment.GetEnvironmentVariable("BRIDGE_APP") ?? "retail",
        TenantId = "shop-demo",
        MessageId = request.MessageId!,
        PhoneNumber = request.PhoneNumber,
        TemplateId = "payment_received",
        LanguageCode = "en-US",
        TransactionRef = "sale-1042",
        ConsentRef = "consent-demo-7",
        ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.Parse(
            Environment.GetEnvironmentVariable("BRIDGE_EXPIRES_UTC") ?? throw new InvalidOperationException("Set BRIDGE_EXPIRES_UTC."),
            System.Globalization.CultureInfo.InvariantCulture)),
        BodyParameters =
        {
            new ComponentValue { Name = "merchant", Value = "Demo Store" },
            new ComponentValue { Name = "amount", Value = "INR 1,250.00" },
            new ComponentValue { Name = "date", Value = "15 January 2027" },
            new ComponentValue { Name = "receipt", Value = "R-17" }
        }
    };

    internal static async Task<bool> EnqueueAsync(
        IServiceProvider provider, SendWhatsAppMessageRequest request, bool utility, CancellationToken token)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        var result = utility
            ? await writer.EnqueueUtilityAsync(Receipt(request), token)
            : await writer.EnqueueWhatsAppAsync(request, token);
        if (result.IsError)
        {
            return false;
        }

        await db.SaveChangesAsync(token);
        var dispatcher = scope.ServiceProvider.GetServices<IHostedService>()
            .OfType<MessageBridgeOutboxDispatcherHostedService<SampleDbContext>>().Single();
        await dispatcher.StartAsync(token);
        try
        {
            while (!await db.MessageBridgeOutbox.AnyAsync(x => x.PublishedAtUtc != null, token))
            {
                await Task.Delay(100, token);
            }
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
        return true;
    }
}
