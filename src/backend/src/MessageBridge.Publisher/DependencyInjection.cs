using FluentValidation;
using MessageBridge.Publisher.Internal;
using MessageBridge.Publisher.Validation;
using MessageBridge.Publisher.Requests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MessageBridge.Publisher;

public static class DependencyInjection
{
    public static IServiceCollection AddMessageBridgePublisher(
        this IServiceCollection services,
        Action<MessageBridgePublisherOptions> configure)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        services.AddOptions<MessageBridgePublisherOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<MessageBridgePublisherOptions>, MessageBridgePublisherOptionsValidator>();
        services.AddSingleton<IValidator<SendWhatsAppMessageRequest>, SendWhatsAppMessageRequestValidator>();
        services.AddSingleton<IValidator<SendEmailConfirmationRequest>, SendEmailConfirmationRequestValidator>();
        services.AddSingleton<RestrictedProducer>();
        services.AddSingleton<IContactPublisher>(sp => sp.GetRequiredService<RestrictedProducer>());
        services.AddSingleton<IMessageBridgePublisherTransport, MassTransitMessageBridgeTransport>();
        services.AddSingleton<DirectMessageBridgePublisher>();
        services.AddSingleton<IMessageBridgePublisher, DirectMessageBridgePublisher>();

        return services;
    }
}
