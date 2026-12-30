using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using MessageBridge.Infrastructure.Reporting;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class ConcurrentCatalogTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Refresh_candidate_already_scheduled_by_another_host_is_left_untouched()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new WhatsAppOptions { Mode = WhatsAppMode.Simulated } };
        await CatalogFixtures.SeedAsync(db, settings);
        var catalog = new TemplateCatalog(db, settings);
        var revision = await catalog.Revisions.SingleAsync(r => r.Key == "payment_received" && r.Variant == "Text" && r.Locale == "en-US");
        revision.Status = "Approved";
        revision.ProviderId = "provider";
        var due = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var item = new DeliveryItem
        {
            Scope = settings.Scope,
            Kind = "Template",
            Match = "Refresh",
            ProviderId = revision.ProviderId,
            Id = "refresh",
            Due = due,
            Received = due
        };
        db.Add(item);
        await db.SaveChangesAsync();
        var operation = await catalog.QueueAsync(revision.Id, revision.Version, false, "system");
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(db.Database.GetConnectionString()).Options;
        await using var replica = new MessageBridgeDbContext(options);
        await replica.Database.OpenConnectionAsync();
        var pid = ((Npgsql.NpgsqlConnection)replica.Database.GetDbConnection()).ProcessID;
        await using var tx = await catalog.LockAsync();
        var competing = new TemplateCatalog(replica, settings).ScheduleAsync();
        var blocked = db.Database.SqlQuery<bool>($"SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS \"Value\"");
        await IntegrationEnvironmentFixture.PollUntilAssertedAsync(() => blocked.SingleAsync(),
            "The second host did not wait for the catalog transaction.");
        item.Match = "Scheduled";
        operation.State = "Running";
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await competing;
        await db.Entry(item).ReloadAsync();
        item.Match.ShouldBe("Scheduled");
        item.Due.ShouldBe(due);
        (await catalog.Operations.CountAsync()).ShouldBe(1);
    }

    private static Invoice Unbalanced() => new("", "", new DateOnly(2026, 1, 1), 1, "USD", "", [], 0, 0, 0, 0);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_stops_waiting_for_the_catalog_lock_when_its_caller_leaves(bool statement)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new WhatsAppOptions { Mode = WhatsAppMode.Simulated } };
        await using var held = await new TemplateCatalog(db, settings).LockAsync();
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(db.Database.GetConnectionString()).Options;
        await using var replica = new MessageBridgeDbContext(options);
        await replica.Database.OpenConnectionAsync();
        var pid = ((Npgsql.NpgsqlConnection)replica.Database.GetDbConnection()).ProcessID;
        using var caller = new CancellationTokenSource();
        Task waiting = statement
            ? new MonthlyClose(replica, settings).ImportAsync(Unbalanced(), "finance", true, caller.Token)
            : new ContactPolicy(replica, settings).RenewalAsync("retail", new("", "purpose", "+919999999999"), caller.Token);
        var blocked = db.Database.SqlQuery<bool>($"SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS \"Value\"");
        await IntegrationEnvironmentFixture.PollUntilAssertedAsync(() => blocked.SingleAsync(),
            "The read did not wait for the catalog transaction.");
        await caller.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        // The abandoned wait must not leave its transaction on the context.
        await using var next = await replica.Database.BeginTransactionAsync();
    }

    [Fact]
    public async Task Two_replicas_claim_one_operation_and_one_grant_version()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var settings = new CatalogSettings { Sender = new WhatsAppOptions { Mode = WhatsAppMode.Simulated } };
        await CatalogFixtures.SeedAsync(db, settings);
        db.ChangeTracker.Clear();
        var repo = new TemplateCatalog(db, settings);
        var revision = await repo.Revisions.SingleAsync(r => r.Key == "payment_received" && r.Variant == "Text" && r.Locale == "en-US");
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(db.Database.GetConnectionString()).Options;
        async Task<Guid> SubmitAsync(string actor)
        {
            await using var replica = new MessageBridgeDbContext(options);
            return (await new TemplateCatalog(replica, settings).QueueAsync(revision.Id, 1, true, actor)).Id;
        }
        var attempts = await Task.WhenAll(SubmitAsync("alpha"), SubmitAsync("beta"));
        attempts.Distinct().Count().ShouldBe(1);
        await ApproveAsync(repo, settings);
        var change = new Decision(revision.Id, "Text", 0, "Publish", "test", null);
        async Task<int> PublishAsync(string actor)
        {
            await using var replica = new MessageBridgeDbContext(options);
            try
            {
                var catalog = new TemplateCatalog(replica, settings);
                await catalog.PublishAsync("retail", revision.Key, revision.Locale, change, actor);
                return 200;
            }
            catch (CatalogError error)
            {
                return error.Status;
            }
        }
        var results = await Task.WhenAll(PublishAsync("alpha"), PublishAsync("beta"));
        results.Order().ShouldBe([200, 409]);
        (await repo.Grants.CountAsync()).ShouldBe(1);
        (await repo.History.CountAsync(a => a.Action == "Publish")).ShouldBe(1);
        (await repo.History.CountAsync(a => a.Action == "Create")).ShouldBe(1);
    }

    private static async Task ApproveAsync(TemplateCatalog repo, CatalogSettings settings)
    {
        using var http = new HttpClient();
        await repo.ProcessAsync(new CatalogClient(http, settings, new EphemeralDataProtectionProvider()), default);
    }
}
