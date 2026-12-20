using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Identity;

public sealed record TeamCommand(Guid OperationId, string Action, Guid? Target, long Version, string? Alias, string Reason)
{
    public string? Email { get; init; }
    public override string ToString() => Action;
}
public sealed record TeamResult(
    Guid Id, long Version, string State, DateTimeOffset? Expires = null, string? Delivery = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool Created { get; init; }
    public override string ToString() => State;
}

public sealed partial class InvitationService
{
    [GeneratedRegex(@"(@|://|www\.|[\p{L}\d-]+\.[\p{L}]{2,}|\b[a-z]+:|\d{1,3}(?:\.\d{1,3}){3})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Contact();

    internal static bool Named(string? alias) =>
        UtilityWire.ValidApp(alias) && alias is not ("local-admin" or "provider" or "system");

    internal static bool Safe(string? reason) => reason != null && reason.Trim().Length is >= 4 and <= 120
        && !reason.Any(char.IsControl) && !Contact().IsMatch(reason);

    public async Task<TeamResult> ChangeAsync(OperatorSession session, TeamCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(command);
        if (!Safe(command.Reason) || command.OperationId == Guid.Empty)
        {
            throw new CatalogError(400, "Use a short, non-sensitive reason without links or contact details.");
        }
        command = command with { Reason = command.Reason.Trim() };
        if (command.Action is "create" or "replace")
        {
            command = command with { Email = Recipient(command.Email) };
        }
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var actor = await AuthorityAsync(session.Account.Id, session.AccessVersion, ct) ?? throw new CatalogError(403, "PermissionDenied");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command)));
        var prior = await db.Set<AccessEvent>().SingleOrDefaultAsync(e => e.Scope == Scope && e.OperationId == command.OperationId, ct);
        if (prior != null)
        {
            if (prior.InputHash != hash || prior.ActorId != actor.Id)
            {
                throw Conflict();
            }
            return await PreviousAsync(prior, ct);
        }
        var now = clock.GetUtcNow();
        var result = command.Action switch
        {
            "create" or "replace" or "revoke" => await InvitationAsync(actor, command, now, ct),
            "disable" or "restore" => await MembershipAsync(command, now, ct),
            _ => throw new CatalogError(400, "Invalid team action.")
        };
        Record(actor, command, result, hash, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<TeamResult> PreviousAsync(AccessEvent prior, CancellationToken ct)
    {
        if (prior.InvitationId is Guid id)
        {
            return await Invitations.Where(i => i.Id == id).Select(i => new TeamResult(i.Id, i.Version, i.State, i.Expires, i.Delivery))
                .SingleAsync(ct);
        }
        return await Accounts.Where(a => a.Id == prior.TargetId)
            .Select(a => new TeamResult(a.Id, a.AccessVersion, a.Enabled ? "Enabled" : "Disabled", null, null)).SingleAsync(ct);
    }

    private void Record(OperatorAccount actor, TeamCommand command, TeamResult result, string hash, DateTimeOffset now)
    {
        var manager = command.Action is "disable" or "restore";
        db.Add(new AccessEvent
        {
            Scope = Scope,
            ActorId = actor.Id,
            Actor = actor.Login,
            TargetId = manager ? result.Id : null,
            InvitationId = manager ? null : result.Id,
            OperationId = command.OperationId,
            InputHash = hash,
            Role = "TemplateManager",
            Previous = command.Action switch { "disable" => "Enabled", "restore" => "Disabled", "revoke" => "Open", _ => null },
            State = result.State,
            At = now,
            Reason = command.Reason
        });
        db.Add(new AuditEntry
        {
            Scope = Scope,
            Actor = actor.Login,
            OperatorId = manager ? result.Id : null,
            TraceReference = result.Id,
            At = now,
            Action = "Template Manager " + command.Action,
            Reason = command.Reason
        });
    }

    private static CatalogError Conflict() => new(409, "Access changed. Reload People and access.");

    private async Task<TeamResult> InvitationAsync(OperatorAccount actor, TeamCommand command, DateTimeOffset now, CancellationToken ct)
    {
        var alias = command.Alias;
        var id = Guid.NewGuid();
        if (command.Action != "create")
        {
            var prior = await Invitations.SingleOrDefaultAsync(i => i.Id == command.Target, ct)
                ?? throw new CatalogError(404, "Not found.");
            if (prior.State != "Open" || prior.Version != command.Version || prior.Expires <= now)
            {
                throw Conflict();
            }
            if (command.Action == "revoke")
            {
                prior.State = "Revoked";
                prior.Closed = now;
                prior.Verifier = null;
                CancelPendingMail(prior);
                prior.Version++;
                return new(prior.Id, prior.Version, prior.State);
            }
            prior.ReplacementId = id;
            Close(db, prior, "Replaced", now, actor, command.Reason);
            alias = prior.Alias;
        }
        else
        {
            await ReserveAsync(alias, now, ct);
        }
        if (!IssuanceEnabled || configuration["OperatorIdentity:PublicOrigin"] is not { Length: > 0 } origin)
        {
            throw new CatalogError(503, "Invitation creation is paused.");
        }
        // Release the filtered unique key before inserting its successor in the same transaction.
        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct);
        }
        var secret = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var link = $"{origin.TrimEnd('/')}/join#{id:D}.{secret}.mail";
        var invitation = new OperatorInvitation
        {
            Id = id,
            Scope = Scope,
            Issuer = Issuer,
            Product = Product,
            ClientId = Client,
            Alias = alias!,
            CreatorId = actor.Id,
            CreatorVersion = actor.AccessVersion,
            Created = now,
            Expires = now.AddHours(24),
            Verifier = Digest(Scope, id, secret, "mail"),
            Delivery = "Queued",
            MailDue = now,
            ProtectedMail = ProtectMail(id, command.Email!, link)
        };
        db.Add(invitation);
        return new(id, invitation.Version, invitation.State, invitation.Expires, invitation.Delivery) { Created = true };
    }

    private async Task ReserveAsync(string? alias, DateTimeOffset now, CancellationToken ct)
    {
        if (!Named(alias))
        {
            throw new CatalogError(400, "Choose a valid, non-reserved operator alias.");
        }
        var invite = await Invitations.SingleOrDefaultAsync(i => i.Alias == alias && i.State == "Open", ct);
        if (invite?.Expires > now || await Accounts.AnyAsync(a => a.Login == alias, ct))
        {
            throw new CatalogError(409, "Alias already reserved. Choose another alias.");
        }
        if (invite != null)
        {
            Close(db, invite, "Expired", now);
        }
    }

    private async Task<TeamResult> MembershipAsync(TeamCommand command, DateTimeOffset now, CancellationToken ct)
    {
        var account = await Accounts.SingleOrDefaultAsync(a => a.Id == command.Target && a.Role == "TemplateManager", ct)
            ?? throw new CatalogError(404, "Not found.");
        var enabled = command.Action == "restore";
        if (account.Enabled == enabled || account.AccessVersion != command.Version)
        {
            throw Conflict();
        }
        account.Enabled = enabled;
        account.AccessVersion++;
        account.Changed = now;
        account.EligibleAfter = now;
        if (!enabled)
        {
            var sessions = db.Set<OperatorSession>().Where(s => s.Account.Scope == Scope && s.Account.Id == account.Id);
            foreach (var row in await sessions.Where(s => !s.Revoked).ToListAsync(ct))
            {
                row.Revoked = true;
                row.RevokedAt = now;
                row.RevocationReason = "manager_disabled";
            }
            foreach (var proof in await db.Set<IdentityProof>().Where(p => p.Scope == Scope && p.Consumed == null &&
                         sessions.Any(s => s.Id == p.SessionId)).ToListAsync(ct))
            {
                proof.Consumed = now;
            }
        }
        return new(account.Id, account.AccessVersion, enabled ? "Enabled" : "Disabled");
    }
}
