using MassTransit;
using MessageBridge.Infrastructure.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Messaging;

[Trait("Category", "Unit")]
public sealed class QuorumRedeliveryTests
{
    // Resolve the real endpoint pipeline without starting a broker connection.
    private static ServiceProvider Configure(bool native, bool durable)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["RabbitMq:ConnectionString"] = "amqps://localhost/dev";
        config["MessageBridge:Topology:EnvironmentPrefix"] = "dev";
        config["MessageBridge:Topology:Durable"] = durable.ToString();
        config["MessageBridge:TransportRetry:UseQuorumRedelivery"] = native.ToString();
        var services = new ServiceCollection();
        services.AddMessageBridgeMassTransit(config);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Native_redelivery_is_opt_in(bool native)
    {
        await using var provider = Configure(native, durable: true);
        var probe = System.Text.Json.JsonSerializer.Serialize(provider.GetRequiredService<IBus>().GetProbeResult());
        probe.Contains("quorumRedelivery", StringComparison.Ordinal).ShouldBe(native);
    }

    [Fact]
    public async Task Rejects_non_durable_quorum_endpoints()
    {
        await using var provider = Configure(native: true, durable: false);
        var error = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IBus>());
        error.Message.ShouldContain("Quorum redelivery requires durable queues.");
    }
}
