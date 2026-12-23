using System.Security.Cryptography;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed partial class UtilityDelivery
{
    private void Queue(SendUtilityCommand c, WhatsAppDispatch d, Binding binding, DateTimeOffset now)
    {
        d.State = "Queued";
        var key = binding.Secret(binding.KeyVersion)!;
        db.Add(new ReadyWork
        {
            DispatchId = d.Id,
            App = d.ApplicationId,
            Merchant = d.TenantId,
            Scope = settings.Scope,
            Due = now,
            KeyVersion = binding.KeyVersion,
            Envelope = UtilityWire.Seal(c, d.Id.ToString("N"), key).Payload
        });
    }

    private static bool CanReview(string? reason) => reason is "BudgetExceeded" or "PricingUnavailable";

    private async Task PaceAsync(WhatsAppDispatch d) =>
        await DeferAsync(d, new AuthorizationResult("ApplicationRateLimited", (await db.NowAsync()).AddSeconds(1)));

    private async Task PauseAsync(WhatsAppDispatch d) =>
        await DeferAsync(d, new AuthorizationResult("SenderPaused", (await db.NowAsync()).AddSeconds(5)));

    private async Task DeferAsync(WhatsAppDispatch d, AuthorizationResult decision)
    {
        var work = await db.Set<ReadyWork>().SingleAsync(x => x.DispatchId == d.Id);
        work.Due = decision.Due!.Value < d.ExpiresAt ? decision.Due.Value : d.ExpiresAt;
        d.State = "Deferred";
        d.Reason = decision.Reason;
        d.NextEligibleAt = work.Due;
        d.Version++;
    }

    private async Task<bool> CoverRetryAsync(SendUtilityCommand c, Claim claim, WhatsAppAttempt previous, WhatsAppAttempt next)
    {
        var decision = await new Authorization(db, settings).AuthorizeAsync(c, next);
        if (decision.Due != null)
        {
            previous.NextEligibleAt = decision.Due;
            return false;
        }
        if (decision.Reason == null)
        {
            return true;
        }
        Complete(claim, "Blocked", decision.Reason, await db.NowAsync());
        await db.Set<ProtectedWhatsAppPayload>().Where(p => p.DispatchId == claim.Dispatch.Id).ExecuteDeleteAsync();
        return false;
    }

    private async Task<string> RotateAsync(string group, IQueryable<string> eligible)
    {
        var cursor = await db.Set<Turn>().FindAsync(settings.Scope, group);
        if (cursor == null)
        {
            cursor = new Turn { Scope = settings.Scope, Group = group };
            db.Add(cursor);
        }
        var last = cursor.Last;
        cursor.Last = await eligible.Distinct().OrderBy(a => string.Compare(a, last) <= 0).ThenBy(a => a).FirstAsync();
        return cursor.Last;
    }

    private async Task<ReadyWork?> PickAsync()
    {
        var now = await db.NowAsync();
        var ready = db.Set<ReadyWork>().Where(w => w.Scope == settings.Scope && w.Due <= now &&
            db.Set<WhatsAppDispatch>().Any(d => d.Id == w.DispatchId &&
                (settings.Rules.Enabled || !d.Governed && d.CredentialVersion != null) && (d.State == "Queued" || d.State == "Deferred")));
        if (!await ready.AnyAsync())
        {
            return null;
        }
        var app = await RotateAsync("", ready.Select(w => w.App));
        ready = ready.Where(w => w.App == app);
        var tenant = await RotateAsync(app, ready.Select(w => w.Merchant));
        return await ready.Where(w => w.Merchant == tenant).OrderBy(w => w.Due).ThenBy(w => w.DispatchId).FirstAsync();
    }

    private async Task<bool> KeyPendingAsync(WhatsAppDispatch d, int version) =>
        d.CredentialVersion.HasValue && d.ExpiresAt > DateTimeOffset.UtcNow &&
        (settings.StoredSecret(d.ApplicationId, version) == null || settings.Route(d.ApplicationId) == null) &&
        await catalog.Credentials.AnyAsync(k => k.ApplicationId == d.ApplicationId && k.Version == version && !k.Revoked);

    private SendUtilityCommand? Open(ReadyWork work, MessageProcessingRecord record)
    {
        if (settings.StoredSecret(work.App, work.KeyVersion) is not { Length: > 0 } key)
        {
            return null;
        }
        try
        {
            var command = UtilityWire.Open(new UtilityEnvelope(work.Envelope), work.DispatchId.ToString("N"), key);
            return command.ApplicationId == work.App && command.TenantId == work.Merchant &&
                MatchesRequest(command, record.PayloadHash) ? command : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException or IOException)
        {
            return null;
        }
    }

    internal async Task<bool> RunNextAsync(CancellationToken token)
    {
        Claim claim;
        SendUtilityCommand? c;
        await using (var tx = await catalog.LockAsync())
        {
            var work = await PickAsync();
            if (work == null)
            {
                return false;
            }
            var d = await db.Set<WhatsAppDispatch>().SingleAsync(x => x.Id == work.DispatchId, token);
            if (await KeyPendingAsync(d, work.KeyVersion))
            {
                await DeferAsync(d, new AuthorizationResult("KeyPending", (await db.NowAsync()).AddSeconds(4)));
                await catalog.CommitAsync(tx);
                return true;
            }
            var record = await db.MessageProcessingRecords.SingleAsync(x => x.Id == d.ProcessingId, token);
            _identity = await IdentitySecret.LoadAsync(db, settings);
            c = Open(work, record);
            var revision = await catalog.Revisions.SingleOrDefaultAsync(r => r.Id == d.RevisionId, token);
            var upload = await db.Set<MediaPreparation>()
                .SingleOrDefaultAsync(x => x.DispatchId == d.Id && x.State != "Retired", token);
            var file = c == null || upload == null ? null : await LookupAsync(c);
            claim = new Claim(d, record, revision, file, upload);
            d.PrepareUntil = (await db.NowAsync()).AddMinutes(3);
            var error = c == null || revision == null || upload != null && file == null
                ? "InputUnavailable" : await RecheckAsync(c, claim);
            if (error == "ApplicationRateLimited")
            {
                await PaceAsync(d);
                await catalog.CommitAsync(tx);
                return true;
            }
            if (error == "SenderPaused")
            {
                await PauseAsync(d);
                await catalog.CommitAsync(tx);
                return true;
            }
            if (error == null && file != null && (file.Sha256 != upload!.Digest || upload.State == "Deleted"))
            {
                error = "DocumentChanged";
            }
            var decision = error == null && settings.Rules.Enabled
                ? await new Authorization(db, settings).AuthorizeAsync(c!, null) : new AuthorizationResult(error);
            if (decision.Due.HasValue)
            {
                await DeferAsync(d, decision);
            }
            else if (decision.Reason != null)
            {
                Complete(claim, "Blocked", decision.Reason, await db.NowAsync());
                if (!CanReview(decision.Reason))
                {
                    db.Remove(work);
                }
            }
            else
            {
                d.NextEligibleAt = null;
                d.State = "Preparing";
                d.Reason = null;
                d.Version++;
            }
            await catalog.CommitAsync(tx);
            if (decision.Reason != null)
            {
                return true;
            }
        }
        var failure = claim.Media?.MediaId == null ? await PrepareAsync(claim, token) : null;
        await SubmitAsync(c!, claim, failure, token);
        return true;
    }
}
