using System.Diagnostics.Metrics;
using FluentAssertions;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class DeliveryOutboxTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Concurrent_claims_are_disjoint_and_a_later_version_waits_for_confirmation()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings();
        settings.Bindings["retail"] = new Binding();
        var now = DateTimeOffset.UtcNow;
        DeliveryEvent Event(Guid dispatch, int version) => new()
        {
            Id = Guid.NewGuid(),
            DispatchId = dispatch,
            Scope = settings.Scope,
            Application = "retail",
            Version = version,
            Due = now,
            Created = now,
            Payload = "{}"
        };
        var parent = Guid.NewGuid();
        db.AddRange(Event(parent, 2), Event(parent, 1));
        db.AddRange(Enumerable.Range(0, 99).Select(_ => Event(Guid.NewGuid(), 1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await using var peer = new MessageBridgeDbContext(new DbContextOptionsBuilder<MessageBridgeDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options);
        var batches = await Task.WhenAll(DeliveryWorker.ClaimAsync(db, settings, now, default),
            DeliveryWorker.ClaimAsync(peer, settings, now, default));
        batches.Select(b => b.Count).Should().Equal(50, 50);
        var all = batches.SelectMany(b => b).ToList();
        all.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        all.Should().OnlyContain(e => e.Version == 1 && e.Tries == 1);
        (await DeliveryWorker.ClaimAsync(db, settings, now.AddSeconds(1), default)).Should().BeEmpty();
        all.Single(e => e.DispatchId == parent).Published = now;
        await db.SaveChangesAsync();
        await peer.SaveChangesAsync();
        var next = await DeliveryWorker.ClaimAsync(db, settings, now.AddSeconds(2), default);
        next.Should().ContainSingle(e => e.DispatchId == parent && e.Version == 2);
    }

    [Fact]
    public async Task Cutover_preserves_event_age_and_excludes_a_late_legacy_delivery_from_publication()
    {
        await using var scenario = await MigratedDatabaseScenario.BeforeOperatorAccessAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new() { PhoneNumberId = "2" } };
        var now = DateTimeOffset.UtcNow;
        var attempt = await DeliveryCallbackTests.SeedAsync(db, settings.Scope, now);
        await DeliveryProjection.RunAsync(db, settings, now, default);
        var delayed = await db.Set<DeliveryEvent>().SingleAsync();
        delayed.Due = now.AddMinutes(1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await scenario.FinishLegacySeedAsync();
        await db.Database.MigrateAsync("20261219145157_DeliveryRecovery");
        await db.Database.MigrateAsync();
        (await db.Set<WhatsAppDispatch>().SingleAsync()).Legacy.Should().BeTrue();
        await CallbackBatch.StoreAsync(db, [new DeliveryItem
        {
            Id = "late",
            Scope = settings.Scope,
            Sender = "2",
            Reference = attempt.CallbackReference,
            ProviderId = "receipt",
            Kind = "delivered",
            Received = now,
            Due = now
        }], default);
        await DeliveryProjection.RunAsync(db, settings, now.AddSeconds(10), default);
        (await db.Set<DeliveryView>().SingleAsync()).State.Should().Be("Delivered");
        var original = await db.Set<DeliveryEvent>().SingleAsync();
        original.Version.Should().Be(1);
        original.Created.Should().BeCloseTo(now, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Backlog_metrics_include_retries_and_only_the_incident_creator_signals_opening()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new() { PhoneNumberId = "2" } };
        var now = DateTimeOffset.UtcNow;
        var attempt = await DeliveryCallbackTests.SeedAsync(db, settings.Scope, now.AddHours(-1));
        await DeliveryProjection.RunAsync(db, settings, now.AddHours(-1), default);
        var delayed = await db.Set<DeliveryEvent>().SingleAsync();
        delayed.Due = now.AddMinutes(1);
        db.Add(new DeliveryItem
        {
            Id = "waiting",
            Kind = "read",
            Scope = settings.Scope,
            Received = now.AddMinutes(-16)
        });
        attempt.Result = "Rejected";
        attempt.ProviderCode = 190;
        await db.SaveChangesAsync();
        using var listener = new MeterListener();
        var gauges = new Dictionary<string, double>();
        long opened = 0;
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter.Name == "MessageBridge.Delivery")
            {
                l.EnableMeasurementEvents(i);
            }
        };
        listener.SetMeasurementEventCallback<int>((i, value, _, _) => gauges[i.Name] = value);
        listener.SetMeasurementEventCallback<double>((i, value, _, _) => gauges[i.Name] = value);
        listener.SetMeasurementEventCallback<long>((i, value, _, _) =>
        {
            if (i.Name == "delivery.incidents.opened")
            {
                opened += value;
            }
        });
        listener.Start();
        await RecoveryGate.RecordIncidentAsync(db, settings, attempt);
        await RecoveryGate.RecordIncidentAsync(db, settings, attempt);
        await DeliveryWorker.SampleAsync(db, settings, now, default);
        opened.Should().Be(1);
        gauges["delivery.incidents.open"].Should().Be(1);
        gauges["delivery.callbacks.aged"].Should().Be(1);
        gauges["delivery.outbox.depth"].Should().Be(0);
        gauges["delivery.outbox.oldest"].Should().Be(0);
        gauges["delivery.outbox.unbound"].Should().Be(1);
        settings.Bindings[delayed.Application] = new Binding();
        db.Add(new DeliveryEvent
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            Scope = settings.Scope,
            Application = "unbound",
            Version = 1,
            Created = now.AddDays(-2),
            Due = now,
            Payload = "{}"
        });
        await db.SaveChangesAsync();
        await DeliveryWorker.SampleAsync(db, settings, now, default);
        gauges["delivery.outbox.unbound"].Should().Be(1);
        gauges["delivery.outbox.depth"].Should().Be(1);
        gauges["delivery.outbox.oldest"].Should().BeApproximately(3600, 0.01);
    }
}
