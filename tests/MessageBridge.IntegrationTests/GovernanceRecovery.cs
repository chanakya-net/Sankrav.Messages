using Google.Protobuf;
using System.Security.Cryptography;
using System.Text;
using MessageBridge.Application.Providers;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Microsoft.Extensions.DependencyInjection;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsRecovery(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_retry_requires_both_the_original_request_and_the_pinned_revision(bool validPin)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        Response = _ => new WhatsAppReceipt(WhatsAppOutcome.Rejected, ProviderCode: 130429);
        var request = UtilityRouteTests.Link(Retail);
        await SendAsync(request);
        await DrainAsync();
        await DeliveryProjection.RunAsync(db, _settings, await db.NowAsync(), default);
        db.ChangeTracker.Clear();
        var attempt = await db.Set<WhatsAppAttempt>().SingleAsync();
        attempt.NextEligibleAt = _now;
        var record = await db.MessageProcessingRecords.SingleAsync();
        var dispatch = await db.Set<WhatsAppDispatch>().SingleAsync();
        request.RequestedAtUtc = null;
        request.ClearCorrelationId();
        string Legacy(byte[] data) => "v1:" + Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(_settings.Sender.DigestKey!), data));
        record.PayloadHash = Legacy(request.ToByteArray());
        var revision = validPin ? dispatch.RevisionId : Guid.NewGuid();
        dispatch.RequestDigest = Legacy(Encoding.UTF8.GetBytes($"{record.PayloadHash}:{revision}::"));
        await db.SaveChangesAsync();
        Response = null;
        await Worker(db).RetryAsync(dispatch.Id, default);
        _calls.Count.ShouldBe(validPin ? 2 : 1);
        if (!validPin)
        {
            (await db.Set<WhatsAppDispatch>().AsNoTracking().SingleAsync()).Reason.ShouldBe("RetryInputUnavailable");
        }
    }

    [Fact]
    public async Task Commit_failure_rolls_back_all_attempt_effects_before_provider_io()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE spending_hold ADD CONSTRAINT test_failure CHECK ("Amount" < 0)
            """);
        await Should.ThrowAsync<DbUpdateException>(DrainAsync);
        _calls.ShouldBeEmpty();
        (await db.Set<Coverage>().CountAsync()).ShouldBe(0);
        (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(0);
        (await db.Set<Posting>().CountAsync(p => p.Kind == "Hold")).ShouldBe(0);
        (await db.Set<Permit>().CountAsync()).ShouldBe(0);
        (await db.Set<Allocation>().SumAsync(a => a.Held)).ShouldBe(0m);
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE spending_hold DROP CONSTRAINT test_failure");
        await db.Set<WhatsAppDispatch>().ExecuteUpdateAsync(u => u.SetProperty(d => d.PrepareUntil, _now));
        await RecoverAsync(db);
        await DrainAsync();
        _calls.Count.ShouldBe(1);
    }

    private async Task RecoverAsync(MessageBridgeDbContext db)
    {
        await using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(db).AddSingleton(_settings).AddScoped<TemplateCatalog>().AddSingleton(_client)
            .AddScoped<MediaClient>().BuildServiceProvider();
        using var sweep = new PreparationSweep(services.GetRequiredService<IServiceScopeFactory>(), _settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PreparationSweep>.Instance);
        await sweep.SweepAsync(default);
    }

    [Fact]
    public async Task Lost_response_and_duplicate_intake_cannot_lose_hold_or_repeat_submission()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        Response = _ => throw new TimeoutException();
        var c = UtilityRouteTests.Link(Retail);
        await SendAsync(c);
        await Should.ThrowAsync<TimeoutException>(DrainAsync);
        (await SendAsync(c)).ShouldBe("Submitting");
        await db.Set<WhatsAppAttempt>().ExecuteUpdateAsync(u => u.SetProperty(a => a.LeaseUntil, _now));
        await DrainAsync();
        _calls.Count.ShouldBe(1);
        (await db.Set<Coverage>().SingleAsync()).Outcome.ShouldBeNull();
        (await db.Set<Allocation>().SumAsync(a => a.Held)).ShouldBe(0.115m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejection_releases_once_then_retry_rechecks_permissions_and_spending(bool withdraw)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        Response = _ => new WhatsAppReceipt(WhatsAppOutcome.Rejected, ProviderCode: 130429);
        await SendAsync(UtilityRouteTests.Link(Retail));
        await DrainAsync();
        await RetryBeforeProjectionAsync(db);
        await DeliveryProjection.RunAsync(db, _settings, DateTimeOffset.UtcNow, default);
        db.ChangeTracker.Clear();
        var attempt = await db.Set<WhatsAppAttempt>().SingleAsync();
        (await db.Set<Coverage>().SingleAsync()).Outcome.ShouldBe("Rejected");
        (await db.Set<Allocation>().SumAsync(a => a.Held)).ShouldBe(0);
        attempt.NextEligibleAt = _now;
        await db.SaveChangesAsync();
        await RotateAsync(db);
        if (withdraw)
        {
            await new ContactPolicy(db, _settings).UpdateAsync(Retail, Grant() with { Kind = "Withdraw" });
        }
        Response = null;
        _settings.Rules.Rates = [_settings.Rules.Rates.Single() with { Ceiling = 0.15m, Version = "revised" }];
        await Worker(db).RetryAsync(attempt.DispatchId, default);
        _calls.Count.ShouldBe(withdraw ? 1 : 2);
        (await db.Set<Allocation>().SumAsync(a => a.Held)).ShouldBe(withdraw ? 0 : 0.15m);
        (await db.Set<Posting>().CountAsync(p => p.Kind == "Close")).ShouldBe(1);
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("disable")]
    [InlineData("tenant")]
    [InlineData("grant")]
    [InlineData("incident")]
    [InlineData("paused")]
    [InlineData("missing")]
    public async Task Mutable_checks_are_repeated_after_intake(string mutation)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await SendAsync(UtilityRouteTests.Link(Retail));
        var catalog = new TemplateCatalog(db, _settings);
        var app = await catalog.Products.SingleAsync(p => p.ApplicationId == Retail);
        switch (mutation)
        {
            case "expiry":
                (await db.Set<WhatsAppDispatch>().SingleAsync()).ExpiresAt = _now;
                break;
            case "disable":
                app.Enabled = false;
                break;
            case "tenant":
                app.Tenants = [];
                break;
            case "grant":
                (await catalog.Grants.SingleAsync(g => g.ApplicationId == Retail)).Epoch++;
                break;
            case "incident":
                db.Add(new SenderIncident { Id = Guid.NewGuid(), Scope = _settings.Scope, Sender = "456" });
                break;
            case "paused":
                await new Accounts(db, _settings).ChangeAsync(Retail, Budget() with
                {
                    Paused = true,
                    ExpectedVersion = 1
                }, "admin");
                break;
            case "missing":
                _settings.Rules.Rates = [];
                break;
        }
        await db.SaveChangesAsync();
        await DrainAsync();
        _calls.ShouldBeEmpty();
        (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(0);
        (await db.Set<Coverage>().CountAsync()).ShouldBe(0);
        if (mutation == "incident")
        {
            var work = await db.Set<ReadyWork>().SingleAsync();
            var deferred = await db.Set<WhatsAppDispatch>().AsNoTracking().SingleAsync();
            deferred.NextEligibleAt.ShouldBe(work.Due);
            deferred.State.ShouldBe("Deferred");
            work.Due = _now;
            (await db.Set<SenderIncident>().SingleAsync()).Resumed = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            await DrainAsync();
            _calls.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task Failed_stops_are_retryable_and_changes_do_not_bypass_a_committed_withdrawal()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await using (var tx = await new TemplateCatalog(db, _settings).LockAsync())
        {
            await new ContactPolicy(db, _settings).InboundAsync("event", Grant().Recipient, "STOP", null);
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        (await db.Set<ContactFact>().CountAsync(f => f.Kind == "Withdraw")).ShouldBe(0);
        var contact = new ContactPolicy(db, _settings);
        await contact.InboundAsync("event", Grant().Recipient, "STOP", null);
        await db.SaveChangesAsync();
        await contact.UpdateAsync(Retail, Grant() with { Effective = await db.NowAsync() });
        (await contact.CheckAsync(UtilityRouteTests.Link(Retail), DateTimeOffset.UtcNow)).ShouldBe("Suppressed");
    }

    private async Task RotateAsync(MessageBridgeDbContext db)
    {
        var prior = _variable + "_retiring";
        Environment.SetEnvironmentVariable(prior, _settings.Sender.DigestKey);
        try
        {
            _settings.Rules.PreviousDigestVariables = [prior];
            Environment.SetEnvironmentVariable(_variable + "_digest", new string('k', 40));
            await new ContactPolicy(db, _settings).RotateAsync("operator");
        }
        finally
        {
            Environment.SetEnvironmentVariable(prior, null);
            _settings.Rules.PreviousDigestVariables = [];
        }
    }

    private async Task RetryBeforeProjectionAsync(MessageBridgeDbContext db)
    {
        var rejected = await db.Set<WhatsAppAttempt>().SingleAsync();
        rejected.NextEligibleAt = _now;
        await db.SaveChangesAsync();
        await Worker(db).RetryAsync(rejected.DispatchId, default);
        _calls.Count.ShouldBe(1);
        (await db.Set<ProtectedWhatsAppPayload>().AnyAsync()).ShouldBeTrue();
    }
}
