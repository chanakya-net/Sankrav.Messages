using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Identity;

public sealed partial class IdentityOperatorStore
{
    private sealed record Continuation(Guid AttemptId, Guid AccountId, long Version, Guid LinkId, long Generation);

    public async Task<IdentityAdmission> JoinAsync(
        IdentityLogin login, IdentityStatus status, TimeSpan lifetime, Func<CancellationToken, Task<IdentityStatus?>> refresh,
        CancellationToken ct, Action? notifyWorker = null)
    {
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(refresh);
        if (login.AttemptId == null || !MatchesDeployment(login) || lifetime <= TimeSpan.Zero
            || login.Invitation?.ContactVersion != status.ContactVersion)
        {
            return new("denied");
        }
        var result = await AcceptInvitationAsync(login, status, ct);
        if (result.Next == null)
        {
            return new(result.Outcome);
        }

        // Only this completion call holds the continuation. The worker can finish even after browser cancellation.
        notifyWorker?.Invoke();
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (!await ReadyAsync(result.Next, wait.Token))
            {
                await Task.Delay(200, wait.Token);
            }
            var latest = await refresh(wait.Token);
            if (latest == null || latest.EvaluatedAt < status.EvaluatedAt || latest.ContactVersion < status.ContactVersion)
            {
                return new("provisioning");
            }
            return await AdmitManagerAsync(result.Next, login, latest, lifetime, wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && wait.IsCancellationRequested)
        {
            return new("provisioning");
        }
    }

    private async Task<(string Outcome, Continuation? Next)> AcceptInvitationAsync(
        IdentityLogin login, IdentityStatus status, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var attempt = await FindCompletionAsync(login.AttemptId, now, ct);
        if (attempt is not { InvitationId: not null, InvitationVersion: > 0, Claimed: not null })
        {
            return ("denied", null);
        }
        var outcome = "denied";
        Continuation? next = null;
        if (ValidLogin(login, status, now) && login.Methods.Contains("mfa", StringComparer.Ordinal)
            && !await VerificationOnlyAsync(login.Subject, ct)
            && await FindLinkAsync(login.Subject, ct) == null && !await Enrollments(login.Subject).AnyAsync(r => r.State == "denied", ct))
        {
            if (!await PermittedAsync(login, status, ct) || configuration.GetValue<bool>("OperatorIdentity:AdmissionPaused"))
            {
                outcome = "unavailable";
            }
            else
            {
                var service = new InvitationService(db, settings, configuration, clock ?? TimeProvider.System);
                now = (clock ?? TimeProvider.System).GetUtcNow();
                if (attempt.Expires > now && ValidLogin(login, status, now)
                    && await service.AcceptAsync(attempt, login.Invitation, now, ct) is { } manager)
                {
                    next = await LinkManagerAsync(attempt, login, manager, now, ct);
                    outcome = "provisioning";
                }
            }
        }
        if (next == null)
        {
            attempt.Expires = now;
            db.Add(new AccessEvent
            {
                Scope = Scope,
                Actor = "unverified",
                InvitationId = attempt.InvitationId,
                Role = "TemplateManager",
                State = "Denied",
                Reason = "Invitation admission " + outcome,
                At = now
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (outcome, next);
    }

    private IQueryable<IdentityEnrollment> Enrollments(string subject) =>
        db.Set<IdentityEnrollment>().Where(r => r.Scope == Scope && r.Issuer == Issuer && r.Product == Product && r.Subject == subject);

    private async Task<Continuation> LinkManagerAsync(
        IdentityAttempt attempt, IdentityLogin login, OperatorAccount manager, DateTimeOffset now, CancellationToken ct)
    {
        if (await Enrollments(login.Subject).SingleOrDefaultAsync(r => r.State == "pending", ct) is { } request)
        {
            request.State = "superseded";
            request.Decided = now;
        }
        var link = new OperatorIdentityLink
        {
            Scope = Scope,
            Issuer = Issuer,
            Product = Product,
            Subject = login.Subject,
            AccountId = manager.Id,
            Generation = manager.Generation
        };
        db.Add(link);
        await EstablishLinkAsync(link, now, ct);
        attempt.Purpose = "join-admission";
        return new(attempt.Id, manager.Id, manager.AccessVersion, link.Id, link.Generation);
    }

    private Task<bool> ReadyAsync(Continuation next, CancellationToken ct) =>
        db.Set<OperatorIdentityLink>().AsNoTracking().AnyAsync(l => l.Scope == Scope && l.Id == next.LinkId
            && l.Generation == next.Generation && l.State == "active" && l.LinkedAt != null && l.ProtectedAt != null, ct);

    private async Task<IdentityAdmission> AdmitManagerAsync(
        Continuation next, IdentityLogin login, IdentityStatus status, TimeSpan lifetime, CancellationToken ct)
    {
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var attempt = await db.Set<IdentityAttempt>().SingleOrDefaultAsync(a => a.Id == next.AttemptId && a.Scope == Scope
            && a.Purpose == "join-admission" && a.Expires > now && a.Completed != null && a.InvitationId != null, ct);
        var manager = await db.Set<OperatorAccount>().SingleOrDefaultAsync(a => a.Scope == Scope && a.Id == next.AccountId
            && a.Enabled && a.Role == "TemplateManager" && a.AccessVersion == next.Version && a.Generation == next.Generation, ct);
        var link = await FindLinkAsync(login.Subject, ct);
        if (attempt == null || manager == null || link is not { State: "active", LinkedAt: not null, ProtectedAt: not null }
            || link.Id != next.LinkId || link.AccountId != manager.Id || link.Generation != manager.Generation || link.Product != Product
            || configuration.GetValue<bool>("OperatorIdentity:AdmissionPaused") || !MatchesDeployment(login)
            || !ValidLogin(login, status, now) || !await PermittedAsync(login, status, ct))
        {
            return new("provisioning");
        }
        attempt.Expires = now;
        var session = SignIn(manager, link, login, status, now, lifetime);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new("approved", session.Id);
    }
}
