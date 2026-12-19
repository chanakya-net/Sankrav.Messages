using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MessageBridge.Worker.Tests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MessageBridge.IntegrationTests")]

namespace MessageBridge.Worker;

internal static class Reconcile
{
    internal static string Summary(bool dryRun, int count, int? changes = null)
    {
        if (changes.HasValue)
        {
            var action = dryRun ? "Shadow comparison" : "Rebuilt";
            return $"{action}. Checked {count} dispatches, {changes} corrections.";
        }
        var outcome = dryRun ? "Dry run rolled back" : "Reconciliation batch committed";
        return $"{outcome}. Processed {count} callback and dispatch work items. No messages submitted.";
    }

    internal static TimeSpan TimeoutFor(IConfiguration config, bool rebuild)
    {
        var minutes = rebuild ? config.GetValue("Delivery:RebuildTimeoutMinutes", 30) : 1;
        return minutes is >= 1 and <= 1440 ? TimeSpan.FromMinutes(minutes)
            : throw new InvalidOperationException("Delivery:RebuildTimeoutMinutes must be between 1 and 1440.");
    }

    internal static async Task RunAsync(IConfiguration config, bool dryRun, Guid? dispatch = null, bool rebuild = false)
    {
        var settings = CatalogSettings.Load(config);
        await using var source = NpgsqlDataSourceFactory.Create(config.GetRequiredSection("Database").Get<DatabaseOptions>()!);
        await using var db = new MessageBridgeDbContext(new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(source).Options);
        using var timeout = new CancellationTokenSource(TimeoutFor(config, rebuild));
        if (rebuild)
        {
            var result = await DeliveryProjection.RebuildAsync(db, settings, dryRun, timeout.Token);
            Console.WriteLine(Summary(dryRun, result.Checked, result.Changes));
            return;
        }
        if (dispatch.HasValue)
        {
            var decision = await DeliveryRepair.InspectAsync(db, settings, dispatch.Value, timeout.Token);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(decision, System.Text.Json.JsonSerializerOptions.Web));
            return;
        }
        var count = await DeliveryProjection.RunAsync(db, settings, DateTimeOffset.UtcNow, timeout.Token, dryRun);
        Console.WriteLine(Summary(dryRun, count));
    }
}
