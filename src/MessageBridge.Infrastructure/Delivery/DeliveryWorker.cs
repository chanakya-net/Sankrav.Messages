using System.Text.Json;
using MassTransit;
using MessageBridge.Contracts.V1;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed class DeliveryWorker(IDbContextFactory<MessageBridgeDbContext> factory, CatalogSettings settings,
    IConfiguration config, IServiceScopeFactory scopes, IBus bus, ILogger<DeliveryWorker> logger) : BackgroundService
{
    private static readonly System.Diagnostics.Metrics.Meter Metrics = new("MessageBridge.Delivery");
    private static readonly System.Diagnostics.Metrics.Counter<long> Published = Metrics.CreateCounter<long>("delivery.published");
    private static readonly System.Diagnostics.Metrics.Counter<long> Errors = Metrics.CreateCounter<long>("delivery.errors");
    private static readonly System.Diagnostics.Metrics.Histogram<double> Batch =
        Metrics.CreateHistogram<double>("delivery.projection.duration", "s");

    internal static readonly System.Diagnostics.Metrics.Counter<long> IncidentOpened =
        Metrics.CreateCounter<long>("delivery.incidents.opened");
    private static readonly System.Diagnostics.Metrics.Gauge<int> OpenIncidents = Metrics.CreateGauge<int>("delivery.incidents.open");
    private static readonly System.Diagnostics.Metrics.Gauge<int> Unmatched = Metrics.CreateGauge<int>("delivery.callbacks.aged");
    private static readonly System.Diagnostics.Metrics.Gauge<int> Unbound = Metrics.CreateGauge<int>("delivery.outbox.unbound");
    private static readonly System.Diagnostics.Metrics.Gauge<int> Depth = Metrics.CreateGauge<int>("delivery.outbox.depth");
    private static readonly System.Diagnostics.Metrics.Gauge<double> Oldest = Metrics.CreateGauge<double>("delivery.outbox.oldest", "s");
    private DateTimeOffset _nextSample;

    internal static async Task SampleAsync(MessageBridgeDbContext db, CatalogSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        OpenIncidents.Record(await db.Set<SenderIncident>().CountAsync(i => i.Scope == settings.Scope &&
            i.Sender == settings.Sender.PhoneNumberId && i.Resumed == null, ct));
        Unmatched.Record(await db.Set<DeliveryItem>().CountAsync(i => i.Scope == settings.Scope &&
            i.Match == "Waiting" && (i.Alerted || i.Received <= now.AddMinutes(-15)), ct));
        var pending = db.Set<DeliveryEvent>().Where(e => e.Scope == settings.Scope && e.Published == null);
        var routes = settings.Bindings.Keys.ToArray();
        var bound = pending.Where(e => routes.Contains(e.Application));
        Unbound.Record(await pending.CountAsync(e => !routes.Contains(e.Application), ct));
        Depth.Record(await bound.CountAsync(ct));
        var first = await bound.MinAsync(e => (DateTimeOffset?)e.Created, ct);
        Oldest.Record(first.HasValue ? Math.Max(0, (now - first.Value).TotalSeconds) : 0);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var count = await DeliveryProjection.RunAsync(db, settings, DateTimeOffset.UtcNow, stoppingToken);
                Batch.Record(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds);
                if (settings.Simulation && config.GetValue<bool>("Delivery:Retries"))
                {
                    await RetryDueAsync(db, stoppingToken);
                }
                db.ChangeTracker.Clear();
                var full = config.GetValue<bool>("Delivery:Publish") && await PublishAsync(db, stoppingToken);
                var now = DateTimeOffset.UtcNow;
                if (now >= _nextSample)
                {
                    _nextSample = now.AddSeconds(15);
                    await SampleAsync(db, settings, now, stoppingToken);
                }
                if (count >= 100 || full)
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or DbUpdateException
                or IOException or InvalidOperationException or System.Net.Sockets.SocketException or CatalogError)
            {
                Errors.Add(1);
                logger.LogWarning("Delivery evidence processing interrupted. Retrying from durable storage.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private async Task RetryDueAsync(MessageBridgeDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (await RecoveryGate.PausedAsync(db, settings))
        {
            return;
        }
        var due = await db.Set<WhatsAppAttempt>().Where(a => a.NextEligibleAt <= now &&
            db.Set<WhatsAppDispatch>().Any(d => d.Id == a.DispatchId && d.Scope == settings.Scope && d.State == "RetryScheduled"))
            .OrderBy(a => a.NextEligibleAt).Select(a => a.DispatchId).Take(25).ToListAsync(ct);
        foreach (var id in due)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<UtilityDelivery>().RetryAsync(id, ct);
        }
    }

    private async Task<bool> PublishAsync(MessageBridgeDbContext db, CancellationToken ct)
    {
        var rows = await ClaimAsync(db, settings, DateTimeOffset.UtcNow, ct);
        return await ConfirmAsync(db, rows, SendStatusAsync, logger, ct);
    }

    internal static async Task<List<DeliveryEvent>> ClaimAsync(MessageBridgeDbContext db, CatalogSettings settings,
        DateTimeOffset now, CancellationToken ct)
    {
        var routes = settings.Bindings.Keys.ToArray();
        var events = db.Set<DeliveryEvent>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = db.Database.IsRelational()
            ? await events.FromSqlInterpolated($"""
                SELECT e.* FROM delivery_outbox e
                WHERE e."Scope" = {settings.Scope} AND e."Published" IS NULL AND e."Due" <= {now}
                  AND e."Application" = ANY({routes})
                  AND NOT EXISTS (SELECT 1 FROM delivery_outbox older
                      WHERE older."DispatchId" = e."DispatchId" AND older."Version" < e."Version"
                        AND older."Published" IS NULL)
                ORDER BY e."Due", e."Version", e."Id" LIMIT 50 FOR UPDATE OF e SKIP LOCKED
                """).ToListAsync(ct)
            : await events.Where(e => e.Scope == settings.Scope && e.Published == null && e.Due <= now &&
                routes.Contains(e.Application) && !events.Any(o => o.DispatchId == e.DispatchId && o.Version < e.Version &&
                    o.Published == null)).OrderBy(e => e.Due).ThenBy(e => e.Version).ThenBy(e => e.Id).Take(50).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.Tries++;
            row.Due = now.AddMinutes(1);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return rows;
    }

    internal static async Task<bool> ConfirmAsync(MessageBridgeDbContext db, List<DeliveryEvent> rows,
        Func<DeliveryEvent, CancellationToken, Task> send, ILogger<DeliveryWorker> logger, CancellationToken ct)
    {
        // Leave time inside the one-minute claim to persist broker confirmations on shutdown.
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        batch.CancelAfter(TimeSpan.FromSeconds(40));
        foreach (var row in rows)
        {
            try
            {
                batch.Token.ThrowIfCancellationRequested();
                await send(row, batch.Token);
                row.Published = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is MassTransitException or TimeoutException or OperationCanceledException or IOException)
            {
                Errors.Add(1);
                logger.LogWarning("Product status publication deferred. No message submission will be repeated.");
                break;
            }
        }
        using var flush = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await db.SaveChangesAsync(flush.Token);
        var confirmed = rows.Count(r => r.Published != null);
        Published.Add(confirmed);
        return confirmed == 50;
    }

    private async Task SendStatusAsync(DeliveryEvent row, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var target = new Uri($"queue:{settings.Environment}-delivery-{row.Application}");
        var endpoint = await bus.GetSendEndpoint(target).WaitAsync(timeout.Token);
        var status = JsonSerializer.Deserialize<WhatsAppDeliveryStatusV1>(row.Payload)!;
        await endpoint.Send(status, x => x.MessageId = row.Id, timeout.Token);
    }
}
