using ErrorOr;
using FluentValidation;
using MessageBridge.Application.Handlers;
using MessageBridge.Infrastructure.Messaging;
using MessageBridge.Infrastructure.Messaging.Consumers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;

namespace MessageBridge.Worker.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class DependencyTests
{
    [Fact]
    public void Application_commands_have_registered_validators_and_use_error_or_results()
    {
        var services = new ServiceCollection();
        using var configuration = new ConfigurationManager();
        services.AddMessageBridgeMassTransit(configuration);
        var handlers = typeof(SendWhatsAppMessageHandler).Assembly.GetTypes()
            .Where(type => type.Name.EndsWith("Handler", StringComparison.Ordinal)).ToArray();
        handlers.ShouldContain(typeof(SendWhatsAppMessageHandler));
        handlers.ShouldContain(typeof(SendEmailConfirmationHandler));
        foreach (var handler in handlers)
        {
            var method = handler.GetMethod("Handle");
            method.ShouldNotBeNull();
            var command = method.GetParameters().First().ParameterType;
            var validator = typeof(IValidator<>).MakeGenericType(command);
            services.ShouldContain(d => d.ServiceType == validator && validator.IsAssignableFrom(d.ImplementationType));
            var result = method.ReturnType;
            result.IsGenericType.ShouldBeTrue();
            result.GetGenericTypeDefinition().ShouldBe(typeof(Task<>));
            result.GenericTypeArguments.Single().GetGenericTypeDefinition().ShouldBe(typeof(ErrorOr<>));
        }
    }

    [Fact]
    public void Transport_coordinator_dispatches_through_Wolverine()
    {
        var dependencies = typeof(MessageProcessingCoordinator).GetConstructors().Single().GetParameters();
        dependencies.ShouldContain(p => p.ParameterType == typeof(IMessageBus));
    }
}
