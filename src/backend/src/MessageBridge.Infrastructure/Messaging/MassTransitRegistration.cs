using MessageBridge.Contracts.V1;
using MassTransit;
using FluentValidation;
using MessageBridge.Application.Messages;
using MessageBridge.Application.Messages.Validation;
using MessageBridge.Infrastructure.Messaging.Consumers;
using MessageBridge.Infrastructure.Messaging.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MessageBridge.Infrastructure.Messaging;

public static class MassTransitRegistration
{
    public static IServiceCollection AddMessageBridgeMassTransit(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var topologyOptions = configuration.GetSection(MessageBridgeTopologyOptions.SectionName)
            .Get<MessageBridgeTopologyOptions>() ?? new MessageBridgeTopologyOptions();

        var nativeDelay = configuration.GetValue<bool>(TransportRetryOptions.SectionName + ":UseQuorumRedelivery");
        var utility = Catalog.CatalogSettings.Load(configuration);
        Delivery.ApplicationRoutes.Register(services, configuration, utility, true);
        Delivery.UtilityRoutes.Register(services, utility);
        RegisterDependencies(services, configuration);
        services.AddMassTransit(bus =>
        {
            ConfigureConsumers(bus, topologyOptions);
            if (!nativeDelay)
            {
                bus.AddDelayedMessageScheduler();
            }

            bus.UsingRabbitMq((ctx, cfg) =>
            {
                ConfigureHost(ctx.GetRequiredService<IOptions<RabbitMqOptions>>().Value, cfg);

                if (!string.IsNullOrEmpty(topologyOptions.EnvironmentPrefix))
                {
                    cfg.Message<SendWhatsAppMessageCommand>(m =>
                        m.SetEntityName(topologyOptions.ExchangeName(nameof(SendWhatsAppMessageCommand))));
                    cfg.Message<SendEmailConfirmationCommand>(m =>
                        m.SetEntityName(topologyOptions.ExchangeName(nameof(SendEmailConfirmationCommand))));
                }

                if (!nativeDelay)
                {
                    cfg.UseDelayedMessageScheduler();
                }

                Delivery.UtilityRoutes.Configure(cfg, ctx, utility, topologyOptions.EnvironmentPrefix);
                cfg.ConfigureEndpoints(ctx);
            });
        });

        return services;
    }

    private static void RegisterDependencies(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RabbitMqOptions>()
            .Bind(configuration.GetSection(RabbitMqOptions.SectionName))
            .ValidateOnStart();
        services.Configure<MessageBridgeTopologyOptions>(
            configuration.GetSection(MessageBridgeTopologyOptions.SectionName));
        services.Configure<TransportRetryOptions>(
            configuration.GetSection(TransportRetryOptions.SectionName));

        services.AddSingleton<IValidateOptions<RabbitMqOptions>, RabbitMqValidateOptions>();
        services.AddScoped<MessageProcessingCoordinator>();
        services.AddSingleton<IValidator<SendWhatsAppMessage>, SendWhatsAppMessageValidator>();
        services.AddSingleton<IValidator<SendEmailConfirmation>, SendEmailConfirmationValidator>();
    }

    private static void ConfigureHost(RabbitMqOptions rabbitOpts, IRabbitMqBusFactoryConfigurator cfg)
    {
        if (rabbitOpts.UsesConnectionString)
        {
            cfg.Host(rabbitOpts.ConnectionString);
        }
        else
        {
            cfg.Host(rabbitOpts.Host, rabbitOpts.Port, rabbitOpts.VirtualHost, h =>
            {
                h.Username(rabbitOpts.Username!);
                h.Password(rabbitOpts.Password!);
                if (rabbitOpts.UseSsl)
                {
                    h.UseSsl(s => s.Protocol = System.Security.Authentication.SslProtocols.Tls12);
                }
            });
        }
    }

    private static void ConfigureConsumers(IBusRegistrationConfigurator bus, MessageBridgeTopologyOptions topologyOptions)
    {
        bus.SetEndpointNameFormatter(
            new KebabCaseEndpointNameFormatter(
                topologyOptions.EnvironmentPrefix,
                includeNamespace: false));
        bus.AddConsumer<SendWhatsAppMessageConsumer>();
        bus.AddConsumer<SendEmailConfirmationConsumer>();
        bus.AddConsumer<SendWhatsAppMessageFaultConsumer>();
        bus.AddConsumer<SendEmailConfirmationFaultConsumer>();
        bus.AddRabbitMqConfigureEndpointsCallback((ctx, _, cfg) =>
        {
            var retryOptions = ctx.GetRequiredService<IOptions<TransportRetryOptions>>().Value;

            cfg.Durable = topologyOptions.Durable;
            cfg.AutoDelete = false;
            if (retryOptions.UseQuorumRedelivery)
            {
                if (!topologyOptions.Durable)
                {
                    throw new InvalidOperationException("Quorum redelivery requires durable queues.");
                }

                cfg.SetQuorumQueue();
                QuorumRedeliveryObserver.Configure(cfg, retryOptions.EffectiveDelayedRedeliveryIntervals);
            }
            else
            {
                cfg.UseDelayedRedelivery(redelivery =>
                    redelivery.Intervals(retryOptions.EffectiveDelayedRedeliveryIntervals));
            }

            cfg.UseMessageRetry(retry => retry.Immediate(retryOptions.ImmediateRetryCount));
        });
    }
}
