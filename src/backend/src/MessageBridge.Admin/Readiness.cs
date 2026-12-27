using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Admin;

// Everyone who asks shares one database check and its answer, so readiness never holds more than one connection of the pool.
internal sealed class Readiness(Func<CancellationToken, Task<bool>> check, TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    // Shorter than the timeout of the probe in deploy/k3s/admin.yaml.
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private Task<bool>? _current;
    private long _ended;

    internal static void Register(IServiceCollection services) => services.AddSingleton(provider => new Readiness(async cancel =>
    {
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<MessageBridgeDbContext>().Database;
        return await database.CanConnectAsync(cancel) && !(await database.GetPendingMigrationsAsync(cancel)).Any();
    }, provider.GetRequiredService<TimeProvider>()));

    // Nobody waits longer than the limit, even if the database does not react to the end of the check. No other check starts until it
    // has really ended. A caller that gives up does not end it for the others.
    internal async Task<bool> IsReadyAsync(CancellationToken cancel)
    {
        try
        {
            return await Current().WaitAsync(Limit, clock, cancel);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private Task<bool> Current()
    {
        lock (_gate)
        {
            if (_current == null || (_current.IsCompleted && clock.GetElapsedTime(_ended) >= Lifetime))
            {
                _current = Task.Run(RunAsync, CancellationToken.None);
            }
            return _current;
        }
    }

    private async Task<bool> RunAsync()
    {
        using var limit = new CancellationTokenSource(Limit, clock);
        try
        {
            return await check(limit.Token);
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _ended = clock.GetTimestamp();
        }
    }
}
