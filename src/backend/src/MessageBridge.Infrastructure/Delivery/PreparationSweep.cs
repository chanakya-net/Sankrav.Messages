using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed class PreparationSweep(IServiceScopeFactory services, CatalogSettings settings,
    ILogger<PreparationSweep> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or DbUpdateException or HttpRequestException or CatalogError
                or TimeoutException or TaskCanceledException)
            {
                log.LogWarning("Utility preparation cleanup incomplete. Retrying next interval.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task SweepAsync(CancellationToken token)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageBridgeDbContext>();
        var catalog = scope.ServiceProvider.GetRequiredService<TemplateCatalog>();
        var media = scope.ServiceProvider.GetRequiredService<MediaClient>();
        var dispatches = db.Set<WhatsAppDispatch>().Where(d => d.Scope == settings.Scope);
        await using (var tx = await catalog.LockAsync())
        {
            var now = await Governance.DispatchTime.NowAsync(db);
            var abandoned = await dispatches.Where(d => d.State == "Preparing" && d.PrepareUntil <= now)
                .OrderBy(d => d.PrepareUntil).Take(100).ToListAsync(token);
            foreach (var d in abandoned)
            {
                if ((settings.Rules.Enabled || d.CredentialVersion != null) && d.ExpiresAt > now &&
                    await db.Set<Governance.ReadyWork>().AnyAsync(w => w.DispatchId == d.Id, token) &&
                    !await db.Set<WhatsAppAttempt>().AnyAsync(a => a.DispatchId == d.Id, token))
                {
                    d.State = "Queued";
                    d.Version++;
                    continue;
                }
                d.State = "Blocked";
                d.Reason = "PreparationInterrupted";
                d.Version++;
                await db.MessageProcessingRecords.Where(r => r.Id == d.ProcessingId)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, ProcessingStatus.Abandoned)
                        .SetProperty(r => r.FailureReason, "PreparationInterrupted").SetProperty(r => r.ProcessedAt, now), token);
            }
            await catalog.CommitAsync(tx);
        }
        await CleanupAsync(db, media, dispatches, token);
    }

    private async Task CleanupAsync(MessageBridgeDbContext db, MediaClient media, IQueryable<WhatsAppDispatch> dispatches,
        CancellationToken token)
    {
        var uploads = db.Set<MediaPreparation>().Where(m => m.Sender == settings.Sender.PhoneNumberId &&
            dispatches.Any(d => d.Id == m.DispatchId &&
                (m.State == "Retired" || d.State == "Blocked" || d.State == "Rejected" || d.State == "Parked")));
        // Walk past failed deletes even when an entire page fails. Each receipt is attempted once per sweep.
        var pending = uploads.Where(m => m.MediaId != null && m.State != "Deleted");
        Guid? after = null;
        while (true)
        {
            var page = after.HasValue ? pending.Where(m => m.Id.CompareTo(after.Value) > 0) : pending;
            var unused = await page.OrderBy(m => m.Id).Take(100).ToListAsync(token);
            foreach (var item in unused)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await media.DeleteAsync(item.MediaId!, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is HttpRequestException or CatalogError or TimeoutException or OperationCanceledException)
                {
                    log.LogWarning("Media deletion failed for preparation {Preparation}. Retrying next interval.", item.Id);
                    continue;
                }
                if (!db.Database.IsRelational())
                {
                    item.State = item.State == "Retired" ? "Retired" : "Deleted";
                    item.MediaId = null;
                    await db.SaveChangesAsync(token);
                    continue;
                }
                await db.Set<MediaPreparation>().Where(m => m.Id == item.Id && m.MediaId == item.MediaId)
                    .ExecuteUpdateAsync(u => u.SetProperty(m => m.State, m => m.State == "Retired" ? "Retired" : "Deleted")
                        .SetProperty(m => m.MediaId, (string?)null), token);
            }
            if (unused.Count < 100)
            {
                return;
            }
            after = unused[^1].Id;
            db.ChangeTracker.Clear();
        }
    }
}
