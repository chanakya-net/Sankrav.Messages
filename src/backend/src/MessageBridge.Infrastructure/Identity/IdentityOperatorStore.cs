using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Identity;

public sealed record IdentityLogin(
    string Issuer, string Product, string ClientId, string Subject, string Sid, long Revision,
    DateTimeOffset AuthTime, string[] Methods, Guid? AttemptId = null)
{
    public long? AssignmentGeneration { get; init; }
    public VerifiedOffer? Invitation { get; init; }
    public override string ToString() => nameof(IdentityLogin);
}

public sealed record IdentityStatus(bool Active, long Revision, long ContactVersion, DateTimeOffset Expires, DateTimeOffset EvaluatedAt);

public sealed record OperatorSessionAccess(OperatorSession Session, bool Gap);

public sealed record IdentityAdmission(string Outcome, Guid? SessionId = null, Guid? RequestId = null);

public sealed partial class IdentityOperatorStore(
    MessageBridgeDbContext db, CatalogSettings settings, IConfiguration configuration, TimeProvider? clock = null)
{
    private string Scope => settings.Scope;
    private string Issuer => configuration["OperatorIdentity:Issuer"] ?? "";
    private string Product => configuration["OperatorIdentity:Product"] ?? "";
    private string Client => configuration["OperatorIdentity:ClientId"] ?? "";

    public async Task<IdentityAdmission> EstablishAsync(
        IdentityLogin login, IdentityStatus status, DateTimeOffset now, TimeSpan lifetime, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(status);
        if (login.Invitation != null || !MatchesDeployment(login) || !ValidLogin(login, status, now) || lifetime <= TimeSpan.Zero)
        {
            return new("denied");
        }
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        now = clock?.GetUtcNow() ?? now;
        var attempt = await FindCompletionAsync(login.AttemptId, now, ct);
        if (!OrdinaryAttempt(login.AttemptId, attempt) || !ValidLogin(login, status, now))
        {
            return new("denied");
        }
        if (attempt != null)
        {
            attempt.Expires = now;
        }
        var link = await FindLinkAsync(login.Subject, ct);
        if (link == null)
        {
            var result = await UnlinkedAsync(login, status, now, attempt, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return result;
        }
        var account = await db.Set<OperatorAccount>().SingleAsync(a => a.Id == link.AccountId && a.Scope == Scope, ct);
        if (link.Product != Product)
        {
            return new("denied");
        }
        if (await CanRequestReapprovalAsync(account, link, ct))
        {
            var request = await EnrollAsync(login, now, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new("pending", RequestId: request);
        }
        if (!Eligible(account, attempt) || !account.Enabled || account.Generation != link.Generation
            || link.State is "disabled" or "disconnected")
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new("denied");
        }
        if (!await PermittedAsync(login, status, ct))
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new("unavailable");
        }
        if (link.State != "active" || link.LinkedAt == null || link.ProtectedAt == null)
        {
            await EstablishLinkAsync(link, now, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new("provisioning");
        }
        var session = SignIn(account, link, login, status, now, lifetime);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new("approved", session.Id);
    }

    public async Task<OperatorSession?> ReadAsync(Guid sessionId, DateTimeOffset now, TimeSpan idle, CancellationToken ct)
    {
        return (await ReadAccessAsync(sessionId, now, idle, ct))?.Session;
    }

    public Task<OperatorSessionAccess?> ReadAccessAsync(Guid sessionId, DateTimeOffset now, TimeSpan idle, CancellationToken ct) =>
        SessionAccessQuery.For(db)(db, sessionId, now, now.Subtract(idle), Scope, Issuer, Product, Client, ct);

    public async Task<bool> ApplyStatusAsync(Guid sessionId, IdentityStatus status, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(status);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var session = await db.Set<OperatorSession>().Include(s => s.Account)
            .SingleOrDefaultAsync(s => s.Id == sessionId && s.Account.Scope == Scope, ct);
        if (session is null || session.Revoked || session.ProviderSid == null || session.ProviderSubject == null
            || !CurrentMembership(session))
        {
            return false;
        }
        if (!status.Active || status.Revision != session.SecurityRevision)
        {
            await IdentityRevocations.RevokePairAsync(db, new IdentityPartition(Scope, Issuer, Product),
                session.ProviderSid, session.ProviderSubject, now, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return false;
        }
        now = clock?.GetUtcNow() ?? now;
        if (status.EvaluatedAt < session.StatusVerifiedAt || status.ContactVersion < session.ContactVersion)
        {
            var idle = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Admin:IdleMinutes", 30), 1, 240));
            var current = await ReadAsync(sessionId, now, idle, ct);
            return current?.StatusVerifiedAt is { } verified && verified > now.AddSeconds(-300) && verified <= now;
        }
        if (!ValidStatus(status, now) || !await LinkPermitsAsync(session, ct)
            || await db.Set<IdentityProductSubject>().AnyAsync(s => s.Scope == Scope && s.Issuer == Issuer && s.Product == Product
                && s.Subject == session.ProviderSubject && s.ContactVersion > status.ContactVersion, ct))
        {
            return false;
        }
        session.StatusVerifiedAt = status.EvaluatedAt > now ? now : status.EvaluatedAt;
        session.ProviderExpires = status.Expires;
        session.ContactVersion = status.ContactVersion;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> GapAsync(CancellationToken ct)
    {
        if (Issuer.Length == 0 || Product.Length == 0)
        {
            return true;
        }
        return !await db.Set<IdentityStream>().AsNoTracking()
            .AnyAsync(s => s.Scope == Scope && s.Issuer == Issuer && s.Product == Product && !s.Uncertain && !s.Quarantined, ct);
    }

    public async Task<bool> ValidateForCommitAsync(
        Guid sessionId, DateTimeOffset now, TimeSpan idle, CancellationToken ct, string? expectedRole = null)
    {
        if (db.Database.IsRelational())
        {
            if (db.Database.CurrentTransaction is null)
            {
                return false;
            }
            await IdentityLock.AcquireAsync(db, Scope, ct);
        }
        now = clock?.GetUtcNow() ?? now;
        var access = await ReadAccessAsync(sessionId, now, idle, ct);
        return access is { Gap: false, Session.StatusVerifiedAt: { } verified }
            && (expectedRole == null || access.Session.Account.Role == expectedRole)
            && verified > now.AddSeconds(-300) && verified <= now;
    }

    public async Task<bool> LogoutAsync(Guid sessionId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var session = await db.Set<OperatorSession>().Include(s => s.Account)
            .SingleOrDefaultAsync(s => s.Id == sessionId && s.Account.Scope == Scope, ct);
        if (session is null || session.ProviderSid is null || session.ProviderSubject is null)
        {
            return false;
        }
        await IdentityRevocations.RevokePairAsync(db, new IdentityPartition(Scope, Issuer, Product),
            session.ProviderSid, session.ProviderSubject, now, ct);
        if (!await db.Set<IdentityTerminationWork>().AnyAsync(w => w.Scope == Scope && w.Issuer == Issuer
            && w.Product == Product && w.Subject == session.ProviderSubject && w.Sid == session.ProviderSid, ct))
        {
            db.Add(new IdentityTerminationWork
            {
                Scope = Scope,
                Issuer = Issuer,
                Product = Product,
                Subject = session.ProviderSubject,
                Sid = session.ProviderSid,
                Created = now,
                Due = now
            });
        }
        db.Add(new AuditEntry
        {
            Scope = Scope,
            Actor = session.Account.Login,
            OperatorId = session.Account.Id,
            Action = "Identity sign-out",
            At = now
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private bool MatchesDeployment(IdentityLogin login) =>
        Issuer.Length > 0 && Product.Length > 0 && Client.Length > 0
        && login.Issuer == Issuer && login.Product == Product && login.ClientId == Client;

    private static bool ValidLogin(IdentityLogin login, IdentityStatus status, DateTimeOffset now) =>
        login.Subject is { Length: > 0 and <= 128 } && login.Sid is { Length: > 0 and <= 128 }
        && login.Revision == status.Revision && login.AuthTime <= now.AddSeconds(60) && !string.IsNullOrWhiteSpace(login.Subject)
        && !string.IsNullOrWhiteSpace(login.Sid) && login.Methods.Any(m => m is "mfa" or "totp" or "recovery")
        && ValidStatus(status, now);

    private static bool ValidStatus(IdentityStatus status, DateTimeOffset now) =>
        status.Active && status.Revision > 0 && status.ContactVersion >= 0 && status.Expires > now
        && status.EvaluatedAt <= now.AddSeconds(60) && status.EvaluatedAt > now.AddSeconds(-300);

    private async Task<bool> LinkPermitsAsync(OperatorSession session, CancellationToken ct)
    {
        return session.ProviderSubject != null && session.ProviderSid != null && session.SecurityRevision is { } revision
            && await db.Set<OperatorIdentityLink>().AsNoTracking().AnyAsync(l => l.Id == session.IdentityLinkId
                && l.Scope == Scope && l.Issuer == Issuer && l.Product == Product && l.Subject == session.ProviderSubject
                && l.AccountId == session.Account.Id && l.Generation == session.LinkGeneration && l.State == "active"
                && l.LinkedAt != null && l.ProtectedAt != null, ct)
            && await SubjectPermitsAsync(session.ProviderSubject, revision, session.ProviderSid,
                session.AuthTime ?? DateTimeOffset.MinValue, long.MaxValue, ct);
    }

    private async Task<bool> SubjectPermitsAsync(
        string subject, long revision, string sid, DateTimeOffset authTime, long contactVersion, CancellationToken ct) =>
        !await db.Set<IdentityProductSubject>().AnyAsync(s => s.Scope == Scope && s.Issuer == Issuer
            && s.Product == Product && s.Subject == subject
            && (s.State != "active" || s.RevisionFloor > revision || s.LogoutFloor >= authTime || s.ContactVersion > contactVersion), ct)
        && !await db.Set<IdentitySessionTombstone>().AnyAsync(t => t.Scope == Scope && t.Issuer == Issuer
            && t.Product == Product && t.Sid == sid && (t.SubjectKey == "" || t.SubjectKey == subject), ct);

    private async Task<bool> CanRequestReapprovalAsync(OperatorAccount account, OperatorIdentityLink link, CancellationToken ct) =>
        // A held legacy account may only request a decision after the deployment operator disabled and re-enabled it.
        account.Enabled && account.Generation > link.Generation && link.State == "disabled"
        && (account.Role == "Admin" || account.Role == null && account.Changed != null
            && await db.Set<AuditEntry>().AnyAsync(h => h.Scope == Scope && h.OperatorId == account.Id
                && h.Action == "Identity operator enabled for new approval" && h.At == account.Changed, ct))
        && !await db.Set<OperatorIdentityLink>().AnyAsync(other => other.Scope == Scope && other.AccountId == account.Id
            && other.Id != link.Id && other.State != "disabled" && other.State != "disconnected", ct);

    private static bool OrdinaryAttempt(Guid? id, IdentityAttempt? attempt) =>
        id == null || attempt is { InvitationId: null, InvitationVersion: null };

    private static bool CurrentMembership(OperatorSession session) =>
        session.Account.Enabled && KnownRole(session.Account) && session.Account.AccessVersion == session.AccessVersion;

    private static bool KnownRole(OperatorAccount account) =>
        account.Role is "Admin" or "TemplateManager" && account.AccessVersion > 0;

    private static bool Eligible(OperatorAccount account, IdentityAttempt? attempt) =>
        KnownRole(account)
        && (account.Role != "TemplateManager" || attempt != null)
        && (account.EligibleAfter == null || attempt?.Created > account.EligibleAfter);

    private async Task<bool> PermittedAsync(IdentityLogin login, IdentityStatus status, CancellationToken ct) =>
        !await GapAsync(ct)
        && await SubjectPermitsAsync(login.Subject, login.Revision, login.Sid, login.AuthTime, status.ContactVersion, ct);

    private Task<IdentityAttempt?> FindCompletionAsync(Guid? attemptId, DateTimeOffset now, CancellationToken ct) =>
        attemptId is not Guid id ? Task.FromResult<IdentityAttempt?>(null)
            : db.Set<IdentityAttempt>().SingleOrDefaultAsync(a => a.Id == id && a.Scope == Scope
                && a.Purpose == "login" && a.Completed != null && a.ProtectedPayload == null && a.Expires > now, ct);

    private Task<OperatorIdentityLink?> FindLinkAsync(string subject, CancellationToken ct) =>
        db.Set<OperatorIdentityLink>().SingleOrDefaultAsync(l => l.Scope == Scope && l.Issuer == Issuer && l.Subject == subject, ct);

    private async Task<Guid> EnrollAsync(IdentityLogin login, DateTimeOffset now, CancellationToken ct)
    {
        var request = await db.Set<IdentityEnrollment>().SingleOrDefaultAsync(r =>
            r.Scope == Scope && r.Issuer == Issuer && r.Product == Product && r.Subject == login.Subject && r.State == "pending", ct);
        if (request is { Expires: var expires } && expires > now)
        {
            return request.Id;
        }
        if (request != null)
        {
            request.State = "expired";
            await db.SaveChangesAsync(ct);
        }
        var pending = new IdentityEnrollment
        {
            Scope = Scope,
            Issuer = Issuer,
            Product = Product,
            Subject = login.Subject,
            Created = now,
            Expires = now.AddMinutes(10)
        };
        db.Add(pending);
        return pending.Id;
    }

    private async Task EstablishLinkAsync(OperatorIdentityLink link, DateTimeOffset now, CancellationToken ct)
    {
        if (link.State == "approved" && !await db.Set<IdentitySignalWork>().AnyAsync(w => w.LinkId == link.Id
            && w.Generation == link.Generation && w.Type == "LinkEstablished", ct))
        {
            link.State = "provisioning";
            db.Add(new IdentitySignalWork
            {
                Scope = Scope,
                Issuer = link.Issuer,
                Product = link.Product,
                Subject = link.Subject,
                LinkId = link.Id,
                Generation = link.Generation,
                Type = "LinkEstablished",
                Created = now,
                Due = now
            });
        }
    }

    private OperatorSession SignIn(
        OperatorAccount account, OperatorIdentityLink link, IdentityLogin login, IdentityStatus status,
        DateTimeOffset now, TimeSpan lifetime)
    {
        var session = new OperatorSession
        {
            Account = account,
            AccessVersion = account.AccessVersion,
            Issued = now,
            LastSeen = now,
            Expires = now.Add(lifetime),
            IdentityLinkId = link.Id,
            LinkGeneration = link.Generation,
            Issuer = link.Issuer,
            Product = link.Product,
            ClientId = login.ClientId,
            ProviderSubject = login.Subject,
            ProviderSid = login.Sid,
            SecurityRevision = login.Revision,
            ContactVersion = status.ContactVersion,
            AuthTime = login.AuthTime,
            StatusVerifiedAt = status.EvaluatedAt > now ? now : status.EvaluatedAt,
            ProviderExpires = status.Expires,
            AuthenticationMethods = login.Methods
        };
        db.Add(session);
        db.Add(new AuditEntry { Scope = Scope, Actor = account.Login, OperatorId = account.Id, Action = "Identity sign-in", At = now });
        return session;
    }
}
