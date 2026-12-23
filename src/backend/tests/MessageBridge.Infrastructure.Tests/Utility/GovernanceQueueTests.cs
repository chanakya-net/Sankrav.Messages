using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class GovernanceQueueTests : GovernanceFixture
{
    [Theory]
    [InlineData("capacity", "CapacityDeferred")]
    [InlineData("incident", "SenderPaused")]
    [InlineData("zero", "BudgetExceeded")]
    [InlineData("pricing", "PricingUnavailable")]
    [InlineData("withdrawn", "Suppressed")]
    [InlineData("merchant", "MerchantMismatch")]
    [InlineData("disabled", "ApplicationDisabled")]
    [InlineData("tenant", "MerchantDenied")]
    [InlineData("key", "InputUnavailable")]
    [InlineData("damaged", "InputUnavailable")]
    [InlineData("binding", "InputUnavailable")]
    [InlineData("missing", "InputUnavailable")]
    [InlineData("expired", "RequestExpired")]
    public async Task Ready_work_rechecks_authority_and_keeps_only_deferrals_and_reviewable_denials(string change, string reason)
    {
        using var s = new Scenario(true, true);
        var c = await SetupAsync(s, amount: change == "zero" ? "0" : "100");
        (await s.SendAsync(c)).ShouldBe("Queued");
        (await s.SendAsync(c)).ShouldBe("Queued");
        var worker = s.Sender((_, _, _) => throw new InvalidOperationException("Unexpected provider call"));
        await ChangeAfterQueueAsync(s, change);
        s.Db.ChangeTracker.Clear();
        (await worker.RunNextAsync(default)).ShouldBeTrue();
        if (change is not ("incident" or "capacity"))
        {
            (await worker.RunNextAsync(default)).ShouldBeFalse();
        }
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        d.Reason.ShouldBe(reason);
        var deferred = change is "incident" or "capacity";
        d.State.ShouldBe(deferred ? "Deferred" : "Blocked");
        d.NextEligibleAt.HasValue.ShouldBe(deferred);
        (await s.Db.Set<ReadyWork>().AnyAsync()).ShouldBe(deferred || change is "zero" or "pricing");
        (await s.Db.Set<Permit>().AnyAsync()).ShouldBeFalse();
        (await s.Db.Set<Coverage>().AnyAsync()).ShouldBeFalse();
        if (change == "pricing")
        {
            await ReviewAsync(s, d);
        }
    }

    private static async Task ChangeAfterQueueAsync(Scenario s, string change)
    {
        var product = await s.Catalog.Registered.SingleAsync(p => p.ApplicationId == App);
        var rules = s.Settings.Rules;
        switch (change)
        {
            case "capacity":
                rules.SenderPerSecond = 0;
                rules.RecipientPerMinute = 0;
                break;
            case "incident":
                await RecoveryGate.RecordIncidentAsync(s.Db, s.Settings, new WhatsAppAttempt
                {
                    Result = "Rejected",
                    SenderId = s.Settings.Sender.PhoneNumberId!,
                    ProviderCode = 190
                });
                break;
            case "pricing":
                rules.Rates = [];
                break;
            case "withdrawn":
                await new ContactPolicy(s.Db, s.Settings).UpdateAsync(App, Grant() with { Kind = "Withdraw" });
                break;
            case "merchant":
                rules.Merchants.Clear();
                break;
            case "disabled":
                product.Enabled = false;
                break;
            case "tenant":
                product.Tenants = [];
                break;
            case "key":
                s.Binding.KeyVersion++;
                break;
            case "missing":
                s.Binding.KeyVariable = Guid.NewGuid().ToString();
                break;
            case "damaged":
                (await s.Db.Set<ReadyWork>().SingleAsync()).Envelope[^1] ^= 1;
                s.Db.Entry(await s.Db.Set<ReadyWork>().SingleAsync()).Property(w => w.Envelope).IsModified = true;
                break;
            case "binding":
                s.Settings.Bindings.Clear();
                break;
            case "expired":
                (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).ExpiresAt = Now.AddMinutes(-1);
                break;
        }
        await s.Db.SaveChangesAsync();
    }

    private static async Task ReviewAsync(Scenario s, WhatsAppDispatch d)
    {
        var accounts = new Accounts(s.Db, s.Settings);
        await Should.ThrowAsync<CatalogError>(() => accounts.ReviewAsync(App, d.Id, "staff", ""));
        await Should.ThrowAsync<CatalogError>(() => accounts.ReviewAsync("garage", d.Id, "staff", "wrong"));
        s.Db.Add(new MediaPreparation { DispatchId = d.Id, Digest = "digest", Sender = "123456" });
        await s.Db.SaveChangesAsync();
        await accounts.ReviewAsync(App, d.Id, "staff", "New rate");
        d.State.ShouldBe("Queued");
        d.Reason.ShouldBeNull();
        (await s.Db.Set<MediaPreparation>().CountAsync(m => m.State == "Retired")).ShouldBe(1);
        (await s.Db.Set<MediaPreparation>().CountAsync()).ShouldBe(2);
        await Should.ThrowAsync<CatalogError>(() => accounts.ReviewAsync(App, d.Id, "staff", "Duplicate"));
    }

    [Fact]
    public async Task Capacity_is_all_or_nothing_and_resets_at_the_longest_window()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        var permits = new DistributedPermits(s.Db, s.Settings);
        var start = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        for (var i = 1; i <= 2; i++)
        {
            (await permits.AcquireAsync(c, start, true)).ShouldBeNull();
            await s.Db.SaveChangesAsync();
            (await s.Db.Set<Permit>().CountAsync(p => p.Count == i)).ShouldBe(4);
        }
        (await permits.AcquireAsync(c, start.AddSeconds(1), true)).ShouldBe(start.AddMinutes(1));
        s.Db.ChangeTracker.HasChanges().ShouldBeFalse();
        (await permits.AcquireAsync(c, start.AddMinutes(1), true)).ShouldBeNull();
        await s.Db.SaveChangesAsync();
        (await s.Db.Set<Permit>().SumAsync(p => p.Count)).ShouldBe(4);
        s.Settings.Rules.Limits.Clear();
        (await permits.AcquireAsync(c, start, false)).ShouldBe(start.AddSeconds(5));
    }

    [Fact]
    public async Task Otp_presets_require_a_registered_merchant_only_for_tenant_routes()
    {
        using var s = new Scenario(true);
        var command = await SetupAsync(s);
        command.TemplateCategory = "AUTHENTICATION";
        command.BodyParameters.Clear();
        command.BodyParameters.Add(new ComponentValue { Name = "1", Value = "123456" });
        var worker = s.Sender((_, _, _) => throw new InvalidOperationException("Unexpected provider call"));
        var merchants = s.Settings.Rules.Merchants;
        worker.MerchantMatches(command).ShouldBeTrue();
        merchants[App][Tenant] = " ";
        worker.MerchantMatches(command).ShouldBeFalse();
        merchants[App].Remove(Tenant);
        worker.MerchantMatches(command).ShouldBeFalse();
        merchants.Remove(App);
        worker.MerchantMatches(command).ShouldBeFalse();
        command.ApplicationOnly = true;
        command.ClearTenantId();
        worker.MerchantMatches(command).ShouldBeTrue();
    }

    [Fact]
    public async Task Intake_enforces_named_or_header_merchant_and_rejects_ungoverned_fallback()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        var rules = s.Settings.Rules;
        var worker = s.Sender((_, _, _) => throw new InvalidOperationException());
        rules.MerchantParameters[c.TemplateId] = "header.1";
        worker.MerchantMatches(c).ShouldBeFalse();
        c.HeaderParameters.Add(new ComponentValue { Name = "1", Value = rules.Merchants[App][Tenant] });
        worker.MerchantMatches(c).ShouldBeTrue();
        rules.Merchants[App].Clear();
        worker.MerchantMatches(c).ShouldBeFalse();
        (await s.SendAsync(c)).ShouldBe("MerchantMismatch");
        c.TenantId = "outside";
        (await s.SendAsync(c)).ShouldBe("MerchantDenied");
        rules.Enabled = false;
        (await s.SendAsync(c)).ShouldBe("GovernanceRequired");
    }
}
