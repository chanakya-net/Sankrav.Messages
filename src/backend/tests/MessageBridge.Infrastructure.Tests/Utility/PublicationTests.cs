using MassTransit;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Contracts.V1;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class PublicationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_batch_keeps_confirmations_and_defers_remaining_events(bool shutdown)
    {
        using var s = new Scenario(true);
        using var stop = new CancellationTokenSource();
        var rows = Enumerable.Range(0, 3).Select(_ => new DeliveryEvent
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            Scope = s.Settings.Scope,
            Application = "retail",
            Payload = "{}"
        }).ToList();
        s.Db.AddRange(rows);
        await s.Db.SaveChangesAsync();
        var calls = 0;
        Task Send(DeliveryEvent row, CancellationToken token)
        {
            calls++;
            if (row == rows[1])
            {
                if (shutdown)
                {
                    stop.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                throw new IOException();
            }
            return Task.CompletedTask;
        }
        (await DeliveryWorker.ConfirmAsync(s.Db, rows, Send, NullLogger<DeliveryWorker>.Instance, stop.Token)).ShouldBeFalse();
        calls.ShouldBe(2);
        s.Db.ChangeTracker.Clear();
        (await s.Db.Set<DeliveryEvent>().SingleAsync(e => e.Published != null)).Id.ShouldBe(rows[0].Id);
    }

    [Fact]
    public async Task Worker_publishes_to_the_scoped_endpoint_and_preserves_the_event_id()
    {
        using var s = new Scenario(true);
        await s.SetupAsync(CatalogFixtures.Receipt);
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt));
        var received = new TaskCompletionSource<WhatsAppDeliveryStatusV1>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bus = Bus.Factory.CreateUsingInMemory(cfg =>
            cfg.ReceiveEndpoint("local-delivery-retail", ep =>
                ep.Handler<WhatsAppDeliveryStatusV1>(context =>
                {
                    received.TrySetResult(context.Message);
                    return Task.CompletedTask;
                })));
        await bus.StartAsync();
        try
        {
            await AssertPublicationAsync(s, bus, received.Task);
        }
        finally
        {
            await bus.StopAsync();
        }
    }

    private static async Task AssertPublicationAsync(Scenario s, IBus bus, Task<WhatsAppDeliveryStatusV1> received)
    {
        using var config = new ConfigurationManager { ["Delivery:Publish"] = "true", ["Delivery:Retries"] = "true" };
        await using var services = new ServiceCollection().BuildServiceProvider();
        var factory = new ContextFactory(s.Db);
        using var worker = new DeliveryWorker(factory, s.Settings, config,
            services.GetRequiredService<IServiceScopeFactory>(), bus, NullLogger<DeliveryWorker>.Instance);
        await worker.StartAsync(default);
        if (await Task.WhenAny(received, worker.ExecuteTask!).WaitAsync(TimeSpan.FromSeconds(8)) == worker.ExecuteTask)
        {
            await worker.ExecuteTask!;
        }
        var status = await received.WaitAsync(TimeSpan.FromSeconds(5));
        status.State.ShouldBe("Simulated");
        status.ApplicationId.ShouldBe("retail");
        await worker.StopAsync(default);
        var entry = await s.Db.Set<DeliveryEvent>().AsNoTracking().SingleAsync();
        entry.Id.ShouldBe(status.EventId);
        entry.Tries.ShouldBe(1);
        entry.Published.ShouldNotBeNull();
    }

    private sealed class ContextFactory(MessageBridgeDbContext context) : IDbContextFactory<MessageBridgeDbContext>
    {
        public MessageBridgeDbContext CreateDbContext() =>
            new((DbContextOptions<MessageBridgeDbContext>)context.GetService<IDbContextOptions>());
    }
}
