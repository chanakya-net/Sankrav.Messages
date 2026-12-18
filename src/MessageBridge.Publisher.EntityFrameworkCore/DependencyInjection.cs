using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;

namespace MessageBridge.Publisher.EntityFrameworkCore;

public static class DependencyInjection
{
    public static IServiceCollection AddMessageBridgeOutboxPublisher<TContext>(
        this IServiceCollection services,
        Action<MessageBridgeOutboxOptions> configure)
        where TContext : DbContext
    {
        AddCoreServices<TContext>(services, configure);

        services.AddHostedService<MessageBridgeOutboxDispatcherHostedService<TContext>>();
        services.AddHostedService<MessageBridgeOutboxCleanupHostedService<TContext>>();

        return services;
    }

    public static IServiceCollection AddMessageBridgeOutboxDispatcher<TContext>(
        this IServiceCollection services,
        Action<MessageBridgeOutboxOptions> configure)
        where TContext : DbContext
    {
        AddCoreServices<TContext>(services, configure);
        services.AddHostedService<MessageBridgeOutboxDispatcherHostedService<TContext>>();
        return services;
    }

    public static IServiceCollection AddMessageBridgeOutboxCleanup<TContext>(
        this IServiceCollection services,
        Action<MessageBridgeOutboxOptions> configure)
        where TContext : DbContext
    {
        AddCoreServices<TContext>(services, configure);
        services.AddHostedService<MessageBridgeOutboxCleanupHostedService<TContext>>();
        return services;
    }

    private static void AddCoreServices<TContext>(
        IServiceCollection services,
        Action<MessageBridgeOutboxOptions> configure)
        where TContext : DbContext
    {
        services.AddDataProtection();
        services.TryAddScoped<IMessageBridgeOutboxWriter>(sp => new MessageBridgeOutboxWriter(
            sp.GetRequiredService<TContext>(),
            sp.GetRequiredService<DirectMessageBridgePublisher>(),
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>()));
        services.AddOptions<MessageBridgeOutboxOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();
    }
}
