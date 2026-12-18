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

var order = args is [_, "--order-confirmation"];
if (args is not ["--direct" or "--outbox", ..] || (args.Length != 1 && !order))
{
    Console.WriteLine("Choose --direct or --outbox, optionally followed by --order-confirmation. Set BRIDGE_REQUEST_ID and BRIDGE_TEST_RECIPIENT.");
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
    return 1;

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

await using var provider = services.BuildServiceProvider(validateScopes: true);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var bus = provider.GetRequiredService<IBusControl>();
await bus.StartAsync(timeout.Token);
try
{
    if (args[0] == "--direct")
    {
        var result = await provider.GetRequiredService<IMessageBridgePublisher>()
            .PublishWhatsAppMessageAsync(request, timeout.Token);
        if (result.IsError)
            return 2;
    }
    else
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        if ((await writer.EnqueueWhatsAppAsync(request, timeout.Token)).IsError)
            return 2;
        await db.SaveChangesAsync(timeout.Token);
        var dispatcher = scope.ServiceProvider.GetServices<IHostedService>()
            .OfType<MessageBridgeOutboxDispatcherHostedService<SampleDbContext>>().Single();
        await dispatcher.StartAsync(timeout.Token);
        try
        {
            while (!await db.MessageBridgeOutbox.AnyAsync(x => x.PublishedAtUtc != null, timeout.Token))
                await Task.Delay(100, timeout.Token);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }
    Console.WriteLine("RabbitMQ confirmed the command. Check worker evidence for the provider outcome.");
    return 0;
}
finally
{
    await bus.StopAsync();
}
