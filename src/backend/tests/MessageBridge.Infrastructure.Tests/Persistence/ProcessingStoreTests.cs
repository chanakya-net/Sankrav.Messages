using System.Text.Json;
using MessageBridge.Application.Persistence;
using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Persistence;

[Trait("Category", "Unit")]
public sealed class ProcessingStoreTests
{
    private readonly HistoryFactory _factory = new();

    [Fact]
    public async Task Disabled_worker_with_recovery_off_starts_without_database_access()
    {
        using var service = new WhatsAppRecoveryService(
            _factory, Options.Create(new MessageProcessingHistoryOptions { RecoveryEnabled = false }),
            Options.Create(new WhatsAppOptions { Mode = WhatsAppMode.Disabled }));
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(ProcessingStatus.Processing, false)]
    [InlineData(ProcessingStatus.Completed, true)]
    [InlineData(ProcessingStatus.Failed, true)]
    [InlineData(ProcessingStatus.Abandoned, true)]
    [InlineData(ProcessingStatus.Rejected, true)]
    public async Task Status_changes_preserve_identity_and_only_terminal_states_set_completion(
        ProcessingStatus status, bool terminal)
    {
        await using var db = _factory.CreateDbContext();
        var store = new MessageProcessingStore(db);
        var request = new CreateMessageProcessingRequest("msg", "send", "hash", "broker", new Dictionary<string, string?>
        {
            ["application"] = "retail",
            ["tenant"] = "tenant",
            ["correlation"] = "trace",
            ["optional"] = null
        });

        (await store.GetAsync("msg", "send")).ShouldBeNull();
        var result = await store.CreateAsync(request);
        result.Outcome.ShouldBe(CreateMessageProcessingOutcome.Created);
        var initial = result.Record;
        initial.Status.ShouldBe(ProcessingStatus.Received);
        initial.Id.ShouldNotBe(Guid.Empty);
        initial.CreatedAt.ShouldBe(initial.UpdatedAt);
        var saved = await store.UpdateStatusAsync("msg", "send", status, terminal ? "reason" : null);

        await using var verification = _factory.CreateDbContext();
        var current = await new MessageProcessingStore(verification).GetAsync("msg", "send");
        current.ShouldNotBeNull();
        current.Id.ShouldBe(initial.Id);
        current.MessageId.ShouldBe(request.MessageId);
        current.MessageType.ShouldBe(request.MessageType);
        current.Provider.ShouldBe(request.Provider);
        current.PayloadHash.ShouldBe(request.PayloadHash);
        current.ProviderMetadata["optional"].ShouldBeNull();
        current.ProviderMetadata["correlation"].ShouldBe("trace");
        current.AttemptCount.ShouldBe(1);
        current.Status.ShouldBe(status);
        current.UpdatedAt.ShouldBe(saved.UpdatedAt);
        current.FailureReason.ShouldBe(terminal ? "reason" : null);
        current.ProcessedAt.ShouldBe(terminal ? current.UpdatedAt : null);
        var row = await verification.MessageProcessingRecords.SingleAsync();
        row.TenantId.ShouldBe("tenant");
        row.ApplicationId.ShouldBe("retail");
        row.CorrelationId.ShouldBe("trace");
    }

    [Theory]
    [InlineData(true, ProcessingStatus.Processing, ProcessingStatus.Abandoned)]
    [InlineData(true, ProcessingStatus.Received, ProcessingStatus.Abandoned)]
    [InlineData(true, ProcessingStatus.Completed, ProcessingStatus.Completed)]
    [InlineData(false, ProcessingStatus.Received, ProcessingStatus.Received)]
    public async Task Startup_recovery_abandons_only_stale_active_work(
        bool enabled, ProcessingStatus before, ProcessingStatus expected)
    {
        await using var db = _factory.CreateDbContext();
        db.Add(Record("old", before, 48));
        db.Add(Record("fresh", ProcessingStatus.Processing, 0));
        await db.SaveChangesAsync();
        var options = Options.Create(new MessageProcessingHistoryOptions { RecoveryEnabled = enabled });
        using var service = new StaleProcessingRecoveryService(_factory, options);
        await service.StartAsync(CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (enabled && before != expected)
        {
            await using var poll = _factory.CreateDbContext();
            if ((await poll.MessageProcessingRecords.SingleAsync(r => r.MessageId == "old", deadline.Token)).Status == expected)
            {
                break;
            }
            await Task.Delay(10, deadline.Token);
        }
        await service.StopAsync(deadline.Token);
        await using var check = _factory.CreateDbContext();
        var rows = await check.MessageProcessingRecords.ToDictionaryAsync(x => x.MessageId);
        rows["old"].Status.ShouldBe(expected);
        rows["fresh"].Status.ShouldBe(ProcessingStatus.Processing);
    }

    [Theory]
    [InlineData("Production", true)]
    [InlineData("Development", false)]
    public async Task Cleanup_honours_environment_retention_and_protects_failed_work(string environment, bool retain)
    {
        await using var db = _factory.CreateDbContext();
        db.Add(Record("expired", ProcessingStatus.Completed, 200));
        db.Add(Record("recent", ProcessingStatus.Completed, 48));
        db.Add(Record("failed", ProcessingStatus.Failed, 200));
        await db.SaveChangesAsync();
        var settings = Options.Create(new MessageProcessingHistoryOptions { CleanupEnabled = true });
        using var service = new ProcessingHistoryCleanupService(_factory, settings, new TestEnvironment(environment));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(timeout.Token);
        try
        {
            while (await db.MessageProcessingRecords.AnyAsync(x => x.MessageId == "expired", timeout.Token))
            {
                await Task.Delay(20, timeout.Token);
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        (await db.MessageProcessingRecords.AnyAsync(x => x.MessageId == "recent")).ShouldBe(retain);
        (await db.MessageProcessingRecords.AnyAsync(x => x.MessageId == "failed")).ShouldBeTrue();
    }

    private static MessageProcessingRecord Record(string id, ProcessingStatus state, int hours)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-hours);
        return new MessageProcessingRecord
        {
            Id = Guid.NewGuid(),
            MessageId = id,
            Status = state,
            CreatedAt = at,
            UpdatedAt = at,
            ProcessedAt = state is ProcessingStatus.Completed or ProcessingStatus.Failed ? at : null
        };
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    [Fact]
    public async Task Unique_conflict_returns_the_original_snapshot_and_detaches_the_failed_insert()
    {
        await using var db = _factory.CreateDbContext();
        var request = new CreateMessageProcessingRequest("id", "type", "hash", "provider", new Dictionary<string, string?>());
        var first = await new MessageProcessingStore(db).CreateAsync(request);
        await using var concurrent = _factory.CreateWithFailure(PostgresErrorCodes.UniqueViolation);
        var duplicate = await new MessageProcessingStore(concurrent).CreateAsync(request);
        duplicate.Outcome.ShouldBe(CreateMessageProcessingOutcome.Duplicate);
        duplicate.Record.Id.ShouldBe(first.Record.Id);
        concurrent.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, typeof(DbUpdateException))]
    [InlineData(PostgresErrorCodes.UniqueViolation, typeof(InvalidOperationException))]
    public async Task Other_constraints_and_missing_originals_do_not_report_success(string state, Type expected)
    {
        await using var db = _factory.CreateWithFailure(state);
        var request = new CreateMessageProcessingRequest("missing", "type", "hash", "provider", new Dictionary<string, string?>());
        var exception = await Xunit.Record.ExceptionAsync(() => new MessageProcessingStore(db).CreateAsync(request));
        exception.ShouldNotBeNull();
        exception.GetType().ShouldBe(expected);
    }

    private sealed class ConstraintFailure(string state) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var error = new PostgresException("constraint", "ERROR", "ERROR", state);
            throw new DbUpdateException("Insert failed", error, eventData.Context!.ChangeTracker.Entries().ToList());
        }
    }

    [Fact]
    public async Task Cleanup_recovers_after_a_transient_database_failure()
    {
        var factory = new FlakyFactory(_factory);
        var options = Options.Create(new MessageProcessingHistoryOptions { CleanupEnabled = true, CleanupIntervalMilliseconds = 20 });
        using var service = new ProcessingHistoryCleanupService(factory, options, new TestEnvironment("Production"));
        await service.StartAsync(default);
        try
        {
            await factory.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await service.StopAsync(default);
        }
    }

    private sealed class FlakyFactory(HistoryFactory inner) : IDbContextFactory<MessageBridgeDbContext>
    {
        private int _calls;
        public TaskCompletionSource Recovered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MessageBridgeDbContext CreateDbContext()
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                throw new TimeoutException();
            }
            Recovered.TrySetResult();
            return inner.CreateDbContext();
        }
    }

    private sealed class HistoryFactory : IDbContextFactory<MessageBridgeDbContext>
    {
        private readonly DbContextOptions<MessageBridgeDbContext> _options = new DbContextOptionsBuilder<MessageBridgeDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ReplaceService<IModelCustomizer, HistoryModel>().Options;

        public MessageBridgeDbContext CreateWithFailure(string state) =>
            new(new DbContextOptionsBuilder<MessageBridgeDbContext>(_options).AddInterceptors(new ConstraintFailure(state)).Options);

        public MessageBridgeDbContext CreateDbContext() => new(_options);
    }

    private sealed class HistoryModel(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder builder, DbContext context)
        {
            base.Customize(builder, context);
            builder.Entity<MessageProcessingRecord>().Property(x => x.ProviderMetadata)
                .HasConversion(doc => doc.RootElement.GetRawText(), json => JsonDocument.Parse(json, default));
        }
    }
}
