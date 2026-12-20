using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.AspNetCore;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal sealed class IdentityInbox(
    MessageBridgeDbContext db, CatalogSettings settings, IConfiguration config, TimeProvider clock) : IIdentityInbox
{
    private IdentityPartition Partition => new(
        settings.Scope, config["OperatorIdentity:Issuer"] ?? "", config["OperatorIdentity:Product"] ?? "");

    public async Task<bool> CommitAsync(Delivery delivery, CancellationToken ct)
    {
        var partition = Partition;
        if (delivery.Iss != partition.Issuer || delivery.Aud != partition.Product || delivery.Events.Length is < 1 or > 100)
        {
            return false;
        }
        var facts = delivery.Events.Select(IdentityEventFacts.Parse).ToArray();
        if (facts.Any(e => e is null) || facts.Select(e => e!.Id).Distinct().Count() != facts.Length
            || facts.Select(e => e!.Position).Distinct().Count() != facts.Length)
        {
            return false;
        }
        var now = clock.GetUtcNow();
        await using var tx = await IdentityLock.BeginAsync(db, partition.Scope, ct);
        var state = await IdentityStreamState.GetAsync(db, partition, ct);
        var effects = new IdentityEventEffects(db, partition, now);
        var unseen = await UnseenAsync(partition, state, facts.Select(e => e!).ToArray(), ct);
        if (unseen == null)
        {
            IdentityStreamState.Quarantine(state, "conflicting_delivery", now);
            await effects.QuarantineAsync(ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return false;
        }
        foreach (var fact in unseen.OrderBy(e => e.Position))
        {
            await effects.ApplyAsync(fact, ct);
            db.Add(new IdentityEventInbox
            {
                Scope = partition.Scope,
                Issuer = partition.Issuer,
                Product = partition.Product,
                EventId = fact.Id,
                Position = fact.Position,
                Digest = fact.Digest,
                Received = now,
                Applied = now
            });
        }
        await db.SaveChangesAsync(ct);
        await IdentityStreamState.AdvanceAsync(db, partition, state, now, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<IdentityEventFacts[]?> UnseenAsync(
        IdentityPartition partition, IdentityStream state, IdentityEventFacts[] facts, CancellationToken ct)
    {
        var ids = facts.Select(f => f.Id).ToArray();
        var positions = facts.Select(f => f.Position).ToArray();
        var existing = await IdentityStreamState.Events(db, partition)
            .Where(e => ids.Contains(e.EventId) || positions.Contains(e.Position)).ToListAsync(ct);
        var snapshots = await IdentityStreamState.SnapshotPositions(db, partition)
            .Where(e => positions.Contains(e.Position)).ToListAsync(ct);
        var unseen = new List<IdentityEventFacts>();
        foreach (var fact in facts)
        {
            var matches = existing.Where(e => e.EventId == fact.Id || e.Position == fact.Position).ToArray();
            if (matches.Length > 0)
            {
                if (matches.Length != 1 || matches[0].EventId != fact.Id || matches[0].Position != fact.Position
                    || matches[0].Digest != fact.Digest)
                {
                    return null;
                }
                continue;
            }
            var snapshot = snapshots.SingleOrDefault(s => s.Position == fact.Position);
            if (fact.Position <= state.Position && fact.Position > state.AcknowledgedBaseline && snapshot == null)
            {
                return null;
            }
            unseen.Add(fact);
        }
        db.RemoveRange(snapshots.Where(s => unseen.Any(f => f.Position == s.Position)));
        return unseen.ToArray();
    }

    public async Task<bool> LogoutAsync(Logout logout, CancellationToken ct)
    {
        var partition = Partition;
        if (logout.Iss != partition.Issuer || logout.Aud != config["OperatorIdentity:ClientId"]
            || string.IsNullOrWhiteSpace(logout.Jti) || logout.Jti.Length > 128
            || (string.IsNullOrWhiteSpace(logout.Sid) && string.IsNullOrWhiteSpace(logout.Sub)))
        {
            return false;
        }
        var now = clock.GetUtcNow();
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(logout)));
        await using var tx = await IdentityLock.BeginAsync(db, partition.Scope, ct);
        var prior = await db.Set<IdentityLogoutInbox>().SingleOrDefaultAsync(l => l.Scope == partition.Scope
            && l.Issuer == partition.Issuer && l.ClientId == logout.Aud && l.Jti == logout.Jti, ct);
        if (prior != null)
        {
            return prior.Digest == digest;
        }
        if (!string.IsNullOrWhiteSpace(logout.Sid) && !string.IsNullOrWhiteSpace(logout.Sub))
        {
            if (!await IdentityRevocations.RevokePairAsync(db, partition, logout.Sid, logout.Sub, now, ct))
            {
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(logout.Sid))
        {
            await IdentityRevocations.RevokeSidAsync(db, partition, logout.Sid, now, ct);
        }
        else
        {
            await new IdentityEventEffects(db, partition, now)
                .SubjectLogoutAsync(logout.Sub!, DateTimeOffset.FromUnixTimeSeconds(logout.Iat), ct);
        }
        db.Add(new IdentityLogoutInbox
        {
            Scope = partition.Scope,
            Issuer = partition.Issuer,
            ClientId = logout.Aud,
            Jti = logout.Jti,
            Digest = digest,
            Received = now
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
