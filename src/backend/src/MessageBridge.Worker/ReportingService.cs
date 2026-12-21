using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Worker;

internal sealed partial class ReportingService(IConfiguration config, ILogger<ReportingService> logger) : BackgroundService
{
    internal Func<NpgsqlDataSource, CatalogSettings, bool, CancellationToken, Task<int>> Refresh { get; init; } = RunAsync;

    internal static NpgsqlDataSource Pool(IConfiguration config)
    {
        var options = config.GetRequiredSection("Reporting:Database").Get<DatabaseOptions>()
            ?? throw new InvalidOperationException("Missing reporting database settings.");
        options.MaxPoolSize = 2;
        return NpgsqlDataSourceFactory.Create(options);
    }

    internal static async Task<int> RunAsync(NpgsqlDataSource pool, CatalogSettings settings, bool rebuild, CancellationToken ct)
    {
        await using var db = new MessageBridgeDbContext(new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(pool).Options);
        return await new ReportJob(db, settings).RefreshAsync(rebuild, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = CatalogSettings.Load(config);
        await using var pool = OpenPool();
        if (pool == null)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await Refresh(pool, settings, false, stoppingToken) == 1000)
                {
                    continue;
                }
            }
            catch (Exception e) when (e is NpgsqlException or DbUpdateException or TimeoutException or
                InvalidOperationException or System.Text.Json.JsonException)
            {
                Failed(logger);
            }
            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private NpgsqlDataSource? OpenPool()
    {
        try
        {
            return Pool(config);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Extensions.Options.OptionsValidationException)
        {
            InvalidPool(logger);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Reporting database configuration invalid. Reporting disabled until restart.")]
    private static partial void InvalidPool(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Report refresh failed. Retrying committed changes.")]
    private static partial void Failed(ILogger logger);
}
