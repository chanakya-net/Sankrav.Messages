using System.Security.Cryptography;
using System.Text;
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

    private static byte[] Digest(string scope, Guid id, string secret, string code)
    {
        using var input = new MemoryStream();
        using var writer = new BinaryWriter(input, Encoding.UTF8);
        writer.Write("Messaging.Invitation.v1");
        writer.Write(scope);
        writer.Write(id.ToByteArray());
        writer.Write(secret);
        writer.Write(code);
        return SHA256.HashData(input.ToArray());
    }

    private async Task<OperatorAccount?> AuthorityAsync(Guid id, long version, CancellationToken ct) =>
        await Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id && a.Role == "Admin" && a.Enabled
            && a.AccessVersion == version && db.Set<OperatorIdentityLink>().Any(l => l.Scope == Scope && l.AccountId == a.Id
                && l.Generation == a.Generation && l.State == "active" && l.LinkedAt != null && l.ProtectedAt != null
                && l.Issuer == Issuer && l.Product == Product && !db.Set<IdentityProductSubject>().Any(s => s.Scope == Scope
                    && s.Issuer == Issuer && s.Product == Product && s.Subject == l.Subject && s.State != "active")), ct);

    public async Task<InvitationIntent?> VerifyAsync(string credential, string source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (!RedemptionEnabled)
        {
            throw new CatalogError(503, "Invitation acceptance is paused.");
        }
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        var now = clock.GetUtcNow();
        var cutoff = now.AddMinutes(-15);
        var parts = credential.Length <= 128 ? credential.Split('.') : [];
        var parsed = Guid.TryParseExact(parts.FirstOrDefault(), "D", out var id);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Scope + "|" + source)));
        var recent = db.Set<InvitationFailure>().Where(f => f.Scope == Scope && f.At > cutoff);
        if (await recent.CountAsync(f => f.SourceHash == hash, ct) >= 30 ||
            parsed && await recent.CountAsync(f => f.InvitationId == id, ct) >= 5)
        {
            throw new CatalogError(429, "Too many attempts. Try again in 15 minutes.");
        }
        var invite = await OpenAsync(id, now, ct);
        InvitationIntent? result = null;
        if (parts is [_, { Length: 43 }, "mail" or { Length: 12 }] && parsed && invite?.Verifier != null &&
            CryptographicOperations.FixedTimeEquals(Digest(Scope, id, parts[1], parts[2]), invite.Verifier)
            && await AuthorityAsync(invite.CreatorId, invite.CreatorVersion, ct) != null)
        {
            result = new(id, invite.Version);
        }
        else
        {
            db.Add(new InvitationFailure { Scope = Scope, InvitationId = parsed ? id : null, SourceHash = hash, At = now });
            db.Add(new AccessEvent
            {
                Scope = Scope,
                Actor = "anonymous",
                State = "Denied",
                At = now,
                InvitationId = invite?.Id,
                Reason = "Invitation verification"
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<InvitationIntent?> ResumeAsync(InvitationIntent intent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (!RedemptionEnabled)
        {
            throw new CatalogError(503, "Invitation acceptance is paused.");
        }
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var invite = await OpenAsync(intent.Id, clock.GetUtcNow(), ct);
        return invite != null && invite.Version == intent.Version && invite.Verifier != null
            && await AuthorityAsync(invite.CreatorId, invite.CreatorVersion, ct) != null ? intent : null;
    }

    private Task<OperatorInvitation?> OpenAsync(Guid id, DateTimeOffset now, CancellationToken ct) =>
        Invitations.SingleOrDefaultAsync(i => i.Id == id && i.State == "Open" && i.Expires > now
            && i.Role == "TemplateManager" && i.ClientId == Client && i.Issuer == Issuer && i.Product == Product, ct);

    // Only the verified admission flow can call this, under the identity lock, before saving its link and outbox.
    internal async Task<OperatorAccount?> AcceptAsync(IdentityAttempt attempt, DateTimeOffset now, CancellationToken ct)
    {
        if (!RedemptionEnabled || attempt.Scope != Scope || attempt.InvitationId is not Guid id ||
            await OpenAsync(id, now, ct) is not { } invite || invite.Version != attempt.InvitationVersion ||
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
        invite.Verifier = null;
        CancelPendingMail(invite);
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
        db.RemoveRange(await db.Set<InvitationFailure>().Where(f => f.Scope == Scope && f.At <= now.AddMinutes(-15))
            .OrderBy(f => f.At).Take(500).ToListAsync(ct));
    }
}
