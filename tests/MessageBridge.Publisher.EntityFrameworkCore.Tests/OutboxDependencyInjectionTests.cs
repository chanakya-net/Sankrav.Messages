using MassTransit;
using MessageBridge.Publisher.Requests;
using MessageBridge.Publisher.EntityFrameworkCore;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MessageBridge.Publisher.EntityFrameworkCore.Tests;

[Trait("Category", "Unit")]
public sealed class OutboxDependencyInjectionTests
{
    [Fact]
    public void AddMessageBridgeOutboxPublisher_RegistersWriterDispatcherAndCleanup()
    {
        var services = new ServiceCollection();

        services.AddMessageBridgeOutboxPublisher<TestDbContext>(_ => { });

        AssertRegistrations(services, 2);
        services.ShouldContain(descriptor => descriptor.ServiceType == typeof(IMessageBridgeOutboxWriter));
    }

    [Fact]
    public void AddMessageBridgeOutboxDispatcher_RegistersOnlyDispatcher()
    {
        var services = new ServiceCollection();

        services.AddMessageBridgeOutboxDispatcher<TestDbContext>(_ => { });

        AssertRegistrations(services, 1);
        services.ShouldContain(descriptor =>
            descriptor.ImplementationType == typeof(MessageBridgeOutboxDispatcherHostedService<TestDbContext>));
    }

    [Fact]
    public void AddMessageBridgeOutboxCleanup_RegistersOnlyCleanup()
    {
        var services = new ServiceCollection();

        services.AddMessageBridgeOutboxCleanup<TestDbContext>(_ => { });

        AssertRegistrations(services, 1);
        services.ShouldContain(descriptor =>
            descriptor.ImplementationType == typeof(MessageBridgeOutboxCleanupHostedService<TestDbContext>));
    }

    [Fact]
    public void AddMessageBridgeOutboxDispatcher_InvalidOptionsFailOnAccess()
    {
        var services = new ServiceCollection();
        services.AddMessageBridgeOutboxDispatcher<TestDbContext>(options => options.BatchSize = 0);
        using var provider = services.BuildServiceProvider();

        var action = () => provider.GetRequiredService<IOptions<MessageBridgeOutboxOptions>>().Value;

        action.ShouldThrow<OptionsValidationException>();
    }

    private static void AssertRegistrations(IServiceCollection services, int hostedServiceCount)
    {
        services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType?.Assembly == typeof(MessageBridgeOutboxOptions).Assembly)
            .ShouldBe(hostedServiceCount);
        services.ShouldContain(descriptor => descriptor.ServiceType == typeof(IMessageBridgeOutboxWriter));
    }

    [Fact]
    public async Task Typed_writer_requires_stable_identity_and_tracks_protected_payload_on_scoped_context()
    {
        await using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        var context = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var request = new SendWhatsAppMessageRequest { TemplateId = "hello_world", PhoneNumber = "+14155552671" };
        (await writer.EnqueueWhatsAppAsync(request)).IsError.ShouldBeTrue();
        request.MessageId = "order-77";
        request.LanguageCode = "en_US";
        (await writer.EnqueueWhatsAppAsync(request)).IsError.ShouldBeTrue();
        request.LanguageCode = "en-US";
        request.Body = "unexpected";
        (await writer.EnqueueWhatsAppAsync(request)).IsError.ShouldBeTrue();
        context.ChangeTracker.Entries().ShouldBeEmpty();
        request.Body = "";
        var result = await writer.EnqueueWhatsAppAsync(request);
        result.IsError.ShouldBeFalse();
        var tracked = context.ChangeTracker.Entries<MessageBridgeOutboxMessage>().Single();
        tracked.State.ShouldBe(EntityState.Added);
        tracked.Entity.MessageId.ShouldBe(request.MessageId);
        tracked.Entity.ProtectionVersion.ShouldBe(1);
        System.Text.Encoding.UTF8.GetString(tracked.Entity.Payload).ShouldNotContain(request.PhoneNumber);
        (await context.Set<MessageBridgeOutboxMessage>().CountAsync()).ShouldBe(0);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            new MessageBridgeOutboxWriter(context).EnqueueWhatsAppAsync(request));
    }

    [Fact]
    public async Task Utility_writer_requires_typed_scope_and_protects_link()
    {
        await using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var request = new Contracts.V2.SendUtilityCommand
        {
            ApplicationId = "retail",
            TemplateId = "invoice_ready",
            ConsentRef = "demo",
            TransactionRef = "sale",
            PhoneNumber = "+12025550123",
            LanguageCode = "en-US",
            ExpiresAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddHours(1)),
            Document = new Contracts.V2.Document { DeliveryMode = "SecureLink", Url = "https://retail.example.com/invoices/sample" }
        };
        (await writer.EnqueueUtilityAsync(request)).IsError.ShouldBeTrue();
        request.MessageId = "test-order";
        (await writer.EnqueueUtilityAsync(request)).IsError.ShouldBeFalse();
        var row = db.ChangeTracker.Entries<MessageBridgeOutboxMessage>().Single().Entity;
        row.ProtectionVersion.ShouldBe(1);
        System.Text.Encoding.UTF8.GetString(row.Payload).ShouldNotContain(request.Document.Url);
        await Should.ThrowAsync<InvalidOperationException>(() => new MessageBridgeOutboxWriter(db).EnqueueUtilityAsync(request));
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<TestDbContext>(options => options.UseInMemoryDatabase("typed-outbox"));
        services.AddMassTransit(bus => bus.UsingInMemory());
        services.AddMessageBridgePublisher(o =>
        {
            o.DefaultTenantId = "test";
            o.UtilityApplication = "retail";
            o.UtilityKeyVariable = "MB_TEST";
            o.EnvironmentPrefix = "local";
        });
        services.AddMessageBridgeOutboxPublisher<TestDbContext>(_ => { });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ConfigureMessageBridgeOutbox();
    }
}
