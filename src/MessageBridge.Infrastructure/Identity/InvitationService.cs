using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Identity;

public sealed partial class InvitationService(
    MessageBridgeDbContext db, CatalogSettings settings, IConfiguration configuration, TimeProvider clock,
    IDataProtectionProvider? keys = null)
{
    private string Scope => settings.Scope;
    private string Issuer => configuration["OperatorIdentity:Issuer"] ?? "";
    private string Product => configuration["OperatorIdentity:Product"] ?? "";
    private string Client => configuration["OperatorIdentity:ClientId"] ?? "";
    public bool IssuanceEnabled => configuration.GetValue<bool>("OperatorAccess:IssuanceEnabled");
    private bool RedemptionEnabled => configuration.GetValue<bool>("OperatorAccess:RedemptionEnabled");
    private IQueryable<OperatorInvitation> Invitations => db.Set<OperatorInvitation>().Where(i => i.Scope == Scope);
    private IQueryable<OperatorAccount> Accounts => db.Set<OperatorAccount>().Where(a => a.Scope == Scope);

    private async Task<OperatorAccount?> AuthorityAsync(Guid id, long version, CancellationToken ct) =>
        await Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id && a.Role == "Admin" && a.Enabled
            && a.AccessVersion == version && db.Set<OperatorIdentityLink>().Any(l => l.Scope == Scope && l.AccountId == a.Id
                && l.Generation == a.Generation && l.State == "active" && l.LinkedAt != null && l.ProtectedAt != null
                && l.Issuer == Issuer && l.Product == Product && !db.Set<IdentityProductSubject>().Any(s => s.Scope == Scope
                    && s.Issuer == Issuer && s.Product == Product && s.Subject == l.Subject && s.State != "active")), ct);

    public async Task<bool> CanStartAsync(InvitationIntent intent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (!RedemptionEnabled)
        {
            throw new CatalogError(503, "Invitation acceptance is paused.");
        }
        var invite = await OpenAsync(intent.Id, clock.GetUtcNow(), ct);
        return invite != null && intent.Version == invite.Version && intent.ChallengeId == invite.ChallengeId
            && await AuthorityAsync(invite.CreatorId, invite.CreatorVersion, ct) != null;
    }

    private Task<OperatorInvitation?> OpenAsync(Guid id, DateTimeOffset now, CancellationToken ct) =>
        Invitations.SingleOrDefaultAsync(i => i.Id == id && i.State == "Open" && i.Expires > now
            && i.Role == "TemplateManager" && i.ClientId == Client && i.Issuer == Issuer && i.Product == Product, ct);

    // Only the verified admission flow can call this, under the identity lock, before saving its link and outbox.
    internal async Task<OperatorAccount?> AcceptAsync(
        IdentityAttempt attempt, VerifiedOffer? proof, DateTimeOffset now, CancellationToken ct)
    {
        if (!RedemptionEnabled || attempt.Scope != Scope || attempt.InvitationId is not Guid id ||
            proof == null || proof.Scope != Scope || proof.Expires <= now || proof.Intent.Id != id ||
            proof.Intent.Version != attempt.InvitationVersion || proof.Intent.ChallengeId == Guid.Empty ||
            await OpenAsync(id, now, ct) is not { } invite || invite.ChallengeId != proof.Intent.ChallengeId ||
            invite.Version != attempt.InvitationVersion ||
            await AuthorityAsync(invite.CreatorId, invite.CreatorVersion, ct) is not { } creator ||
            await Accounts.AnyAsync(a => a.Login == invite.Alias, ct))
        {
            return null;
        }
        var account = new OperatorAccount
        {
            Scope = Scope,
            Login = invite.Alias,
            Role = "TemplateManager",
            Created = now,
            EligibleAfter = now,
            Changed = now,
            Creator = creator.Login
        };
        db.Add(account);
        invite.AccountId = account.Id;
        Close(db, invite, "Accepted", now, account);
        return account;
    }

    internal static void Close(MessageBridgeDbContext context, OperatorInvitation invite, string state,
        DateTimeOffset now, OperatorAccount? actor = null, string? reason = null)
    {
        invite.State = state;
        invite.Version++;
        invite.Closed = now;
        CancelPendingMail(invite, now);
        context.Add(new AccessEvent
        {
            Scope = invite.Scope,
            Actor = actor?.Login ?? "system",
            ActorId = actor?.Id,
            State = state,
            Previous = "Open",
            TargetId = invite.AccountId,
            InvitationId = invite.Id,
            At = now,
            Role = invite.Role,
            Reason = reason
        });
    }

    public static async Task CancelIssuedAsync(MessageBridgeDbContext context, Guid creator, string scope,
        DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var open = await context.Set<OperatorInvitation>()
            .Where(i => i.Scope == scope && i.CreatorId == creator && i.State == "Open").ToListAsync(ct);
        foreach (var invite in open.Where(i => i.State == "Open"))
        {
            Close(context, invite, invite.Expires <= now ? "Expired" : "Revoked", now, reason: "Issuer access ended");
        }
    }

    public async Task ExpireAsync(DateTimeOffset now, CancellationToken ct)
    {
        foreach (var invite in await Invitations.Where(i => i.State == "Open" && i.Expires <= now)
                     .OrderBy(i => i.Expires).Take(500).ToListAsync(ct))
        {
            Close(db, invite, "Expired", now);
        }
    }
}
