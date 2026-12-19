using System.Data;
using System.Diagnostics.Metrics;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Reporting;

public sealed class ReportJob(MessageBridgeDbContext db, CatalogSettings settings)
{
    private static readonly Meter Meter = new("MessageBridge.Governance");
    private static readonly Gauge<double> Lag = Meter.CreateGauge<double>("report.lag", "s");

    public async Task<int> RefreshAsync(bool rebuild, CancellationToken ct)
    {
        if (db.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("Report processing requires a clean context.");
        }
        db.ChangeTracker.Clear();
        var scope = settings.Scope;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({scope}, 31)) AS \"Value\"")
            .SingleAsync(ct))
        {
            if (rebuild)
            {
                throw new InvalidOperationException("Reporting is busy. Retry the rebuild after the current refresh finishes.");
            }
            return 0;
        }
        var now = await db.NowAsync();
        var marker = await db.Set<Checkpoint>().SingleOrDefaultAsync(x => x.Scope == scope, ct);
        if (marker == null)
        {
            marker = new Checkpoint { Scope = scope };
            db.Add(marker);
        }
        var changes = db.Set<ChangeNotice>().Where(c => c.Scope == scope);
        var batch = await changes.OrderBy(c => c.Id).Take(1000).ToListAsync(ct);
        var rows = db.Set<ReportRow>().Where(r => r.Scope == scope);
        var sources = db.Set<WhatsAppDispatch>().AsNoTracking()
            .Where(d => d.Scope == scope &&
            d.Governed && !d.Legacy && d.Policy == settings.Sender.Mode.ToString());
        var ids = rebuild ? await sources.Select(d => d.Id).ToArrayAsync(ct) : batch.Select(c => c.Dispatch).Distinct().ToArray();
        if (rebuild || ids.Length != 0)
        {
            marker.Generation++;
            await rows.Where(r => r.Until == null && (rebuild || ids.Contains(r.Dispatch)))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Until, marker.Generation).SetProperty(r => r.Retired, now), ct);
            foreach (var chunk in ids.Chunk(200))
            {
                await ProjectAsync(sources, chunk, marker.Generation, ct);
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                db.Attach(marker);
            }
            if (rebuild)
            {
                var expected = await sources.CountAsync(ct);
                var actual = await rows.CountAsync(r => r.Generation == marker.Generation && !r.Events, ct);
                if (expected != actual)
                {
                    throw new InvalidOperationException("Report ownership mismatch");
                }
                await changes.ExecuteDeleteAsync(ct);
            }
            else
            {
                var keys = batch.Select(c => c.Id).ToArray();
                await changes.Where(c => keys.Contains(c.Id)).ExecuteDeleteAsync(ct);
            }
        }
        await rows.Where(x => x.Retired < now.AddMinutes(-20)).ExecuteDeleteAsync(ct);
        marker.Oldest = await changes.MinAsync(c => (DateTimeOffset?)c.At, ct);
        marker.AsOf = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        Lag.Record((now - (marker.Oldest ?? now)).TotalSeconds);
        return batch.Count;
    }

    internal async Task ProjectAsync(IQueryable<WhatsAppDispatch> sources, Guid[] ids, long generation, CancellationToken ct)
    {
        var requests = await (from d in sources
                              join r in db.MessageProcessingRecords.AsNoTracking() on d.ProcessingId equals r.Id
                              where ids.Contains(d.Id) && d.ApplicationId == r.ApplicationId &&
                                  r.DispatchScope == settings.Scope && d.TenantId == r.TenantId
                              select new { d, r }).ToListAsync(ct);
        // Notices can include legacy or deleted dispatches. Only eligible sources must have a matching owner.
        if (requests.Count != ids.Length && requests.Count != await sources.CountAsync(d => ids.Contains(d.Id), ct))
        {
            throw new InvalidOperationException("Report ownership mismatch");
        }
        var attempts = await db.Set<WhatsAppAttempt>().AsNoTracking()
            .Where(a => ids.Contains(a.DispatchId))
            .OrderBy(a => a.Number).ToListAsync(ct);
        var facts = await db.Set<DeliveryItem>().AsNoTracking()
            .Where(i => i.Scope == settings.Scope && i.Match == "Matched" &&
            i.DispatchId != null && ids.Contains(i.DispatchId.Value)).ToListAsync(ct);
        var holds = await db.Set<Coverage>().AsNoTracking()
            .Where(h => ids.Contains(h.DispatchId)).ToListAsync(ct);
        var ledger = await db.Set<Posting>().AsNoTracking()
            .Where(p => p.DispatchId != null && ids.Contains(p.DispatchId.Value)).ToListAsync(ct);
        var links = await db.Set<DeliveryLink>().AsNoTracking()
            .Where(l => l.Scope == settings.Scope && ids.Contains(l.ParentId)).ToListAsync(ct);
        var conflicts = await db.Set<DeliveryView>().Where(v => ids.Contains(v.DispatchId) && v.Conflict)
            .Select(v => v.DispatchId).ToListAsync(ct);
        foreach (var pair in requests)
        {
            var id = pair.d.Id;
            var funnel = new Funnel(pair.d, pair.r, attempts.Where(a => a.DispatchId == id).ToList(),
                facts.Where(i => i.DispatchId == id).ToList(), holds.Where(h => h.DispatchId == id).ToList(),
                ledger.Where(p => p.DispatchId == id).ToList(), links.SingleOrDefault(l => l.ParentId == id), conflicts.Contains(id));
            db.AddRange(funnel.Rows(generation));
        }
    }
}
