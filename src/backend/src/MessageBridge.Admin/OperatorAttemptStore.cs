using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.AspNetCore;

namespace MessageBridge.Admin;

internal sealed class OperatorAttemptStore(MessageBridgeDbContext db, CatalogSettings settings, TimeProvider clock,
    AssignedIdentity? assignment = null)
    : IIdentityAttemptStore
{
    internal DateTimeOffset? Started { get; set; }
    internal InvitationIntent? Invitation { get; set; }
    internal Guid? CompletedAttemptId { get; private set; }

    public async Task CreateAsync(string handleHash, string protectedAttempt, DateTimeOffset expires, CancellationToken ct)
    {
        db.Add(new IdentityAttempt
        {
            Scope = settings.Scope,
            HandleHash = handleHash,
            ProtectedPayload = protectedAttempt,
            Created = Started ?? clock.GetUtcNow(),
            InvitationId = Invitation?.Id,
            InvitationVersion = Invitation?.Version,
            Expires = expires,
            SessionGeneration = assignment?.RequireCurrent().Generation,
            Purpose = "login"
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> ClaimAsync(string handleHash, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, ct);
        var row = await FindAsync(handleHash, now, ct);
        if (row is not { Claimed: null, Completed: null, ProtectedPayload: { } value })
        {
            return null;
        }
        row.Claimed = now;
        row.ProtectedPayload = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return value;
    }

    public async Task<bool> StageAsync(string handleHash, string protectedEvidence, DateTimeOffset expires, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, ct);
        var now = clock.GetUtcNow();
        var row = await FindAsync(handleHash, now, ct);
        if (row is not { Claimed: not null, Completed: null, ProtectedPayload: null } || expires <= now || expires > row.Expires)
        {
            return false;
        }
        row.Expires = expires;
        row.ProtectedPayload = protectedEvidence;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<string?> TakeAsync(string handleHash, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, ct);
        var row = await FindAsync(handleHash, now, ct);
        if (row is not { Claimed: not null, Completed: null, ProtectedPayload: { } evidence })
        {
            return null;
        }
        row.Completed = now;
        row.ProtectedPayload = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        CompletedAttemptId = row.Id;
        return evidence;
    }

    public async Task CancelAsync(string handleHash, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, settings.Scope, ct);
        var now = clock.GetUtcNow();
        var row = await FindAsync(handleHash, now, ct);
        if (row != null)
        {
            row.Expires = now;
            row.ProtectedPayload = null;
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private Task<IdentityAttempt?> FindAsync(string handleHash, DateTimeOffset now, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var generation = assignment?.RequireCurrent().Generation;
        return db.Set<IdentityAttempt>().SingleOrDefaultAsync(a => a.Scope == settings.Scope && a.Purpose == "login"
            && a.SessionGeneration == generation && a.HandleHash == handleHash && a.Expires > now, ct);
    }
}
