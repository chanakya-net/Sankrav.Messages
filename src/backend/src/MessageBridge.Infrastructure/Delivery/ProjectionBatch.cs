using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed class ProjectionBatch(MessageBridgeDbContext db, CatalogSettings settings, DateTimeOffset now, CancellationToken ct)
{
    private readonly string _scope = settings.Scope;
    private readonly List<(Guid Parent, Guid Child)> _pairs = [];
    private readonly List<DeliveryItem> _bindings = [];
    private readonly List<WhatsAppAttempt> _attempts = [];
    private bool _balances;

    private async Task LockBudgetsAsync(IQueryable<WhatsAppDispatch> set, Guid[] ids)
    {
        _balances = await new Governance.Accounts(db, settings).ActiveAsync();
        if (_balances)
        {
            var apps = await set.Where(d => d.Scope == _scope && ids.Contains(d.Id)).Select(d => d.ApplicationId)
                .Distinct().OrderBy(app => app).ToArrayAsync(ct);
            foreach (var app in apps)
            {
                await new Governance.Accounts(db, settings).LockBudgetAsync(app);
            }
        }
    }

    internal async Task<int> ApplyAsync(List<DeliveryItem> pending, Guid[]? rebuild = null)
    {
        var ids = await TargetsAsync(pending, rebuild);
        if (ids.Length == 0 && pending.Count == 0)
        {
            return 0;
        }
        var set = db.Set<WhatsAppDispatch>();
        await LockBudgetsAsync(set, ids);
        var rows = db.Database.IsRelational()
            ? await set.FromSql($"""
                SELECT * FROM whatsapp_dispatch WHERE "Scope" = {_scope} AND "Id" = ANY({ids})
                ORDER BY "Id" FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct)
            : await set.Where(d => ids.Contains(d.Id) && d.Scope == _scope).ToListAsync(ct);
        // A partial pair cannot establish or clear a linked conflict. Defer both sides together.
        var acquired = rows.Select(d => d.Id).ToHashSet();
        foreach (var (parent, child) in _pairs)
        {
            if (!acquired.Contains(parent) || !acquired.Contains(child))
            {
                acquired.Remove(parent);
                acquired.Remove(child);
            }
        }
        rows.RemoveAll(d => !acquired.Contains(d.Id));
        var locked = rows.Select(d => d.Id).ToArray();
        var facts = await db.Set<DeliveryItem>().Where(i => i.Scope == _scope && i.Match == "Matched" &&
            i.DispatchId != null && locked.Contains(i.DispatchId.Value)).ToListAsync(ct);
        _bindings.AddRange(facts.Where(i => i.Match == "Matched"));
        var attempts = await db.Set<WhatsAppAttempt>().Where(a => locked.Contains(a.DispatchId)).ToListAsync(ct);
        _attempts.RemoveAll(a => locked.Contains(a.DispatchId));
        _attempts.AddRange(attempts);
        foreach (var item in pending.OrderByDescending(i => i.Reference.HasValue))
        {
            Match(item, locked, facts);
        }
        var views = await ViewsAsync(locked);
        var records = rows.Select(d => d.ProcessingId).ToArray();
        var processing = await db.MessageProcessingRecords.Where(r => records.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var conflicts = Linked(facts, attempts);
        foreach (var d in rows)
        {
            var evidence = new DeliveryProjection.Evidence(d, processing[d.ProcessingId], facts.Where(i => i.DispatchId == d.Id).ToList(),
                attempts.Where(a => a.DispatchId == d.Id).ToList(), conflicts.Contains(d.Id));
            if (_balances)
            {
                await new Governance.Accounts(db, settings).ApplyAsync(evidence);
            }
            DeliveryProjection.Project(db, evidence, views.GetValueOrDefault(d.Id), settings, now);
        }
        return rows.Count;
    }

    private async Task<Dictionary<Guid, DeliveryView>> ViewsAsync(Guid[] locked)
    {
        var views = await db.Set<DeliveryView>().Where(v => locked.Contains(v.DispatchId)).ToDictionaryAsync(v => v.DispatchId, ct);
        var missing = locked.Except(views.Keys).ToArray();
        if (missing.Length > 0)
        {
            var versions = await db.Set<DeliveryEvent>().Where(e => missing.Contains(e.DispatchId))
                .GroupBy(e => e.DispatchId).Select(g => new { Id = g.Key, Last = g.Max(e => e.Version) }).ToListAsync(ct);
            foreach (var version in versions)
            {
                var restored = new DeliveryView { DispatchId = version.Id, Version = version.Last, State = "" };
                db.Add(restored);
                views.Add(version.Id, restored);
            }
        }
        return views;
    }

    private async Task<Guid[]> TargetsAsync(List<DeliveryItem> pending, Guid[]? rebuild)
    {
        var set = db.Set<WhatsAppDispatch>();
        var dirty = set.Where(d => d.Scope == _scope && d.ProjectionDue);
        if (!db.Database.IsRelational())
        {
            dirty = set.Where(d => d.Scope == _scope && !db.Set<DeliveryView>()
                .Any(v => v.DispatchId == d.Id && v.SourceVersion == d.Version));
        }
        var ids = rebuild?.ToList() ?? await dirty.OrderBy(x => x.Id).Select(x => x.Id).Take(100).ToListAsync(ct);
        if (pending.Count != 0)
        {
            var providers = pending.Select(i => i.ProviderId).ToArray();
            var refs = pending.Where(i => i.Reference.HasValue).Select(i => i.Reference!.Value).ToArray();
            _bindings.AddRange(await db.Set<DeliveryItem>().Where(i => i.Scope == _scope && i.Match == "Matched" &&
                providers.Contains(i.ProviderId)).ToListAsync(ct));
            _attempts.AddRange(await db.Set<WhatsAppAttempt>().AsNoTracking().Where(a => a.SenderId == settings.Sender.PhoneNumberId &&
                ((a.ProviderId != null && providers.Contains(a.ProviderId)) || refs.Contains(a.CallbackReference))).ToListAsync(ct));
            ids.AddRange(_attempts.Select(a => a.DispatchId));
            ids.AddRange(_bindings.Select(i => i.DispatchId!.Value));
        }
        if (ids.Count == 0)
        {
            return [];
        }
        var pairs = await (from link in db.Set<DeliveryLink>()
                           join child in set on link.Id.ToString() equals child.TransactionReference
                           where link.Scope == _scope && child.Scope == _scope && (ids.Contains(link.ParentId) || ids.Contains(child.Id))
                           select new { link.ParentId, child.Id }).ToListAsync(ct);
        _pairs.AddRange(pairs.Select(x => (x.ParentId, x.Id)));
        ids.AddRange(pairs.SelectMany(x => new[] { x.ParentId, x.Id }));
        return ids.Distinct().ToArray();
    }

    private HashSet<Guid> Linked(List<DeliveryItem> facts, List<WhatsAppAttempt> attempts)
    {
        var delivered = facts.Where(i => i.Kind is "delivered" or "read").Select(i => i.DispatchId!.Value).ToHashSet();
        var conflicts = new HashSet<Guid>();
        foreach (var (parent, child) in _pairs)
        {
            if (delivered.Contains(parent) && attempts.Any(a => a.DispatchId == child))
            {
                conflicts.Add(child);
                conflicts.Add(parent);
            }
        }
        return conflicts;
    }

    private void Match(DeliveryItem item, Guid[] locked, List<DeliveryItem> facts)
    {
        var binding = _bindings.FirstOrDefault(i => i.Sender == item.Sender && i.ProviderId == item.ProviderId);
        var candidates = _attempts.Where(a => a.SenderId == item.Sender && (a.ProviderId == item.ProviderId ||
            a.CallbackReference == item.Reference || (a.DispatchId == binding?.DispatchId && a.Number == binding.Attempt))).ToArray();
        var attempt = candidates.FirstOrDefault();
        if (attempt == null || !locked.Contains(attempt.DispatchId))
        {
            item.Due = now.AddSeconds(10);
            item.Alerted |= now >= item.Received.AddMinutes(15);
            return;
        }
        if (candidates.Length != 1 || item.Sender != settings.Sender.PhoneNumberId ||
            (item.Reference.HasValue && attempt.CallbackReference != item.Reference) ||
            (attempt.ProviderId != null && attempt.ProviderId != item.ProviderId) ||
            _bindings.Any(i => i.Sender == item.Sender &&
                ((i.ProviderId == item.ProviderId && (i.DispatchId != attempt.DispatchId || i.Attempt != attempt.Number)) ||
                (i.DispatchId == attempt.DispatchId && i.Attempt == attempt.Number && i.ProviderId != item.ProviderId))))
        {
            item.Match = "Quarantined";
            return;
        }
        item.DispatchId = attempt.DispatchId;
        item.Attempt = attempt.Number;
        item.Match = "Matched";
        _bindings.Add(item);
        facts.Add(item);
    }
}
