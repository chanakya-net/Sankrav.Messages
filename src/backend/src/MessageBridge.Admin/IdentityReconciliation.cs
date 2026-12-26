using System.Diagnostics;
using MessageBridge.Infrastructure.Identity;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal sealed class IdentityBaselineVerifier(IProductIdentityClient client) : IIdentityBaselineVerifier
{
    public async Task<bool> ExistsAsync(long position, CancellationToken ct)
    {
        var snapshot = await client.ReadSnapshotAsync(new SnapshotRequest(position - 1, 1), ct);
        return snapshot.Items is [var item] && item.Position == position;
    }
}

internal static class IdentityReconciliation
{
    internal static IServiceCollection AddIdentityReconciliation(this IServiceCollection services)
    {
        services.AddScoped<IIdentityBaselineVerifier, IdentityBaselineVerifier>();
        services.AddScoped<IdentityWorkStore>();
        services.AddSingleton<IdentityWorkWakeup>();
        services.AddHostedService<IdentityReconciliationWorker>();
        return services;
    }
}

// Speed up local onboarding without replacing durable cross-replica queue polling.
internal sealed class IdentityWorkWakeup : IDisposable
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    internal void Notify()
    {
        lock (_wake)
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
    }

    internal Task WaitAsync(CancellationToken ct) => _wake.WaitAsync(TimeSpan.FromSeconds(5), ct);
    public void Dispose() => _wake.Dispose();
}

internal sealed class IdentityReconciliationWorker(
    IServiceScopeFactory scopes, ILogger<IdentityReconciliationWorker> log, IdentityWorkWakeup? wakeup = null)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var backlog = false;
            try
            {
                backlog = await DrainAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is IdentityClientException || StorageFailure(ex))
            {
                log.LogWarning("Identity reconciliation interrupted ({FailureType}); pending work remains durable.", ex.GetType().Name);
            }
            // Yield between bounded bursts, but reserve the idle interval for empty queues and failures.
            if (backlog || wakeup == null)
            {
                await Task.Delay(backlog ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(5), stoppingToken);
            }
            else
            {
                await wakeup.WaitAsync(stoppingToken);
            }
        }
    }

    internal async Task<bool> DrainAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IdentityWorkStore>();
        var client = scope.ServiceProvider.GetRequiredService<IProductIdentityClient>();
        await store.ExpireAsync(stoppingToken);
        if (client is AssignedIdentity { Current: null })
        {
            return false;
        }
        if (client is AssignedIdentity assigned)
        {
            await store.ReportSignInAsync(assigned, stoppingToken);
            await scope.ServiceProvider.GetRequiredService<PublisherSignIns>().FlushAsync(assigned, stoppingToken);
        }
        var started = Stopwatch.GetTimestamp();
        var snapshotFailed = false;
        for (var count = 0; count < 32 && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30); count++)
        {
            var cycle = await store.ClaimAsync(stoppingToken);
            if (cycle == null)
            {
                return false;
            }
            bool released;
            var snapshot = cycle.SnapshotDue && !snapshotFailed;
            try
            {
                if (!snapshot && cycle.Signal == null && cycle.Termination == null && cycle.Application == null)
                {
                    return false;
                }
                if (!await ReconcileAsync(store, client, cycle, snapshot, stoppingToken))
                {
                    snapshotFailed = true;
                }
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                released = await TryReleaseAsync(store, cycle, release.Token);
            }
            if (!released)
            {
                return false;
            }
        }
        return !snapshotFailed;
    }

    private static bool StorageFailure(Exception ex) =>
        ex is Npgsql.NpgsqlException or Microsoft.EntityFrameworkCore.DbUpdateException or TimeoutException
            or InvalidOperationException { InnerException: Npgsql.NpgsqlException or TimeoutException };

    internal async Task<bool> TryReleaseAsync(IdentityWorkStore store, IdentityWorkCycle cycle, CancellationToken deadline)
    {
        try
        {
            await store.ReleaseAsync(cycle, deadline);
            return true;
        }
        catch (Exception ex) when ((ex is OperationCanceledException && deadline.IsCancellationRequested) || StorageFailure(ex))
        {
            log.LogWarning("Identity lease release interrupted ({FailureType}). Work will resume after expiry.", ex.GetType().Name);
            return false;
        }
    }

    private static async Task<bool> ReconcileAsync(
        IdentityWorkStore store, IProductIdentityClient client, IdentityWorkCycle cycle, bool snapshotDue, CancellationToken ct)
    {
        var snapshotSucceeded = true;
        if (snapshotDue)
        {
            try
            {
                var snapshot = await client.ReadSnapshotAsync(new SnapshotRequest(cycle.After, 500), ct);
                await store.ApplySnapshotAsync(cycle, snapshot, ct);
            }
            catch (IdentityClientException)
            {
                snapshotSucceeded = false;
            }
        }
        if (cycle.Signal is { } signal && await store.CanSendSignalAsync(cycle, ct))
        {
            var result = await SendSignalAsync(client, signal, ct);
            await store.FinishSignalAsync(cycle, result.Receipt, result.Conflict, ct, result.RetryAfter);
        }
        if (cycle.Termination is { } termination)
        {
            var result = await TerminateAsync(client, termination, ct);
            await store.FinishTerminationAsync(cycle, result.Receipt, result.Conflict, ct);
        }
        if (cycle.Application is { Applied: { } applied } application)
        {
            try
            {
                await client.ApplyReceiptAsync(new ApplicationReceipt(
                    application.EventId, application.EventId, application.Position, applied, "applied"), ct);
                await store.FinishApplicationAsync(cycle, true, false, ct);
            }
            catch (IdentityClientException ex)
            {
                await store.FinishApplicationAsync(cycle, false, ex.StatusCode == 409, ct);
            }
        }
        return snapshotSucceeded;
    }

    private static async Task<(Receipt? Receipt, bool Conflict, int? RetryAfter)> SendSignalAsync(
        IProductIdentityClient client, Infrastructure.Identity.IdentitySignalWork work, CancellationToken ct)
    {
        try
        {
            return (await client.SignalAsync(new Signal(work.Id.ToString("D"), work.Subject, work.Type), ct), false, null);
        }
        catch (IdentityClientException ex)
        {
            return (null, ex.StatusCode == 409, ex.RetryAfterSeconds);
        }
    }

    private static async Task<(Receipt? Receipt, bool Conflict)> TerminateAsync(
        IProductIdentityClient client, Infrastructure.Identity.IdentityTerminationWork work, CancellationToken ct)
    {
        try
        {
            return (await client.TerminateAsync(new Binding(work.Subject, work.Sid), ct), false);
        }
        catch (IdentityClientException ex)
        {
            return (null, ex.StatusCode == 409);
        }
    }
}
