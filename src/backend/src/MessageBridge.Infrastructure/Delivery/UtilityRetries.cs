using System.Security.Cryptography;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V2;
using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Governance;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed partial class UtilityDelivery
{
    internal static DateTimeOffset? RetryTime(WhatsAppReceipt receipt, int number, DateTimeOffset now, TimeSpan jitter)
    {
        if (receipt.Outcome != WhatsAppOutcome.Rejected || receipt.ProviderId != null ||
            receipt.ProviderCode is not (130429 or 131056) || number is < 1 or > 3)
        {
            return null;
        }
        var due = now.AddMinutes(number switch { 1 => 1, 2 => 5, _ => 30 }) + jitter;
        return receipt.RetryAfter > due ? receipt.RetryAfter : due;
    }

    private async Task FinishAsync(Claim claim, WhatsAppAttempt attempt, WhatsAppReceipt receipt, SendUtilityCommand command)
    {
        var d = claim.Dispatch;
        var now = await db.NowAsync();
        // A real MetaTest confirmation always authorizes exactly one submission.
        if (!settings.Simulation)
        {
            Complete(claim, attempt.Result, receipt.ErrorCode, now);
            return;
        }
        var payload = await db.Set<ProtectedWhatsAppPayload>().FindAsync(d.Id);
        var due = RetryTime(receipt, attempt.Number, now, TimeSpan.FromSeconds(Random.Shared.Next(16)));
        if (due != null && due < d.ExpiresAt)
        {
            if (payload == null)
            {
                var binding = settings.Route(command.ApplicationId);
                var key = binding?.Secret(binding.KeyVersion);
                if (binding == null || string.IsNullOrEmpty(key) || binding.KeyVersion < 1)
                {
                    Complete(claim, "Blocked", "RetryInputUnavailable", now);
                    return;
                }
                db.Add(new ProtectedWhatsAppPayload
                {
                    DispatchId = d.Id,
                    KeyVersion = binding.KeyVersion,
                    Ciphertext = UtilityWire.Seal(command, d.Id.ToString("N"), key).Payload,
                    ExpiresAt = d.ExpiresAt
                });
            }
            attempt.NextEligibleAt = due;
            d.State = d.Reason = "RetryScheduled";
            d.Version++;
            claim.Record.Status = ProcessingStatus.Processing;
            claim.Record.ProcessedAt = null;
            claim.Record.UpdatedAt = now;
            return;
        }
        if (payload != null)
        {
            db.Remove(payload);
        }
        if (due >= d.ExpiresAt)
        {
            Complete(claim, "Blocked", "RequestExpired", now);
        }
        else if (receipt.Outcome == WhatsAppOutcome.Rejected && receipt.ProviderCode is 130429 or 131056 && attempt.Number >= 4)
        {
            Complete(claim, "Parked", "RetryExhausted", now);
        }
        else
        {
            Complete(claim, attempt.Result, receipt.ErrorCode, now);
        }
    }

    private async Task<bool> EligibleAsync(WhatsAppAttempt previous, DateTimeOffset now, CancellationToken token)
    {
        if (previous.NextEligibleAt == null || previous.NextEligibleAt > now || await RecoveryGate.PausedAsync(db, settings))
        {
            return false;
        }
        // Wait for projection to close the preceding rejection before competing for fresh funds.
        return !await db.Set<Coverage>().AnyAsync(h => h.DispatchId == previous.DispatchId &&
            (h.Attempt == previous.Number && h.Outcome == null ||
                !settings.Rules.Enabled && !db.Set<Allocation>().Any(p => p.Id == h.Period && p.PricingOnly)), token);
    }

    internal async Task RetryAsync(Guid id, CancellationToken token)
    {
        if (!settings.Simulation)
        {
            return;
        }
        db.ChangeTracker.Clear();
        Claim claim;
        WhatsAppAttempt next;
        SendUtilityCommand command;
        object template;
        await using (var tx = await catalog.LockAsync())
        {
            var d = await db.Set<WhatsAppDispatch>().SingleOrDefaultAsync(x =>
                x.Id == id && x.Scope == settings.Scope && x.State == "RetryScheduled", token);
            if (d == null)
            { return; }
            var previous = await db.Set<WhatsAppAttempt>().Where(x => x.DispatchId == id)
                .OrderByDescending(x => x.Number).FirstAsync(token);
            var now = await db.NowAsync();
            if (!await EligibleAsync(previous, now, token))
            {
                return;
            }
            _identity = await IdentitySecret.LoadAsync(db, settings);
            var record = await db.MessageProcessingRecords.SingleAsync(x => x.Id == d.ProcessingId, token);
            var upload = await db.Set<MediaPreparation>()
                .SingleOrDefaultAsync(x => x.DispatchId == id && x.State != "Retired", token);
            var payload = await db.Set<ProtectedWhatsAppPayload>().FindAsync([id], token);
            if (payload != null && await KeyPendingAsync(d, payload.KeyVersion))
            {
                previous.NextEligibleAt = now.AddSeconds(4);
                await catalog.CommitAsync(tx);
                return;
            }
            var data = await RestoreAsync(d, record, payload, previous, now);
            var revision = await catalog.Revisions.SingleOrDefaultAsync(x => x.Id == d.RevisionId, token);
            var file = data != null && upload != null ? await LookupAsync(data) : null;
            claim = new Claim(d, record, revision, file, upload);
            d.PrepareUntil = now.AddMinutes(2);
            var error = await ValidateRetryAsync(claim, data, now);
            if (error != null)
            {
                RejectRetry(claim, previous, payload, error, now);
                await catalog.CommitAsync(tx);
                return;
            }
            previous.NextEligibleAt = null;
            command = data!;
            template = Components.Build(revision!, Components.Map(command), upload?.MediaId, file?.Filename);
            next = new WhatsAppAttempt
            {
                DispatchId = id,
                Number = previous.Number + 1,
                CallbackReference = Guid.NewGuid(),
                SenderId = previous.SenderId,
                StartedAt = now,
                LeaseUntil = now.AddMinutes(2)
            };
            if (!await CoverRetryAsync(command, claim, previous, next))
            {
                await catalog.CommitAsync(tx);
                return;
            }
            db.Add(next);
            record.AttemptCount = next.Number;
            d.Version++;
            d.State = "Submitting";
            d.Reason = null;
            await catalog.CommitAsync(tx);
        }
        await PostAsync(command, claim, next, template, token);
    }

    private void RejectRetry(Claim claim, WhatsAppAttempt previous, ProtectedWhatsAppPayload? payload,
        string error, DateTimeOffset now)
    {
        if (error is "ApplicationRateLimited" or "SenderPaused")
        {
            previous.NextEligibleAt = now.AddSeconds(1);
        }
        else
        {
            Complete(claim, "Blocked", error, now);
            previous.NextEligibleAt = null;
            if (payload != null)
            {
                db.Remove(payload);
            }
        }
    }

    private async Task<SendUtilityCommand?> RestoreAsync(WhatsAppDispatch d, MessageProcessingRecord record,
        ProtectedWhatsAppPayload? payload, WhatsAppAttempt previous, DateTimeOffset now)
    {
        if (payload == null || payload.ExpiresAt <= now || previous.Number >= 4 ||
            previous.Result != "Rejected" || previous.ProviderCode is not (130429 or 131056) || previous.ProviderId != null ||
            previous.SenderId != settings.Sender.PhoneNumberId ||
            settings.StoredSecret(d.ApplicationId, payload.KeyVersion) is not { Length: > 0 } key ||
            await db.Set<DeliveryItem>().AnyAsync(i => i.DispatchId == d.Id || i.Reference == previous.CallbackReference))
        {
            return null;
        }
        try
        {
            var c = UtilityWire.Open(new UtilityEnvelope(payload.Ciphertext), d.Id.ToString("N"), key);
            return c.ApplicationId == d.ApplicationId && c.TenantId == d.TenantId && c.MessageId == record.MessageId &&
                UtilityWire.Valid(c, now) && MatchesRequest(c, record.PayloadHash) ? c : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or IOException)
        {
            return null;
        }
    }

    private async Task<string?> ValidateRetryAsync(Claim claim, SendUtilityCommand? c, DateTimeOffset now)
    {
        var d = claim.Dispatch;
        if (d.ExpiresAt <= now)
        {
            return "RequestExpired";
        }
        if (c == null || claim.Revision == null || !MatchesRequest(c, claim.Record.PayloadHash, claim) ||
            (d.Variant is "Attachment" or "Image" && (claim.File == null || claim.Media?.MediaId == null ||
                claim.Media.Digest != claim.File.Sha256 || claim.Media.State != "Ready")))
        {
            return "RetryInputUnavailable";
        }
        return await RecheckAsync(c, claim);
    }
}
