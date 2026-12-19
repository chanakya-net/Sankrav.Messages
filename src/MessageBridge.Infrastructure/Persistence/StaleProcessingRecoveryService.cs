using MessageBridge.Domain.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MessageBridge.Infrastructure.Persistence;

public sealed class StaleProcessingRecoveryService(
    IDbContextFactory<MessageBridgeDbContext> contextFactory,
    IOptions<MessageProcessingHistoryOptions> options)
    : BackgroundService
{
    private static readonly ProcessingStatus[] StaleStatuses =
        [ProcessingStatus.Received, ProcessingStatus.Processing];

    private readonly MessageProcessingHistoryOptions _options = options.Value;
    private readonly IDbContextFactory<MessageBridgeDbContext> _contextFactory = contextFactory;

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!_options.RecoveryEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await RecoverAsync(cancellationToken);
            }
            catch (Exception error) when (error is Npgsql.NpgsqlException or DbUpdateException or TimeoutException or IOException)
            {
                // A subsequent sweep rechecks the row version and current state.
            }
        } while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var threshold = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(_options.StaleThresholdMinutes);
        var stale = await context.Set<MessageProcessingRecord>()
            .Where(record => StaleStatuses.Contains(record.Status) && record.UpdatedAt < threshold)
            .OrderBy(r => r.UpdatedAt).Take(500).ToListAsync(cancellationToken);

        if (stale.Count == 0)
        {
            return;
        }

        var ids = stale.Select(r => r.Id).ToArray();
        var states = await context.Set<WhatsAppDispatch>().Where(d => ids.Contains(d.ProcessingId))
            .ToDictionaryAsync(d => d.ProcessingId, d => d.State, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var record in stale)
        {
            var state = states.GetValueOrDefault(record.Id);
            if (state is "RetryScheduled" or "Submitting" or "Preparing" or "Deferred" or "Queued")
            {
                continue;
            }
            record.Status = state is "Accepted" or "Simulated" ? ProcessingStatus.Completed : ProcessingStatus.Abandoned;
            record.UpdatedAt = now;
            record.ProcessedAt = now;
        }

        await context.SaveChangesAsync(cancellationToken);
    }
}
