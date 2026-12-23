using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin;

internal sealed class IdentityEventEffects(MessageBridgeDbContext db, IdentityPartition partition, DateTimeOffset now)
{
    private bool _preloaded;

    internal async Task PreloadSnapshotAsync(Sankrav.Identity.Contracts.Change[] items, CancellationToken ct)
    {
        var subjects = items.Select(i => i.Sub).Distinct(StringComparer.Ordinal).ToArray();
        var sids = items.Where(i => i.RevokedSid != null).Select(i => i.RevokedSid!).Distinct(StringComparer.Ordinal).ToArray();
        await db.Set<IdentityProductSubject>().Where(s => s.Scope == partition.Scope && s.Issuer == partition.Issuer
            && s.Product == partition.Product && subjects.Contains(s.Subject)).LoadAsync(ct);
        await db.Set<OperatorSession>().Include(s => s.Account).Where(s => s.Account.Scope == partition.Scope
            && s.Issuer == partition.Issuer && s.Product == partition.Product && !s.Revoked
            && (subjects.Contains(s.ProviderSubject!) || sids.Contains(s.ProviderSid!))).LoadAsync(ct);
        await db.Set<IdentitySessionTombstone>().Where(t => t.Scope == partition.Scope && t.Issuer == partition.Issuer
            && t.Product == partition.Product && sids.Contains(t.Sid)).LoadAsync(ct);
        _preloaded = true;
    }
    internal async Task ApplyAsync(IdentityEventFacts facts, CancellationToken ct)
    {
        if (facts.Type == "SessionRevoked")
        {
            await IdentityRevocations.RevokeSidAsync(db, partition, facts.Reference!, now, ct);
            return;
        }
        if (facts.Type == "DeletionReviewRequested")
        {
            await RecordReviewAsync(facts, ct);
            return;
        }
        var subject = await SubjectAsync(facts.Subject, ct);
        if (facts.Type is "ContactChanged" or "VerificationWithdrawn")
        {
            await UpdateContactAsync(subject, facts.Version, ct);
        }
        else if (facts.Type == "ProfileChanged")
        {
            subject.ProfileVersion = Math.Max(subject.ProfileVersion, facts.Version);
        }
        else
        {
            await UpdateRevisionAsync(subject, facts.Version, facts.Type, ct);
        }
    }

    internal async Task ApplySnapshotAsync(Sankrav.Identity.Contracts.Change change, CancellationToken ct)
    {
        var subject = await SubjectAsync(change.Sub, ct);
        await UpdateRevisionAsync(subject, change.Revision, change.Active ? "SnapshotActive" : "SnapshotInactive", ct);
        await UpdateContactAsync(subject, change.ContactVersion, ct);
        if (change.RevokedSid != null)
        {
            if (_preloaded)
            {
                RevokeLoadedSid(change.RevokedSid);
            }
            else
            {
                await IdentityRevocations.RevokeSidAsync(db, partition, change.RevokedSid, now, ct);
            }
        }
    }

    internal async Task SubjectLogoutAsync(string subjectId, DateTimeOffset issued, CancellationToken ct)
    {
        var subject = await SubjectAsync(subjectId, ct);
        if (subject.LogoutFloor is null || subject.LogoutFloor < issued)
        {
            subject.LogoutFloor = issued;
            await EndActivationsAsync(subjectId, ct);
            foreach (var session in await Sessions(subjectId).Where(s => s.AuthTime <= issued || s.AuthTime == null).ToListAsync(ct))
            {
                Revoke(session, "provider_subject_logout");
            }
        }
    }

    internal async Task QuarantineAsync(CancellationToken ct)
    {
        foreach (var session in await db.Set<OperatorSession>().Where(s => s.Account.Scope == partition.Scope
                     && s.Issuer == partition.Issuer && s.Product == partition.Product && !s.Revoked).ToListAsync(ct))
        {
            Revoke(session, "identity_stream_quarantined");
        }
    }

    private async Task UpdateRevisionAsync(IdentityProductSubject subject, long revision, string reason, CancellationToken ct)
    {
        subject.RevisionFloor = Math.Max(subject.RevisionFloor, revision);
        if (subject.State != "closed")
        {
            if (reason == "AccountClosed")
            {
                subject.State = "closed";
                subject.StateRevision = Math.Max(subject.StateRevision, revision);
            }
            else if (reason is ("AccountDisabled" or "SnapshotInactive") && revision >= subject.StateRevision)
            {
                subject.State = "inactive";
                subject.StateRevision = revision;
            }
            else if (reason is ("AccountEnabled" or "SnapshotActive") && revision > subject.StateRevision)
            {
                subject.State = "active";
                subject.StateRevision = revision;
            }
        }
        if (subject.State != "active")
        {
            await EndActivationsAsync(subject.Subject, ct);
            var creator = await db.Set<OperatorIdentityLink>().Where(l => l.Scope == partition.Scope && l.Issuer == partition.Issuer
                && l.Product == partition.Product && l.Subject == subject.Subject).Select(l => (Guid?)l.AccountId).SingleOrDefaultAsync(ct);
            if (creator.HasValue)
            {
                await InvitationService.CancelIssuedAsync(db, creator.Value, partition.Scope, now, ct);
            }
        }
        foreach (var session in await SessionsAsync(subject.Subject, ct))
        {
            if (subject.State != "active" || session.SecurityRevision < subject.RevisionFloor)
            {
                Revoke(session, "provider_revision_changed");
            }
        }
    }

    private async Task EndActivationsAsync(string subject, CancellationToken ct)
    {
        foreach (var grant in await db.Set<IdentityActivation>().Where(a => a.Scope == partition.Scope
            && a.Issuer == partition.Issuer && a.Product == partition.Product && a.Subject == subject && a.Ended == null).ToListAsync(ct))
        {
            grant.Ended = now;
        }
    }

    private async Task UpdateContactAsync(IdentityProductSubject subject, long version, CancellationToken ct)
    {
        if (version <= subject.ContactVersion)
        {
            return;
        }
        subject.ContactVersion = version;
        foreach (var session in (await SessionsAsync(subject.Subject, ct)).Where(s => s.ContactVersion < version))
        {
            session.StatusVerifiedAt = null;
        }
    }

    private async Task<IdentityProductSubject> SubjectAsync(string id, CancellationToken ct)
    {
        var subjects = db.Set<IdentityProductSubject>();
        var subject = subjects.Local.FirstOrDefault(s => s.Scope == partition.Scope && s.Issuer == partition.Issuer
            && s.Product == partition.Product && s.Subject == id)
            ?? (_preloaded ? null : await subjects.SingleOrDefaultAsync(s => s.Scope == partition.Scope && s.Issuer == partition.Issuer
                && s.Product == partition.Product && s.Subject == id, ct));
        if (subject != null)
        {
            return subject;
        }
        subject = new IdentityProductSubject
        {
            Scope = partition.Scope,
            Issuer = partition.Issuer,
            Product = partition.Product,
            Subject = id
        };
        db.Add(subject);
        return subject;
    }

    private async Task<IReadOnlyList<OperatorSession>> SessionsAsync(string subject, CancellationToken ct) =>
        _preloaded
            ? db.Set<OperatorSession>().Local.Where(s => s.Account.Scope == partition.Scope && s.Issuer == partition.Issuer
                && s.Product == partition.Product && s.ProviderSubject == subject && !s.Revoked).ToArray()
            : await Sessions(subject).ToListAsync(ct);

    private void RevokeLoadedSid(string sid)
    {
        if (!db.Set<IdentitySessionTombstone>().Local.Any(t => t.Scope == partition.Scope && t.Issuer == partition.Issuer
            && t.Product == partition.Product && t.Sid == sid && t.SubjectKey == ""))
        {
            db.Add(new IdentitySessionTombstone
            {
                Scope = partition.Scope,
                Issuer = partition.Issuer,
                Product = partition.Product,
                Sid = sid,
                Revoked = now,
                RetainUntil = now.AddDays(37)
            });
        }
        foreach (var session in db.Set<OperatorSession>().Local.Where(s => s.Account.Scope == partition.Scope
                     && s.Issuer == partition.Issuer && s.Product == partition.Product && s.ProviderSid == sid && !s.Revoked))
        {
            Revoke(session, "provider_session_ended");
        }
    }

    private IQueryable<OperatorSession> Sessions(string subject) =>
        db.Set<OperatorSession>().Where(s => s.Account.Scope == partition.Scope && s.Issuer == partition.Issuer
            && s.Product == partition.Product && s.ProviderSubject == subject && !s.Revoked);

    private void Revoke(OperatorSession session, string reason)
    {
        session.Revoked = true;
        session.RevokedAt = now;
        session.RevocationReason = reason;
    }

    private async Task RecordReviewAsync(IdentityEventFacts facts, CancellationToken ct)
    {
        var reviews = db.Set<IdentityDeletionReview>();
        if (reviews.Local.Any(r => r.CaseId == facts.Reference && r.Subject == facts.Subject)
            || await reviews.AnyAsync(r => r.Scope == partition.Scope && r.Issuer == partition.Issuer
                && r.Product == partition.Product && r.CaseId == facts.Reference && r.Subject == facts.Subject, ct))
        {
            return;
        }
        db.Add(new IdentityDeletionReview
        {
            Scope = partition.Scope,
            Issuer = partition.Issuer,
            Product = partition.Product,
            Subject = facts.Subject,
            CaseId = facts.Reference!,
            Position = facts.Position,
            Received = now
        });
    }
}
