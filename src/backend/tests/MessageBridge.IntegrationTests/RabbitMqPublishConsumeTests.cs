using System.Collections.Concurrent;
using ErrorOr;
using FluentAssertions;
using Google.Protobuf.WellKnownTypes;
using MassTransit;
using MessageBridge.Application.Abstractions;
using MessageBridge.Application.Handlers;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V1;
using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure;
using MessageBridge.Infrastructure.Messaging;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using MessageBridge.Publisher;
using MessageBridge.Publisher.Requests;
using MessageBridge.Publisher.EntityFrameworkCore;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class RabbitMqPublishConsumeTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task DirectEmailReachesTypedWorker()
    {
        await using var harness = await MessagingHarness.StartAsync(fixture);
        var sent = await harness.Services.GetRequiredService<IMessageBridgePublisher>()
            .PublishEmailConfirmationAsync(new SendEmailConfirmationRequest
            {
                ConfirmationCode = "code",
                Email = "ada@example.com"
            });
        await harness.WaitForCompletedAsync(sent.Value.MessageId, nameof(SendEmailConfirmationCommand));
        harness.EmailConfirmations.Should().ContainSingle().Which.ConfirmationToken.Should().Be("code");
    }

    [Fact]
    public async Task UnboundExchangeFailsClosed()
    {
        await using var harness = await MessagingHarness.StartAsync(fixture);
        var services = new ServiceCollection();
        services.AddSingleton(harness.Services.GetRequiredService<IBus>());
        services.AddMessageBridgePublisher(o =>
        {
            o.DefaultTenantId = "tenant-integration";
            o.EnvironmentPrefix = IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix();
        });
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IMessageBridgePublisher>();
        var act = () => publisher.PublishWhatsAppMessageAsync(new SendWhatsAppMessageRequest
        {
            PhoneNumber = "+14155552671",
            TemplateId = "hello_world"
        });
        await act.Should().ThrowAsync<Exception>();
        harness.WhatsAppMessages.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealPublisherReachesTypedWorker(bool outbox)
    {
        await using var harness = await MessagingHarness.StartAsync(fixture);
        using var trace = new System.Diagnostics.Activity("publisher");
        trace.Start();
        var request = new SendWhatsAppMessageRequest
        {
            MessageId = Guid.NewGuid().ToString("N"),
            CorrelationId = Guid.NewGuid().ToString("N"),
            PhoneNumber = "+14155552671",
            TemplateId = "welcome",
            LanguageCode = "en-US",
            Body = "Ada"
        };
        if (outbox)
        {
            await PublishThroughOutboxAsync(harness, request);
        }
        else
        {
            var result = await harness.Services.GetRequiredService<IMessageBridgePublisher>()
                .PublishWhatsAppMessageAsync(request);
            result.IsError.Should().BeFalse();
        }
        var record = await harness.WaitForCompletedAsync(request.MessageId, nameof(SendWhatsAppMessageCommand));
        record.TenantId.Should().Be("tenant-integration");
        record.CorrelationId.Should().Be(request.CorrelationId);
        record.ProviderMetadata.RootElement.GetProperty("traceparent").GetString().Should().Be(trace.Id);
        var message = harness.WhatsAppMessages.Should().ContainSingle().Which;
        message.CorrelationId.Should().Be(request.CorrelationId);
        message.TemplateLanguage.Should().Be(request.LanguageCode);
        message.TemplateParameters!["body"].Should().Be(request.Body);
    }

    private static async Task PublishThroughOutboxAsync(MessagingHarness harness, SendWhatsAppMessageRequest request)
    {
        await using var scope = harness.Services.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageBridgeOutboxWriter>();
        var db = scope.ServiceProvider.GetRequiredService<OutboxTestDbContext>();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            (await writer.EnqueueWhatsAppAsync(request)).IsError.Should().BeFalse();
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        (await db.Set<MessageBridgeOutboxMessage>().CountAsync()).Should().Be(0);
        harness.WhatsAppMessages.Should().BeEmpty();
        request.MessageId = Guid.NewGuid().ToString("N");
        (await writer.EnqueueWhatsAppAsync(request)).IsError.Should().BeFalse();
        var row = db.ChangeTracker.Entries<MessageBridgeOutboxMessage>().Single();
        row.State.Should().Be(EntityState.Added);
        row.Entity.ProtectionVersion.Should().Be(1);
        await db.SaveChangesAsync();
        await IntegrationEnvironmentFixture.PollUntilAssertedAsync(() =>
            db.Set<MessageBridgeOutboxMessage>().AnyAsync(m => m.PublishedAtUtc != null));
    }

    [Fact]
    public async Task PublishWhatsAppMessage_RoutesThroughProductionConsumerAndPersistsCompletedHistory()
    {
        await using var harness = await MessagingHarness.StartAsync(fixture);
        var requestedAt = DateTimeOffset.UtcNow;
        var command = new SendWhatsAppMessageCommand
        {
            MessageId = $"whatsapp-{Guid.NewGuid():N}",
            TenantId = "tenant-integration",
            RecipientPhoneNumber = "+14155552671",
            TemplateName = "welcome",
            TemplateLanguage = "en",
            TemplateParameters = { ["name"] = "Ada" },
            RequestedAtUtc = Timestamp.FromDateTimeOffset(requestedAt)
        };

        await harness.PublishAsync(command);
        var record = await harness.WaitForCompletedAsync(
            command.MessageId,
            nameof(SendWhatsAppMessageCommand));

        record.MessageId.Should().Be(command.MessageId);
        record.MessageType.Should().Be(nameof(SendWhatsAppMessageCommand));
        record.Status.Should().Be(ProcessingStatus.Completed);
        record.ProcessedAt.Should().NotBeNull();
        record.FailureReason.Should().BeNull();
        record.Provider.Should().Be("rabbitmq");
        record.ProviderMetadata.RootElement.GetProperty("transport").GetString()
            .Should().Be("masstransit");
        harness.WhatsAppMessages.Should().ContainSingle()
            .Which.MessageId.Should().Be(command.MessageId);
    }

    [Fact]
    public async Task PublishEmailConfirmation_RoutesThroughProductionConsumerAndPersistsCompletedHistory()
    {
        await using var harness = await MessagingHarness.StartAsync(fixture);
        var requestedAt = DateTimeOffset.UtcNow;
        var command = new SendEmailConfirmationCommand
        {
            MessageId = $"email-{Guid.NewGuid():N}",
            TenantId = "tenant-integration",
            RecipientEmail = "ada@example.com",
            RecipientName = "Ada",
            ConfirmationToken = "token-123",
            RequestedAtUtc = Timestamp.FromDateTimeOffset(requestedAt),
            ExpiresAtUtc = Timestamp.FromDateTimeOffset(requestedAt.AddHours(1))
        };

        await harness.PublishAsync(command);
        var record = await harness.WaitForCompletedAsync(
            command.MessageId,
            nameof(SendEmailConfirmationCommand));

        record.MessageId.Should().Be(command.MessageId);
        record.MessageType.Should().Be(nameof(SendEmailConfirmationCommand));
        record.Status.Should().Be(ProcessingStatus.Completed);
        record.ProcessedAt.Should().NotBeNull();
        record.FailureReason.Should().BeNull();
        record.Provider.Should().Be("rabbitmq");
        record.ProviderMetadata.RootElement.GetProperty("transport").GetString()
            .Should().Be("masstransit");
        harness.EmailConfirmations.Should().ContainSingle()
            .Which.MessageId.Should().Be(command.MessageId);
    }

    private sealed class MessagingHarness : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly MigratedDatabaseScenario _database;
        private readonly TrackingWhatsAppSender _whatsAppSender;
        private readonly TrackingEmailSender _emailSender;

        private MessagingHarness(
            IHost host,
            MigratedDatabaseScenario database,
            TrackingWhatsAppSender whatsAppSender,
            TrackingEmailSender emailSender)
        {
            _host = host;
            _database = database;
            _whatsAppSender = whatsAppSender;
            _emailSender = emailSender;
        }

        public IReadOnlyCollection<WhatsAppMessage> WhatsAppMessages =>
            _whatsAppSender.Messages;

        public IReadOnlyCollection<EmailConfirmation> EmailConfirmations =>
            _emailSender.Emails;

        public static async Task<MessagingHarness> StartAsync(
            IntegrationEnvironmentFixture fixture)
        {
            var database = await MigratedDatabaseScenario.CreateAsync(fixture);
            var connectionString = database.DbContext.Database.GetConnectionString()!;
            var settings = IntegrationEnvironmentFixture.CreateDatabaseSettings(connectionString);
            settings.Add("RabbitMq:ConnectionString", fixture.GetRabbitMqConnectionString());
            settings.Add(
                "MessageBridge:Topology:EnvironmentPrefix",
                IntegrationEnvironmentFixture.CreateUniqueTopologyPrefix());
            settings.Add("MessageBridge:ProcessingHistory:RecoveryEnabled", "false");
            var whatsAppSender = new TrackingWhatsAppSender();
            var emailSender = new TrackingEmailSender();
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(settings);
            ConfigureServices(
                builder.Services,
                builder.Configuration,
                whatsAppSender,
                emailSender);
            builder.Services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseNpgsql(connectionString));
            builder.Services.AddMessageBridgeOutboxPublisher<OutboxTestDbContext>(o => o.PollIntervalMilliseconds = 50);
            var host = builder.Build();

            try
            {
                await using var db = host.Services.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>()
                    .CreateDbContext();
                await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
                await host.StartAsync();
                return new MessagingHarness(host, database, whatsAppSender, emailSender);
            }
            catch
            {
                host.Dispose();
                await database.DisposeAsync();
                throw;
            }
        }

        public IServiceProvider Services => _host.Services;

        public Task PublishAsync<T>(T message)
            where T : class =>
            _host.Services.GetRequiredService<IPublishEndpoint>().Publish(message);

        public async Task<MessageProcessingRecord> WaitForCompletedAsync(
            string messageId,
            string messageType)
        {
            ProcessingStatus? lastStatus = null;

            try
            {
                return await IntegrationEnvironmentFixture.PollUntilAssertedAsync(
                    async () =>
                    {
                        await using var scope = _host.Services.CreateAsyncScope();
                        var dbContext = scope.ServiceProvider
                            .GetRequiredService<MessageBridgeDbContext>();
                        var record = await dbContext.MessageProcessingRecords
                            .AsNoTracking()
                            .SingleOrDefaultAsync(item =>
                                item.MessageId == messageId &&
                                item.MessageType == messageType);
                        lastStatus = record?.Status;
                        return record?.Status == ProcessingStatus.Completed ? record : null;
                    },
                    $"Expected {messageType}/{messageId} to complete; " +
                    $"last status={lastStatus?.ToString() ?? "not-persisted"}.");
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException(
                    $"Expected {messageType}/{messageId} to complete; " +
                    $"last status={lastStatus?.ToString() ?? "not-persisted"}.",
                    exception);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _database.DisposeAsync();
        }

        private static void ConfigureServices(
            IServiceCollection services,
            ConfigurationManager configuration,
            TrackingWhatsAppSender whatsAppSender,
            TrackingEmailSender emailSender)
        {
            services.AddOptions<MassTransitHostOptions>().Configure(options =>
            {
                options.WaitUntilStarted = true;
                options.StartTimeout = IntegrationEnvironmentFixture.AssertionTimeout;
                options.StopTimeout = IntegrationEnvironmentFixture.AssertionTimeout;
            });
            services.AddMessageBridgeMassTransit(configuration);
            services.AddMessageBridgePublisher(o =>
            {
                o.DefaultTenantId = "tenant-integration";
                o.EnvironmentPrefix = configuration["MessageBridge:Topology:EnvironmentPrefix"]!;
            });
            services.AddMessageBridgeProcessingStore(configuration);
            services.AddSingleton<IWhatsAppMessageSender>(whatsAppSender);
            services.AddSingleton<IEmailConfirmationSender>(emailSender);
            services.AddSingleton<ITenantConfigurationProvider, ReadyTenantProvider>();
            services.AddSingleton<IProviderRateLimiter, ReadyRateLimiter>();
            services.AddWolverine(options =>
                options.Discovery.IncludeAssembly(typeof(SendWhatsAppMessageHandler).Assembly));
        }
    }

    private sealed class TrackingWhatsAppSender : IWhatsAppMessageSender
    {
        private readonly ConcurrentQueue<WhatsAppMessage> _messages = new();

        public IReadOnlyCollection<WhatsAppMessage> Messages => _messages.ToArray();

        public Task<WhatsAppReceipt> SendAsync(WhatsAppMessage message, string tenantId, CancellationToken cancellationToken = default)
        {
            _messages.Enqueue(message);
            return Task.FromResult(new WhatsAppReceipt(WhatsAppOutcome.Simulated));
        }
    }

    private sealed class TrackingEmailSender : IEmailConfirmationSender
    {
        private readonly ConcurrentQueue<EmailConfirmation> _emails = new();

        public IReadOnlyCollection<EmailConfirmation> Emails => _emails.ToArray();

        public Task<ErrorOr<Success>> SendAsync(EmailConfirmation email, string tenantId)
        {
            _emails.Enqueue(email);
            return Task.FromResult<ErrorOr<Success>>(new Success());
        }
    }

    private sealed class ReadyTenantProvider : ITenantConfigurationProvider
    {
        public Task<ErrorOr<TenantConfiguration>> GetTenantConfigAsync(string tenantId) =>
            Task.FromResult<ErrorOr<TenantConfiguration>>(new TenantConfiguration(tenantId, true));
    }

    private sealed class ReadyRateLimiter : IProviderRateLimiter
    {
        public Task<ErrorOr<Success>> CheckRateLimitAsync(string tenantId, string providerType) =>
            Task.FromResult<ErrorOr<Success>>(new Success());
    }
}
