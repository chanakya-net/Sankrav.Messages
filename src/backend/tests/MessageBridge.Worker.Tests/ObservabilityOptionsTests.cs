using MessageBridge.Worker.Observability;
using Shouldly;

namespace MessageBridge.Worker.Tests;

public sealed class ObservabilityOptionsTests
{
    [Theory]
    [InlineData("bridge", null, true)]
    [InlineData("bridge", "http://localhost:4318", true)]
    [InlineData("bridge", "https://collector.example", true)]
    [InlineData("bridge", "file:///tmp/log", false)]
    [InlineData("bridge", "relative", false)]
    [InlineData(" ", null, false)]
    public void Only_absolute_http_collectors_are_accepted(string name, string? endpoint, bool valid)
    {
        var options = new ObservabilityOptions { ServiceName = name, OtlpEndpoint = endpoint };
        new ObservabilityOptionsValidator().Validate(null, options).Succeeded.ShouldBe(valid);
    }
}
