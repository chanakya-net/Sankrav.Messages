using MassTransit;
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
            o.DefaultTenantId = "local-test";
            o.EnvironmentPrefix = Environment.GetEnvironmentVariable("BRIDGE_PREFIX") ?? "local";
        });
        services.AddDbContextFactory<SampleDbContext>(o => o.UseInMemoryDatabase("sample"));
        services.AddMessageBridgeOutboxPublisher<SampleDbContext>(_ => { });

        return services.BuildServiceProvider(validateScopes: true);
    }

    internal static async Task<bool> EnqueueAsync(IServiceProvider provider, SendWhatsAppMessageRequest request, CancellationToken token)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        if ((await writer.EnqueueWhatsAppAsync(request, token)).IsError)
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
