using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsFinance(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{

    [Theory]
    [InlineData("0.115", 1)]
    [InlineData("0.11499999", 0)]
    [InlineData("0", 0)]
    public async Task Racing_for_last_fractional_amount(string limit, int count)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        await SetupAsync(scenario.DbContext, limit);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await SendAsync(UtilityRouteTests.Link(Retail));
        await Task.WhenAll(DrainAsync(), DrainAsync());
        _calls.Count.ShouldBe(count);
        (await scenario.DbContext.Set<Permit>().SumAsync(p => p.Count)).ShouldBe(count * 4);
    }

    [Fact]
    public async Task Preview_and_operations_are_versioned_idempotent_and_auditable()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var accounts = new Accounts(db, _settings);
        var change = Budget("125") with { Preview = true, ExpectedVersion = 1 };
        (await accounts.ChangeAsync(Retail, change, "alpha")).Available.ShouldBe(125m);
        (await accounts.Periods(Retail).AsNoTracking().SingleAsync()).Limit.ShouldBe(100m);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        change = change with { Preview = false };
        await Should.ThrowAsync<CatalogError>(() => accounts.ChangeAsync(Retail, change, "alpha"));
        await Should.ThrowAsync<CatalogError>(() => accounts.ChangeAsync(Retail, change with
        {
            ExpectedVersion = 2,
            Amount = "0.1"
        }, "alpha"));
        var credit = change with { ExpectedVersion = 2, Kind = "Credit", Amount = "25" };
        var period = await accounts.ChangeAsync(Retail, credit, "alpha");
        period.Available.ShouldBe(124.885m);
        period.Renewal.ShouldBe(100);
        var offset = TimeSpan.FromHours(5.5);
        var replay = credit with { Start = credit.Start.ToOffset(offset), End = credit.End.ToOffset(offset) };
        (await accounts.ChangeAsync(Retail, replay, "alpha")).Version.ShouldBe(3);
        (await accounts.ChangeAsync(Retail, credit, "alpha")).Version.ShouldBe(3);
        await Should.ThrowAsync<CatalogError>(() => accounts.ChangeAsync(Retail, credit with { Amount = "26" }, "alpha"));
        var history = await accounts.HistoryAsync(Retail, period.Id, 0, long.MaxValue);
        history.Count.ShouldBe(3);
        history.Last().Actor.ShouldBe("alpha");
        history.Last().Before.ShouldBe(99.885m);
        await Should.ThrowAsync<CatalogError>(() => accounts.HistoryAsync(Garage, period.Id, 0, long.MaxValue));
        await Should.ThrowAsync<Npgsql.PostgresException>(() => db.Set<Posting>().ExecuteDeleteAsync());
    }

    [Fact]
    public async Task Thresholds_rearm_and_deficits_survive_midnight_until_reconciled()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var accounts = new Accounts(db, _settings);
        async Task<Allocation> Apply(string kind, string amount, int version) =>
            await accounts.ChangeAsync(Retail, Budget(amount) with { Kind = kind, ExpectedVersion = version }, "finance");
        var first = await Apply("Charge", "100", 1);
        first.Threshold.ShouldBe(100);
        await Apply("Refund", "30", 2);
        await Apply("Charge", "31", 3);
        var ledger = await accounts.HistoryAsync(Retail, first.Id, 0, long.MaxValue);
        ledger[1].Alerts.ShouldBe([80, 95, 100]);
        ledger[2].Alerts.ShouldBeEmpty();
        ledger[3].Alerts.ShouldBe(ledger[1].Alerts);
        first.Available.ShouldBe(-1m);
        first.Freeze.ShouldBe("Deficit");
        var next = await accounts.ReadAsync(Retail, first.End);
        next!.Available.ShouldBe(100m);
        (await accounts.ReadAsync(Retail, first.End))!.Id.ShouldBe(next.Id);
        await Should.ThrowAsync<CatalogError>(() => Apply("Unfreeze", "0", 4));
        await Apply("Credit", "3", 4);
        await Apply("Unfreeze", "0", 5);
        first.Freeze.ShouldBeNull();
        first.Limit += 1;
        await db.SaveChangesAsync();
        await accounts.VerifyAsync();
        first.Freeze.ShouldBe("LedgerMismatch");
        await Should.ThrowAsync<CatalogError>(() => Apply("Unfreeze", "0", first.Version));
        await SendAsync(UtilityRouteTests.Link(Retail));
        await SendAsync(UtilityRouteTests.Link(Garage));
        await DrainAsync();
        _calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Funding_requires_deliberate_review_and_current_permission()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db, "0");
        var accounts = new Accounts(db, _settings);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        var id = (await db.Set<WhatsAppDispatch>().SingleAsync()).Id;
        await accounts.ChangeAsync(Retail, Budget("50") with { ExpectedVersion = 1 }, "operator");
        await DrainAsync();
        _calls.ShouldBeEmpty();
        await accounts.ReviewAsync(Retail, id, "operator", "Reviewed");
        await new ContactPolicy(db, _settings).UpdateAsync(Retail, Grant() with { Kind = "Withdraw" });
        await DrainAsync();
        _calls.ShouldBeEmpty();
        (await db.Set<WhatsAppDispatch>().AsNoTracking().SingleAsync()).Reason.ShouldBe("Suppressed");
    }

    [Fact]
    public async Task Reporting_uses_committed_balance_and_never_rounds_fractional_capacity_up()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var accounts = new Accounts(db, _settings);
        await accounts.ChangeAsync(Retail, Budget("69") with { Kind = "Charge", ExpectedVersion = 1 }, "finance");
        for (var i = 0; i < 20; i++)
        {
            await SendAsync(UtilityRouteTests.Link(Retail));
        }
        await DrainAsync();
        db.ChangeTracker.Clear();
        var summary = JsonSerializer.SerializeToElement(await accounts.SummaryAsync(Retail));
        summary.GetProperty("Period").GetProperty("Available").GetDecimal().ShouldBe(28.70m);
        summary.GetProperty("Rates")[0].GetProperty("Remaining").GetDecimal().ShouldBe(249);
        await accounts.ChangeAsync(Retail, Budget("28.635") with { Kind = "Charge", ExpectedVersion = 22 }, "finance");
        var exhausted = JsonSerializer.SerializeToElement(await accounts.SummaryAsync(Retail));
        exhausted.GetProperty("Rates")[0].GetProperty("Insufficient").GetBoolean().ShouldBeTrue();
        exhausted.GetProperty("Period").GetProperty("Threshold").GetInt32().ShouldBe(95);
    }

    [Fact]
    public async Task Reconciled_price_releases_only_the_unused_fraction_of_the_original_hold()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        var accounts = new Accounts(db, _settings);
        var hold = await db.Set<Coverage>().SingleAsync();
        var settlement = Budget("0.100") with
        {
            Kind = "Settle",
            DispatchId = hold.DispatchId,
            Attempt = 1,
            ExpectedVersion = 2,
            Reason = "Evidence 17"
        };
        await Should.ThrowAsync<CatalogError>(() => accounts.ChangeAsync(Retail, settlement, "operator"));
        await EvidenceAsync(db, "delivered", null);
        var balance = await accounts.ChangeAsync(Retail, settlement, "operator");
        balance.Settled.ShouldBe(0.1m);
        balance.Available.ShouldBe(99.9m);
        balance.Held.ShouldBe(0);
        await EvidenceAsync(db, "read", true);
        (await accounts.Periods(Retail).SingleAsync()).Settled.ShouldBe(0.1m);
        (await accounts.MatchesAsync(balance)).ShouldBeTrue();
    }

    private async Task EvidenceAsync(MessageBridgeDbContext db, string kind, bool? billable)
    {
        var id = _calls.Single().CallbackReference.ToString("N");
        var status = new
        { id, status = kind, timestamp = "1700000000", pricing = new { billable }, errors = new[] { new { code = 131026 } } };
        var value = new { metadata = new { phone_number_id = "456" }, statuses = new[] { status } };
        var entry = new { id = "123", changes = new[] { new { field = "messages", value } } };
        var root = JsonSerializer.SerializeToElement(new { @object = "whatsapp_business_account", entry = new[] { entry } });
        await CallbackBatch.StoreAsync(db, CallbackBatch.Parse(root, _settings, _now), default);
        db.ChangeTracker.Clear();
        await DeliveryProjection.RunAsync(db, _settings, DateTimeOffset.UtcNow, default);
        db.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(true, "delivered")]
    [InlineData(false, "delivered")]
    [InlineData(true, "read")]
    public async Task Late_evidence_closes_once_and_keeps_failure_history(bool paid, string kind)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        var accounts = new Accounts(db, _settings);
        var old = await accounts.Periods(Retail).SingleAsync();
        await accounts.ReadAsync(Retail, old.End);
        foreach (var fact in new[] { "sent", "failed", kind })
        {
            await EvidenceAsync(db, fact, null);
            (await accounts.Periods(Retail).SingleAsync(p => p.Id == old.Id)).Held.ShouldBe(0.115m);
        }
        await EvidenceAsync(db, kind, paid);
        await EvidenceAsync(db, kind, paid);
        await EvidenceAsync(db, "read", paid);
        await DeliveryProjection.RebuildAsync(db, _settings, false, default);
        var period = await accounts.Periods(Retail).SingleAsync(p => p.Id == old.Id);
        period.Held.ShouldBe(0);
        period.Settled.ShouldBe(paid ? 0.115m : 0m);
        (await db.Set<DeliveryView>().SingleAsync()).Conflict.ShouldBeTrue();
        (await db.Set<Posting>().CountAsync(p => p.Kind == "Close")).ShouldBe(1);
        (await accounts.MatchesAsync(period)).ShouldBeTrue();
        (await accounts.Periods(Retail).SingleAsync(p => p.Id != old.Id)).Available.ShouldBe(100m);
    }

    [Fact]
    public async Task Fixed_period_does_not_renew_and_missing_funding_or_downgrade_cannot_authorize()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var accounts = new Accounts(db, _settings);
        var fixedPeriod = Budget() with { Monthly = false, ExpectedVersion = 1, RenewalScope = "CurrentAndFuture" };
        var allocation = await accounts.ChangeAsync(Retail, fixedPeriod, "operator");
        (await accounts.ReadAsync(Retail, allocation.End)).ShouldBeNull();
        await Should.ThrowAsync<CatalogError>(() => accounts.ChangeAsync(Retail, fixedPeriod with
        {
            OperationId = Guid.NewGuid(),
            Start = fixedPeriod.Start.AddMinutes(1),
            ExpectedVersion = 0
        }, "operator"));
        _settings.Rules.Enabled = false;
        (await SendAsync(UtilityRouteTests.Link(Retail))).ShouldBe("GovernanceRequired");
        _settings.Rules.Enabled = true;
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        var history = await accounts.HistoryAsync(Retail, allocation.Id, 0, long.MaxValue);
        var json = JsonSerializer.Serialize(history);
        json.ShouldNotContain(Grant().Recipient);
        json.ShouldNotContain("demo%2Fvalue");
        json.ShouldNotContain("Demo Store");
        json.ShouldNotContain(Grant().Reference);
        (await accounts.Periods("unknown").AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Fresh_rate_is_resolved_at_dispatch_and_invalid_quotes_fail_closed()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var rules = _settings.Rules;
        var rate = rules.Rates.Single();
        foreach (var invalid in new Rate[][] { [], [rate, rate], [rate with { FreshUntil = _now }],
            [rate with { Currency = "USD" }], [rate with { Ceiling = -1 }] })
        {
            await SendAsync(UtilityRouteTests.Link(Retail));
            rules.Rates = invalid;
            await DrainAsync();
        }
        (await db.Set<WhatsAppDispatch>().CountAsync(d => d.Reason == "PricingUnavailable")).ShouldBe(5);
        _calls.ShouldBeEmpty();
        await SendAsync(UtilityRouteTests.Link(Retail));
        rules.Rates = [rate with { TaxPercent = 18, Version = "new" }];
        await DrainAsync();
        (await db.Set<Coverage>().SingleAsync()).Amount.ShouldBe(0.1357m);
        rules.Rates = [rate with { Ceiling = 0 }];
        await SendAsync(UtilityRouteTests.Link(Garage));
        await DrainAsync();
        _calls.Count.ShouldBe(2);
        (await db.Set<Coverage>().CountAsync(h => h.Amount == 0)).ShouldBe(1);
    }

}
