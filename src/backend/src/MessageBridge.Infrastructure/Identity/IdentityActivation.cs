using System.Text.Json.Serialization;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Identity;

public interface IIdentityAssignment
{
    long? Generation { get; }
}

// A verification-only sign-in has no operator account, membership, business history or browser session cookie.
public sealed class IdentityActivation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Scope { get; init; }
    public required string Issuer { get; init; }
    public required string Product { get; init; }
    public required string ClientId { get; init; }
    public long Generation { get; init; }
    [JsonIgnore] public required string Subject { get; init; }
    [JsonIgnore] public required string Sid { get; set; }
    public DateTimeOffset Expires { get; set; }
    public DateTimeOffset? Approved { get; set; }
    public DateTimeOffset? Linked { get; set; }
    public DateTimeOffset? Verified { get; set; }
    public DateTimeOffset? Reported { get; set; }
    public DateTimeOffset? Ended { get; set; }
}

public sealed partial class IdentityOperatorStore
{
    private sealed record ActivationWindowInfo(long Generation, DateTimeOffset Now, DateTimeOffset Until);

    private DateTimeOffset? ActivationWindow(DateTimeOffset now) =>
        configuration.GetValue<DateTimeOffset?>("OperatorIdentity:ActivationUntil") is { } until
            && until > now && until <= now.AddMinutes(30) ? until : null;

    private async Task<IdentityAdmission> UnlinkedAsync(IdentityLogin login, IdentityStatus status, DateTimeOffset now,
        IdentityAttempt? attempt, CancellationToken ct)
    {
        if (login.AssignmentGeneration is { } generation && ActivationWindow(now) is { } until)
        {
            return await ActivateAsync(login, status, new(generation, now, until), attempt, ct);
        }
        if (await VerificationOnlyAsync(login.Subject, ct))
        {
            return new("denied");
        }
        return new("pending", RequestId: await EnrollAsync(login, now, ct));
    }

    private Task<bool> VerificationOnlyAsync(string subject, CancellationToken ct) =>
        db.Set<IdentityActivation>().AnyAsync(a => a.Scope == Scope && a.Issuer == Issuer
            && a.Product == Product && a.Subject == subject && a.Approved != null, ct);

    private async Task<IdentityAdmission> ActivateAsync(IdentityLogin login, IdentityStatus status, ActivationWindowInfo window,
        IdentityAttempt? attempt, CancellationToken ct)
    {
        if (attempt == null || !await PermittedAsync(login, status, ct) || window.Generation <= 0
            || await Enrollments(login.Subject).AnyAsync(r => r.State == "pending" || r.State == "denied", ct))
        {
            return new("denied");
        }
        var grant = await db.Set<IdentityActivation>().SingleOrDefaultAsync(a => a.Scope == Scope && a.Issuer == Issuer
            && a.Product == Product && a.ClientId == Client && a.Subject == login.Subject && a.Generation == window.Generation, ct);
        if (grant == null)
        {
            grant = new IdentityActivation
            {
                Scope = Scope,
                Issuer = Issuer,
                Product = Product,
                ClientId = Client,
                Generation = window.Generation,
                Subject = login.Subject,
                Sid = login.Sid,
                Expires = Earlier(window.Until, window.Now.AddMinutes(10))
            };
            db.Add(grant);
        }
        if (grant.Ended != null || grant.Verified != null || grant.Expires <= window.Now)
        {
            return new("denied");
        }
        if (grant.Approved == null)
        {
            return new("verification-pending", RequestId: grant.Id);
        }
        if (attempt.Created <= grant.Approved)
        {
            return new("denied");
        }
        grant.Sid = login.Sid;
        if (grant.Linked == null)
        {
            if (!await db.Set<IdentitySignalWork>().AnyAsync(w => w.LinkId == grant.Id, ct))
            {
                db.Add(new IdentitySignalWork
                {
                    Scope = Scope,
                    Issuer = Issuer,
                    Product = Product,
                    Subject = login.Subject,
                    LinkId = grant.Id,
                    Generation = grant.Generation,
                    Type = "LinkEstablished",
                    Created = window.Now,
                    Due = window.Now
                });
            }
            return new("provisioning");
        }
        grant.Verified = window.Now;
        grant.Expires = Earlier(grant.Expires, Earlier(status.Expires, window.Now.AddMinutes(2)));
        db.Add(new AuditEntry
        {
            Scope = Scope,
            Actor = "Identity",
            Action = "Identity activation verified",
            At = window.Now,
            TraceReference = grant.Id
        });
        return new("verified");
    }

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}

public sealed partial class IdentityProvisioning
{
    private async Task DecideTestAsync(Guid reference, bool approve, ProvisioningDecision decision, CancellationToken ct)
    {
        ValidateDecision(decision);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var grant = await db.Set<IdentityActivation>().SingleOrDefaultAsync(a => a.Id == reference && a.Scope == Scope, ct);
        if (grant == null || grant.Ended != null || grant.Issuer != config?["OperatorIdentity:Issuer"]
            || grant.Product != config["OperatorIdentity:Product"] || grant.ClientId != config["OperatorIdentity:ClientId"])
        {
            throw new InvalidOperationException("Unknown or ended activation request.");
        }
        if (approve)
        {
            if (grant.Approved != null || grant.Expires <= now || assignment?.Generation != grant.Generation
                || config.GetValue<DateTimeOffset?>("OperatorIdentity:ActivationUntil") is not { } until
                || until <= now || until > now.AddMinutes(30) || config.GetValue<bool>("OperatorIdentity:AdmissionPaused"))
            {
                throw new InvalidOperationException("This activation request cannot be approved.");
            }
            grant.Approved = now;
        }
        else
        {
            grant.Ended = now;
        }
        Audit(decision, approve ? "Identity activation approved" : "Identity activation cancelled", reference);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
