using System.Data.Common;
using System.Text.Json;
using System.Security.Cryptography;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsPolicy(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{

    private async Task InboundAsync(MessageBridgeDbContext db, string text, string sender = "456", string? button = null)
    {
        var message = new { from = "12025550123", id = text, text = new { body = text }, button = new { payload = button } };
        var value = new { metadata = new { phone_number_id = sender }, messages = new[] { message } };
        var entry = new { id = "123", changes = new[] { new { field = "messages", value } } };
        var root = JsonSerializer.SerializeToElement(new { @object = "whatsapp_business_account", entry = new[] { entry } });
        var items = CallbackBatch.Parse(root, _settings, _now);
        await CallbackBatch.StoreVerifiedAsync(db, _settings, root, items, default);
    }

    [Fact]
    public async Task Concurrent_first_inbound_events_share_one_sender_identity()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        Environment.SetEnvironmentVariable(_variable + "_digest", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Configure();
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(db.Database.GetConnectionString()).Options;
        await using var other = new MessageBridgeDbContext(options);
        await Task.WhenAll(InboundAsync(db, "STOP"), InboundAsync(other, "stop"));
        (await db.Set<IdentitySecret>().CountAsync()).ShouldBe(1);
        var stops = await db.Set<ContactFact>().Where(x => x.Kind == "Withdraw").ToListAsync();
        stops.Count.ShouldBe(2);
        stops.Select(x => x.Recipient).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task First_garage_permission_after_a_sender_stop_only_renews_garage()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await db.Set<ContactFact>().Where(x => x.App == Garage).ExecuteDeleteAsync();
        await InboundAsync(db, "STOP");
        var policy = new ContactPolicy(db, _settings);
        var request = UtilityRouteTests.Link(Garage);
        var current = await policy.RenewalAsync(Garage, new(request.TenantId, request.TemplateId, request.PhoneNumber));
        current.ShouldNotBeNull();
        request.ConsentRef = "fresh";
        await policy.UpdateAsync(Garage, Grant() with
        {
            Reference = request.ConsentRef,
            Effective = await db.NowAsync(),
            Renewal = current.Renewal
        });
        (await policy.CheckAsync(request, await db.NowAsync())).ShouldBeNull();
        (await policy.CheckAsync(UtilityRouteTests.Link(Retail), await db.NowAsync())).ShouldBe("Suppressed");
    }

    [Fact]
    public async Task Signed_inbox_stop_overrides_stale_grants_but_scoped_renewal_survives_duplicate()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var contacts = new ContactPolicy(db, _settings);
        var retail = UtilityRouteTests.Link(Retail);
        var garage = UtilityRouteTests.Link(Garage);
        _settings.Rules.StopPhrases = ["STOP", "ನಿಲ್ಲಿಸಿ"];
        await InboundAsync(db, "Do I need to stop here?");
        await InboundAsync(db, "STOP", "unknown");
        (await db.Set<ContactFact>().CountAsync(x => x.Kind == "Support")).ShouldBe(1);
        (await contacts.CheckAsync(retail, _now)).ShouldBeNull();
        await SendAsync(retail);
        await SendAsync(garage);
        await InboundAsync(db, " ನಿಲ್ಲಿಸಿ ");
        await contacts.UpdateAsync(Retail, Grant());
        await DrainAsync();
        _calls.ShouldBeEmpty();
        (await db.Set<WhatsAppDispatch>().CountAsync(d => d.Reason == "Suppressed")).ShouldBe(2);
        var stop = await contacts.RenewalAsync(Garage, new(garage.TenantId, garage.TemplateId, garage.PhoneNumber));
        var renewal = Grant() with { Effective = await db.NowAsync(), Renewal = stop!.Renewal, Reference = "renewed" };
        await contacts.UpdateAsync(Garage, renewal);
        await InboundAsync(db, " ನಿಲ್ಲಿಸಿ ");
        garage.ConsentRef = "renewed";
        (await contacts.CheckAsync(garage, await db.NowAsync())).ShouldBeNull();
        (await contacts.CheckAsync(retail, await db.NowAsync())).ShouldBe("Suppressed");
        var old = _variable + "_old";
        Environment.SetEnvironmentVariable(old, _settings.Sender.DigestKey);
        try
        {
            _settings.Rules.PreviousDigestVariables = [old];
            Environment.SetEnvironmentVariable(_variable + "_digest", new string('a', 40));
            (await contacts.CheckAsync(retail, await db.NowAsync())).ShouldBe("Suppressed");
            await contacts.RotateAsync("operator");
            _settings.Rules.PreviousDigestVariables = [];
            (await contacts.CheckAsync(retail, await db.NowAsync())).ShouldBe("Suppressed");
            (await contacts.CheckAsync(garage, await db.NowAsync())).ShouldBeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(old, null);
        }
    }

    [Theory]
    [InlineData("shop-demo", "invoice_ready")]
    [InlineData("shop-demo", "*")]
    [InlineData("*", "*")]
    public async Task Narrow_withdrawal_cannot_mask_a_sender_stop(string tenant, string purpose)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var policy = new ContactPolicy(db, _settings);
        var request = UtilityRouteTests.Link(Retail);
        var lookup = new ContactPolicy.Lookup(request.TenantId, request.TemplateId, request.PhoneNumber);
        await InboundAsync(db, "STOP");
        var original = await policy.RenewalAsync(Retail, lookup);
        await policy.UpdateAsync(Retail, Grant(tenant) with { Purpose = purpose, Kind = "Withdraw", Reference = "narrow" });
        foreach (var stale in new[] { "narrow", original!.Renewal })
        {
            request.ConsentRef = Guid.NewGuid().ToString("N");
            await policy.UpdateAsync(Retail, Grant() with
            {
                Effective = await db.NowAsync(),
                Reference = request.ConsentRef,
                Renewal = stale
            });
            (await policy.CheckAsync(request, await db.NowAsync())).ShouldBe("Suppressed");
        }
        var current = await policy.RenewalAsync(Retail, lookup);
        request.ConsentRef = "fresh";
        await policy.UpdateAsync(Retail, Grant() with
        {
            Effective = await db.NowAsync(),
            Reference = request.ConsentRef,
            Renewal = current!.Renewal
        });
        (await policy.CheckAsync(request, await db.NowAsync())).ShouldBeNull();
        (await policy.CheckAsync(UtilityRouteTests.Link(Garage), await db.NowAsync())).ShouldBe("Suppressed");
    }

    [Fact]
    public async Task Button_and_control_events_only_change_the_authorized_merchant_and_occurrence()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var contacts = new ContactPolicy(db, _settings);
        _settings.Rules.StopButtons["mute"] = "retail/shop-demo/invoice_ready";
        await InboundAsync(db, "button", button: "mute");
        var first = UtilityRouteTests.Link(Retail);
        (await contacts.CheckAsync(first, _now)).ShouldBe("Suppressed");
        first.TenantId = "shop-other";
        (await contacts.CheckAsync(first, _now)).ShouldBeNull();
        var garage = UtilityRouteTests.Link(Garage);
        var cancel = Grant() with { Kind = "Cancel", Reference = garage.TransactionRef };
        await contacts.UpdateAsync(Garage, cancel);
        await contacts.UpdateAsync(Garage, cancel);
        await Should.ThrowAsync<CatalogError>(() => contacts.UpdateAsync(Garage, cancel with { Reference = "changed" }));
        await Should.ThrowAsync<CatalogError>(() => contacts.UpdateAsync(Retail, Grant("unknown")));
        await SendAsync(garage);
        var replacement = UtilityRouteTests.Link(Garage);
        replacement.TransactionRef = "later";
        await SendAsync(replacement);
        await DrainAsync();
        _calls.Single().MessageId.ShouldBe(replacement.MessageId);
        (await db.Set<WhatsAppDispatch>().SingleAsync(d => d.TransactionReference == garage.TransactionRef))
            .Reason.ShouldBe("Cancelled");
        await contacts.UpdateAsync(Garage, Grant() with { Kind = "Cancel", Reference = "later" });
        (await db.Set<ContactFact>().SingleAsync(c => c.Reference == "later")).Late.ShouldBeTrue();
    }

    [Fact]
    public async Task Invalid_evidence_and_missing_linked_issuer_cannot_open_contact()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var policy = new ContactPolicy(db, _settings);
        var request = UtilityRouteTests.Link(Retail);
        foreach (var bad in new[] { Grant() with { Notice = "" }, Grant() with { Until = _now },
            Grant() with { Effective = _now.AddDays(1) }, Grant() with { Source = "" }, Grant() with { Recipient = "other" } })
        {
            await Should.ThrowAsync<CatalogError>(() => policy.UpdateAsync(Retail, bad));
        }
        foreach (var bad in new[] { "purpose", "recipient", "reference", "merchant", "application", "stale" })
        {
            var c = request.Clone();
            switch (bad)
            {
                case "purpose":
                    c.TemplateId = "reminder";
                    break;
                case "recipient":
                    c.PhoneNumber = "+12025550124";
                    break;
                case "reference":
                    c.ConsentRef = "missing";
                    break;
                case "merchant":
                    c.TenantId = "unregistered";
                    break;
                case "application":
                    c.ApplicationId = "unknown";
                    break;
                case "stale":
                    _settings.Rules.ConsentDays = 0;
                    break;
            }
            (await policy.CheckAsync(c, _now)).ShouldBe("ConsentRequired");
        }
        _settings.Rules.ConsentDays = 30;
        _settings.Rules.LinkedTemplates = [request.TemplateId];
        (await policy.CheckAsync(request, _now)).ShouldBe("IssuerDenied");
        _settings.Rules.Issuers[request.TransactionRef] = Garage;
        (await policy.CheckAsync(request, _now)).ShouldBe("IssuerDenied");
        (await policy.CheckAsync(UtilityRouteTests.Link(Garage), _now)).ShouldBeNull();
    }

    [Theory]
    [InlineData("sender")]
    [InlineData("app")]
    [InlineData("tenant")]
    [InlineData("recipient")]
    public async Task Four_atomic_permits_or_none(string scope)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var rules = _settings.Rules;
        rules.SenderPerSecond = scope == "sender" ? 0 : 10;
        rules.RecipientPerMinute = scope == "recipient" ? 0 : 1;
        rules.Limits[Retail] = new Capacity(scope == "app" ? 0 : 3, scope == "tenant" ? 0 : 2);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await using var worker = new MessageBridgeDbContext(_options);
        (await Worker(worker).RunNextAsync(default)).ShouldBeTrue();
        (await db.Set<Permit>().CountAsync()).ShouldBe(0);
        (await db.Set<Coverage>().CountAsync()).ShouldBe(0);
        (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(0);
        (await db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe("Deferred");
        (await db.Set<ReadyWork>().SingleAsync()).Due.ShouldBeGreaterThan(_now);
        _calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Fair_turn_survives_worker_recreation_and_recipient_quota_is_shared()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await SendAsync(UtilityRouteTests.Link(Retail));
        await SendAsync(UtilityRouteTests.Link(Garage));
        _settings.Rules.RecipientPerMinute = 2;
        // Both sends must share a sender second and recipient minute. Freeze only the worker
        // contexts after enqueue so every job is already due, even on slow CI runners.
        var now = await db.NowAsync();
        _options = new DbContextOptionsBuilder<MessageBridgeDbContext>(_options)
            .AddInterceptors(new DispatchClock(now)).Options;
        await DrainAsync();
        _calls.Count.ShouldBe(2);
        var sent = await db.Set<WhatsAppDispatch>().Where(x => x.State == "Accepted").Select(x => x.ApplicationId).ToListAsync();
        sent.Distinct().Count().ShouldBe(2);
        (await db.Set<WhatsAppDispatch>().CountAsync(x => x.State == "Deferred")).ShouldBe(1);
        (await db.Set<Permit>().SumAsync(p => p.Count)).ShouldBe(8);
        var sender = await db.Set<Permit>().SingleAsync(p => p.Bucket == "sender");
        sender.Window.ShouldBe(now.ToUnixTimeSeconds());
        sender.Count.ShouldBe(2);
    }

    private sealed class DispatchClock(DateTimeOffset now) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            const string query = """SELECT clock_timestamp() AS "Value" """;
            if (command.CommandText.Contains(query, StringComparison.Ordinal))
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = "dispatch_test_now";
                parameter.Value = now;
                command.Parameters.Add(parameter);
                command.CommandText = command.CommandText.Replace(query, """SELECT @dispatch_test_now AS "Value" """,
                    StringComparison.Ordinal);
            }
            return ValueTask.FromResult(result);
        }
    }

}
