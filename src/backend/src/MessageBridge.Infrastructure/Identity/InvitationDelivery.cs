using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Identity;

public sealed record InvitationMail(Guid Id, int Attempt, string? Email, Guid? ChallengeId, DateTimeOffset Expires, bool Cancel)
{
    public int? RetryAfterSeconds { get; init; }

    internal DateTimeOffset RetryAt(DateTimeOffset now)
    {
        var backoff = Math.Min(300, 10 << Math.Clamp(Attempt - 1, 0, 5));
        var retry = now.AddSeconds(Math.Max(backoff, Math.Min(3600, RetryAfterSeconds ?? 0)));
        return retry < Expires ? retry : Expires;
    }

    public override string ToString() => nameof(InvitationMail);
}

public sealed partial class InvitationService
{

    [GeneratedRegex(@"\A[A-Za-z0-9_+%.'-]{1,64}@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Address();

    private string Recipient(string? input)
    {
        var email = input?.Trim();
        if (email is not { Length: > 0 and <= 254 } || input!.Any(char.IsControl) || !Address().IsMatch(email)
            || !MailAddress.TryCreate(email, out var address) || address.Address != email || email.Contains("..", StringComparison.Ordinal)
            || address.User.StartsWith('.') || address.User.EndsWith('.')
            || address.Host.Split('.').Any(part => part.Length > 63 || part.StartsWith('-') || part.EndsWith('-')))
        {
            throw new CatalogError(400, "Enter a valid email address.");
        }
        if (configuration.GetValue<bool>("OperatorAccess:LocalInbox")
            && !address.Host.Equals("sankrav.test", StringComparison.OrdinalIgnoreCase))
        {
            throw new CatalogError(400, "Use an @sankrav.test address for local account registration and Mailpit.");
        }
        return email;
    }

    private IDataProtector MailProtector(Guid id) =>
        (keys ?? throw new InvalidOperationException("Invitation protection is unavailable."))
        .CreateProtector("operator.invitation.registration.v2", Scope, Issuer, Product, Client, id.ToString("D"));

    private static void CancelPendingMail(OperatorInvitation row, DateTimeOffset now)
    {
        if (row.Delivery == "Queued")
        {
            row.Delivery = "Cancelled";
            row.MailDue = null;
            row.ProtectedMail = null;
        }
        // An earlier registration can have committed even if the reply never reached us.
        row.SyncDue = row.Expires > now && (row.ChallengeId != null || row.MailAttempts > 0) ? now : null;
    }

    // Registration, status polling and cancellation share the invitation lock. Network calls run after the lease commits.
    public async Task<InvitationMail?> ClaimMailAsync(CancellationToken ct)
    {
        var time = clock.GetUtcNow();
        var enabled = IssuanceEnabled;
        var candidates = Invitations.Where(i => i.Issuer == Issuer && i.Product == Product && i.ClientId == Client
            && (i.SyncDue <= time || enabled && i.MailDue <= time));
        if (!await candidates.AsNoTracking().AnyAsync(ct))
        {
            return null;
        }
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var row = await candidates.OrderBy(i => i.SyncDue ?? i.MailDue).ThenBy(i => i.Id).FirstOrDefaultAsync(ct);
        if (row == null)
        {
            return null;
        }
        var now = clock.GetUtcNow();
        if (row.State == "Open" && row.Expires <= now)
        {
            Close(db, row, "Expired", now);
        }
        if (row.State == "Open" && await AuthorityAsync(row.CreatorId, row.CreatorVersion, ct) == null)
        {
            Close(db, row, "Revoked", now, reason: "Issuer access ended");
        }
        InvitationMail? work = null;
        if (row.Expires <= now)
        {
            row.SyncDue = null;
        }
        else if (row.ChallengeId != null || row.State != "Open" && row.SyncDue != null)
        {
            row.SyncDue = now.AddMinutes(2);
            work = new(row.Id, ++row.MailAttempts, null, row.ChallengeId, row.Expires, row.State != "Open");
        }
        else if (row.State == "Open" && row.ProtectedMail != null)
        {
            try
            {
                var email = MailProtector(row.Id).Unprotect(row.ProtectedMail);
                row.MailDue = now.AddMinutes(2);
                work = new(row.Id, ++row.MailAttempts, email, null, row.Expires, false);
            }
            catch (CryptographicException)
            {
                SetDelivery(row, "Failed", now);
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return work;
    }

    public async Task CompleteMailAsync(InvitationMail work, Guid? challenge, string? delivery, string? maskedEmail, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var row = await Invitations.SingleOrDefaultAsync(i => i.Id == work.Id && i.MailAttempts == work.Attempt
            && i.Issuer == Issuer && i.Product == Product && i.ClientId == Client, ct);
        if (row == null)
        {
            return;
        }
        var now = clock.GetUtcNow();
        if (!work.Cancel && challenge.HasValue && row.ChallengeId == null)
        {
            row.ChallengeId = challenge;
            row.MaskedEmail = maskedEmail;
        }
        if (row.State == "Open" && now >= row.Expires)
        {
            Close(db, row, "Expired", now);
        }
        if (row.State != "Open")
        {
            row.SyncDue = work.Cancel && delivery == "Cancelled" || now >= row.Expires
                ? null : work.RetryAt(now);
        }
        else if (row.ChallengeId == null && delivery == null)
        {
            row.MailDue = work.RetryAt(now);
        }
        else
        {
            if (row.ChallengeId != null && delivery is null or "Queued")
            {
                row.SyncDue = delivery == null ? work.RetryAt(now) : now.AddSeconds(2);
            }
            else
            {
                row.SyncDue = null;
            }
            SetDelivery(row, delivery ?? (row.ChallengeId == null ? "Failed" : "Queued"), now);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private void SetDelivery(OperatorInvitation row, string status, DateTimeOffset now)
    {
        row.MailDue = null;
        row.ProtectedMail = null;
        if (row.Delivery == status)
        {
            return;
        }
        db.Add(new AccessEvent
        {
            Scope = Scope,
            Actor = "system",
            InvitationId = row.Id,
            Previous = row.Delivery,
            State = status,
            Role = row.Role,
            Reason = "Identity invitation",
            At = now
        });
        row.Delivery = status;
    }
}
