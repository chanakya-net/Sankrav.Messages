using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Identity;

public sealed record InvitationMail(Guid Id, int Attempt, string Email, string Link, DateTimeOffset Expires)
{
    public override string ToString() => nameof(InvitationMail);
}

public sealed partial class InvitationService
{
    private const int MaximumAttempts = 3;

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
        if (configuration["OperatorAccess:Mail:Security"] == "Mailpit"
            && !address.Host.Equals("sankrav.test", StringComparison.OrdinalIgnoreCase))
        {
            throw new CatalogError(400, "Use an @sankrav.test address for local account registration and Mailpit.");
        }
        return email;
    }

    private IDataProtector MailProtector(Guid id) =>
        (keys ?? throw new InvalidOperationException("Invitation protection is unavailable."))
        .CreateProtector("operator.invitation.mail.v1", Scope, Issuer, Product, Client, id.ToString("D"));

    private string ProtectMail(Guid id, string email, string link) =>
        MailProtector(id).Protect(JsonSerializer.Serialize(new[] { email, link }));

    private static void CancelPendingMail(OperatorInvitation invitation)
    {
        if (invitation.Delivery == "Queued")
        {
            invitation.Delivery = "Cancelled";
            invitation.MailDue = null;
            invitation.ProtectedMail = null;
        }
    }

    // A short lease allows a replica to retry the same single-use link after an interrupted submission.
    // No SMTP I/O occurs under the identity lock.
    public async Task<InvitationMail?> ClaimMailAsync(CancellationToken ct)
    {
        if (!IssuanceEnabled)
        {
            return null;
        }
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var row = await Invitations.Where(i => i.State == "Open" && i.Delivery == "Queued" && i.MailDue <= now &&
                i.Issuer == Issuer && i.Product == Product && i.ClientId == Client)
            .OrderBy(i => i.MailDue).ThenBy(i => i.Id).FirstOrDefaultAsync(ct);
        if (row == null)
        {
            return null;
        }
        InvitationMail? mail = null;
        if (row.Expires <= now)
        {
            Close(db, row, "Expired", now);
        }
        else if (await AuthorityAsync(row.CreatorId, row.CreatorVersion, ct) == null)
        {
            Close(db, row, "Revoked", now, reason: "Issuer access ended");
        }
        else if (row.MailAttempts >= MaximumAttempts)
        {
            FinishMail(row, "Failed", now);
        }
        else
        {
            try
            {
                var data = JsonSerializer.Deserialize<string[]>(MailProtector(row.Id).Unprotect(row.ProtectedMail!))!;
                row.MailDue = now.AddMinutes(2);
                mail = new(row.Id, ++row.MailAttempts, data[0], data[1], row.Expires);
            }
            catch (CryptographicException)
            {
                FinishMail(row, "Failed", now);
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return mail;
    }

    public async Task CompleteMailAsync(InvitationMail mail, bool submitted, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mail);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var row = await Invitations.SingleOrDefaultAsync(i => i.Id == mail.Id && i.State == "Open" && i.Delivery == "Queued"
            && i.MailAttempts == mail.Attempt && i.Issuer == Issuer && i.Product == Product && i.ClientId == Client, ct);
        if (row == null)
        {
            return;
        }
        var now = clock.GetUtcNow();
        if (submitted || row.MailAttempts >= MaximumAttempts)
        {
            FinishMail(row, submitted ? "Submitted" : "Failed", now);
        }
        else
        {
            row.MailDue = now.AddSeconds(15 * row.MailAttempts);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private void FinishMail(OperatorInvitation invitation, string state, DateTimeOffset now)
    {
        invitation.ProtectedMail = null;
        invitation.MailDue = null;
        invitation.Delivery = state;
        db.Add(new AccessEvent
        {
            Scope = Scope,
            Actor = "system",
            InvitationId = invitation.Id,
            Previous = "Queued",
            State = state,
            Role = invitation.Role,
            Reason = "Invitation email",
            At = now
        });
    }
}
