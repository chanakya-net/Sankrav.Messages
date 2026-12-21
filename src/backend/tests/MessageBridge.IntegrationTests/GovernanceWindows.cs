using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTestsWindows(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    private async Task<DateTimeOffset?> TryPermitAsync(SendUtilityCommand command, DateTimeOffset timestamp)
    {
        await using var db = new MessageBridgeDbContext(_options);
        var catalog = new TemplateCatalog(db, _settings);
        await using var tx = await catalog.LockAsync();
        var due = await new DistributedPermits(db, _settings).AcquireAsync(command, timestamp, true);
        await catalog.CommitAsync(tx);
        return due;
    }

    [Fact]
    public async Task Two_replicas_share_ten_sender_slots_and_respect_the_latest_window()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        await SetupAsync(scenario.DbContext);
        var rules = _settings.Rules;
        rules.SenderPerSecond = 10;
        var stamp = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var permits = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            TryPermitAsync(UtilityRouteTests.Link(i % 2 == 0 ? Retail : Garage), stamp)));
        permits.Count(p => p == null).ShouldBe(10);
        permits.Count(p => p == stamp.AddSeconds(1)).ShouldBe(10);
        rules.RecipientPerMinute = 1;
        rules.SenderPerSecond = 5;
        (await TryPermitAsync(UtilityRouteTests.Link(Garage), stamp)).ShouldBe(stamp.AddMinutes(1));
        (await TryPermitAsync(UtilityRouteTests.Link(Retail), stamp.AddMinutes(1))).ShouldBeNull();
        (await TryPermitAsync(UtilityRouteTests.Link(Garage), stamp.AddMinutes(1))).ShouldBe(stamp.AddMinutes(2));
    }

    [Fact]
    public async Task Merchant_then_application_capacity_isolated_from_Garage()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        await SetupAsync(scenario.DbContext);
        _settings.Rules.Limits[Retail] = new Capacity(3, 2);
        var request = UtilityRouteTests.Link(Retail);
        (await TryPermitAsync(request, _now)).ShouldBeNull();
        (await TryPermitAsync(request, _now)).ShouldBeNull();
        (await TryPermitAsync(request, _now)).ShouldNotBeNull();
        request.TenantId = "shop-other";
        (await TryPermitAsync(request, _now)).ShouldBeNull();
        (await TryPermitAsync(request, _now)).ShouldNotBeNull();
        (await TryPermitAsync(UtilityRouteTests.Link(Garage), _now)).ShouldBeNull();
        (await scenario.DbContext.Set<Permit>().SumAsync(p => p.Count)).ShouldBe(16);
    }

    [Theory]
    [InlineData("X-Application-Id", "garage")]
    [InlineData("routing-key", "utility-v2-garage")]
    [InlineData("x-environment", "foreign")]
    [InlineData("reply-to", "garage")]
    public void Reject_untrusted_return_addresses_and_inconsistent_route_headers(string key, string value)
    {
        var address = new Uri("queue:garage");
        Should.Throw<InvalidDataException>(() => UtilityRoutes.ValidateHeaders(Retail, "local", [new(key, value)], null, null));
        Should.Throw<InvalidDataException>(() => UtilityRoutes.ValidateHeaders(Retail, "local", [], address, null));
        Should.Throw<InvalidDataException>(() => UtilityRoutes.ValidateHeaders(Retail, "local", [], null, address));
        UtilityRoutes.ValidateHeaders(Retail, "local", [new("routing-key", "utility-v2-retail")], null, null);
    }

    [Fact]
    public async Task Forged_route_wrong_merchant_and_changed_content_fail_before_submission()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var request = UtilityRouteTests.Link(Retail);
        var key = Environment.GetEnvironmentVariable(_variable)!;
        foreach (var route in new[] { "local:utility-v2-garage", "foreign:utility-v2-retail" })
        {
            var app = route.StartsWith("local", StringComparison.Ordinal) ? Garage : Retail;
            var job = new UtilityJob(app, route, UtilityWire.Seal(request, route, key).Payload);
            await Should.ThrowAsync<InvalidDataException>(() => Worker(db).DeliverAsync(job, default));
        }
        (await db.Set<WhatsAppDispatch>().AnyAsync()).ShouldBeFalse();
        var spoof = UtilityRouteTests.Link(Retail);
        spoof.BodyParameters.Single(p => p.Name == "merchant").Value = "Other merchant";
        (await SendAsync(spoof)).ShouldBe("MerchantMismatch");
        (await SendAsync(request)).ShouldBe("Queued");
        Action<SendUtilityCommand>[] changes =
        [
            c => c.Document.Url += "changed", c => c.Document.DeliveryMode = "Attachment", c => c.TemplateRevision = 5,
            c => c.BodyParameters[0].Value = "different", c => c.ConsentRef = "other", c => c.TransactionRef = "other",
            c => c.ExpiresAtUtc.Seconds++, c => c.Buttons.Add(new ButtonValue { Index = 1, Value = "changed" })
        ];
        foreach (var change in changes)
        {
            var altered = request.Clone();
            change(altered);
            (await SendAsync(altered)).ShouldBe("Conflict");
        }
        await DrainAsync();
        _calls.Count.ShouldBe(1);
        (await db.Set<WhatsAppDispatch>().SumAsync(d => d.Conflicts)).ShouldBe(changes.Length);
    }
}
