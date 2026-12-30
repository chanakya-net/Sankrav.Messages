using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Admin;

// Everyone who asks shares one database check and its answer, so readiness never holds more than one connection of the pool.
internal sealed class Readiness(Func<CancellationToken, Task<bool>> check, TimeProvider clock, ILogger<Readiness>? log = null)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    // Shorter than the timeout of the probe in deploy/k3s/admin.yaml.
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private Check? _current;
    private long _ended;

    internal static void Register(IServiceCollection services) => services.AddSingleton(provider => new Readiness(async cancel =>
    {
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<MessageBridgeDbContext>().Database;
        return await database.CanConnectAsync(cancel) && !(await database.GetPendingMigrationsAsync(cancel)).Any();
    }, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<Readiness>>()));

    // Nobody waits longer than the limit, even if the database does not react to the end of the check. No other check starts until it
    // has really ended. A caller that gives up does not end it for the others.
    internal async Task<bool> IsReadyAsync(CancellationToken cancel)
    {
        var current = Current();
        try
        {
            return await current.Answer.WaitAsync(Limit, clock, cancel);
        }
        catch (TimeoutException)
        {
            Report(current, "no answer in time", null);
            return false;
        }
    }

    // One line per check, however many callers share it.
    private void Report(Check source, string reason, string? state)
    {
        if (source.FirstReport())
        {
            log?.LogWarning("Not ready: {Reason} (database state {DatabaseState}).", reason, state ?? "none");
        }
    }

    private Check Current()
    {
        lock (_gate)
        {
            if (_current == null || (_current.Answer.IsCompleted && clock.GetElapsedTime(_ended) >= Lifetime))
            {
                var next = new Check();
                next.Answer = Task.Run(() => RunAsync(next), CancellationToken.None);
                _current = next;
            }
            return _current;
        }
    }

    private async Task<bool> RunAsync(Check source)
    {
        using var limit = new CancellationTokenSource(Limit, clock);
        try
        {
            var ready = await check(limit.Token);
            if (!ready)
            {
                Report(source, "the database is unreachable or has pending migrations", null);
            }
            return ready;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            Report(source, e.GetType().Name, (e as PostgresException)?.SqlState);
            return false;
        }
        finally
        {
            _ended = clock.GetTimestamp();
        }
    }

    private sealed class Check
    {
        private int _reported;
        internal Task<bool> Answer { get; set; } = null!;
        internal bool FirstReport() => Interlocked.Exchange(ref _reported, 1) == 0;
    }
}
