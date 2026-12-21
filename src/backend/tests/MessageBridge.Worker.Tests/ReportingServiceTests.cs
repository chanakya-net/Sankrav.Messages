using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace MessageBridge.Worker.Tests;

public sealed class ReportingServiceTests : ILogger<ReportingService>
{
    private readonly TaskCompletionSource<string> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Unavailable_reporting_pool_retries_without_stopping_host_or_logging_connection_details()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Reporting:Database:Host"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            ["Reporting:Database:Username"] = "reader",
            ["Reporting:Database:Database"] = "offline",
            ["Reporting:Database:Password"] = "synthetic"
        }).Build();
        using var service = new ReportingService(config, this);
        await service.StartAsync(default);
        var warning = await _failure.Task.WaitAsync(TimeSpan.FromSeconds(10));
        warning.ShouldBe("Report refresh failed. Retrying committed changes.");
        service.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await service.StopAsync(default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Absent_report_credentials_stop_only_reporting(bool empty)
    {
        var config = new ConfigurationBuilder();
        if (empty)
        {
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Reporting:Database"] = "" });
        }
        using var service = new ReportingService(config.Build(), this);
        await service.StartAsync(default);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        _failure.Task.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task Backlog_drains_before_idle_delay_and_observes_shutdown()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Reporting:Database:Host"] = "localhost",
            ["Reporting:Database:Username"] = "reader",
            ["Reporting:Database:Database"] = "synthetic",
            ["Reporting:Database:Password"] = "synthetic"
        }).Build();
        using var lifetime = new CancellationTokenSource();
        var count = 0;
        using var service = new ReportingService(config, this)
        {
            Refresh = (pool, settings, rebuild, ct) =>
            {
                rebuild.ShouldBeFalse();
                if (++count == 1)
                {
                    return Task.FromResult(1000);
                }
                lifetime.Cancel();
                return Task.FromResult(0);
            }
        };
        await service.StartAsync(lifetime.Token);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3));
        count.ShouldBe(2);
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
        => _failure.TrySetResult(formatter(state, exception));
}
