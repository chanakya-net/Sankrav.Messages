using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed class TemplateRefreshWorker(IServiceScopeFactory scopes, ILogger<TemplateRefreshWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var catalog = scope.ServiceProvider.GetRequiredService<TemplateCatalog>();
                await catalog.ScheduleAsync();
                var client = scope.ServiceProvider.GetRequiredService<CatalogClient>();
                await catalog.ProcessAsync(client, stoppingToken, syncOnly: true);
            }
            catch (Exception e) when (e is Npgsql.NpgsqlException or DbUpdateException or CatalogError or TimeoutException
                or IOException or InvalidOperationException or HttpRequestException)
            {
                logger.LogWarning("Template refresh deferred.");
            }
        }
    }
}
