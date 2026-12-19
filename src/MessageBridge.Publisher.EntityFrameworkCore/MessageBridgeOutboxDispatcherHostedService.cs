using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
using MessageBridge.Publisher.EntityFrameworkCore.Outbox;
using MessageBridge.Publisher.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MessageBridge.Publisher.EntityFrameworkCore;

public sealed class MessageBridgeOutboxDispatcherHostedService<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _contextFactory;
    private readonly IMessageBridgePublisherTransport _transport;
    private readonly MessageBridgeOutboxOptions _options;
    private readonly IDataProtectionProvider? _protection;
    private readonly TimeSpan _pollDelay;
    private readonly TimeSpan _retryDelay;

    public MessageBridgeOutboxDispatcherHostedService(
        IDbContextFactory<TContext> contextFactory,
        IMessageBridgePublisherTransport transport,
        IOptions<MessageBridgeOutboxOptions> options,
        IDataProtectionProvider? protection = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _contextFactory = contextFactory;
        _transport = transport;
        _options = options.Value;
        _protection = protection;
        _pollDelay = TimeSpan.FromMilliseconds(_options.PollIntervalMilliseconds);
        _retryDelay = TimeSpan.FromMilliseconds(_options.RetryDelayMilliseconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await DispatchPendingMessagesAsync(stoppingToken);
            await Task.Delay(_pollDelay, stoppingToken);
        }
    }

    private async Task DispatchPendingMessagesAsync(CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var ids = await Eligible(context, now)
            .OrderBy(m => m.CreatedAtUtc)
            .ThenBy(m => m.Id)
            .Select(m => m.Id)
            .Take(_options.BatchSize)
            .ToListAsync(cancellationToken);

        await Parallel.ForEachAsync(ids, new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.Concurrency,
            CancellationToken = cancellationToken
        }, DispatchOneAsync);
    }

    private static IQueryable<MessageBridgeOutboxMessage> Eligible(TContext context, DateTime now) =>
        context.Set<MessageBridgeOutboxMessage>().Where(m => m.PublishedAtUtc == null &&
            (m.NextAttemptUtc == null || m.NextAttemptUtc <= now) &&
            (m.LeaseUntilUtc == null || m.LeaseUntilUtc <= now));

    private async ValueTask DispatchOneAsync(string id, CancellationToken token)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(token);
        var row = await Eligible(db, DateTime.UtcNow).SingleOrDefaultAsync(m => m.Id == id, token);
        if (row is null)
        {
            return;
        }

        // A concurrency token fences both competing claims and late lease owners.
        row.LeaseId = Guid.NewGuid();
        row.LeaseUntilUtc = DateTime.UtcNow.AddMinutes(2);
        try
        {
            await db.SaveChangesAsync(token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(105));
            if (await PublishWithRetriesAsync(row, deadline.Token))
            {
                row.PublishedAtUtc = DateTime.UtcNow;
                row.NextAttemptUtc = null;
                if (row.ProtectionVersion != null)
                {
                    row.Payload = [];
                }
            }
            else
            {
                row.NextAttemptUtc = DateTime.UtcNow.Add(_retryDelay);
            }

            row.LeaseId = null;
            row.LeaseUntilUtc = null;
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another dispatcher won the claim or recovered an expired lease.
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The deadline expired. Recovery uses the original row and request ID.
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031",
        Justification = "A transport implementation may throw any exception. Retain the outbox row on every publish failure.")]
    private async Task<bool> PublishWithRetriesAsync(MessageBridgeOutboxMessage message, CancellationToken cancellationToken)
    {
        var retryDelay = _retryDelay;
        for (var attempt = 0; attempt <= _options.MaxRetryAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(retryDelay, cancellationToken);
                retryDelay = TimeSpan.FromMilliseconds(Math.Min(
                    retryDelay.TotalMilliseconds * _options.RetryBackoffMultiplier,
                    5_000));
            }

            try
            {
                var envelope = new MessageBridgePublisherEnvelope(
                    message.ExchangeName,
                    message.RoutingKey,
                    message.MessageId,
                    message.CorrelationId,
                    ParseHeaders(message.Headers),
                    message.ProtectionVersion switch
                    {
                        null => message.Payload,
                        1 when _protection != null => MessageBridgeOutboxWriter.Protector(_protection, message)
                            .Unprotect(message.Payload),
                        _ => throw new InvalidDataException("Unsupported outbox protection.")
                    });

                await _transport.PublishAsync(envelope, cancellationToken);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch
            {
                if (attempt >= _options.MaxRetryAttempts)
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static Dictionary<string, string> ParseHeaders(string headers)
    {
        if (string.IsNullOrWhiteSpace(headers))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(headers)
                ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
