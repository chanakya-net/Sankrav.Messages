using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

public sealed record RepairDecision(string Current, string Proposed, string? Reason, int Revision,
    int Attempts, int Facts, bool CanRepair, string Explanation);

public static class DeliveryRepair
{
    public static async Task<RepairDecision> InspectAsync(MessageBridgeDbContext db, CatalogSettings settings, Guid id,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(settings);
        var dispatch = await db.Set<WhatsAppDispatch>().SingleAsync(d => d.Scope == settings.Scope && d.Id == id, token);
        var view = await db.Set<DeliveryView>().SingleOrDefaultAsync(v => v.DispatchId == id, token);
        var evidence = await LoadAsync(db, dispatch, token);
        var result = DeliveryProjection.Evaluate(evidence);
        var blocked = dispatch.Legacy || view == null || view.Conflict || result.Conflict || view.SourceVersion != dispatch.Version;
        var verified = evidence.Facts.Count > 0 || evidence.Attempts.Any(a => a.Result == "Accepted" && a.ProviderId != null);
        var different = view != null && (result.State != view.State || result.Reason != view.Reason);
        var repair = verified && different && !blocked;
        return new RepairDecision(view?.State ?? "Unverified", result.State, result.Reason, view?.Revision ?? 0,
            evidence.Attempts.Count, evidence.Facts.Count, repair, repair ? "Rebuild status from verified evidence."
                : blocked ? "Resolve conflicting, historical or pending evidence first."
                : !verified ? "No verified provider receipt or callback." : "Status matches recorded evidence.");
    }

    private static async Task<DeliveryProjection.Evidence> LoadAsync(MessageBridgeDbContext db, WhatsAppDispatch d, CancellationToken ct)
    {
        var facts = await db.Set<DeliveryItem>().Where(i => i.DispatchId == d.Id && i.Scope == d.Scope && i.Match == "Matched")
            .ToListAsync(ct);
        var attempts = await db.Set<WhatsAppAttempt>().Where(a => a.DispatchId == d.Id).ToListAsync(ct);
        var record = await db.MessageProcessingRecords.SingleAsync(r => r.Id == d.ProcessingId, ct);
        var linked = await (from link in db.Set<DeliveryLink>()
                            join child in db.Set<WhatsAppDispatch>() on link.Id.ToString() equals child.TransactionReference
                            where link.Scope == d.Scope && child.Scope == d.Scope && (link.ParentId == d.Id || child.Id == d.Id)
                                && db.Set<WhatsAppAttempt>().Any(a => a.DispatchId == child.Id)
                                && db.Set<DeliveryItem>().Any(i => i.DispatchId == link.ParentId && i.Match == "Matched" &&
                                    (i.Kind == "delivered" || i.Kind == "read"))
                            select link.Id).AnyAsync(ct);
        return new DeliveryProjection.Evidence(d, record, facts, attempts, linked);
    }

    public static async Task ApplyAsync(MessageBridgeDbContext db, CatalogSettings settings, Guid id, RepairDecision expected)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(expected);
        if (db.Database.CurrentTransaction == null && db.Database.IsRelational())
        {
            throw new InvalidOperationException("Repair requires an audit transaction.");
        }
        await DeliveryProjection.LockAsync(db, id);
        var current = await InspectAsync(db, settings, id);
        if (!current.CanRepair || current != expected)
        {
            throw new CatalogError(409, "Evidence changed. Preview again.");
        }
        var dispatch = await db.Set<WhatsAppDispatch>().SingleAsync(x => x.Id == id && x.Scope == settings.Scope);
        var evidence = await LoadAsync(db, dispatch, default);
        var view = await db.Set<DeliveryView>().SingleAsync(x => x.DispatchId == id);
        DeliveryProjection.Project(db, evidence, view, settings, DateTimeOffset.UtcNow);
    }
}
