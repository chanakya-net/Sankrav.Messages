using System.Security.Cryptography;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

[Trait("Category", "Unit")]
public sealed class AgentBrokerAccessTests
{
    private static IConfigurationRoot Settings()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["RabbitMq:VirtualHost"] = "dev";
        config["Applications:AgentUri"] = "amqps://mb-controller:x@localhost/mb-control-dev";
        config["Applications:AgentKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return config;
    }

    [Theory]
    [InlineData("amqp://mb-controller:x@localhost/mb-control-dev")]
    [InlineData("amqps://mb-controller:x@localhost/dev")]
    [InlineData("amqps://sankrav-worker:x@localhost/mb-control-dev")]
    [InlineData("amqps://mb-controller:@localhost/mb-control-dev")]
    [InlineData("amqps://mb-controller:x@localhost/mb-control-dev?ignore=true")]
    [InlineData("amqps://mb-controller:x@localhost/mb-control-dev#fragment")]
    public void Rejects_invalid_agent_routes(string uri)
    {
        var config = Settings();
        config["Applications:AgentUri"] = uri;
        Should.Throw<InvalidOperationException>(() => new AgentBrokerAccess(config, "dev"));
    }

    [Theory]
    [InlineData("RabbitMq:VirtualHost", "mb-control-dev")]
    [InlineData("Applications:ManagementUri", "https://localhost/api/")]
    [InlineData("Applications:ManagementUser", "other")]
    [InlineData("Applications:ManagementPassword", "example")]
    [InlineData("Applications:AgentUri", null)]
    [InlineData("Applications:AgentKey", null)]
    [InlineData("Applications:AgentKey", "abcd")]
    public void Rejects_mixed_management_or_incomplete_agent_settings(string setting, string? value)
    {
        var config = Settings();
        config[setting] = value;
        Should.Throw<InvalidOperationException>(() => new AgentBrokerAccess(config, "dev"));
    }

    [Fact]
    public void Rejects_non_hex_key_without_disclosing_credentials()
    {
        var config = Settings();
        config["Applications:AgentKey"] = new string('z', 64);
        var error = Should.Throw<InvalidOperationException>(() => new AgentBrokerAccess(config, "dev"));
        error.Message.ShouldNotContain(config["Applications:AgentKey"]!);
        error.Message.ShouldNotContain(config["Applications:AgentUri"]!);
    }

    [Fact]
    public void Only_dev_workers_can_register_the_provisioning_agent()
    {
        using var scenario = new Scenario();
        var config = Settings();
        config["Applications:VaultKey"] = "https://example.vault.azure.net/keys/main/0123456789abcdef0123456789abcdef";
        config["MessageBridge:Topology:EnvironmentPrefix"] = scenario.Settings.Environment = "production";
        Should.Throw<InvalidOperationException>(() =>
            ApplicationRoutes.Register(new ServiceCollection(), config, scenario.Settings, worker: true));

        config["MessageBridge:Topology:EnvironmentPrefix"] = scenario.Settings.Environment = "dev";
        var services = new ServiceCollection();
        ApplicationRoutes.Register(services, config, scenario.Settings, worker: true);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IBrokerAccess>().ShouldBeOfType<AgentBrokerAccess>();
    }

    [Theory]
    [InlineData("retail", "dev-utility-v2-sankrav-garage", false)]
    [InlineData("retail", "production-utility-v2-retail", false)]
    [InlineData("bad|id", "", true)]
    public async Task Rejects_invalid_provisioning_before_contacting_the_broker(string app, string exchange, bool remove)
    {
        var broker = new AgentBrokerAccess(Settings(), "dev");
        var key = new ApplicationKey
        {
            Scope = "dev:Simulated:",
            ApplicationId = app,
            Master = "test",
            Wrapped = [],
            BrokerUser = "mb-test",
            BrokerHash = "hashed",
            ReadHash = "",
            ControlHash = ""
        };
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => broker.SetAsync(key, exchange, remove, cancelled.Token));
        error.Message.ShouldBe("Invalid provisioning route.");
    }
}
