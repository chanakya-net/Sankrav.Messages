using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public abstract class GovernanceFixture
{
    private protected const string App = "retail";
    private protected const string Tenant = "shop-demo";
    private protected static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private protected static readonly Rate Price = new("+1", "test", 0.115m, Now.AddDays(-1), Now.AddDays(1), Now.AddHours(1));

    private protected static BudgetChange Budget(string amount = "100", int version = 0, string kind = "Limit")
    {
        var start = Accounts.Month(Now);
        return new BudgetChange(Guid.NewGuid(), version, start, start.AddHours(5.5).AddMonths(1).AddHours(-5.5),
            amount, "approved")
        { Monthly = true, Evidence = "receipt", Kind = kind };
    }

    private protected static ContactUpdate Grant() => new(Guid.NewGuid().ToString("N"), "Grant", Tenant, "payment_received",
        "consent-7", Now.AddMinutes(-1))
    {
        Recipient = "+12025550123",
        Notice = "notice",
        Source = "checkout",
        Until = Now.AddHours(2)
    };

    private protected static async Task<SendUtilityCommand> SetupAsync(Scenario s, bool consent = true,
        string? amount = "100", bool attachment = false)
    {
        var draft = attachment ? CatalogFixtures.Receipt with { Variant = "Attachment" } : CatalogFixtures.Receipt;
        await s.SetupAsync(draft);
        var c = Scenario.Request(draft);
        var rules = s.Settings.Rules;
        rules.Enabled = true;
        rules.Notice = "notice";
        rules.ConsentDays = 30;
        rules.Rates = [Price];
        rules.SenderPerSecond = 10;
        rules.RecipientPerMinute = 2;
        rules.Merchants[App] = new() { [Tenant] = c.BodyParameters.Single(p => p.Name == "merchant").Value };
        rules.Limits[App] = new(5, 3);
        if (consent)
        {
            await new ContactPolicy(s.Db, s.Settings).UpdateAsync(App, Grant());
        }
        if (amount != null)
        {
            await new Accounts(s.Db, s.Settings).ChangeAsync(App, Budget(amount), "operator");
        }
        return c;
    }

}

public sealed class GovernanceTests : GovernanceFixture
{
    [Theory]
    [InlineData("MARKETING", "Marketing")]
    [InlineData("AUTHENTICATION", "Authentication")]
    public async Task Category_pricing_does_not_use_a_utility_rate(string category, string rate)
    {
        using var s = new Scenario(simulate: true, trackTransactions: true);
        var c = await SetupAsync(s);
        c.TemplateCategory = category;
        var auth = new Authorization(s.Db, s.Settings);
        await using var tx = await s.Catalog.LockAsync();
        (await auth.AuthorizeAsync(c, null)).Reason.ShouldBe("PricingUnavailable");
        s.Settings.Rules.Rates = [Price, Price with { Category = rate, Ceiling = 0.5m }];
        (await auth.AuthorizeAsync(c, null)).Reason.ShouldBeNull();
    }

    [Fact]
    public async Task Dispatch_needs_a_transaction_and_preflight_never_spends()
    {
        using var s = new Scenario(simulate: true, trackTransactions: true);
        var c = await SetupAsync(s);
        var auth = new Authorization(s.Db, s.Settings);
        await Should.ThrowAsync<InvalidOperationException>(() => auth.AuthorizeAsync(c, null));
        await using var tx = await s.Catalog.LockAsync();
        (await auth.AuthorizeAsync(c, null)).ShouldBe(new AuthorizationResult());
        s.Db.ChangeTracker.HasChanges().ShouldBeFalse();
        var attempt = new WhatsAppAttempt { DispatchId = Guid.NewGuid(), Number = 1, SenderId = "123456" };
        (await auth.AuthorizeAsync(c, attempt)).ShouldBe(new AuthorizationResult());
        s.Db.Add(attempt);
        await s.Catalog.CommitAsync(tx);
        (await s.Db.Set<Permit>().CountAsync()).ShouldBe(4);
        (await s.Db.Set<Coverage>().SingleAsync()).Amount.ShouldBe(Price.Ceiling);
        var accounts = new Accounts(s.Db, s.Settings);
        var period = await accounts.Periods(App).SingleAsync();
        period.Held.ShouldBe(Price.Ceiling);
        (await accounts.MatchesAsync(period)).ShouldBeTrue();
        attempt.LeaseUntil.ShouldBe(attempt.StartedAt.AddMinutes(2));
    }
}
