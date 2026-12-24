using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf.WellKnownTypes;
using MessageBridge.Application.Providers;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using MessageBridge.Publisher;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.IntegrationTests;

public abstract class GovernanceFixture : IDisposable
{
    private protected readonly string _variable = "MB_" + Guid.NewGuid().ToString("N");
    private protected readonly ConcurrentBag<WhatsAppMessage> _calls = [];
    private protected readonly HttpClient _client = new();
    private protected readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private protected CatalogSettings _settings = null!;
    private protected DbContextOptions<MessageBridgeDbContext> _options = null!;
    private protected const string Retail = "retail";
    private protected const string Garage = "garage";

    private protected BudgetChange Budget(string amount = "100")
    {
        var start = Accounts.Month(_now);
        return new BudgetChange(Guid.NewGuid(), 0, start, start.AddHours(5.5).AddMonths(1).AddHours(-5.5),
            amount, "Synthetic budget")
        { Monthly = true, Evidence = "synthetic-receipt" };
    }

    private protected ContactUpdate Grant(string tenant = "shop-demo") =>
        new(Guid.NewGuid().ToString("N"), "Grant", tenant, "invoice_ready", "consent-7", _now.AddMinutes(-5))
        {
            Recipient = "+12025550123",
            Source = "checkout",
            Notice = "notice-1",
            Until = _now.AddDays(1)
        };

    private protected async Task SetupAsync(MessageBridgeDbContext db, string amount = "100")
    {
        Environment.SetEnvironmentVariable(_variable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable(_variable + "_digest", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        _options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(db.Database.GetConnectionString()).Options;
        Configure();
        using var services = new ServiceCollection().AddSingleton(_settings).BuildServiceProvider();
        foreach (var app in new[] { Retail, Garage })
        {
            _settings.Bindings.Add(app, new Binding { Policy = "Allow", KeyVariable = _variable });
            _settings.Rules.Merchants[app] = new() { ["shop-demo"] = "Demo Store", ["shop-other"] = "Demo Store" };
            _settings.Rules.Limits.Add(app, new Capacity(2000, 2000));
            await UtilityRouteTests.PrepareAsync(services, db, app);
            var product = await new TemplateCatalog(db, _settings).Products.SingleAsync(p => p.ApplicationId == app);
            product.Tenants = ["shop-demo", "shop-other"];
            await db.SaveChangesAsync();
            await new Accounts(db, _settings).ChangeAsync(app, Budget(amount), "operator");
            await GrantContactsAsync(db, app);
        }
        db.ChangeTracker.Clear();
    }

    private protected async Task ConvertAsync(MessageBridgeDbContext db, string app)
    {
        _settings.Bindings.Remove(app);
        _settings.Runtime[app] = new Binding { Policy = "Allow", Secrets = { [1] = Environment.GetEnvironmentVariable(_variable)! } };
        var p = await db.Set<Product>().SingleAsync(p => p.ApplicationId == app);
        p.CredentialVersion = 1;
        p.Tenants = [];
        p.PerSecond = 1;
        db.Add(new ApplicationKey
        {
            Scope = p.Scope,
            ApplicationId = app,
            Version = 1,
            BrokerUser = app,
            BrokerHash = app,
            ControlHash = app,
            ReadHash = app,
            Master = "test",
            Wrapped = []
        });
        await db.SaveChangesAsync();
        await new ContactPolicy(db, _settings).UpdateAsync(app, Grant(""), 1);
    }

    private async Task GrantContactsAsync(MessageBridgeDbContext db, string app)
    {
        var contacts = new ContactPolicy(db, _settings);
        await contacts.UpdateAsync(app, Grant());
        await contacts.UpdateAsync(app, Grant("shop-other"));
    }

    private protected void Configure()
    {
        _settings = new CatalogSettings
        {
            Sender = new WhatsAppOptions
            {
                Mode = WhatsAppMode.Simulated,
                WabaId = "123",
                PhoneNumberId = "456",
                DigestKeyEnvironmentVariable = _variable + "_digest"
            },
            Rules = new DispatchRules
            {
                Enabled = true,
                Notice = "notice-1",
                ConsentDays = 30,
                SenderPerSecond = 2000,
                RecipientPerMinute = 2000,
                Rates = [new Rate("+1", "usd-market", 0.115m, _now.AddDays(-1), _now.AddDays(1), _now.AddHours(1))]
            }
        };
    }

    private protected Func<WhatsAppMessage, WhatsAppReceipt>? Response { get; set; }

    private protected IPrivateFiles? Files { get; set; }

    private protected UtilityDelivery Worker(MessageBridgeDbContext db) =>
        new(db, new TemplateCatalog(db, _settings), _settings, Files ?? new AzureFiles(_settings), new MediaClient(_client, _settings),
            (message, _, _) =>
            {
                _calls.Add(message);
                return Task.FromResult(Response?.Invoke(message) ?? new WhatsAppReceipt(WhatsAppOutcome.Accepted,
                    ProviderId: message.CallbackReference.ToString("N"), AcceptedAt: DateTimeOffset.UtcNow));
            });

    private protected async Task<string> SendAsync(SendUtilityCommand c)
    {
        await using var db = new MessageBridgeDbContext(_options);
        c.RequestedAtUtc = Timestamp.FromDateTimeOffset(_now);
        c.CorrelationId = Guid.NewGuid().ToString("N");
        var route = _settings.Environment + ":" + UtilityWire.Route(c.ApplicationId);
        var bytes = UtilityWire.Seal(c, route, Environment.GetEnvironmentVariable(_variable)!).Payload;
        return await Worker(db).DeliverAsync(new UtilityJob(c.ApplicationId, route, bytes), default);
    }

    private protected async Task DrainAsync()
    {
        for (var count = 0; count <= 1100; count++)
        {
            await using var db = new MessageBridgeDbContext(_options);
            if (!await Worker(db).RunNextAsync(default))
            {
                return;
            }
        }
        throw new InvalidOperationException("Queue failed to drain");
    }

    public void Dispose()
    {
        _client.Dispose();
        Environment.SetEnvironmentVariable(_variable, null);
        Environment.SetEnvironmentVariable(_variable + "_digest", null);
    }
}

[Collection(IntegrationTestCollection.Name)]
public sealed class GovernanceTests(IntegrationEnvironmentFixture fixture) : GovernanceFixture
{
    private async Task<CatalogSettings> PrepareHostAsync(IServiceProvider services, MessageBridgeDbContext db, string app)
    {
        var settings = services.GetRequiredService<CatalogSettings>();
        settings.Rules = _settings.Rules;
        await UtilityRouteTests.PrepareAsync(services, db, app);
        await new Accounts(db, settings).ChangeAsync(app, Budget(), "operator");
        await new ContactPolicy(db, settings).UpdateAsync(app, Grant());
        await using var scope = services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<OutboxTestDbContext>();
        await outbox.Database.ExecuteSqlRawAsync(outbox.Database.GenerateCreateScript());
        return settings;
    }

    private async Task<ServiceProvider> ProducerAsync(string app)
    {
        var user = "restricted-" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await fixture.AddProducerAsync(user, password, "local", app);
        var uri = new UriBuilder(fixture.GetRabbitMqConnectionString()) { UserName = user, Password = password };
        Environment.SetEnvironmentVariable(_variable + "_connection", uri.Uri.AbsoluteUri);
        return new ServiceCollection().AddMessageBridgePublisher(o =>
        {
            o.UtilityApplication = app;
            o.DefaultTenantId = "shop-demo";
            o.EnvironmentPrefix = "local";
            o.UtilityKeyVariable = _variable;
            o.UtilityConnectionVariable = _variable + "_connection";
        }).BuildServiceProvider();
    }

    [Theory]
    [InlineData(Retail)]
    [InlineData(Garage)]
    public async Task Governed_host_processes_bound_publisher_through_broker_and_reserves_only_once(string app)
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        const string prefix = "local";
        using var host = new UtilityHost(fixture).Configure(app, prefix, _variable, db.Database.GetConnectionString()!, true);
        var settings = await PrepareHostAsync(host.Services, db, app);
        await host.StartAsync();
        try
        {
            await using var producer = await ProducerAsync(app);
            var publisher = producer.GetRequiredService<IMessageBridgePublisher>();
            var control = producer.GetRequiredService<IContactPublisher>();
            await control.PublishAsync(Grant() with { Kind = "Cancel", Reference = "stale" });
            await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
                await db.Set<ContactFact>().SingleOrDefaultAsync(x => x.Scope == settings.Scope && x.Kind == "Cancel"),
                "Expected broker cancellation without admin host");
            var request = UtilityRouteTests.Link(app);
            (await publisher.PublishUtilityAsync(request)).IsError.ShouldBeFalse();
            (await publisher.PublishUtilityAsync(request)).IsError.ShouldBeFalse();
            var sent = await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
                await db.Set<WhatsAppDispatch>().AsNoTracking().SingleOrDefaultAsync(d => d.Scope == settings.Scope &&
                    d.State == "Simulated"), "Expected a governed dispatch");
            sent.ApplicationId.ShouldBe(app);
            (await db.Set<Coverage>().SingleAsync()).Amount.ShouldBe(0.115m);
            (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(1);
            (await db.Set<Allocation>().AsNoTracking().SingleAsync(p => p.Scope == _settings.Scope && p.App == app))
                .Available.ShouldBe(100);
        }
        finally
        {
            Environment.SetEnvironmentVariable(_variable + "_connection", null);
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Competing_workers_reserve_exactly_869_and_never_post_an_uncovered_attempt()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        await Parallel.ForEachAsync(Enumerable.Range(0, 1000), new ParallelOptions { MaxDegreeOfParallelism = 6 },
            async (_, _) => (await SendAsync(UtilityRouteTests.Link(Retail))).ShouldBe("Queued"));
        await Task.WhenAll(DrainAsync(), DrainAsync());
        _calls.Count.ShouldBe(869);
        var attempts = await db.Set<WhatsAppAttempt>().Select(a => a.CallbackReference).ToListAsync();
        attempts.Count.ShouldBe(869);
        _calls.Select(c => c.CallbackReference).Except(attempts).ShouldBeEmpty();
        (await db.Set<Coverage>().CountAsync()).ShouldBe(869);
        (await db.Set<WhatsAppDispatch>().CountAsync(d => d.Reason == "BudgetExceeded")).ShouldBe(131);
        var accounts = new Accounts(db, _settings);
        var balance = await accounts.Periods(Retail).SingleAsync();
        balance.Held.ShouldBe(99.935m);
        balance.Available.ShouldBe(0.065m);
        (await accounts.MatchesAsync(balance)).ShouldBeTrue();
        (await accounts.Periods(Garage).SingleAsync()).Available.ShouldBe(100);
    }

    [Fact]
    public async Task Duplicate_delivery_conflicts_and_four_independent_merchant_keys()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        await SetupAsync(db);
        var first = UtilityRouteTests.Link(Retail);
        await Parallel.ForEachAsync(Enumerable.Range(0, 100), new ParallelOptions { MaxDegreeOfParallelism = 6 },
            async (_, _) => (await SendAsync(first.Clone())).ShouldBe("Queued"));
        var change = first.Clone();
        change.PhoneNumber = "+12025550124";
        (await SendAsync(change)).ShouldBe("Conflict");
        foreach (var (app, tenant) in new[] { (Retail, "shop-other"), (Garage, "shop-demo"), (Garage, "shop-other") })
        {
            var c = UtilityRouteTests.Link(app);
            c.MessageId = first.MessageId;
            c.TenantId = tenant;
            (await SendAsync(c)).ShouldBe("Queued");
        }
        await Task.WhenAll(DrainAsync(), DrainAsync());
        _calls.Count.ShouldBe(4);
        (await db.Set<WhatsAppDispatch>().SumAsync(d => d.Conflicts)).ShouldBe(1);
        (await db.Set<Coverage>().CountAsync()).ShouldBe(4);
    }

}
