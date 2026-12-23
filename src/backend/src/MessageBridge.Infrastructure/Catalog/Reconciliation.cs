using System.Text.Json;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MessageBridge.Infrastructure.Catalog;

public sealed partial class TemplateCatalog
{
    public async Task<Revision> ImportAsync(Draft draft, ProviderTemplate template, string actor)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(template);
        await using var tx = await LockAsync();
        Check(template.Language == draft.ProviderLocale && !string.IsNullOrWhiteSpace(template.Id));
        var existing = await Revisions.FirstOrDefaultAsync(x => x.Locale == draft.Locale &&
            (x.ProviderId == template.Id || x.ProviderName == template.Name));
        if (existing != null)
        {
            return existing;
        }
        Validate(await InspectAsync(draft, true, forSubmission: false), true);
        var revision = await NewAsync(draft, template.Name);
        db.Add(revision);
        Observe(revision, template, DateTimeOffset.UtcNow);
        Audit(revision, actor, "Imported");
        await CommitAsync(tx);
        return revision;
    }

    private void Observe(Revision r, ProviderTemplate observation, DateTimeOffset at)
    {
        if (r.Observed >= at || r.Stop != null)
        {
            return;
        }
        Check(observation.Id.Length > 0 && (r.ProviderId == null || r.ProviderId == observation.Id));
        r.ProviderId = observation.Id;
        r.Category = observation.Category;
        r.Reason = observation.Reason;
        var previous = r.Status;
        r.Status = observation.Category != r.Draft.Category ? "Reclassified" : observation.Status switch
        {
            "APPROVED" => ProviderSchema.Matches(r, observation) ? "Approved" : "Incompatible",
            "PENDING" => "Pending",
            "REJECTED" => "Rejected",
            "PAUSED" => "Paused",
            "DISABLED" => "Disabled",
            _ => "Unavailable"
        };
        r.Observed = at;
        r.NextSync = at.AddSeconds(30);
        r.Sample = null;
        if (previous != r.Status)
        {
            r.Changed = at;
            r.Version++;
            Audit(r, "provider", r.Status, previous);
        }
    }

    public async Task<bool> ProcessAsync(CatalogClient client, CancellationToken token, bool syncOnly = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        var now = DateTimeOffset.UtcNow;
        CatalogOperation operation;
        Revision r;
        bool create;
        await using (var tx = await LockAsync())
        {
            var due = await Operations.Where(o => !syncOnly || o.Kind == "Sync")
                .Where(o => o.State != "Done" && o.State != "Stopped" && o.Due <= now)
                .OrderBy(o => o.Due).FirstOrDefaultAsync(token);
            if (due == null)
            {
                return false;
            }
            r = await FindAsync(due.RevisionId);
            operation = due;
            // Consume permission to POST under the lock. An expired Running lease can only do a lookup.
            create = operation.Kind == "Create" && operation.State is "Queued" or "RateLimited";
            operation.State = r.Stop == null ? "Running" : "Stopped";
            operation.Claims++;
            operation.Due = now.AddMinutes(3);
            await CommitAsync(tx);
        }
        if (operation.State == "Stopped")
        {
            return true;
        }
        db.ChangeTracker.Clear();
        ProviderTemplate? result = null;
        string? rateLimit = null;
        string? refusal = null;
        var backoff = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(operation.Claims, 6))));
        try
        {
            result = await client.ExecuteAsync(r, create, token);
        }
        catch (CatalogError ex) when (create && ex.Status == 422)
        {
            refusal = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or CatalogError or TaskCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or System.Security.Cryptography.CryptographicException)
        {
            rateLimit = create && ex is CatalogError { Status: 429 } busy ? busy.Message : null;
            if (ex is CatalogError { Details: TimeSpan delay } && delay > backoff)
            {
                backoff = delay;
            }
        }
        await using var finish = await LockAsync();
        var current = await Operations.SingleAsync(x => x.Id == operation.Id, token);
        if (current.Claims != operation.Claims)
        {
            return true;
        }
        var target = await FindAsync(r.Id);
        if (target.Stop != null)
        {
            current.State = "Stopped";
        }
        else if (refusal != null)
        {
            Reject(target, current, refusal);
        }
        else if (result == null || (target.ProviderId != null && target.ProviderId != result.Id))
        {
            Defer(target, current, rateLimit, backoff);
        }
        else
        {
            Observe(target, result, now);
            current.State = "Done";
            current.Error = null;
        }
        await CommitAsync(finish);
        return true;
    }

    private static void Defer(Revision target, CatalogOperation current, string? rateLimit, TimeSpan backoff)
    {
        current.State = rateLimit != null ? "RateLimited" : "Uncertain";
        current.Error = rateLimit != null
            ? $"{rateLimit} Submission will retry automatically."
            : "Lookup required. Automatic refresh scheduled.";
        current.Due = DateTimeOffset.UtcNow.Add(backoff);
        target.NextSync = current.Due;
    }

    private void Reject(Revision target, CatalogOperation current, string refusal)
    {
        target.Status = "Rejected";
        target.Reason = refusal;
        target.Changed = DateTimeOffset.UtcNow;
        target.NextSync = null;
        target.Sample = null;
        target.Version++;
        current.State = "Done";
        current.Error = refusal;
        Audit(target, "provider", target.Status, refusal);
    }

    private async Task ScheduleRefreshAsync(DeliveryItem change, DateTimeOffset now)
    {
        var revisions = await Revisions.AsNoTracking().Where(r => r.ProviderId == change.ProviderId && r.Stop == null)
            .ToListAsync();
        var matches = revisions.Where(r => change.TemplateLocale == null || r.Draft.ProviderLocale == change.TemplateLocale)
            .ToArray();
        var revision = matches.Length == 1 ? matches[0] : null;
        if (revision != null)
        {
            try
            {
                var operation = await QueueLockedAsync(revision.Id, revision.Version, false, "system");
                if (operation.State == "Running" || operation.Kind != "Sync")
                {
                    // The active fetch may have taken its snapshot before this notification.
                    change.Due = now.AddSeconds(10);
                    return;
                }
            }
            catch (CatalogError e) when (e.Status == 409)
            {
                change.Due = now.AddMinutes(1);
                return;
            }
        }
        change.Match = revision == null ? "Quarantined" : "Scheduled";
    }

    internal async Task ScheduleAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddMinutes(-settings.SyncMinutes);
        var refresh = db.Set<DeliveryItem>().Where(i => i.Scope == settings.Scope && i.Match == "Refresh" && i.Due <= now);
        var changes = await refresh.OrderBy(i => i.Received).Select(i => i.Id).Take(25).ToListAsync();
        foreach (var change in changes)
        {
            await using var tx = await LockAsync();
            // Both hosts use the catalog lock. Recheck eligibility after waiting for the other host.
            var item = await refresh.SingleOrDefaultAsync(i => i.Id == change);
            if (item != null)
            {
                await ScheduleRefreshAsync(item, now);
                await CommitAsync(tx);
            }
        }
        var pending = Operations.Where(x => x.State != "Done" && x.State != "Stopped").Select(o => o.RevisionId);
        var due = await Revisions.Where(r => r.Stop == null && r.ProviderId != null && r.Status != "Submitting" &&
            r.Status != "Draft" && r.Observed <= cutoff &&
            r.NextSync <= now && !pending.Contains(r.Id)).OrderBy(r => r.Observed).AsNoTracking().Take(25).ToListAsync();
        foreach (var r in due)
        {
            await QueueAsync(r.Id, r.Version, false, "system");
        }
    }
}

public sealed class CatalogWorker(IServiceScopeFactory scopes, ILogger<CatalogWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var catalog = services.GetRequiredService<TemplateCatalog>();
                var db = services.GetRequiredService<MessageBridgeDbContext>();
                var client = services.GetRequiredService<CatalogClient>();
                await catalog.ActivateAsync();
                db.ChangeTracker.Clear();
                await catalog.ScheduleAsync();
                db.ChangeTracker.Clear();
                var config = services.GetRequiredService<CatalogSettings>();
                await db.Set<OperatorSession>().Where(s => s.Account.Scope == config.Scope &&
                    s.IdentityLinkId == null && (s.Expires < DateTimeOffset.UtcNow || s.Revoked)).ExecuteDeleteAsync(stoppingToken);
                var abandoned = DateTimeOffset.UtcNow.AddHours(-24);
                await catalog.Revisions.Where(r => r.Status == "Draft" && r.Sample != null && r.Changed < abandoned)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.Sample, (byte[]?)null)
                        .SetProperty(r => r.SampleType, (string?)null).SetProperty(r => r.Version, r => r.Version + 1), stoppingToken);
                for (var count = 0; count < 10 && await catalog.ProcessAsync(client, stoppingToken); count++)
                {
                    db.ChangeTracker.Clear();
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or DbUpdateException or CatalogError or TimeoutException
                                       or InvalidOperationException { InnerException: NpgsqlException or TimeoutException })
            {
                log.LogWarning("Catalog refresh interrupted ({FailureType}). Pending operations remain durable.", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
