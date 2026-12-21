using System.Security.Cryptography;
using System.Text.Json;
using MassTransit;
using MessageBridge.Application.Templates;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class GovernanceRouteTests : GovernanceFixture
{
    [Fact]
    public void Routing_headers_allow_only_bound_identity_and_no_response_or_fault_destination()
    {
        const string prefix = "sandbox";
        void Check(string key, string value) => UtilityRoutes.ValidateHeaders(App, prefix, [new(key, value)], null, null);
        foreach (var alias in new[] { "X-Application-Id", "ApplicationId", "x-application", "application-id" })
        {
            Check(alias, App);
            Should.Throw<InvalidDataException>(() => Check(alias, "garage"));
        }
        foreach (var name in new[] { "Reply-To", "replyto", "responseaddress", "FaultAddress", "x-environment", "routing-key" })
        {
            Should.Throw<InvalidDataException>(() => Check(name, "outside"));
        }
        Check("routing-key", UtilityWire.Route(App));
        Check("x-environment", prefix);
        Check("correlation-id", "trace");
        var uri = new Uri("queue:outside");
        Should.Throw<InvalidDataException>(() => UtilityRoutes.ValidateHeaders(App, prefix, [], uri, null));
        Should.Throw<InvalidDataException>(() => UtilityRoutes.ValidateHeaders(App, prefix, [], null, uri));
    }

    [Fact]
    public void Overlap_requires_distinct_versioned_keys_and_a_bound_migration_product()
    {
        using var s = new Scenario(true);
        using var old = new Scenario(true);
        var settings = s.Settings;
        var bus = Substitute.For<IRabbitMqBusFactoryConfigurator>();
        var context = Substitute.For<IBusRegistrationContext>();
        void Configure() => UtilityRoutes.Configure(bus, context, settings, settings.Environment);
        settings.Rules.MigrationApplication = App;
        Should.Throw<InvalidOperationException>(Configure);
        settings.Rules.Enabled = true;
        settings.Rules.MigrationApplication = "garage";
        Should.Throw<InvalidOperationException>(Configure);
        settings.Rules.MigrationApplication = null;
        Should.Throw<InvalidOperationException>(() => UtilityRoutes.Configure(bus, context, settings, "other"));
        s.Binding.KeyVersion = 0;
        Should.Throw<InvalidOperationException>(Configure);
        s.Binding.KeyVersion = 2;
        foreach (var variable in new[] { "missing-" + Guid.NewGuid(), s.Binding.KeyVariable, settings.Sender.DigestKeyEnvironmentVariable })
        {
            s.Binding.PreviousKeyVariables = new() { [1] = variable };
            Should.Throw<InvalidOperationException>(Configure);
        }
        foreach (var version in new[] { 0, 2 })
        {
            s.Binding.PreviousKeyVariables = new() { [version] = old.Binding.KeyVariable };
            Should.Throw<InvalidOperationException>(Configure);
        }
        s.Binding.PreviousKeyVariables = new() { [1] = old.Binding.KeyVariable };
        settings.Rules.MigrationApplication = App;
        Configure();
        var endpoints = bus.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "ReceiveEndpoint")
            .Select(c => c.GetArguments()).ToList();
        endpoints.Select(e => e[0]).ShouldBe(["local-migration-retail", "local-utility-v2-retail"]);
        foreach (var endpoint in endpoints)
        {
            var configure = endpoint[1].ShouldBeAssignableTo<Action<IRabbitMqReceiveEndpointConfigurator>>();
            var route = Substitute.For<IRabbitMqReceiveEndpointConfigurator>();
            configure.ShouldNotBeNull()(route);
            route.Received().PublishFaults = false;
            route.Received().ConfigureConsumeTopology = false;
        }
        settings.Bindings["garage"] = old.Binding;
        Should.Throw<InvalidOperationException>(Configure);
    }

    [Fact]
    public async Task Legacy_migration_records_only_a_scoped_rejection_and_requires_a_known_owner()
    {
        using var s = new Scenario(true);
        await SetupAsync(s);
        var legacy = new LegacyIntake(s.Db, s.Settings);
        var input = new Contracts.V1.SendWhatsAppMessageCommand { MessageId = "id", TenantId = Tenant };
        await Should.ThrowAsync<InvalidDataException>(() => legacy.ReceiveAsync(App, input));
        s.Settings.Rules.MigrationApplication = App;
        await legacy.ReceiveAsync(App, input);
        await legacy.ReceiveAsync(App, input);
        (await s.Db.MessageProcessingRecords.SingleAsync()).FailureReason.ShouldBe("LegacyEvidenceRequired");
        (await s.Db.Set<WhatsAppDispatch>().AnyAsync()).ShouldBeFalse();
        input.TenantId = "unknown";
        await Should.ThrowAsync<InvalidDataException>(() => legacy.ReceiveAsync(App, input));
        input.TenantId = Tenant;
        input.MessageId = "";
        await Should.ThrowAsync<InvalidDataException>(() => legacy.ReceiveAsync(App, input));
        s.Settings.Rules.MigrationApplication = "outside";
        await Should.ThrowAsync<InvalidDataException>(() => legacy.ReceiveAsync("outside", input));
        s.Settings.Rules.Enabled = false;
        await Should.ThrowAsync<InvalidDataException>(() => legacy.ReceiveAsync(App, input));
    }

    [Fact]
    public async Task Executor_opens_the_overlapping_key_only_for_the_bound_route_and_product()
    {
        using var s = new Scenario(true);
        using var old = new Scenario(true);
        var c = await SetupAsync(s);
        var key = Environment.GetEnvironmentVariable(old.Binding.KeyVariable)!;
        var route = "local:" + UtilityWire.Route(App);
        UtilityJob Job(string name) => new(App, name, UtilityWire.Seal(c, name, key).Payload);
        var services = new ServiceCollection();
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(s.Keys);
        UtilityRoutes.Register(services, s.Settings);
        services.AddSingleton(s.Sender((_, _, _) => throw new InvalidOperationException()));
        using var provider = services.BuildServiceProvider();
        var executor = provider.GetRequiredService<IUtilityDelivery>();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<CatalogClient>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<MediaClient>().ShouldNotBeNull();
        await Should.ThrowAsync<CryptographicException>(() => executor.DeliverAsync(Job(route), default));
        s.Binding.KeyVersion = 3;
        s.Binding.PreviousKeyVariables = new() { [2] = "unset-" + Guid.NewGuid(), [1] = old.Binding.KeyVariable };
        await Should.ThrowAsync<InvalidDataException>(() => executor.DeliverAsync(Job("other"), default));
        (await executor.DeliverAsync(Job(route), default)).ShouldBe("Queued");
        c.ApplicationId = "garage";
        await Should.ThrowAsync<InvalidDataException>(() => executor.DeliverAsync(Job(route), default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mixed_inbound_callbacks_quarantine_bad_recipients_without_losing_valid_events(bool includeStatus)
    {
        using var s = new Scenario(true);
        s.Settings.Rules.Enabled = true;
        object[] messages =
        [
            new { from = "12025550123", id = "stop" }, new { from = "12025550123", id = "stop" },
            new { from = "bad", id = "bad" }, new { id = "" }, new { from = "12025550123" }, new { id = new string('x', 513) }
        ];
        var status = new { id = "paid", status = "delivered", timestamp = "1", pricing = new { billable = true } };
        var value = new { metadata = new { phone_number_id = "123456" }, messages, statuses = includeStatus ? new[] { status } : [] };
        var change = new { field = "messages", value };
        var root = new { @object = "whatsapp_business_account", entry = new[] { new { id = "999999", changes = new[] { change } } } };
        var facts = CallbackBatch.Parse(JsonSerializer.SerializeToElement(root), s.Settings, Now);
        facts.Single(f => f.Kind == "Contact").Match.ShouldBe("Recorded");
        facts.Count(f => f.Match == "Quarantined").ShouldBe(4);
        facts.Any(f => f.Billable == true).ShouldBe(includeStatus);
        JsonSerializer.Serialize(facts).ShouldNotContain("12025550123");
    }
}
