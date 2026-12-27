using MessageBridge.Domain.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace MessageBridge.Infrastructure.Persistence;

public sealed class ProcessingHistoryCleanupService : BackgroundService
{
    private readonly MessageProcessingHistoryOptions _options;
    private readonly IDbContextFactory<MessageBridgeDbContext> _contextFactory;
    private readonly IHostEnvironment _environment;
    private readonly TimeSpan _interval;
    private readonly ILogger<ProcessingHistoryCleanupService>? _logger;
    private DateTimeOffset _lastDeliveryCleanup = DateTimeOffset.MinValue;

    public ProcessingHistoryCleanupService(
        IDbContextFactory<MessageBridgeDbContext> contextFactory,
        IOptions<MessageProcessingHistoryOptions> options,
        IHostEnvironment environment, ILogger<ProcessingHistoryCleanupService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _contextFactory = contextFactory;
        _options = options.Value;
        _environment = environment;
        _logger = logger;
        _interval = TimeSpan.FromMilliseconds(_options.CleanupIntervalMilliseconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CleanupAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or TimeoutException or DbUpdateException
                or IOException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                _logger?.LogWarning("Processing history cleanup interrupted. Retrying at the next interval.");
            }
            await Task.Delay(_interval, stoppingToken);
        }
    }

    internal static async Task CleanupDeliveryAsync(MessageBridgeDbContext db, int limit, CancellationToken token)
    {
        var now = await Governance.DispatchTime.NowAsync(db);
        var window = now.ToUnixTimeSeconds() / 60 - 1;
        await db.Set<Governance.Permit>().Where(x => x.Bucket.StartsWith("recipient:") && x.Window < window)
            .OrderBy(x => x.Window).Take(limit).ExecuteDeleteAsync(token);
        var cutoff = now.AddDays(-30);
        var expired = now.AddMinutes(-5);
        await db.Set<Governance.ReadyWork>().Where(w => db.Set<WhatsAppDispatch>().Any(d => d.Id == w.DispatchId &&
            d.State == "Blocked" && d.ExpiresAt <= expired)).OrderBy(w => w.Due).Take(limit).ExecuteDeleteAsync(token);
        await db.Set<DeliveryEvent>().Where(e => e.Published < cutoff).OrderBy(e => e.Published).Take(limit).ExecuteDeleteAsync(token);
        await db.Set<DeliveryItem>().Where(i => (i.Match == "Scheduled" || i.Match == "Quarantined") && i.Received < cutoff)
            .OrderBy(i => i.Received).Take(limit).ExecuteDeleteAsync(token);
        await db.Set<DeliveryReview>().Where(r => r.Action == "Preview" && r.At < expired &&
            !db.Set<DeliveryLink>().Any(l => l.PreviewId == r.Id)).OrderBy(r => r.At).Take(limit).ExecuteDeleteAsync(token);
    }

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        var deliveryDue = _options.DeliveryCleanupEnabled &&
            DateTimeOffset.UtcNow - _lastDeliveryCleanup >= TimeSpan.FromMinutes(_options.DeliveryCleanupIntervalMinutes);
        if (!_options.CleanupEnabled && !deliveryDue)
        {
            return;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (deliveryDue && context.Database.IsRelational())
        {
            await CleanupDeliveryAsync(context, _options.CleanupBatchSize, cancellationToken);
            _lastDeliveryCleanup = DateTimeOffset.UtcNow;
        }
        if (!_options.CleanupEnabled)
        {
            return;
        }
        var retentionHours = _environment.IsProduction()
            ? _options.ProductionRetentionHours
            : _options.DevelopmentRetentionHours;
        var cutoff = (await Governance.DispatchTime.NowAsync(context)).AddHours(-retentionHours);
        var stale = await context.Set<MessageProcessingRecord>()
            .Where(record =>
                !context.Set<WhatsAppDispatch>().Any(d => d.ProcessingId == record.Id) &&
                _options.EligibleStatusesForCleanup.Contains(record.Status) &&
                record.ProcessedAt != null &&
                record.ProcessedAt < cutoff)
            .OrderBy(record => record.ProcessedAt)
            .Take(_options.CleanupBatchSize)
            .ToListAsync(cancellationToken);

        if (stale.Count == 0)
        {
            return;
        }

        context.RemoveRange(stale);
        await context.SaveChangesAsync(cancellationToken);
    }
}
