using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ApplicationPricingTests
{
    private const string App = "retail";
    internal static readonly ApplicationPricing Prices = new(0.2m, 0.1357m, 1.5m, 10m);

    internal static async Task SaveAsync(Scenario s, ApplicationPricing pricing)
    {
        s.Db.ChangeTracker.Clear();
        await using var tx = await s.Catalog.LockAsync();
        var product = await s.Catalog.Registered.SingleAsync(p => p.ApplicationId == App);
        product.SettingsVersion++;
        await new ApplicationPrices(s.Db, s.Settings).SaveAsync(product, pricing, "operator", "Agreed price");
        await s.Catalog.CommitAsync(tx);
    }

    internal static async Task<SendUtilityCommand> SetupAsync(Scenario s, ApplicationPricing? pricing)
    {
        await s.SetupAsync(CatalogFixtures.Receipt);
        if (pricing != null)
        {
            await SaveAsync(s, pricing);
        }
        return Next();
    }

    internal static SendUtilityCommand Next(string phone = "+919876543210")
    {
        var c = Scenario.Request(CatalogFixtures.Receipt);
        c.PhoneNumber = phone;
        return c;
    }

    internal static Task<string> SendAsync(Scenario s, SendUtilityCommand c, string? id = "wamid")
    {
        var outcome = id == null ? WhatsAppOutcome.Rejected : WhatsAppOutcome.Accepted;
        return s.SendAsync(c, (_, _, _) => Task.FromResult(new WhatsAppReceipt(outcome, ProviderId: id)));
    }

    internal static Task<Allocation> BalanceAsync(Scenario s) => new Accounts(s.Db, s.Settings).Periods(App).SingleAsync();

    [Theory]
    [InlineData("0.115", "18", "0.1357")]
    [InlineData("0.8631", "18", "1.0185")]
    [InlineData("0.115", "0", "0.115")]
    public void Minimum_is_the_meta_rate_plus_tax_rounded_up(string price, string tax, string expected)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        new MetaRate
        {
            Scope = "test",
            Prefix = MetaRates.Prefix,
            Category = "Utility",
            Actor = "test",
            Reason = "test",
            Price = decimal.Parse(price, culture),
            TaxPercent = decimal.Parse(tax, culture)
        }.Minimum.ShouldBe(decimal.Parse(expected, culture));
    }

    [Fact]
    public async Task Prices_below_the_minimum_and_invalid_balances_are_refused_without_changing_the_application()
    {
        using var s = new Scenario(true, true);
        await SetupAsync(s, null);
        foreach (var bad in new[]
        {
            Prices with { Utility = 0.1356m }, Prices with { Authentication = 0 }, Prices with { Marketing = 1.0184m },
            Prices with { Utility = 0.20001m }, Prices with { Marketing = 10_000m }, Prices with { MonthlyBalance = null },
            Prices with { MonthlyBalance = 0 }, Prices with { MonthlyBalance = -5 }, Prices with { MonthlyBalance = 1.00001m }
        })
        {
            (await Should.ThrowAsync<CatalogError>(() => SaveAsync(s, bad))).Status.ShouldBe(400);
        }
        s.Db.ChangeTracker.Clear();
        (await s.Catalog.Registered.SingleAsync(p => p.ApplicationId == App)).Priced.ShouldBeFalse();
        (await s.Db.Set<Allocation>().AnyAsync()).ShouldBeFalse();
        await SaveAsync(s, new(0.1357m, 0.1357m, 1.0185m, 1m));
        var audit = await s.Catalog.History.SingleAsync(a => a.Action.StartsWith("Prices"));
        audit.Action.ShouldBe("Prices INR: Utility 0.1357, OTP 0.1357, Marketing 1.0185, monthly balance 1.00");
        audit.Actor.ShouldBe("operator");
    }

    [Fact]
    public async Task Each_message_reserves_the_current_selling_price_and_records_metas_cost()
    {
        using var s = new Scenario(true, true);
        (await SendAsync(s, await SetupAsync(s, null))).ShouldBe("Accepted");
        (await s.Db.Set<Coverage>().AnyAsync()).ShouldBeFalse();
        await SaveAsync(s, Prices);
        (await SendAsync(s, Next())).ShouldBe("Accepted");
        await SaveAsync(s, Prices with { Utility = 0.25m, MonthlyBalance = null });
        (await SendAsync(s, Next())).ShouldBe("Accepted");
        var holds = await s.Db.Set<Coverage>().OrderBy(h => h.Amount).ToListAsync();
        holds.Select(h => h.Amount).ShouldBe([0.2m, 0.25m]);
        holds.ShouldAllBe(h => h.Cost == 0.115m && h.CostTax == 0.0207m);
        var period = await BalanceAsync(s);
        period.Held.ShouldBe(0.45m);
        period.Available.ShouldBe(9.55m);
        period.PricingOnly.ShouldBeTrue();
        (await s.Db.Set<Permit>().AnyAsync()).ShouldBeFalse();
    }

    [Theory]
    [InlineData("low", "BudgetExceeded")]
    [InlineData("paused", "BudgetExceeded")]
    [InlineData("country", "PricingUnavailable")]
    public async Task A_low_balance_or_an_unpriced_country_blocks_the_message(string change, string reason)
    {
        using var s = new Scenario(true, true);
        await SetupAsync(s, Prices with { MonthlyBalance = change == "low" ? 0.19m : 10m });
        if (change == "paused")
        {
            (await BalanceAsync(s)).Paused = true;
            await s.Db.SaveChangesAsync();
        }
        (await SendAsync(s, Next(change == "country" ? "+12025550123" : "+919876543210"))).ShouldBe(reason);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe("Blocked");
        (await s.Db.Set<WhatsAppAttempt>().AnyAsync()).ShouldBeFalse();
        (await BalanceAsync(s)).Held.ShouldBe(0);
    }

    [Theory]
    [InlineData(true, "0.2")]
    [InlineData(false, "0")]
    [InlineData(null, "0")]
    public async Task Billable_delivery_spends_the_price_and_free_or_rejected_messages_release_it(bool? billable, string spent)
    {
        using var s = new Scenario(true, true);
        await SendAsync(s, await SetupAsync(s, Prices), billable == null ? null : "wamid");
        var attempt = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        if (billable != null)
        {
            s.Db.Add(new DeliveryItem
            {
                Id = "delivered",
                Scope = s.Settings.Scope,
                Sender = attempt.SenderId,
                ProviderId = "wamid",
                Reference = attempt.CallbackReference,
                Kind = "delivered",
                Billable = billable,
                Match = "Waiting",
                Received = DateTimeOffset.UtcNow,
                Due = DateTimeOffset.UtcNow.AddSeconds(-1)
            });
            await s.Db.SaveChangesAsync();
        }
        await DeliveryProjection.RunAsync(s.Db, s.Settings, DateTimeOffset.UtcNow, default);
        var period = await BalanceAsync(s);
        period.Held.ShouldBe(0);
        period.Settled.ShouldBe(decimal.Parse(spent, System.Globalization.CultureInfo.InvariantCulture));
        await new Accounts(s.Db, s.Settings).VerifyAsync();
        period.Freeze.ShouldBeNull();
    }

    [Fact]
    public async Task Statements_are_compared_with_metas_cost_so_margin_is_not_a_variance()
    {
        using var s = new Scenario(true, true);
        await SendAsync(s, await SetupAsync(s, Prices));
        var period = await BalanceAsync(s);
        var month = DateOnly.FromDateTime(period.Start.ToOffset(TimeSpan.FromMinutes(330)).Date);
        var invoice = new Invoice(s.Settings.Sender.WabaId, App, month, 1, "INR", "statement-1",
            [new("utility", 0.115m)], 0, 0, 0.0207m, 0.1357m);
        var close = new MonthlyClose(s.Db, s.Settings);
        (await close.ImportAsync(invoice, "finance", true)).Pending.ShouldBe(0.115m);
        var hold = await s.Db.Set<Coverage>().SingleAsync();
        s.Db.Add(new DeliveryItem
        {
            Id = "delivered",
            Scope = s.Settings.Scope,
            DispatchId = hold.DispatchId,
            Attempt = 1,
            Kind = "delivered",
            Match = "Matched"
        });
        await s.Db.SaveChangesAsync();
        await new Accounts(s.Db, s.Settings).ChangeAsync(App, new BudgetChange(Guid.NewGuid(), period.Version, period.Start,
            period.End, "0.2", "Confirmed")
        {
            Kind = "Settle",
            DispatchId = hold.DispatchId,
            Attempt = 1
        }, "finance");
        (await BalanceAsync(s)).Settled.ShouldBe(0.2m);
        var result = await close.ImportAsync(invoice, "finance", true);
        result.ShouldBe(new Comparison(0.115m, 0.115m, 0, 0, 0.1357m, 0.115m));
    }

    [Fact]
    public async Task A_higher_meta_rate_applies_only_when_a_price_is_changed()
    {
        using var s = new Scenario(true, true);
        await SetupAsync(s, new(0.1357m, 0.1357m, 1.0185m, 10m));
        var rates = new MetaRates(s.Db, s.Settings);
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(330)).Date);
        var rise = new MetaRateEdit("Utility", 0.15m, 18, today, "New rate card");
        await rates.AddAsync(rise, "operator");
        await rates.AddAsync(rise with { Price = 5m, Start = today.AddDays(1) }, "operator");
        (await rates.CurrentAsync(DateTimeOffset.UtcNow))["Utility"].Minimum.ShouldBe(0.177m);
        (await SendAsync(s, Next())).ShouldBe("Accepted");
        var hold = await s.Db.Set<Coverage>().SingleAsync();
        hold.Amount.ShouldBe(0.1357m);
        hold.Cost.ShouldBe(0.15m);
        await SaveAsync(s, new(0.1357m, 0.2m, 1.0185m));
        (await Should.ThrowAsync<CatalogError>(() => SaveAsync(s, new(0.1769m, 0.2m, 1.0185m)))).Message.ShouldContain("0.1770");
        foreach (var bad in new[]
        {
            rise with { Category = "Service" }, rise with { Price = 0 }, rise with { TaxPercent = 101 }, rise with { Reason = " " },
            rise with { Start = new DateOnly(2020, 1, 1) }
        })
        {
            (await Should.ThrowAsync<CatalogError>(() => rates.AddAsync(bad, "operator"))).Status.ShouldBe(400);
        }
        (await Should.ThrowAsync<CatalogError>(() => rates.AddAsync(rise with { Start = today.AddDays(-1) }, "operator")))
            .Status.ShouldBe(409);
        (await s.Catalog.History.CountAsync(a => a.Action.StartsWith("Meta rate Utility INR"))).ShouldBe(2);
    }

    [Fact]
    public async Task Changing_the_monthly_balance_keeps_credits_and_cannot_undercut_commitments()
    {
        using var s = new Scenario(true, true);
        await SetupAsync(s, Prices);
        var accounts = new Accounts(s.Db, s.Settings);
        var period = await BalanceAsync(s);
        await accounts.ChangeAsync(App, new BudgetChange(Guid.NewGuid(), 1, period.Start, period.End, "5", "Top-up") { Kind = "Credit" },
            "finance");
        await SaveAsync(s, Prices with { MonthlyBalance = 20m });
        period = await BalanceAsync(s);
        period.Limit.ShouldBe(25m);
        period.Renewal.ShouldBe(20m);
        (await SendAsync(s, Next())).ShouldBe("Accepted");
        await SaveAsync(s, Prices with { MonthlyBalance = 1m });
        (await SendAsync(s, Next())).ShouldBe("Accepted");
        period = await BalanceAsync(s);
        period.Limit.ShouldBe(6m);
        var next = (await accounts.ReadAsync(App, period.End)).ShouldNotBeNull();
        next.Limit.ShouldBe(1m);
        next.PricingOnly.ShouldBeTrue();
        period.Limit = period.Held;
        period.Renewal = 1m;
        await s.Db.SaveChangesAsync();
        (await Should.ThrowAsync<CatalogError>(() => SaveAsync(s, Prices with { MonthlyBalance = 0.3m }))).Status.ShouldBe(409);
    }

    [Fact]
    public async Task A_limit_lowered_for_one_month_does_not_reduce_a_new_monthly_balance()
    {
        using var s = new Scenario(true, true);
        await SetupAsync(s, Prices with { MonthlyBalance = 100m });
        var period = await BalanceAsync(s);
        await new Accounts(s.Db, s.Settings).ChangeAsync(App, new BudgetChange(Guid.NewGuid(), 1, period.Start, period.End, "60", "Cap"),
            "finance");
        await SaveAsync(s, Prices with { MonthlyBalance = 100m });
        (await BalanceAsync(s)).Limit.ShouldBe(60m);
        await SaveAsync(s, Prices with { MonthlyBalance = 40m });
        period = await BalanceAsync(s);
        (period.Limit, period.Renewal).ShouldBe((40m, 40m));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task A_custom_period_must_be_changed_under_budgets(int minutes)
    {
        using var s = new Scenario(true, true);
        await SetupAsync(s, null);
        var now = DateTimeOffset.UtcNow;
        s.Db.Add(new Allocation
        {
            Scope = s.Settings.Scope,
            App = App,
            Start = now.AddMinutes(minutes),
            End = Accounts.Month(now).AddDays(40)
        });
        await s.Db.SaveChangesAsync();
        (await Should.ThrowAsync<CatalogError>(() => SaveAsync(s, Prices))).Status.ShouldBe(409);
    }

    [Fact]
    public async Task Summary_shows_application_prices_and_says_when_a_balance_is_not_enforced()
    {
        using var s = new Scenario(true, true);
        await SetupAsync(s, null);
        var accounts = new Accounts(s.Db, s.Settings);
        static System.Text.Json.JsonElement Json(object value) => System.Text.Json.JsonSerializer.SerializeToElement(value);
        Json(await accounts.SummaryAsync(App)).GetProperty("Enforced").GetBoolean().ShouldBeFalse();
        await SaveAsync(s, Prices);
        var summary = Json(await accounts.SummaryAsync(App));
        summary.GetProperty("Enforced").GetBoolean().ShouldBeTrue();
        summary.GetProperty("Priced").GetBoolean().ShouldBeTrue();
        var rate = summary.GetProperty("Rates").EnumerateArray().First();
        rate.GetProperty("Price").GetDecimal().ShouldBe(0.2m);
        rate.GetProperty("Cost").GetDecimal().ShouldBe(0.1357m);
        rate.GetProperty("Remaining").GetDecimal().ShouldBe(50);
        Json(await new MetaRates(s.Db, s.Settings).ListAsync()).GetProperty("Current").GetArrayLength().ShouldBe(3);
    }

    [Fact]
    public async Task Balances_from_the_global_rules_still_block_sending_when_the_rules_are_switched_off()
    {
        using var s = new Scenario(true, true);
        var c = await SetupAsync(s, Prices);
        s.Settings.Rules.Enabled = true;
        var period = await BalanceAsync(s);
        await new Accounts(s.Db, s.Settings).ChangeAsync(App, new BudgetChange(Guid.NewGuid(), 1, period.Start, period.End, "1", "Top-up")
        {
            Kind = "Credit"
        }, "finance");
        s.Settings.Rules.Enabled = false;
        (await SendAsync(s, c)).ShouldBe("GovernanceRequired");
    }
}
