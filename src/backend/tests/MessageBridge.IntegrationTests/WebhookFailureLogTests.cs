using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class WebhookFailureLogTests(IntegrationEnvironmentFixture fixture)
{
    private const string Batch = """
        {"object":"whatsapp_business_account","entry":[{"id":"123456","changes":[{"field":"messages","value":{
            "metadata":{"phone_number_id":"654321"},"statuses":[{"status":"read","id":"private-id","timestamp":"100"}]}}]}]}
        """;

    [Fact]
    public async Task An_outage_is_logged_by_type_without_callback_data_and_accepted_callbacks_are_not()
    {
        await using var database = await MigratedDatabaseScenario.CreateAsync(fixture);
        var db = database.DbContext;
        using var logs = new LogSink();
        await using var host = new WebApplicationFactory<WebhookHost>();
        await using var factory = host.WithWebHostBuilder(b => Configure(b, db.Database.GetConnectionString()!, logs));
        (await SendAsync(factory, new MemoryStream(Encoding.UTF8.GetBytes(Batch)))).Should().Be(200);
        logs.Lines.Should().BeEmpty();

        using var broken = new BrokenBody();
        (await SendAsync(factory, broken)).Should().Be(503);
        logs.Lines.Should().ContainSingle().Which.Should().Contain(nameof(IOException))
            .And.Contain("POST /webhooks/whatsapp").And.NotContain("private");
        logs.Lines.Clear();

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE delivery_inbox RENAME TO offline_inbox");
        (await SendAsync(factory, new MemoryStream(Encoding.UTF8.GetBytes(Batch)))).Should().Be(503);
        logs.Lines.Should().ContainSingle().Which.Should().Contain("42P01")
            .And.Contain("POST /webhooks/whatsapp").And.NotContain("private");
        logs.Lines.Clear();
        (await SendAsync(factory, Stream.Null, "/health/ready")).Should().Be(503);
        logs.Lines.Should().ContainSingle().Which.Should().Contain("42P01").And.Contain("GET /health/ready");
    }

    private static void Configure(IWebHostBuilder builder, string connection, LogSink logs)
    {
        foreach (var (key, value) in IntegrationEnvironmentFixture.CreateDatabaseSettings(connection))
        {
            builder.UseSetting(key, value);
        }
        builder.UseSetting("Webhook:Token", "verify");
        builder.UseSetting("Webhook:Secret", "synthetic");
        builder.UseSetting("MessageBridge:WhatsApp:Mode", "MetaTest");
        builder.UseSetting("MessageBridge:WhatsApp:WabaId", "123456");
        builder.UseSetting("MessageBridge:WhatsApp:PhoneNumberId", "654321");
        builder.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(logs));
    }

    private static async Task<int> SendAsync(WebApplicationFactory<WebhookHost> factory, Stream body,
        string path = "/webhooks/whatsapp")
    {
        var signature = HMACSHA256.HashData("synthetic"u8, Encoding.UTF8.GetBytes(Batch));
        var result = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Scheme = "https";
            context.Connection.LocalPort = path == "/health/ready" ? 8091 : 8080;
            context.Request.Method = path == "/health/ready" ? "GET" : "POST";
            context.Request.Path = path;
            context.Request.Headers["X-Hub-Signature-256"] = "sha256=" + Convert.ToHexString(signature);
            context.Request.Body = body;
        });
        return result.Response.StatusCode;
    }

    private sealed class BrokenBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("private"));
    }

    private sealed class LogSink : ILoggerProvider, ILogger
    {
        internal List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Lines.Add(formatter(state, exception) + exception);
            }
        }
        public void Dispose()
        {
        }
    }
}
