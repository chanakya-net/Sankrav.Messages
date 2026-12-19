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

var utility = args is [_, "--utility"];
var order = args is [_, "--order-confirmation"];
if (args is not ["--direct" or "--outbox", ..] || (args.Length != 1 && !order && !utility))
{
    Console.WriteLine("Choose --direct or --outbox, optionally followed by --order-confirmation or --utility. " +
        "Set BRIDGE_REQUEST_ID and BRIDGE_TEST_RECIPIENT.");
    return 1;
}

var request = new SendWhatsAppMessageRequest
{
    MessageId = Environment.GetEnvironmentVariable("BRIDGE_REQUEST_ID"),
    CorrelationId = Environment.GetEnvironmentVariable("BRIDGE_CORRELATION_ID"),
    PhoneNumber = Environment.GetEnvironmentVariable("BRIDGE_TEST_RECIPIENT") ?? "",
    TemplateId = order ? OrderConfirmationTestTemplate.Name : "hello_world",
    TestOrderDeliveryDate = order ? DateOnly.FromDateTime(DateTime.Today) : null,
    LanguageCode = "en-US"
};
if (string.IsNullOrWhiteSpace(request.MessageId) || string.IsNullOrWhiteSpace(request.PhoneNumber))
{
    return 1;
}

await using var provider = SamplePublisher.CreateProvider();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var bus = provider.GetRequiredService<IBusControl>();
await bus.StartAsync(timeout.Token);
try
{
    if (args[0] == "--direct")
    {
        var publisher = provider.GetRequiredService<IMessageBridgePublisher>();
        var result = utility
            ? await publisher.PublishUtilityAsync(SamplePublisher.Receipt(request), timeout.Token)
            : await publisher.PublishWhatsAppMessageAsync(request, timeout.Token);
        if (result.IsError)
        {
            return 2;
        }
    }
    else
    {
        if (!await SamplePublisher.EnqueueAsync(provider, request, utility, timeout.Token))
        {
            return 2;
        }
    }
    Console.WriteLine("RabbitMQ confirmed the command. Check worker evidence for the provider outcome.");
    return 0;
}
finally
{
    await bus.StopAsync();
}
