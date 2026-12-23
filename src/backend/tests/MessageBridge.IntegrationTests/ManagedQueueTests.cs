using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class ManagedQueueTests(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    [Fact]
    public async Task Restart_defers_unavailable_keys_and_rotation_preserves_accepted_work()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await ConvertAsync(db, Retail);
        await ConvertAsync(db, Garage);
        var a = Request(Retail);
        var b = Request(Garage);
        b.MessageId = a.MessageId;
        (await SendAsync(a)).ShouldBe("Queued");
        (await SendAsync(b)).ShouldBe("Queued");

        _settings.Runtime.TryRemove(Retail, out var old).ShouldBeTrue();
        await DrainAsync();
        _calls.Count.ShouldBe(1);
        var row = await db.Set<WhatsAppDispatch>().AsNoTracking().SingleAsync(d => d.ApplicationId == Retail);
        row.State.ShouldBe("Deferred");
        row.Reason.ShouldBe("KeyPending");
        var first = await db.Set<ApplicationKey>().SingleAsync(k => k.ApplicationId == Retail);
        first.Until = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        _settings.Archived[(Retail, 1)] = old!.Secret(1)!;
        _settings.Runtime[Retail] = new Binding { KeyVersion = 2, Policy = "Allow", Secrets = { [2] = "unused" } };
        await db.Set<ReadyWork>().ExecuteUpdateAsync(set => set.SetProperty(w => w.Due, _now));
        await DrainAsync();
        _calls.Count.ShouldBe(2);
        (await db.Set<ReadyWork>().AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_burst_is_paced_and_revocation_stops_remaining_work_without_a_cached_route()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await ConvertAsync(db, Retail);
        for (var count = 0; count < 3; count++)
        {
            (await SendAsync(Request(Retail))).ShouldBe("Queued");
        }
        await DrainAsync();
        _calls.Count.ShouldBe(1);
        (await db.Set<WhatsAppDispatch>().CountAsync(d => d.Reason == "ApplicationRateLimited")).ShouldBe(2);
        await db.Set<WhatsAppAttempt>().ExecuteUpdateAsync(set => set.SetProperty(a => a.StartedAt, _now.AddSeconds(-5)));
        await db.Set<ReadyWork>().ExecuteUpdateAsync(set => set.SetProperty(w => w.Due, _now));
        await DrainAsync();
        _calls.Count.ShouldBe(2);
        var key = await db.Set<ApplicationKey>().SingleAsync();
        key.Revoked = true;
        await db.SaveChangesAsync();
        _settings.Runtime.Clear();
        _settings.Bindings.Clear();
        await db.Set<ReadyWork>().ExecuteUpdateAsync(set => set.SetProperty(w => w.Due, _now));
        await DrainAsync();
        _calls.Count.ShouldBe(2);
        (await db.Set<ReadyWork>().AnyAsync()).ShouldBeFalse();
        (await db.Set<WhatsAppDispatch>().CountAsync(d => d.State == "Blocked")).ShouldBe(1);
    }

    private static MessageBridge.Contracts.V2.SendUtilityCommand Request(string app)
    {
        var c = UtilityRouteTests.Link(app);
        c.ClearTenantId();
        c.ApplicationOnly = true;
        return c;
    }

    private async Task ConvertAsync(MessageBridgeDbContext db, string app)
    {
        _settings.Bindings.Remove(app);
        _settings.Runtime[app] = new Binding { Policy = "Allow", Secrets = { [1] = Environment.GetEnvironmentVariable(_variable)! } };
        var p = await db.Set<Product>().SingleAsync(p => p.ApplicationId == app);
        p.CredentialVersion = 1;
        p.Tenants = [];
        p.PerSecond = 1;
        db.Add(new ApplicationKey
        {
            Scope = p.Scope,
            ApplicationId = app,
            Version = 1,
            BrokerUser = app,
            BrokerHash = app,
            ControlHash = app,
            ReadHash = app,
            Master = "test",
            Wrapped = []
        });
        await db.SaveChangesAsync();
        await new ContactPolicy(db, _settings).UpdateAsync(app, Grant(""), 1);
    }
}
