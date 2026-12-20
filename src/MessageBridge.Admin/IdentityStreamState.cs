using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class IdentityStreamState
{
    internal static async Task<IdentityStream> GetAsync(
        MessageBridgeDbContext db, IdentityPartition partition, CancellationToken ct)
    {
        var state = await db.Set<IdentityStream>().SingleOrDefaultAsync(s => s.Scope == partition.Scope
            && s.Issuer == partition.Issuer && s.Product == partition.Product, ct);
        if (state != null)
        {
            return state;
        }
        state = new IdentityStream { Scope = partition.Scope, Issuer = partition.Issuer, Product = partition.Product };
        db.Add(state);
        return state;
    }

    internal static IQueryable<IdentityEventInbox> Events(MessageBridgeDbContext db, IdentityPartition partition) =>
        db.Set<IdentityEventInbox>().Where(e => e.Scope == partition.Scope
            && e.Issuer == partition.Issuer && e.Product == partition.Product);

    internal static IQueryable<IdentitySnapshotPosition> SnapshotPositions(MessageBridgeDbContext db, IdentityPartition partition) =>
        db.Set<IdentitySnapshotPosition>().Where(e => e.Scope == partition.Scope
            && e.Issuer == partition.Issuer && e.Product == partition.Product);

    internal static async Task AdvanceAsync(
        MessageBridgeDbContext db, IdentityPartition partition, IdentityStream state, DateTimeOffset now, CancellationToken ct)
    {
        var positions = await Events(db, partition).Where(e => e.Position > state.Position)
            .OrderBy(e => e.Position).Select(e => e.Position).Take(501).ToListAsync(ct);
        foreach (var position in positions)
        {
            if (position != state.Position + 1)
            {
                state.Uncertain = true;
                state.GapSince ??= now;
                return;
            }
            state.Position = position;
        }
        if (positions.Count == 501)
        {
            state.Uncertain = true;
            state.GapSince ??= now;
        }
        else if (!state.Quarantined && state.LastSnapshotAt != null && state.GapReason != "operator_reconcile" && positions.Count > 0)
        {
            state.Uncertain = false;
            state.GapSince = null;
            state.LastReconciled = now;
        }
    }

    internal static void Quarantine(IdentityStream state, string reason, DateTimeOffset now)
    {
        state.Uncertain = true;
        state.Quarantined = true;
        state.GapSince ??= now;
        state.GapReason ??= reason;
    }
}
