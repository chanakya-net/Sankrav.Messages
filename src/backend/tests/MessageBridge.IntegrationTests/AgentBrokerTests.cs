using System.Security.Cryptography;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using Microsoft.Extensions.Configuration;
using RabbitMQ.Client;
using Shouldly;

namespace MessageBridge.IntegrationTests;

public sealed class AgentBrokerTests
{
    [Theory]
    [InlineData("amqp://mb-controller:x@localhost/mb-control-dev")]
    [InlineData("amqps://mb-controller:x@localhost/dev")]
    [InlineData("amqps://sankrav-worker:x@localhost/mb-control-dev")]
    [InlineData("amqps://mb-controller:x@localhost/mb-control-dev?ignore=true")]
    public void Rejects_invalid_agent_routes(string uri) =>
        Should.Throw<InvalidOperationException>(() => new AgentBrokerAccess(Settings(uri), "dev"));

    [Fact]
    public void Rejects_mixed_modes_or_deployments()
    {
        var config = Settings("amqps://mb-controller:x@localhost/mb-control-dev");
        Should.Throw<InvalidOperationException>(() => new AgentBrokerAccess(config, "other"));
        config["Applications:ManagementUri"] = "https://localhost/api/";
        Should.Throw<InvalidOperationException>(() => new AgentBrokerAccess(config, "dev"));
    }

    private static IConfigurationRoot Settings(string uri) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["RabbitMq:VirtualHost"] = "dev",
            ["Applications:AgentUri"] = uri,
            ["Applications:AgentKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
        }).Build();

    private static ApplicationKey Key(string app, string password) => new()
    {
        Scope = "dev:Simulated:",
        ApplicationId = app,
        Master = "test",
        Wrapped = [],
        BrokerUser = "mb-" + Guid.NewGuid().ToString("N"),
        BrokerHash = ApplicationKey.PasswordHash(password),
        ReadHash = "",
        ControlHash = ""
    };

    // Standalone TLS fixture started by scripts/infra/rabbitmq/agent/test-local.sh.
    [AgentFixtureFact]
    public async Task Local_agent_round_trip()
    {
        var directory = Environment.GetEnvironmentVariable("MB_AGENT_TEST_DIRECTORY")!;
        var port = Environment.GetEnvironmentVariable("MB_AGENT_TEST_PORT") ?? "25671";
        var uri = $"amqps://mb-controller:{Read("mb-controller")}@localhost:{port}/mb-control-dev";
        var config = Settings(uri);
        config["Applications:AgentKey"] = Read("agent-key");
        var broker = new AgentBrokerAccess(config, "dev");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var app = "test" + Guid.NewGuid().ToString("N");
        var original = Key(app, password);
        var replacement = Key(app, password);
        var route = "dev-utility-v2-" + app;
        if (Environment.GetEnvironmentVariable("MB_AGENT_TEST_UNROUTABLE") == "1")
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAsync<InvalidOperationException>(() => broker.SetAsync(original, route, false, default));
            started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));
            return;
        }

        await broker.SetAsync(original, route, false, default);
        await broker.SetAsync(original, route, false, default);
        await broker.SetAsync(replacement, route, false, default);
        await broker.SetAsync(original, "", true, default);
        await broker.SetAsync(original, "", true, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.SetAsync(original, route, false, default));
        var factory = new ConnectionFactory
        {
            Uri = new Uri($"amqps://{replacement.BrokerUser}:{password}@localhost:{port}/dev"),
            AutomaticRecoveryEnabled = false
        };
        await using var connection = await factory.CreateConnectionAsync();
        connection.IsOpen.ShouldBeTrue();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionShutdownAsync += (_, _) =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };

        await broker.SetAsync(replacement, "", true, default);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        connection.IsOpen.ShouldBeFalse();
        await Assert.ThrowsAsync<RabbitMQ.Client.Exceptions.BrokerUnreachableException>(
            () => factory.CreateConnectionAsync());

        string Read(string name) => File.ReadAllText(Path.Combine(directory, name)).Trim();
    }
}

internal sealed class AgentFixtureFactAttribute : FactAttribute
{
    public AgentFixtureFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MB_AGENT_TEST_DIRECTORY")))
        {
            Skip = "Run scripts/infra/rabbitmq/agent/test-local.sh for the TLS control-plane fixture.";
        }
    }
}
