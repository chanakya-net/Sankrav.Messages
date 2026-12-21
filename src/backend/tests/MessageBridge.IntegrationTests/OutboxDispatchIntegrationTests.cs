using Google.Protobuf;
using MessageBridge.Contracts.V1;
using FluentAssertions;
using MessageBridge.IntegrationTests.Fixtures;
using MessageBridge.Publisher.EntityFrameworkCore;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class OutboxDispatchIntegrationTests(IntegrationEnvironmentFixture fixture)
{
    [Fact]
    public async Task Committed_transaction_is_invisible_until_commit_then_dispatches_and_marks_published()
    {
        await using var scenario = await OutboxDispatchScenario.CreateAsync(fixture, failFirst: false);
        var marker = new OutboxBusinessMarker { Id = Guid.NewGuid(), Value = "committed" };
        var message = CreateMessage();

        await using var context = scenario.CreateDbContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        context.BusinessMarkers.Add(marker);
        await new MessageBridgeOutboxWriter(context).WriteAsync(message);
        await context.SaveChangesAsync();
        await scenario.StartDispatcherAsync();

        await scenario.AssertNoDispatchAttemptsAsync();
        await scenario.AssertRowsInvisibleAsync(marker.Id, message.Id);
        await scenario.Probe.AssertNoMessagesAsync(message.MessageId);
        scenario.Transport.Attempts.Should().Be(0);

        await transaction.CommitAsync();
        await scenario.WaitForRowsAsync(marker.Id, message.Id);
        await scenario.WaitForAttemptAsync(1);
        (await scenario.GetOutboxAsync(message.Id)).PublishedAtUtc.Should().BeNull();

        scenario.Transport.AllowPublication();
        await scenario.Transport.WaitForSuccessfulPublicationAsync();
        var envelope = await scenario.Probe.WaitForMessageAsync(message.MessageId);
        envelope.ExchangeName.Should().Be(message.ExchangeName);
        envelope.RoutingKey.Should().Be(message.RoutingKey);
        (await scenario.GetOutboxAsync(message.Id)).PublishedAtUtc.Should().BeNull();

        scenario.Transport.AllowDispatcherCompletion();
        (await scenario.WaitForPublishedAsync(message.Id)).PublishedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Transient_publish_failure_retries_then_dispatches_the_row_once()
    {
        await using var scenario = await OutboxDispatchScenario.CreateAsync(fixture, failFirst: true);
        var marker = new OutboxBusinessMarker { Id = Guid.NewGuid(), Value = "retry" };
        var message = CreateMessage();

        await using (var context = scenario.CreateDbContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.BusinessMarkers.Add(marker);
            await new MessageBridgeOutboxWriter(context).WriteAsync(message);
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await scenario.StartDispatcherAsync();
        await scenario.Transport.WaitForFirstFailureAsync();
        await scenario.WaitForAttemptAsync(2);
        (await scenario.GetOutboxAsync(message.Id)).PublishedAtUtc.Should().BeNull();
        await scenario.Probe.AssertNoMessagesAsync(message.MessageId);

        scenario.Transport.AllowPublication();
        await scenario.Transport.WaitForSuccessfulPublicationAsync();
        await scenario.Probe.WaitForMessageAsync(message.MessageId);
        (await scenario.GetOutboxAsync(message.Id)).PublishedAtUtc.Should().BeNull();

        scenario.Transport.AllowDispatcherCompletion();
        (await scenario.WaitForPublishedAsync(message.Id)).PublishedAtUtc.Should().NotBeNull();
        await scenario.AssertNoDuplicateDispatchAsync(message.MessageId, expectedAttempts: 2);
    }

    [Fact]
    public async Task Expired_lease_is_reclaimed_by_only_one_dispatcher()
    {
        await using var scenario = await OutboxDispatchScenario.CreateAsync(fixture, failFirst: false);
        var message = CreateMessage();
        message.LeaseId = Guid.NewGuid();
        message.LeaseUntilUtc = DateTime.UtcNow.AddSeconds(-1);
        await using var db = scenario.CreateDbContext();
        db.Add(message);
        await db.SaveChangesAsync();
        using var competitor = scenario.CreateCompetingDispatcher();
        await Task.WhenAll(scenario.StartDispatcherAsync(), competitor.StartAsync(default));
        try
        {
            await scenario.WaitForAttemptAsync(1);
            scenario.Transport.AllowPublication();
            await scenario.Transport.WaitForSuccessfulPublicationAsync();
            scenario.Transport.AllowDispatcherCompletion();
            (await scenario.WaitForPublishedAsync(message.Id)).MessageId.Should().Be(message.MessageId);
            await scenario.AssertNoDuplicateDispatchAsync(message.MessageId, 1);
        }
        finally
        {
            await competitor.StopAsync(default);
        }
    }

    [Fact]
    public async Task Unbound_route_stays_pending_across_restart()
    {
        await using var scenario = await OutboxDispatchScenario.CreateAsync(fixture, failFirst: false);
        var message = CreateMessage();
        await using var db = scenario.CreateDbContext();
        db.Add(message);
        await db.SaveChangesAsync();
        await scenario.Probe.UnbindAsync("probe-send-whats-app-message");
        scenario.Transport.AllowPublication();
        scenario.Transport.AllowDispatcherCompletion();
        using (var first = scenario.CreateCompetingDispatcher())
        {
            await first.StartAsync(default);
            await IntegrationEnvironmentFixture.PollUntilAssertedAsync(async () =>
                (await scenario.GetOutboxAsync(message.Id)).NextAttemptUtc != null);
            await first.StopAsync(default);
        }
        var attempts = scenario.Transport.Attempts;
        await scenario.StartDispatcherAsync();
        await scenario.WaitForAttemptAsync(attempts + 1);
        var pending = await scenario.GetOutboxAsync(message.Id);
        pending.PublishedAtUtc.Should().BeNull();
        pending.MessageId.Should().Be(message.MessageId);
    }

    private static MessageBridgeOutboxMessage CreateMessage()
    {
        var command = new SendWhatsAppMessageCommand
        {
            MessageId = $"message-{Guid.NewGuid():N}",
            CorrelationId = $"correlation-{Guid.NewGuid():N}",
            TenantId = "integration",
            TemplateName = "hello_world",
            TemplateLanguage = "en-US",
            RecipientPhoneNumber = "+14155552671",
            RequestedAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow)
        };

        return new MessageBridgeOutboxMessage
        {
            Id = $"outbox-{Guid.NewGuid():N}",
            MessageId = command.MessageId,
            CorrelationId = command.CorrelationId,
            ExchangeName = "messagebridge.commands",
            RoutingKey = "whatsapp.send",
            Headers = """{"MessageBridge-Command":"SendWhatsAppMessageCommand"}""",
            Payload = command.ToByteArray(),
            CreatedAtUtc = DateTime.UtcNow,
        };
    }
}

internal sealed class OutboxTestDbContext(DbContextOptions<OutboxTestDbContext> options)
    : DbContext(options)
{
    public DbSet<OutboxBusinessMarker> BusinessMarkers => Set<OutboxBusinessMarker>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OutboxBusinessMarker>(builder =>
        {
            builder.ToTable("OutboxBusinessMarkers");
            builder.HasKey(marker => marker.Id);
            builder.Property(marker => marker.Value).IsRequired();
        });
        modelBuilder.ConfigureMessageBridgeOutbox();
    }
}

internal sealed class OutboxBusinessMarker
{
    public Guid Id { get; set; }
    public string Value { get; set; } = string.Empty;
}
