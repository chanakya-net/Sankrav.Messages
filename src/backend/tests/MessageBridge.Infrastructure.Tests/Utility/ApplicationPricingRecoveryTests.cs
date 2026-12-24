using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using static MessageBridge.Infrastructure.Tests.Utility.ApplicationPricingTests;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ApplicationPricingRecoveryTests
{
    private const string App = "retail";

    private static decimal Number(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("UTILITY", "0.2", "0.115", "0.0207")]
    [InlineData("AUTHENTICATION", "0.1357", "0.115", "0.0207")]
    [InlineData("MARKETING", "1.5", "0.8631", "0.155358")]
    public async Task Each_message_type_uses_its_own_price_and_cost(string category, string price, string cost, string tax)
    {
        using var s = new Scenario(true, true);
        var draft = category switch
        {
            "AUTHENTICATION" => TemplateCategoryTests.Otp,
            "MARKETING" => TemplateCategoryTests.Campaign,
            _ => CatalogFixtures.Receipt
        };
        await s.SetupAsync(draft);
        await SaveAsync(s, Prices);
        var c = Scenario.Request(draft);
        c.PhoneNumber = "+919876543210";
        c.TemplateCategory = category;
        c.ExpiresAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(2));
        (await SendAsync(s, c)).ShouldBe("Accepted");
        var hold = await s.Db.Set<Coverage>().SingleAsync();
        (hold.Amount, hold.Cost, hold.CostTax).ShouldBe((Number(price), Number(cost), Number(tax)));
    }

    [Fact]
    public async Task A_retry_waits_for_the_released_amount_and_reserves_it_again()
    {
        using var s = new Scenario(true, true);
        var c = await SetupAsync(s, Prices with { MonthlyBalance = 0.2m });
        var calls = 0;
        Task<WhatsAppReceipt> Submit(WhatsAppMessage message, object template, CancellationToken token) =>
            Task.FromResult(++calls == 1 ? new WhatsAppReceipt(WhatsAppOutcome.Rejected, ProviderCode: 130429)
                : new WhatsAppReceipt(WhatsAppOutcome.Accepted, ProviderId: "wamid"));
        await s.SendAsync(c, Submit);
        var attempt = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        attempt.NextEligibleAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await s.Db.SaveChangesAsync();
        await s.Sender(Submit).RetryAsync(attempt.DispatchId, default);
        calls.ShouldBe(1);
        await DeliveryProjection.RunAsync(s.Db, s.Settings, DateTimeOffset.UtcNow, default);
        (await BalanceAsync(s)).Held.ShouldBe(0);
        await s.Sender(Submit).RetryAsync(attempt.DispatchId, default);
        calls.ShouldBe(2);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe("Accepted");
        (await BalanceAsync(s)).Held.ShouldBe(0.2m);
    }

    [Theory]
    [InlineData("0.2", "Refund", "0.2", "0")]
    [InlineData("0", "Charge", "0.2", "0.115")]
    [InlineData("0.2", "Charge", "0.005", "0.12")]
    [InlineData("0.2", "Refund", "0.015", "0.1")]
    [InlineData("0", "Charge", "0.115", "0.115")]
    public async Task Corrections_reconcile_with_metas_statement(string settled, string kind, string amount, string billed)
    {
        using var s = new Scenario(true, true);
        await SendAsync(s, await SetupAsync(s, Prices));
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
        foreach (var (step, value) in new[] { ("Settle", settled), (kind, amount) })
        {
            var period = await BalanceAsync(s);
            await new Accounts(s.Db, s.Settings).ChangeAsync(App, new BudgetChange(Guid.NewGuid(), period.Version, period.Start,
                period.End, value, "Meta statement review")
            {
                Kind = step,
                DispatchId = hold.DispatchId,
                Attempt = 1,
                Evidence = "statement-1"
            }, "finance");
        }
        var month = DateOnly.FromDateTime((await BalanceAsync(s)).Start.ToOffset(TimeSpan.FromMinutes(330)).Date);
        var charge = Number(billed);
        var invoice = new Invoice(s.Settings.Sender.WabaId, App, month, 1, "INR", "statement-1", [new("utility", charge)], 0, 0, 0, charge);
        var result = await new MonthlyClose(s.Db, s.Settings).ImportAsync(invoice, "finance", true);
        (result.Ledger, result.Variance).ShouldBe((charge, 0m));
    }

    [Fact]
    public async Task Daily_verification_freezes_a_priced_balance_when_an_attempt_has_no_reservation()
    {
        using var s = new Scenario(true, true);
        await SendAsync(s, await SetupAsync(s, null));
        await SaveAsync(s, Prices);
        await SendAsync(s, Next());
        var accounts = new Accounts(s.Db, s.Settings);
        await accounts.VerifyAsync();
        (await BalanceAsync(s)).Freeze.ShouldBeNull();
        s.Db.RemoveRange(await s.Db.Set<Posting>().Where(p => p.DispatchId != null).ToListAsync());
        s.Db.RemoveRange(await s.Db.Set<Coverage>().ToListAsync());
        (await BalanceAsync(s)).Held = 0;
        await s.Db.SaveChangesAsync();
        await accounts.VerifyAsync();
        (await BalanceAsync(s)).Freeze.ShouldBe("LedgerMismatch");
    }
}
