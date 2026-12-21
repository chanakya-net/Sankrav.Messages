using System.Net;
using System.Text.Json;
using ErrorOr;
using MessageBridge.Application.Abstractions;
using MessageBridge.Application.Messages;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V1;
using MessageBridge.Infrastructure.Messaging.Consumers;
using MessageBridge.Infrastructure.Messaging.Options;
using MessageBridge.Worker.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Exporter;
using Shouldly;
using Wolverine;
using Xunit;

namespace MessageBridge.Worker.Tests;

public sealed partial class ObservabilityRegistrationTests
{
    private sealed class ReadyWhatsAppMessageSender : IWhatsAppMessageSender
    {
        public Task<WhatsAppReceipt> SendAsync(WhatsAppMessage message, string tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WhatsAppReceipt(WhatsAppOutcome.Simulated));
    }

    private sealed class ReadyEmailConfirmationMessageSender : IEmailConfirmationSender
    {
        public Task<ErrorOr<Success>> SendAsync(EmailConfirmation email, string tenantId) =>
            Task.FromResult<ErrorOr<Success>>(new Success());
    }

    private sealed class ReadyMessageProcessingStore : IMessageProcessingStore
    {
        public Task<ErrorOr<Success>> RecordMessageSentAsync(string messageId, string tenantId) =>
            Task.FromResult<ErrorOr<Success>>(new Success());
    }

    private sealed class ReadyReadinessProbe : IRabbitMqReadinessProbe, IPostgresReadinessProbe
    {
        public Task<bool> IsReadyAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class ControllableRabbitProbe : IRabbitMqReadinessProbe
    {
        public bool Result { get; init; }
        public Exception? Exception { get; init; }
        public CancellationToken CancellationToken { get; private set; }

        public Task<bool> IsReadyAsync(CancellationToken cancellationToken)
        {
            CancellationToken = cancellationToken;
            if (Exception is not null)
            {
                throw Exception;
            }

            return Task.FromResult(Result);
        }
    }

    private sealed class ControllablePostgresProbe : IPostgresReadinessProbe
    {
        public bool Result { get; init; }
        public Exception? Exception { get; init; }
        public CancellationToken CancellationToken { get; private set; }

        public Task<bool> IsReadyAsync(CancellationToken cancellationToken)
        {
            CancellationToken = cancellationToken;
            if (Exception is not null)
            {
                throw Exception;
            }

            return Task.FromResult(Result);
        }
    }

    private sealed class ReadyTenantConfigurationProvider : ITenantConfigurationProvider
    {
        public Task<ErrorOr<TenantConfiguration>> GetTenantConfigAsync(string tenantId) =>
            Task.FromResult<ErrorOr<TenantConfiguration>>(new TenantConfiguration(tenantId, true));
    }

    private sealed class ReadyProviderRateLimiter : IProviderRateLimiter
    {
        public Task<ErrorOr<Success>> CheckRateLimitAsync(string tenantId, string providerType) =>
            Task.FromResult<ErrorOr<Success>>(new Success());
    }

    private sealed class ObservabilityTestHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private ObservabilityTestHost(WebApplication app)
        {
            _app = app;
            Client = app.GetTestClient();
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => _app.Services;

        public static async Task<ObservabilityTestHost> StartAsync(
            IReadOnlyDictionary<string, string?> values,
            Action<IServiceCollection> configureServices)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(values);

            builder.Services.AddMessageBridgeObservability(builder.Configuration);
            configureServices(builder.Services);

            var app = builder.Build();
            app.MapMessageBridgeHealthAndMetrics();
            await app.StartAsync();

            return new ObservabilityTestHost(app);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }
}
