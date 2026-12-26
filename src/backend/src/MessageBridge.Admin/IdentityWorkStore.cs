using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal sealed record IdentityWorkCycle(
    IdentityPartition Partition, Guid Lease, long After, IdentitySignalWork? Signal, IdentityTerminationWork? Termination,
    IdentityEventInbox? Application, long KnownThrough, bool SnapshotDue);

internal sealed partial class IdentityWorkStore(MessageBridgeDbContext db, CatalogSettings settings, IConfiguration config,
    TimeProvider clock, IIdentityAssignment? assignment = null)
{
    private IdentityPartition Partition => new(
        settings.Scope, config["OperatorIdentity:Issuer"] ?? "", config["OperatorIdentity:Product"] ?? "");

    internal async Task<IdentityWorkCycle?> ClaimAsync(CancellationToken ct)
    {
        var part = Partition;
        if (part.Issuer.Length == 0 || part.Product.Length == 0)
        {
            return null;
        }
        var now = clock.GetUtcNow();
        await using var tx = await IdentityLock.BeginAsync(db, part.Scope, ct);
        db.ChangeTracker.Clear();
        var state = await IdentityStreamState.GetAsync(db, part, ct);
        if (state.Lease != null && state.LeaseUntil > now)
        {
            return null;
        }
        var lease = Guid.NewGuid();
        state.Lease = lease;
        state.LeaseUntil = now.AddSeconds(90);
        var signal = state.Uncertain || state.Quarantined ? null : await ClaimSignalAsync(part, state, now, ct);
        var termination = await db.Set<IdentityTerminationWork>().Where(w => w.Scope == part.Scope
                && w.Issuer == part.Issuer && w.Product == part.Product && w.State == "pending"
                && w.Due <= now && (w.LeaseUntil == null || w.LeaseUntil <= now))
            .OrderBy(w => w.Due).ThenBy(w => w.Id).FirstOrDefaultAsync(ct);
        if (termination != null)
        {
            termination.Lease = lease;
            termination.LeaseUntil = state.LeaseUntil;
        }
        var application = await ClaimApplicationAsync(part, state, now, ct);
        var interval = TimeSpan.FromSeconds(55 + Math.Abs((long)StringComparer.Ordinal.GetHashCode(part.Product)) % 11);
        var snapshotDue = !state.Quarantined
            && (state.Uncertain || state.LastSnapshotAt == null || state.LastSnapshotAt <= now - interval);
        var knownThrough = snapshotDue
            ? await IdentityStreamState.Events(db, part).Select(e => (long?)e.Position).MaxAsync(ct) ?? state.Position
            : state.Position;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(part, lease, state.Position, signal, termination, application, knownThrough, snapshotDue);
    }

    private async Task<IdentityEventInbox?> ClaimApplicationAsync(
        IdentityPartition part, IdentityStream state, DateTimeOffset now, CancellationToken ct)
    {
        if (!config.GetValue<bool>("OperatorIdentity:ReportApplication"))
        {
            return null;
        }
        var application = await IdentityStreamState.Events(db, part).Where(e => e.Applied != null
                && e.ApplicationState == "pending" && (e.ApplicationDue == null || e.ApplicationDue <= now)
                && (e.ApplicationLeaseUntil == null || e.ApplicationLeaseUntil <= now))
            .OrderBy(e => e.Position).FirstOrDefaultAsync(ct);
        if (application != null)
        {
            application.ApplicationLease = state.Lease;
            application.ApplicationLeaseUntil = state.LeaseUntil;
        }
        return application;
    }

    private async Task<IdentitySignalWork?> ClaimSignalAsync(
        IdentityPartition part, IdentityStream state, DateTimeOffset now, CancellationToken ct)
    {
        var signal = await db.Set<IdentitySignalWork>().Where(w => w.Scope == part.Scope
                && w.Issuer == part.Issuer && w.Product == part.Product && w.State == "pending"
                && w.Due <= now && (w.LeaseUntil == null || w.LeaseUntil <= now)
                && !db.Set<IdentityProductSubject>().Any(s => s.Scope == part.Scope && s.Issuer == part.Issuer
                    && s.Product == part.Product && s.Subject == w.Subject && s.State != "active"))
            .OrderBy(w => w.Due).ThenBy(w => w.Id).FirstOrDefaultAsync(ct);
        if (signal == null)
        {
            return null;
        }
        if (!await LinkCurrentAsync(signal, ct))
        {
            signal.State = "quarantined";
            return null;
        }
        signal.Lease = state.Lease;
        signal.LeaseUntil = state.LeaseUntil;
        return signal;
    }

    internal async Task ApplySnapshotAsync(IdentityWorkCycle cycle, Snapshot snapshot, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await IdentityLock.BeginAsync(db, cycle.Partition.Scope, ct);
        db.ChangeTracker.Clear();
        var state = await LockedStreamAsync(cycle, now, ct);
        if (state == null || state.Quarantined)
        {
            return;
        }
        var effects = new IdentityEventEffects(db, cycle.Partition, now);
        var expected = state.Position;
        foreach (var item in snapshot.Items.Where(item => item.Position > state.Position))
        {
            if (item.Position != expected + 1)
            {
                IdentityStreamState.Quarantine(state, "snapshot_gap", now);
                await effects.QuarantineAsync(ct);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return;
            }
            expected = item.Position;
        }
        await effects.PreloadSnapshotAsync(snapshot.Items, ct);
        state.LastSnapshotAt = now;
        var positions = snapshot.Items.Select(i => i.Position).ToArray();
        var delivered = await IdentityStreamState.Events(db, cycle.Partition).Where(e => positions.Contains(e.Position))
            .Select(e => e.Position).ToHashSetAsync(ct);
        foreach (var item in snapshot.Items)
        {
            if (item.Position <= state.Position)
            {
                continue;
            }
            await effects.ApplySnapshotAsync(item, ct);
            state.Position = item.Position;
            if (!delivered.Contains(item.Position))
            {
                db.Add(new IdentitySnapshotPosition
                {
                    Scope = cycle.Partition.Scope,
                    Issuer = cycle.Partition.Issuer,
                    Product = cycle.Partition.Product,
                    Position = item.Position,
                    Reconciled = now
                });
            }
        }
        await FinishSnapshotAsync(cycle, state, snapshot, now, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task FinishSnapshotAsync(
        IdentityWorkCycle cycle, IdentityStream state, Snapshot snapshot, DateTimeOffset now, CancellationToken ct)
    {
        var part = cycle.Partition;
        await IdentityStreamState.AdvanceAsync(db, part, state, now, ct);
        var next = await IdentityStreamState.Events(db, part).Where(e => e.Position > state.Position)
            .Select(e => (long?)e.Position).MinAsync(ct);
        if (snapshot.NextKey.HasValue || next == state.Position + 1)
        {
            state.Uncertain = true;
        }
        else if (next.HasValue && next <= cycle.KnownThrough)
        {
            IdentityStreamState.Quarantine(state, "snapshot_history_missing", now);
            await new IdentityEventEffects(db, part, now).QuarantineAsync(ct);
        }
        else if (next.HasValue)
        {
            state.Uncertain = true;
            state.GapSince ??= now;
        }
        else
        {
            state.Uncertain = false;
            state.GapSince = null;
            state.GapReason = null;
            state.LastReconciled = now;
        }
    }

    internal async Task<bool> CanSendSignalAsync(IdentityWorkCycle cycle, CancellationToken ct)
    {
        if (cycle.Signal == null)
        {
            return false;
        }
        await using var tx = await IdentityLock.BeginAsync(db, cycle.Partition.Scope, ct);
        db.ChangeTracker.Clear();
        var state = await LockedStreamAsync(cycle, clock.GetUtcNow(), ct);
        return state is { Uncertain: false, Quarantined: false } && await LinkCurrentAsync(cycle.Signal, ct)
            && !await db.Set<IdentityProductSubject>().AnyAsync(s => s.Scope == cycle.Partition.Scope
                && s.Issuer == cycle.Partition.Issuer && s.Product == cycle.Partition.Product
                && s.Subject == cycle.Signal.Subject && s.State != "active", ct);
    }

    internal async Task FinishSignalAsync(
        IdentityWorkCycle cycle, Receipt? receipt, bool conflict, CancellationToken ct, int? retryAfter = null)
    {
        if (cycle.Signal == null)
        {
            return;
        }
        var now = clock.GetUtcNow();
        await using var tx = await IdentityLock.BeginAsync(db, cycle.Partition.Scope, ct);
        db.ChangeTracker.Clear();
        var state = await LockedStreamAsync(cycle, now, ct);
        if (state == null)
        {
            return;
        }
        var work = await db.Set<IdentitySignalWork>().SingleOrDefaultAsync(w => w.Id == cycle.Signal.Id && w.Lease == cycle.Lease, ct);
        if (work == null)
        {
            return;
        }
        work.Lease = null;
        work.LeaseUntil = null;
        work.Attempts++;
        if (receipt is { Committed: true } && receipt.Id == work.Id.ToString("D"))
        {
            work.State = "committed";
            work.Committed = now;
            await ApplySignalReceiptAsync(work, now, ct);
        }
        else if (conflict || receipt != null)
        {
            work.State = "quarantined";
        }
        else if (work.Attempts >= 12)
        {
            work.State = "parked";
        }
        else
        {
            var minimum = now.AddSeconds(Math.Clamp(retryAfter ?? 0, 0, 3600));
            var backoff = RetryAt(now, work.Attempts);
            work.Due = (minimum > backoff ? minimum : backoff).AddMilliseconds(Random.Shared.Next(250));
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task ApplySignalReceiptAsync(IdentitySignalWork work, DateTimeOffset now, CancellationToken ct)
    {
        if (await ApplyActivationAsync(work, now, ct) || !await OperatorLinkCurrentAsync(work, ct))
        {
            return;
        }
        var link = await db.Set<OperatorIdentityLink>().SingleAsync(l => l.Id == work.LinkId, ct);
        if (work.Type == "LinkEstablished")
        {
            link.LinkedAt = now;
            if (!await db.Set<IdentitySignalWork>().AnyAsync(w => w.LinkId == link.Id && w.Generation == link.Generation
                && w.Type == "ProtectedBusinessHistoryEstablished", ct))
            {
                db.Add(new IdentitySignalWork
                {
                    Scope = link.Scope,
                    Issuer = link.Issuer,
                    Product = link.Product,
                    Subject = link.Subject,
                    LinkId = link.Id,
                    Generation = link.Generation,
                    Type = "ProtectedBusinessHistoryEstablished",
                    Created = now,
                    Due = now
                });
            }
        }
        else if (work.Type == "ProtectedBusinessHistoryEstablished" && link.LinkedAt != null)
        {
            link.ProtectedAt = now;
            link.State = "active";
        }
    }

    internal async Task FinishTerminationAsync(IdentityWorkCycle cycle, Receipt? receipt, bool conflict, CancellationToken ct)
    {
        if (cycle.Termination == null)
        {
            return;
        }
        var now = clock.GetUtcNow();
        await using var tx = await IdentityLock.BeginAsync(db, cycle.Partition.Scope, ct);
        db.ChangeTracker.Clear();
        if (await LockedStreamAsync(cycle, now, ct) == null)
        {
            return;
        }
        var work = await db.Set<IdentityTerminationWork>().SingleOrDefaultAsync(w =>
            w.Id == cycle.Termination.Id && w.Lease == cycle.Lease, ct);
        if (work == null)
        {
            return;
        }
        work.Lease = null;
        work.LeaseUntil = null;
        work.Attempts++;
        if (receipt is { Committed: true } && receipt.Id == work.Sid)
        {
            work.State = "committed";
            work.Committed = now;
        }
        else if (conflict || receipt != null)
        {
            work.State = "quarantined";
        }
        else
        {
            work.Due = RetryAt(now, work.Attempts);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal async Task FinishApplicationAsync(IdentityWorkCycle cycle, bool success, bool conflict, CancellationToken ct)
    {
        if (cycle.Application == null)
        {
            return;
        }
        var now = clock.GetUtcNow();
        await using var tx = await IdentityLock.BeginAsync(db, cycle.Partition.Scope, ct);
        db.ChangeTracker.Clear();
        if (await LockedStreamAsync(cycle, now, ct) == null)
        {
            return;
        }
        var item = await IdentityStreamState.Events(db, cycle.Partition).SingleOrDefaultAsync(e =>
            e.EventId == cycle.Application.EventId && e.ApplicationLease == cycle.Lease, ct);
        if (item == null)
        {
            return;
        }
        item.ApplicationLease = null;
        item.ApplicationLeaseUntil = null;
        item.ApplicationAttempts++;
        if (success)
        {
            item.ApplicationState = "reported";
            item.ReportedAt = now;
        }
        else if (conflict && item.ApplicationAttempts >= 10)
        {
            item.ApplicationState = "quarantined";
        }
        else
        {
            item.ApplicationDue = RetryAt(now, item.ApplicationAttempts);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal async Task ReleaseAsync(IdentityWorkCycle cycle, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, cycle.Partition.Scope, ct);
        db.ChangeTracker.Clear();
        var state = await IdentityStreamState.GetAsync(db, cycle.Partition, ct);
        if (state.Lease == cycle.Lease)
        {
            state.Lease = null;
            state.LeaseUntil = null;
            foreach (var signal in await db.Set<IdentitySignalWork>().Where(w => w.Scope == cycle.Partition.Scope
                         && w.Lease == cycle.Lease).ToListAsync(ct))
            {
                signal.Lease = null;
                signal.LeaseUntil = null;
            }
            foreach (var work in await db.Set<IdentityTerminationWork>().Where(w => w.Scope == cycle.Partition.Scope
                         && w.Lease == cycle.Lease).ToListAsync(ct))
            {
                work.Lease = null;
                work.LeaseUntil = null;
            }
            foreach (var receipt in await IdentityStreamState.Events(db, cycle.Partition)
                         .Where(e => e.ApplicationLease == cycle.Lease).ToListAsync(ct))
            {
                receipt.ApplicationLease = null;
                receipt.ApplicationLeaseUntil = null;
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
    }

    internal async Task ExpireAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, ct);
        db.ChangeTracker.Clear();
        await new InvitationService(db, settings, config, clock).ExpireAsync(now, ct);
        var timeout = now.AddMinutes(-Math.Clamp(config.GetValue("Admin:IdleMinutes", 30), 1, 240));
        foreach (var session in await db.Set<OperatorSession>().Where(s => s.Account.Scope == settings.Scope
                     && s.IdentityLinkId != null && !s.Revoked && (s.Expires <= now || s.ProviderExpires <= now || s.LastSeen <= timeout))
                     .OrderBy(s => s.Expires).ThenBy(s => s.Id).Take(500).ToListAsync(ct))
        {
            session.Revoked = true;
            session.RevokedAt = now;
            session.RevocationReason = "local_expired";
        }
        db.RemoveRange(await db.Set<IdentityAttempt>().Where(a => a.Scope == settings.Scope && a.Expires <= now)
            .OrderBy(a => a.Expires).ThenBy(a => a.Id).Take(500).ToListAsync(ct));
        db.RemoveRange(await db.Set<IdentityProof>().Where(p => p.Scope == settings.Scope && p.Expires <= now)
            .OrderBy(a => a.Expires).ThenBy(a => a.Id).Take(500).ToListAsync(ct));
        db.RemoveRange(await db.Set<IdentitySessionTombstone>().Where(t => t.Scope == settings.Scope && t.RetainUntil <= now)
            .OrderBy(t => t.RetainUntil).ThenBy(t => t.Sid).Take(500).ToListAsync(ct));
        await ExpireActivationsAsync(now, ct);
        var cutoff = now.AddDays(-37);
        db.RemoveRange(await db.Set<IdentityLogoutInbox>().Where(l => l.Scope == settings.Scope && l.Received <= cutoff)
            .OrderBy(l => l.Received).ThenBy(l => l.Jti).Take(500).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<IdentityStream?> LockedStreamAsync(IdentityWorkCycle cycle, DateTimeOffset now, CancellationToken ct)
    {
        var state = await IdentityStreamState.GetAsync(db, cycle.Partition, ct);
        return state.Lease == cycle.Lease && state.LeaseUntil > now ? state : null;
    }

    private async Task<bool> LinkCurrentAsync(IdentitySignalWork work, CancellationToken ct) =>
        await OperatorLinkCurrentAsync(work, ct) || await ActivationLinkAsync(work, clock.GetUtcNow(), ct) != null;

    private Task<bool> OperatorLinkCurrentAsync(IdentitySignalWork work, CancellationToken ct) =>
        db.Set<OperatorIdentityLink>().AnyAsync(l => l.Id == work.LinkId && l.Generation == work.Generation
            && l.State == "provisioning" && l.Scope == work.Scope && l.Issuer == work.Issuer
            && l.Product == work.Product && l.Subject == work.Subject
            && db.Set<OperatorAccount>().Any(a => a.Id == l.AccountId && a.Scope == work.Scope
                && (a.Enabled && a.Role == "Admin" || a.Role == "TemplateManager") && a.Generation == work.Generation), ct);

    private static DateTimeOffset RetryAt(DateTimeOffset now, int attempts) =>
        now.AddSeconds(Math.Min(600, Math.Pow(2, Math.Min(attempts, 10))));
}
