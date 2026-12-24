using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class GovernanceConsentTests : GovernanceFixture
{
    [Fact]
    public async Task Contact_updates_bind_evidence_to_a_valid_merchant_and_an_immutable_event()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s, false);
        var policy = new ContactPolicy(s.Db, s.Settings);
        var grant = Grant();
        foreach (var invalid in new[]
        {
            grant with { Tenant = "missing" }, grant with { Tenant = "*" }, grant with { Purpose = "*" },
            grant with { EventId = "" }, grant with { Kind = "Unknown" }, grant with { Reference = "" },
            grant with { Effective = default }, grant with { Effective = Now.AddDays(1) },
            grant with { Recipient = "+02025550123" }, grant with { Recipient = "+123" },
            grant with { Recipient = "+1202555012x" }, grant with { Recipient = "12025550123" },
            grant with { Notice = "obsolete" }, grant with { Source = "" }, grant with { Until = null },
            grant with { Until = Now.AddDays(-1) }, grant with { Kind = "Withdraw", Tenant = "missing", Purpose = "*" }
        })
        {
            (await Should.ThrowAsync<CatalogError>(() => policy.UpdateAsync(App, invalid))).Status.ShouldBe(400);
        }
        await Should.ThrowAsync<CatalogError>(() => policy.UpdateAsync("unknown", grant));
        (await policy.CheckAsync(c, Now)).ShouldBe("ConsentRequired");
        await policy.UpdateAsync(App, grant);
        await policy.UpdateAsync(App, grant);
        (await s.Db.Set<ContactFact>().CountAsync()).ShouldBe(1);
        (await Should.ThrowAsync<CatalogError>(() => policy.UpdateAsync(App, grant with { Reference = "other" }))).Status.ShouldBe(409);
        (await policy.CheckAsync(c, Now)).ShouldBeNull();
        (await policy.CheckAsync(c, Now.AddDays(-1))).ShouldBe("ConsentRequired");
        (await policy.CheckAsync(c, Now.AddDays(1))).ShouldBe("ConsentRequired");
        s.Settings.Rules.ConsentDays = 0;
        (await policy.CheckAsync(c, Now)).ShouldBe("ConsentRequired");
        s.Settings.Rules.ConsentDays = 36501;
        (await policy.CheckAsync(c, Now)).ShouldBe("ConsentRequired");
        (await s.Catalog.Products.SingleAsync(x => x.ApplicationId == App)).Enabled = false;
        await s.Db.SaveChangesAsync();
        (await Should.ThrowAsync<CatalogError>(() => policy.UpdateAsync(App, Grant()))).Status.ShouldBe(403);
        await policy.UpdateAsync(App, Grant() with { Kind = "Withdraw", Tenant = "*", Purpose = "*" });
        (await policy.CheckAsync(c, Now)).ShouldBe("Suppressed");
    }

    [Fact]
    public async Task Without_an_age_limit_consents_last_exactly_until_their_own_end_date()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s, false);
        var policy = new ContactPolicy(s.Db, s.Settings);
        var grant = Grant();
        var century = grant.Effective.AddYears(100);
        var limited = Now.AddDays(60);
        await policy.UpdateAsync(App, grant with { Until = century });
        await policy.UpdateAsync(App, Grant() with { Reference = "limited", Until = limited });
        (await policy.CheckAsync(c, Now.AddDays(31))).ShouldBe("ConsentRequired");
        s.Settings.Rules.ConsentDays = 36500;
        (await policy.CheckAsync(c, grant.Effective.AddDays(36500))).ShouldBe("ConsentRequired");

        s.Settings.Rules.ConsentDays = 30;
        s.Settings.Rules.ConsentUntilEndDate = true;
        foreach (var (reference, end) in new[] { (grant.Reference, century), ("limited", limited) })
        {
            c.ConsentRef = reference;
            (await policy.CheckAsync(c, end.AddTicks(-1))).ShouldBeNull();
            (await policy.CheckAsync(c, end)).ShouldBe("ConsentRequired");
        }
        c.ConsentRef = grant.Reference;
        (await policy.CheckAsync(c, grant.Effective.AddDays(36500))).ShouldBeNull();
        (await policy.CheckAsync(c, grant.Effective.AddTicks(-1))).ShouldBe("ConsentRequired");
        s.Settings.Rules.Notice = "next";
        (await policy.CheckAsync(c, Now)).ShouldBe("ConsentRequired");
        s.Settings.Rules.Notice = grant.Notice;
        var stored = await s.Db.Set<ContactFact>().SingleAsync(x => x.Reference == grant.Reference);
        s.Db.Entry(stored).Property(x => x.Until).CurrentValue = null;
        await s.Db.SaveChangesAsync();
        (await policy.CheckAsync(c, Now)).ShouldBe("ConsentRequired");
    }

    [Fact]
    public async Task A_sender_stop_survives_narrow_withdrawal_and_requires_a_new_reference_and_the_latest_token()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        var policy = new ContactPolicy(s.Db, s.Settings);
        var query = new ContactPolicy.Lookup(Tenant, c.TemplateId, c.PhoneNumber);
        (await policy.RenewalAsync(App, query)).ShouldBeNull();
        await policy.InboundAsync("help", c.PhoneNumber, "stop when?", null);
        await policy.InboundAsync("sender", c.PhoneNumber, " StOp ", null);
        await policy.InboundAsync("sender", c.PhoneNumber, "STOP", null);
        await s.Db.SaveChangesAsync();
        (await s.Db.Set<ContactFact>().CountAsync(x => x.Kind == "Support")).ShouldBe(1);
        var broad = (await policy.RenewalAsync(App, query)).ShouldNotBeNull();
        s.Settings.Rules.StopButtons["stop"] = $"{App}/{Tenant}/{c.TemplateId}";
        await policy.InboundAsync("narrow", c.PhoneNumber, null, "stop");
        await s.Db.SaveChangesAsync();
        var current = (await policy.RenewalAsync(App, query)).ShouldNotBeNull();
        current.Renewal.ShouldNotBe(broad.Renewal);
        (await policy.CheckAsync(c, Now)).ShouldBe("Suppressed");
        c.ConsentRef = "missing";
        (await policy.CheckAsync(c, Now)).ShouldBe("Suppressed");
        var effective = current.Recorded.AddTicks(1);
        foreach (var (reference, token, expected) in new[]
        {
            ("stale", broad.Renewal, "Suppressed"), ("consent-7", current.Renewal, "Suppressed"),
            ("new", current.Renewal, (string?)null)
        })
        {
            c.ConsentRef = reference;
            await policy.UpdateAsync(App, Grant() with { Effective = effective, Reference = reference, Renewal = token });
            (await policy.CheckAsync(c, DateTimeOffset.UtcNow)).ShouldBe(expected);
        }
        foreach (var bad in new[] { query with { Purpose = "*" }, query with { Tenant = "*" }, query with { Recipient = "?" } })
        {
            await Should.ThrowAsync<CatalogError>(() => policy.RenewalAsync(App, bad));
        }
        await Should.ThrowAsync<CatalogError>(() => policy.RenewalAsync("unknown", query));
        await Should.ThrowAsync<CatalogError>(() => policy.RenewalAsync(App, query with { Purpose = "other" }));
    }

    [Fact]
    public async Task Only_the_issuer_can_send_and_cancellation_is_scoped_to_the_transaction()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        var policy = new ContactPolicy(s.Db, s.Settings);
        var rules = s.Settings.Rules;
        rules.LinkedTemplates = [c.TemplateId];
        (await policy.CheckAsync(c, Now)).ShouldBe("IssuerDenied");
        rules.Issuers[c.TransactionRef] = App;
        (await policy.CheckAsync(c, Now)).ShouldBeNull();
        await policy.UpdateAsync(App, Grant() with { Kind = "Cancel", Reference = c.TransactionRef });
        (await policy.CheckAsync(c, Now)).ShouldBe("Cancelled");
        c.TransactionRef = "other";
        rules.Issuers[c.TransactionRef] = App;
        (await policy.CheckAsync(c, Now)).ShouldBeNull();
    }

    [Fact]
    public async Task Rotation_needs_overlap_and_never_replaces_lost_identity_material()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        var rules = s.Settings.Rules;
        var policy = new ContactPolicy(s.Db, s.Settings);
        var variable = s.Settings.Sender.DigestKeyEnvironmentVariable;
        var previous = variable + "_previous";
        Environment.SetEnvironmentVariable(previous, s.Settings.Sender.DigestKey);
        try
        {
            Environment.SetEnvironmentVariable(variable, Guid.NewGuid().ToString("N"));
            await Should.ThrowAsync<InvalidOperationException>(() => policy.RotateAsync("actor"));
            rules.PreviousDigestVariables = [previous];
            await policy.RotateAsync("actor");
            rules.PreviousDigestVariables = [];
            (await policy.CheckAsync(c, Now)).ShouldBeNull();
            s.Db.Remove(await s.Db.Set<IdentitySecret>().SingleAsync());
            await s.Db.SaveChangesAsync();
            await Should.ThrowAsync<InvalidOperationException>(() => IdentitySecret.LoadAsync(s.Db, s.Settings));
            rules.Enabled = false;
            await Should.ThrowAsync<CatalogError>(() => policy.RotateAsync("actor"));
            await Should.ThrowAsync<CatalogError>(() => policy.UpdateAsync(App, Grant()));
        }
        finally
        {
            Environment.SetEnvironmentVariable(previous, null);
        }
    }
}
