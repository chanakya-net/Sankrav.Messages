using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class ApplicationPricingTests(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    private async Task PriceAsync(MessageBridgeDbContext db, ApplicationPricing pricing)
    {
        db.ChangeTracker.Clear();
        var catalog = new TemplateCatalog(db, _settings);
        await using var tx = await catalog.LockAsync();
        var product = await catalog.Registered.SingleAsync(p => p.ApplicationId == Retail);
        await new ApplicationPrices(db, _settings).SaveAsync(product, pricing, "operator", "Agreed price");
        await catalog.CommitAsync(tx);
        db.ChangeTracker.Clear();
    }

    private static SendUtilityCommand Message(string app = Retail)
    {
        var c = UtilityRouteTests.Link(app);
        c.PhoneNumber = "+919876543210";
        return c;
    }

    private async Task DeliverAsync(MessageBridgeDbContext db)
    {
        foreach (var a in await db.Set<WhatsAppAttempt>().AsNoTracking().ToListAsync())
        {
            db.Add(new DeliveryItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Scope = _settings.Scope,
                Sender = a.SenderId,
                ProviderId = a.ProviderId,
                Kind = "delivered",
                Billable = true,
                Received = _now,
                ProviderTime = _now,
                Due = _now
            });
        }
        await db.SaveChangesAsync();
        await DeliveryProjection.RunAsync(db, _settings, DateTimeOffset.UtcNow, default);
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Concurrent_sends_stop_at_the_balance_and_settle_against_metas_statement()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        // Treat the seeded balances as created while the global rules were off.
        await db.Set<Allocation>().ExecuteUpdateAsync(u => u.SetProperty(p => p.PricingOnly, true));
        _settings.Rules.Enabled = false;
        await PriceAsync(db, new(0.2m, 0.1357m, 1.0185m, 0.5m));
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SendAsync(Message())));
        results.Count(r => r == "Accepted").ShouldBe(2);
        results.Count(r => r == "BudgetExceeded").ShouldBe(3);
        (await SendAsync(Message(Garage))).ShouldBe("Accepted");
        var accounts = new Accounts(db, _settings);
        (await accounts.Periods(Retail).AsNoTracking().SingleAsync()).Held.ShouldBe(0.4m);
        await DeliverAsync(db);
        await accounts.VerifyAsync();
        var period = await accounts.Periods(Retail).SingleAsync();
        (period.Held, period.Settled, period.Freeze).ShouldBe((0m, 0.4m, null));
        var month = DateOnly.FromDateTime(_now.AddHours(5.5).Date);
        var invoice = new Invoice("123", Retail, month.AddDays(1 - month.Day), 1, "INR", "month-1",
            [new ChargeLine("utility", 0.23m)], 0, 0, 0.0414m, 0.2714m);
        await new MonthlyClose(db, _settings).ImportAsync(invoice, "finance", false);
        var statement = await db.Set<Statement>().SingleAsync();
        (statement.Ledger, statement.Variance, statement.Pending, statement.Frozen).ShouldBe((0.23m, 0m, 0m, false));
    }

    [Fact]
    public async Task Low_balances_block_queued_messages_and_retries_until_reviewed()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await ConvertAsync(db, Retail);
        await db.Set<Allocation>().ExecuteUpdateAsync(u => u.SetProperty(p => p.PricingOnly, true));
        _settings.Rules.Enabled = false;
        var c = Message();
        c.ApplicationOnly = true;
        c.ClearTenantId();
        (await SendAsync(c)).ShouldBe("Queued");
        await PriceAsync(db, new(0.2m, 0.1357m, 1.0185m, 0.1m));
        await DrainAsync();
        _calls.ShouldBeEmpty();
        var blocked = await db.Set<WhatsAppDispatch>().AsNoTracking().SingleAsync();
        (blocked.State, blocked.Reason, blocked.Governed).ShouldBe(("Blocked", "BudgetExceeded", false));
        await PriceAsync(db, new(0.2m, 0.1357m, 1.0185m, 0.2m));
        await new Accounts(db, _settings).ReviewAsync(Retail, blocked.Id, "operator", "Balance raised");
        Response = _ => new(Application.Providers.WhatsAppOutcome.Rejected, ProviderCode: 130429);
        await DrainAsync();
        _calls.Count.ShouldBe(1);
        db.ChangeTracker.Clear();
        await DeliveryProjection.RunAsync(db, _settings, DateTimeOffset.UtcNow, default);
        db.ChangeTracker.Clear();
        await PriceAsync(db, new(0.3m, 0.1357m, 1.0185m));
        await db.Set<WhatsAppAttempt>().ExecuteUpdateAsync(u => u.SetProperty(a => a.NextEligibleAt, _now.AddMinutes(-1))
            .SetProperty(a => a.StartedAt, _now.AddSeconds(-5)));
        await Worker(db).RetryAsync(blocked.Id, default);
        _calls.Count.ShouldBe(1);
        db.ChangeTracker.Clear();
        var retried = await db.Set<WhatsAppDispatch>().SingleAsync();
        (retried.Reason, retried.Priced).ShouldBe(("BudgetExceeded", true));
        (await new Accounts(db, _settings).Periods(Retail).SingleAsync()).Held.ShouldBe(0);
    }

    [Fact]
    public async Task Application_prices_replace_configured_rates_while_consent_rules_still_apply()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await PriceAsync(db, new(0.2m, 0.1357m, 1.0185m, 50m));
        await SendAsync(Message());
        await DrainAsync();
        _calls.ShouldBeEmpty();
        await new ContactPolicy(db, _settings).UpdateAsync(Retail, Grant() with
        {
            Recipient = "+919876543210",
            Reference = "consent-india"
        });
        var c = Message();
        c.ConsentRef = "consent-india";
        await SendAsync(c);
        await DrainAsync();
        _calls.Count.ShouldBe(1);
        var hold = await db.Set<Coverage>().SingleAsync();
        (hold.Amount, hold.Cost).ShouldBe((0.2m, 0.115m));
        (await db.Set<Allocation>().SingleAsync(p => p.App == Retail)).PricingOnly.ShouldBeFalse();
    }
}
