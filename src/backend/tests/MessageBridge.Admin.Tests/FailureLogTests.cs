using MessageBridge.Infrastructure.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sankrav.Identity.Client;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class FailureLogTests
{
    private const string Private = "recipient +919999999999";

    private static async Task<(HttpContext Context, List<string> Lines)> RunAsync(Exception error, bool gone = false)
    {
        using var sink = new LogSink();
        await using var services = new ServiceCollection().AddLogging(b => b.AddProvider(sink)
            .AddFilter((category, _) => category == "MessageBridge.Admin.Failures")).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, TraceIdentifier = "trace-1" };
        context.Request.Method = "POST";
        context.Request.Path = "/v1/items/" + Private;
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/v1/items/{id}"), 0, null, null));
        context.RequestAborted = new CancellationToken(gone);
        await Failures.RunAsync(context, _ => throw error);
        return (context, sink.Lines);
    }

    [Fact]
    public async Task An_unavailable_answer_is_logged_with_its_reference_and_without_private_text()
    {
        var database = new PostgresException(Private, "ERROR", "ERROR", "55P03");
        foreach (var error in new Exception[]
        {
            new TimeoutException(Private), new InvalidOperationException(Private, database), database
        })
        {
            var (context, lines) = await RunAsync(error);
            context.Response.StatusCode.ShouldBe(503);
            var line = lines.ShouldHaveSingleItem();
            line.ShouldContain("trace-1");
            line.ShouldContain("POST /v1/items/{id}");
            line.ShouldContain(error.GetType().Name);
            line.ShouldNotContain("+91");
            if (error is not TimeoutException)
            {
                line.ShouldContain("55P03");
            }
        }
    }

    [Fact]
    public async Task An_identity_outage_is_logged()
    {
        var (context, lines) = await RunAsync(new IdentityClientException("unavailable"));
        context.Response.StatusCode.ShouldBe(503);
        lines.ShouldHaveSingleItem().ShouldContain(nameof(IdentityClientException));
    }

    [Fact]
    public async Task A_pause_is_a_warning_and_a_failed_key_service_is_an_error_with_its_cause()
    {
        var (paused, pauses) = await RunAsync(new CatalogError(503, "Sensitive actions are paused."));
        paused.Response.StatusCode.ShouldBe(503);
        pauses.ShouldHaveSingleItem().ShouldStartWith("Warning");
        var (_, faults) = await RunAsync(new CatalogError(503, "Could not protect", cause: new IOException(Private)));
        var line = faults.ShouldHaveSingleItem();
        line.ShouldStartWith("Error");
        line.ShouldContain(nameof(IOException));
        line.ShouldNotContain("+91");
    }

    [Fact]
    public async Task A_failed_readiness_check_is_logged_once_while_its_answer_is_shared()
    {
        using var sink = new LogSink();
        using var logs = LoggerFactory.Create(b => b.AddProvider(sink));
        var readiness = new Readiness(_ => throw new TimeoutException(Private), TimeProvider.System, logs.CreateLogger<Readiness>());
        (await readiness.IsReadyAsync(default)).ShouldBeFalse();
        (await readiness.IsReadyAsync(default)).ShouldBeFalse();
        var line = sink.Lines.ShouldHaveSingleItem();
        line.ShouldContain(nameof(TimeoutException));
        line.ShouldNotContain("+91");
    }

    [Fact]
    public async Task Refusals_and_visitors_who_left_are_not_logged()
    {
        var (refused, refusals) = await RunAsync(new CatalogError(409, Private));
        refused.Response.StatusCode.ShouldBe(409);
        refusals.ShouldBeEmpty();
        var (_, departures) = await RunAsync(new OperationCanceledException(Private), gone: true);
        departures.ShouldBeEmpty();
        var (_, stopped) = await RunAsync(new OperationCanceledException(Private));
        stopped.ShouldHaveSingleItem();
    }

    internal sealed class LogSink : ILoggerProvider, ILogger
    {
        internal List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(logLevel + " " + formatter(state, exception) + exception);
        public void Dispose()
        {
        }
    }
}
