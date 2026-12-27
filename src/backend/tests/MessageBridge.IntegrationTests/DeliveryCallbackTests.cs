using FluentAssertions;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MassTransit;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class DeliveryCallbackTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Duplicate_early_and_conflicting_evidence_produces_scoped_versioned_events_once()
    {
        await using var database = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = database.DbContext;
        var settings = new CatalogSettings { Sender = new() { WabaId = "1", PhoneNumberId = "2" } };
        var now = DateTimeOffset.UtcNow;
        var attempt = await SeedAsync(db, settings.Scope, now);
        var early = new DeliveryItem
        {
            Id = "first",
            Scope = settings.Scope,
            Sender = "2",
            ProviderId = "wamid.x",
            Kind = "delivered",
            Received = now,
            Due = now
        };
        await CallbackBatch.StoreAsync(db, [early, early], default);
        await DeliveryProjection.RunAsync(db, settings, now.AddMinutes(16), default, dryRun: true);
        (await db.Set<DeliveryView>().CountAsync()).Should().Be(0);
        (await db.Set<DeliveryItem>().SingleAsync()).Alerted.Should().BeFalse();
        await DeliveryProjection.RunAsync(db, settings, now.AddMinutes(16), default);
        db.ChangeTracker.Clear();
        (await db.Set<DeliveryItem>().SingleAsync()).Alerted.Should().BeTrue();
        attempt.ProviderId = early.ProviderId;
        db.Update(attempt);
        await db.SaveChangesAsync();
        await DeliveryProjection.RunAsync(db, settings, now.AddMinutes(17), default);
        (await db.Set<DeliveryView>().SingleAsync()).State.Should().Be("Delivered");
        early.Id = "second";
        early.Kind = "failed";
        early.Code = 131026;
        early.Reference = attempt.CallbackReference;
        await CallbackBatch.StoreAsync(db, [early], default);
        await DeliveryProjection.RunAsync(db, settings, now.AddMinutes(18), default);
        await CallbackBatch.StoreAsync(db, [early], default);
        await DeliveryProjection.RunAsync(db, settings, now.AddMinutes(19), default);
        var view = await db.Set<DeliveryView>().SingleAsync();
        view.State.Should().Be("Delivered");
        view.Conflict.Should().BeTrue();
        view.Version.Should().Be(3);
        var events = await db.Set<DeliveryEvent>().OrderBy(e => e.Version).ToListAsync();
        events.Should().HaveCount(3);
        events.Last().Payload.Should().Contain("retail").And.NotContain("wamid.x");
        early.Id = "bad";
        early.Reference = Guid.NewGuid();
        await CallbackBatch.StoreAsync(db, [early], default);
        await DeliveryProjection.RunAsync(db, settings, now.AddMinutes(20), default);
        (await db.Set<DeliveryItem>().SingleAsync(x => x.Id == "bad")).Match.Should().Be("Quarantined");
    }

    [Fact]
    public async Task Product_status_is_sent_only_to_the_bound_application_queue()
    {
        await using var database = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = database.DbContext;
        var prefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        var settings = new CatalogSettings { Environment = prefix, Sender = new() { PhoneNumberId = "2" } };
        settings.Bindings["retail"] = new Binding();
        await SeedAsync(db, settings.Scope, DateTimeOffset.UtcNow);
        using var host = StatusHost(db.Database.GetConnectionString()!, settings);
        await host.StartAsync();
        try
        {
            await IntegrationEnvironmentFixture.PollUntilAssertedAsync(() => db.Set<DeliveryEvent>().AnyAsync(e => e.Published != null));
            (await fixture.GetQueueDepthAsync(prefix + "-delivery-retail")).Should().Be(1);
            (await fixture.GetQueueDepthAsync(prefix + "-delivery-garage")).Should().Be(0);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Held_attempt_keeps_late_acceptance_and_rejects_delayed_fault()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new() { PhoneNumberId = "2" } };
        var receipt = await SeedAsync(db, settings.Scope, DateTimeOffset.UtcNow);
        db.ChangeTracker.Clear();
        receipt.ProviderId = "late-provider";
        receipt.Result = "Accepted";
        receipt.AcceptedAt = DateTimeOffset.UtcNow;
        (await Infrastructure.Providers.DurableWhatsAppSender.PreserveReceiptAsync(db, receipt)).Should().BeTrue();
        (await Infrastructure.Providers.DurableWhatsAppSender.PreserveReceiptAsync(db, receipt)).Should().BeTrue();
        await new MessageProcessingStore(db).UpdateStatusAsync("test", "utility", Domain.Processing.ProcessingStatus.Failed);
        db.ChangeTracker.Clear();
        (await db.MessageProcessingRecords.SingleAsync()).Status.Should().Be(Domain.Processing.ProcessingStatus.Completed);
        (await db.Set<WhatsAppAttempt>().SingleAsync()).ProviderId.Should().Be("late-provider");
        await DeliveryProjection.RunAsync(db, settings, DateTimeOffset.UtcNow, default);
        (await db.Set<DeliveryView>().SingleAsync()).Reason.Should().Be("LateReceipt");
    }

    [Fact]
    public async Task Rebuild_detects_drift_and_cleanup_keeps_open_evidence_and_unpublished_events()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new() { PhoneNumberId = "2" } };
        var now = DateTimeOffset.UtcNow;
        var attempt = await SeedAsync(db, settings.Scope, now);
        await DeliveryProjection.RunAsync(db, settings, now, default);
        var view = await db.Set<DeliveryView>().SingleAsync();
        view.State = "Delivered";
        (await db.Set<DeliveryEvent>().SingleAsync()).Published = now.AddDays(-31);
        await db.SaveChangesAsync();
        (await DeliveryProjection.RebuildAsync(db, settings, true, default)).Changes.Should().Be(1);
        (await db.Set<DeliveryView>().SingleAsync()).State.Should().Be("Delivered");
        (await DeliveryProjection.RebuildAsync(db, settings, false, default)).Changes.Should().Be(1);
        (await DeliveryProjection.RebuildAsync(db, settings, false, default)).Changes.Should().Be(0);
        foreach (var state in new[] { "Scheduled", "Waiting", "Matched", "Quarantined" })
        {
            db.Add(new DeliveryItem { Id = state, Scope = settings.Scope, Kind = "Template", Match = state, Received = now.AddDays(-32) });
        }
        db.Add(new DeliveryReview
        {
            Id = Guid.NewGuid(),
            DispatchId = attempt.DispatchId,
            Actor = "operator",
            Reason = "preview",
            Action = "Preview",
            At = now.AddMinutes(-6)
        });
        await db.SaveChangesAsync();
        await ProcessingHistoryCleanupService.CleanupDeliveryAsync(db, 100, default);
        db.ChangeTracker.Clear();
        (await db.Set<DeliveryView>().SingleAsync()).State.Should().Be("Unknown");
        (await db.Set<DeliveryEvent>().SingleAsync()).Version.Should().Be(2);
        (await db.Set<DeliveryReview>().CountAsync()).Should().Be(0);
        (await db.Set<DeliveryItem>().CountAsync()).Should().Be(2);
        (await db.Set<DeliveryItem>().AnyAsync(i => i.Match == "Quarantined")).Should().BeFalse();
    }

    [Fact]
    public async Task Command_preview_and_shadow_rebuild_are_read_only_and_repair_commits_once()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        using var config = new ConfigurationManager();
        config.AddInMemoryCollection(IntegrationEnvironmentFixture.CreateDatabaseSettings(db.Database.GetConnectionString()!));
        config["MessageBridge:WhatsApp:PhoneNumberId"] = "2";
        var settings = CatalogSettings.Load(config);
        var attempt = await SeedAsync(db, settings.Scope, DateTimeOffset.UtcNow);
        await Worker.Reconcile.RunAsync(config, true);
        (await db.Set<DeliveryView>().CountAsync()).Should().Be(0);
        await Worker.Reconcile.RunAsync(config, false);
        var view = await db.Set<DeliveryView>().SingleAsync();
        view.State.Should().Be("Unknown");
        db.Add(new DeliveryItem
        {
            Id = "verified",
            DispatchId = attempt.DispatchId,
            Attempt = 1,
            ProviderId = "verified-message",
            Scope = settings.Scope,
            Sender = "2",
            Match = "Matched",
            Kind = "delivered",
            Received = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        await Worker.Reconcile.RunAsync(config, true, attempt.DispatchId);
        await Worker.Reconcile.RunAsync(config, true, rebuild: true);
        var decision = await DeliveryRepair.InspectAsync(db, settings, attempt.DispatchId);
        decision.CanRepair.Should().BeTrue();
        decision.Current.Should().Be("Unknown");
        decision.Proposed.Should().Be("Delivered");
        await Worker.Reconcile.RunAsync(config, false, rebuild: true);
        await Worker.Reconcile.RunAsync(config, false, rebuild: true);
        db.ChangeTracker.Clear();
        (await db.Set<DeliveryView>().SingleAsync()).State.Should().Be("Delivered");
        (await db.Set<DeliveryEvent>().CountAsync()).Should().Be(2);
        (await db.Set<WhatsAppAttempt>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Busy_child_defers_matching_until_both_linked_dispatches_can_be_projected()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new() { PhoneNumberId = "2" } };
        var now = DateTimeOffset.UtcNow;
        var parent = await SeedAsync(db, settings.Scope, now);
        var link = new DeliveryLink
        {
            Id = Guid.NewGuid(),
            Scope = settings.Scope,
            ParentId = parent.DispatchId,
            Actor = "operator",
            Reason = "approved"
        };
        db.Add(link);
        var child = await SeedAsync(db, settings.Scope, now, link.Id.ToString());
        await DeliveryProjection.RunAsync(db, settings, now, default);
        db.ChangeTracker.Clear();
        await CallbackBatch.StoreAsync(db, [new DeliveryItem
        {
            Id = "late", Scope = settings.Scope, Sender = "2", ProviderId = "p", Reference = parent.CallbackReference,
            Kind = "delivered", Received = now, Due = now
        }], default);
        await using var reviewer = new MessageBridgeDbContext(new DbContextOptionsBuilder<MessageBridgeDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options);
        await using var review = await reviewer.Database.BeginTransactionAsync();
        await DeliveryProjection.LockAsync(reviewer, child.DispatchId);
        await DeliveryProjection.RunAsync(db, settings, now.AddSeconds(1), default);
        (await db.Set<DeliveryItem>().SingleAsync()).Match.Should().Be("Waiting");
        (await db.Set<DeliveryView>().AnyAsync(v => v.Conflict)).Should().BeFalse();
        await review.CommitAsync();
        db.ChangeTracker.Clear();
        await DeliveryProjection.RunAsync(db, settings, now.AddSeconds(12), default);
        (await db.Set<DeliveryItem>().SingleAsync()).Match.Should().Be("Matched");
        (await db.Set<DeliveryView>().CountAsync(v => v.Conflict && v.Reason == "LinkedSubmissionConflict")).Should().Be(2);
    }

    [Fact]
    public async Task Rebuild_of_missing_view_continues_the_existing_outbox_sequence()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new() { PhoneNumberId = "2" } };
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(db, settings.Scope, now);
        await DeliveryProjection.RunAsync(db, settings, now, default);
        await db.Set<DeliveryView>().ExecuteDeleteAsync();
        (await DeliveryProjection.RebuildAsync(db, settings, true, default)).Changes.Should().Be(1);
        (await db.Set<DeliveryView>().AnyAsync()).Should().BeFalse();
        await DeliveryProjection.RebuildAsync(db, settings, false, default);
        (await db.Set<DeliveryView>().SingleAsync()).Version.Should().Be(2);
        (await db.Set<DeliveryEvent>().OrderBy(e => e.Version).Select(e => e.Version).ToListAsync()).Should().Equal(1, 2);
    }

    private IHost StatusHost(string connection, CatalogSettings settings)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Delivery:Publish"] = "true";
        builder.Services.AddSingleton(settings);
        builder.Services.AddDbContextFactory<MessageBridgeDbContext>(o => o.UseNpgsql(connection));
        var uri = new Uri(fixture.GetRabbitMqConnectionString());
        builder.Services.AddMassTransit(bus => bus.UsingRabbitMq((_, cfg) => cfg.Host(uri.Host, (ushort)uri.Port, "/", h =>
        {
            h.Username(uri.UserInfo.Split(':')[0]);
            h.Password(uri.UserInfo.Split(':')[1]);
        })));
        builder.Services.AddHostedService<DeliveryWorker>();
        return builder.Build();
    }

    internal static async Task<WhatsAppAttempt> SeedAsync(MessageBridgeDbContext db, string scope, DateTimeOffset now,
        string reference = "test")
    {
        var record = new MessageProcessingRecord
        {
            Id = Guid.NewGuid(),
            ApplicationId = "retail",
            TenantId = "shop",
            MessageId = reference,
            MessageType = "utility",
            CreatedAt = now,
            UpdatedAt = now,
            Status = Domain.Processing.ProcessingStatus.Completed
        };
        var dispatch = new WhatsAppDispatch
        {
            Id = Guid.NewGuid(),
            Scope = scope,
            ProcessingId = record.Id,
            ApplicationId = "retail",
            TenantId = "shop",
            TransactionReference = reference,
            DestinationDigest = "masked",
            TemplateRevision = "receipt",
            Locale = "en-US",
            Policy = "MetaTest",
            State = "Held",
            ExpiresAt = now.AddDays(1)
        };
        var attempt = new WhatsAppAttempt
        {
            DispatchId = dispatch.Id,
            Number = 1,
            CallbackReference = Guid.NewGuid(),
            SenderId = "2",
            StartedAt = now,
            LeaseUntil = now,
            Result = "Held"
        };
        db.AddRange(record, dispatch, attempt);
        await db.SaveChangesAsync();
        return attempt;
    }
}
