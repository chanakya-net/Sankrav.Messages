using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Identity;

public sealed record IdentityPartition(string Scope, string Issuer, string Product);

public static class IdentityRevocations
{
    public static Task RevokeSidAsync(
        MessageBridgeDbContext db, IdentityPartition partition, string sid,
        DateTimeOffset now, CancellationToken ct) =>
        RevokeAsync(db, partition, sid, "", now, ct);

    public static Task<bool> RevokePairAsync(
        MessageBridgeDbContext db, IdentityPartition partition, string sid, string subject,
        DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        return RevokeAsync(db, partition, sid, subject, now, ct);
    }

    private static async Task<bool> RevokeAsync(
        MessageBridgeDbContext db, IdentityPartition partition, string sid, string subject,
        DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(partition);
        var sessions = await db.Set<OperatorSession>()
            .Where(s => s.Account.Scope == partition.Scope && s.Issuer == partition.Issuer
                && s.Product == partition.Product && s.ProviderSid == sid && !s.Revoked).ToListAsync(ct);

        var table = db.Set<IdentitySessionTombstone>();
        var existing = await table.FindAsync([partition.Scope, partition.Issuer, partition.Product, sid, subject], ct);
        // A sid bound to a different active subject does not prove this pair. Preserve exact prior acknowledgements.
        if (subject.Length > 0 && existing == null && !sessions.Any(s => s.ProviderSubject == subject)
            && sessions.Any(s => s.Expires > now && s.ProviderExpires > now))
        {
            return false;
        }
        if (existing == null)
        {
            db.Add(new IdentitySessionTombstone
            {
                Scope = partition.Scope,
                Issuer = partition.Issuer,
                Product = partition.Product,
                Sid = sid,
                SubjectKey = subject,
                Revoked = now,
                RetainUntil = now.AddDays(37)
            });
        }
        foreach (var grant in await db.Set<IdentityActivation>().Where(a => a.Scope == partition.Scope && a.Issuer == partition.Issuer
            && a.Product == partition.Product && a.Sid == sid && (subject == "" || a.Subject == subject)
            && a.Ended == null).ToListAsync(ct))
        {
            grant.Ended = now;
        }
        foreach (var session in sessions.Where(s => subject.Length == 0 || s.ProviderSubject == subject))
        {
            session.Revoked = true;
            session.RevokedAt = now;
            session.RevocationReason = "provider_session_ended";
        }
        return true;
    }
}
