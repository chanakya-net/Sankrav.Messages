using System.Security.Cryptography;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using MessageBridge.Publisher;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class ApplicationOnboardingTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Empty_worker_discovers_an_application_without_restarting_and_enforces_its_route()
    {
        await using var scenario = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = scenario.DbContext;
        var variable = "MB_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable + "_digest", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        try
        {
            using var host = new UtilityHost(fixture).Configure("", "local", variable, db.Database.GetConnectionString()!);
            var settings = host.Services.GetRequiredService<CatalogSettings>();
            var protector = host.Services.GetRequiredService<IApplicationProtector>();
            await using var scope = host.Services.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<OutboxTestDbContext>();
            await outbox.Database.ExecuteSqlRawAsync(outbox.Database.GenerateCreateScript());
            await host.StartAsync();
            try
            {
                await RegisterAsync(host.Services, db, settings, protector, variable);
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(variable + "_uri", null);
            Environment.SetEnvironmentVariable(variable + "_digest", null);
            File.Delete(Path.Combine(Path.GetTempPath(), variable));
        }
    }

    private async Task RegisterAsync(IServiceProvider services, MessageBridgeDbContext db, CatalogSettings settings,
        IApplicationProtector protector, string variable)
    {
        var catalog = new TemplateCatalog(db, settings);
        var app = "test" + Guid.NewGuid().ToString("N");
        var request = new ApplicationEdit("Test application", "", true, "Pilot", PerDay: 1,
            Prefixes: ["https://retail.example.com/invoices/"])
        {
            Pricing = new(0.2m, 0.1357m, 1.0185m, 100m)
        };
        var key = (await catalog.ManageAsync(app, request, "create", "operator", protector, default)).ShouldNotBeNull();
        await Assert.ThrowsAsync<CatalogError>(() =>
            catalog.ManageAsync(app, request, "create", "operator", protector, default));
        await UtilityRouteTests.PrepareAsync(services, db, "retail");
        var r = await catalog.Revisions.SingleAsync(r => r.Variant == "SecureLink" && r.Status == "Approved");
        await catalog.PublishAsync(app, r.Key, r.Locale, new Decision(r.Id, r.Variant, 0, "Publish", "test", null), "beta");
        await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
            await catalog.Credentials.AsNoTracking().SingleOrDefaultAsync(k => k.Ready != null), "Application route not ready");
        (await catalog.IdentifyAsync(key.ManifestToken, false)).ShouldBe(app);
        (await catalog.IdentifyAsync(key.ManifestToken, true)).ShouldBeNull();
        await PublishAsync(key, db, variable);
        await catalog.ManageAsync(app, request with { Version = 1 }, "revoke", "operator", protector, default);
        (await catalog.IdentifyAsync(key.ManifestToken, false)).ShouldBeNull();
        (await catalog.Registered.SingleAsync(p => p.ApplicationId == app)).Enabled.ShouldBeFalse();
    }

    private async Task PublishAsync(Handoff key, MessageBridgeDbContext db, string variable)
    {
        var uri = new UriBuilder(fixture.GetRabbitMqConnectionString()) { UserName = key.BrokerUser, Password = key.BrokerPassword };
        Environment.SetEnvironmentVariable(variable, key.EncryptionKey);
        Environment.SetEnvironmentVariable(variable + "_uri", uri.Uri.AbsoluteUri);
        var services = new ServiceCollection();
        services.AddMessageBridgePublisher(o =>
        {
            o.ApplicationOnly = true;
            o.UtilityApplication = key.App;
            o.EnvironmentPrefix = key.Environment;
            o.UtilityKeyVariable = variable;
            o.UtilityConnectionVariable = variable + "_uri";
        });
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IMessageBridgePublisher>();
        var command = UtilityRouteTests.Link("retail");
        command.ApplicationId = key.App;
        command.PhoneNumber = "+919876543210";
        (await publisher.PublishUtilityAsync(command)).IsError.ShouldBeTrue();
        command.ClearTenantId();
        (await publisher.PublishUtilityAsync(command)).IsError.ShouldBeFalse();
        (await publisher.PublishUtilityAsync(command)).IsError.ShouldBeFalse();
        var first = await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
            await db.Set<WhatsAppDispatch>().AsNoTracking().SingleOrDefaultAsync(x => x.State == "Simulated"), "First dispatch");
        first.TenantId.ShouldBeEmpty();
        first.Reason.ShouldBeNull();
        (await db.Set<Infrastructure.Governance.Coverage>().SingleAsync(h => h.DispatchId == first.Id)).Amount.ShouldBe(0.2m);
        command.MessageId = Guid.NewGuid().ToString("N");
        (await publisher.PublishUtilityAsync(command)).IsError.ShouldBeFalse();
        await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
            await db.Set<WhatsAppDispatch>().AsNoTracking().SingleOrDefaultAsync(x => x.Reason == "ApplicationLimitReached"), "Quota");
        (await db.Set<WhatsAppAttempt>().CountAsync()).ShouldBe(1);
    }
}
