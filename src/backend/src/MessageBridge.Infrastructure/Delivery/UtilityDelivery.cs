using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Google.Protobuf;
using MessageBridge.Application.Providers;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Infrastructure.Delivery;

internal delegate Task<WhatsAppReceipt> SubmitUtility(WhatsAppMessage message, object template, CancellationToken token);

internal sealed partial class UtilityDelivery(MessageBridgeDbContext db, TemplateCatalog catalog, CatalogSettings settings,
    IPrivateFiles files, MediaClient media, SubmitUtility submit) : IUtilityDelivery
{
    private sealed record Claim(WhatsAppDispatch Dispatch, MessageProcessingRecord Record, Revision? Revision,
        RegisteredFile? File, MediaPreparation? Media);

    public async Task<string> DeliverAsync(UtilityJob job, CancellationToken token)
    {
        var binding = settings.Bindings[job.Application];
        var c = UtilityRoutes.Open(job, binding);
        if (job.Application != c.ApplicationId || !UtilityWire.ValidId(c.MessageId) || !UtilityWire.ValidId(c.TenantId))
        {
            throw new InvalidDataException("Invalid utility scope.");
        }
        if (settings.Rules.Enabled && job.Route != settings.Environment + ":" + UtilityWire.Route(c.ApplicationId))
        {
            throw new InvalidDataException("Invalid utility environment.");
        }
        var (claim, prior) = await IntakeAsync(c, binding);
        if (claim == null)
        {
            return prior!;
        }
        var failure = await PrepareAsync(claim, token);
        return await SubmitAsync(c, claim, failure, token);
    }

    private string _identity = null!;

    private string Digest(byte[] bytes, string? legacyKey = null)
    {
        var prefix = settings.Rules.Enabled && legacyKey == null ? "v2:" : "v1:";
        return prefix + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(legacyKey ?? _identity), bytes));
    }

    private bool MatchesRequest(SendUtilityCommand c, string stored, Claim? claim = null)
    {
        // A pre-governance retry must authenticate both the business request and its pinned revision with the same key.
        bool Matches(string? legacyKey)
        {
            if (stored != RequestHash(c, legacyKey))
            {
                return false;
            }
            if (claim == null)
            {
                return true;
            }
            var pin = $"{stored}:{claim.Dispatch.RevisionId}:{claim.File?.ETag}:{claim.File?.Sha256}";
            return claim.Dispatch.RequestDigest == Digest(Encoding.UTF8.GetBytes(pin), legacyKey);
        }

        return settings.Rules.Enabled && stored.StartsWith("v1:", StringComparison.Ordinal)
            ? settings.Rules.PreviousDigestVariables.Select(Environment.GetEnvironmentVariable)
                .Prepend(settings.Sender.DigestKey).Any(k => k is { Length: >= 32 } && Matches(k))
            : Matches(null);
    }

    private string RequestHash(SendUtilityCommand c, string? legacyKey = null)
    {
        var copy = c.Clone();
        copy.RequestedAtUtc = null;
        copy.ClearCorrelationId();
        if (copy.Document is { DeliveryMode: "" })
        {
            copy.Document.DeliveryMode = "Attachment";
        }
        return Digest(copy.ToByteArray(), legacyKey);
    }

    private MessageProcessingRecord CreateRecord(SendUtilityCommand c, bool valid, string hash, DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            DispatchScope = settings.Scope,
            ApplicationId = c.ApplicationId,
            TenantId = c.TenantId,
            MessageId = c.MessageId,
            MessageType = nameof(SendUtilityCommand),
            CorrelationId = valid ? c.CorrelationId : null,
            Provider = "rabbitmq",
            ProviderMetadata = Reporting.OperationsMetrics.Capture(),
            PayloadHash = hash,
            Status = ProcessingStatus.Processing,
            CreatedAt = now,
            UpdatedAt = now
        };

    private async Task<(Claim?, string?)> IntakeAsync(SendUtilityCommand c, Binding binding)
    {
        await using var tx = await catalog.LockAsync();
        if (!settings.Rules.Enabled && await db.Set<Governance.Allocation>().AnyAsync(p => p.Scope == settings.Scope))
        {
            return (null, "GovernanceRequired");
        }
        _identity = await IdentitySecret.LoadAsync(db, settings);
        var hash = RequestHash(c);
        var previous = await db.MessageProcessingRecords.SingleOrDefaultAsync(x =>
            x.DispatchScope == settings.Scope && x.ApplicationId == c.ApplicationId && x.TenantId == c.TenantId &&
            x.MessageType == nameof(SendUtilityCommand) && x.MessageId == c.MessageId);
        if (previous != null)
        {
            var pin = await db.Set<WhatsAppDispatch>().SingleAsync(x => x.ProcessingId == previous.Id);
            if (pin.Scope == settings.Scope && MatchesRequest(c, previous.PayloadHash))
            {
                return (null, pin.State);
            }
            await db.Set<WhatsAppDispatch>().Where(x => x.Id == pin.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Conflicts, x => x.Conflicts + 1));
            await tx.CommitAsync();
            return (null, "Conflict");
        }
        if (await db.MessageProcessingRecords.AnyAsync(x => (x.DispatchScope == null || !settings.Rules.Enabled) &&
            x.MessageType == nameof(SendUtilityCommand) && x.MessageId == c.MessageId))
        {
            return (null, "LegacyQuarantine");
        }
        var now = await db.NowAsync();
        var valid = UtilityWire.Valid(c, now);
        var record = CreateRecord(c, valid, hash, now);
        db.Add(record);
        var d = new WhatsAppDispatch
        {
            Id = Guid.NewGuid(),
            ProcessingId = record.Id,
            Scope = settings.Scope,
            ApplicationId = c.ApplicationId,
            TenantId = c.TenantId,
            Governed = settings.Rules.Enabled,
            Purpose = valid ? c.TemplateId : null,
            DestinationDigest = Digest(Encoding.UTF8.GetBytes(c.PhoneNumber)),
            TransactionReference = valid ? c.TransactionRef : "invalid",
            TemplateRevision = "unassigned",
            Locale = valid ? c.LanguageCode : "invalid",
            Variant = c.Document == null ? "Text" : c.Document.DeliveryMode.Length == 0 ? "Attachment" : c.Document.DeliveryMode,
            ExpiresAt = valid ? c.ExpiresAtUtc.ToDateTimeOffset() : now,
            Policy = settings.Sender.Mode.ToString(),
            State = "Preparing",
            PrepareUntil = now.AddMinutes(3)
        };
        db.Add(d);
        var claim = new Claim(d, record, null, null, null);
        var result = valid ? await ResolveAsync(c, binding, claim) : (claim, InvalidReason(c, now));
        if (result.Item2 != null)
        {
            Complete(claim, "Blocked", result.Item2, now);
        }
        else if (settings.Rules.Enabled)
        {
            Queue(c, d, binding, now);
            await catalog.CommitAsync(tx);
            return (null, "Queued");
        }
        await catalog.CommitAsync(tx);
        return result.Item2 == null ? result : (null, result.Item2);
    }

    private static string InvalidReason(SendUtilityCommand c, DateTimeOffset now) =>
        c.ExpiresAtUtc?.Seconds <= now.ToUnixTimeSeconds() ? "RequestExpired" : "InvalidComponents";

    private async Task<(Claim, string?)> ResolveAsync(SendUtilityCommand c, Binding binding, Claim claim)
    {
        var d = claim.Dispatch;
        var product = await catalog.Registered.SingleOrDefaultAsync(p => p.ApplicationId == c.ApplicationId);
        if (AccessError(product, c) is string denied)
        {
            return (claim, denied);
        }
        var grants = catalog.Grants.Where(g => g.ApplicationId == c.ApplicationId && g.Key == c.TemplateId &&
            g.Variant == d.Variant && g.Current != null);
        var grant = await grants.SingleOrDefaultAsync(g => g.Locale == c.LanguageCode);
        if (grant?.Current == null)
        {
            return (claim, await grants.AnyAsync() ? "LocaleUnavailable" : "TemplateNotAssigned");
        }
        var r = await catalog.FindAsync(grant.Current.Value);
        if (!catalog.Compatible(r, product!) || !Components.MatchesRequest(c, r) ||
            (c.HasTemplateRevision && c.TemplateRevision != r.Number))
        {
            return (claim, "TemplateUnavailable");
        }
        d.GrantId = grant.Id;
        d.GrantEpoch = grant.Epoch;
        d.RevisionId = r.Id;
        d.TemplateRevision = $"{r.Key}:{r.Number}";
        if (!MerchantMatches(c))
        {
            return (claim, "MerchantMismatch");
        }
        var issue = TemplateSchema.Validate(r.Draft, Components.Map(c), product!.Prefixes);
        if (issue != null)
        {
            return (claim, issue);
        }
        RegisteredFile? file = null;
        if (d.Variant is "Attachment" or "Image")
        {
            file = await LookupAsync(c);
            var error = FileChecks.Check(file, d.Variant, c.Document.Filename, settings);
            if (error != null)
            {
                return (claim, error);
            }
            d.ObjectVersion = file!.ETag;
        }
        d.RequestDigest = Digest(Encoding.UTF8.GetBytes($"{claim.Record.PayloadHash}:{r.Id}:{file?.ETag}:{file?.Sha256}"));
        if (binding.Policy is not ("Allow" or "DenyFinal") || !LivePolicy.Allowed(settings, c, r.Id))
        {
            return (claim, binding.Policy == "Timeout" ? "PolicyTimeout" : "SubmissionBlocked");
        }
        MediaPreparation? upload = null;
        if (file != null)
        {
            upload = new MediaPreparation
            {
                DispatchId = d.Id,
                Sender = settings.Sender.PhoneNumberId,
                Digest = file.Sha256,
                Expires = (await db.NowAsync()).AddHours(1)
            };
            db.Add(upload);
        }
        return (claim with { File = file, Revision = r, Media = upload }, null);
    }

    private string? AccessError(Product? product, SendUtilityCommand c)
    {
        if (product == null || !product.Enabled)
        {
            return settings.Rules.Enabled ? "ApplicationDisabled" : "DocumentDenied";
        }
        return product.Tenants.Contains(c.TenantId) ? null : settings.Rules.Enabled ? "MerchantDenied" : "DocumentDenied";
    }

    internal bool MerchantMatches(SendUtilityCommand c)
    {
        if (!settings.Rules.Enabled)
        {
            return true;
        }
        if (UtilityWire.Category(c) == "AUTHENTICATION")
        {
            // Meta's preset cannot include a merchant field. Still require a configured merchant for this tenant.
            return settings.Rules.Merchants.TryGetValue(c.ApplicationId, out var registered) &&
                registered.TryGetValue(c.TenantId, out var merchantName) && !string.IsNullOrWhiteSpace(merchantName);
        }
        var parameter = settings.Rules.MerchantParameters.GetValueOrDefault(c.TemplateId, "merchant");
        var fields = parameter.StartsWith("header.", StringComparison.Ordinal) ? c.HeaderParameters : c.BodyParameters;
        var fieldName = parameter.StartsWith("header.", StringComparison.Ordinal) ? parameter[7..] : parameter;
        var merchant = fields.Where(p => p.Name == fieldName).ToArray();
        return merchant.Length == 1 && settings.Rules.Merchants.TryGetValue(c.ApplicationId, out var merchants) &&
            merchants.TryGetValue(c.TenantId, out var name) && merchant.All(p => p.Value == name);
    }

    private Task<RegisteredFile?> LookupAsync(SendUtilityCommand c) => db.Set<RegisteredFile>().AsNoTracking()
        .SingleOrDefaultAsync(f => f.Scope == settings.Scope && f.ApplicationId == c.ApplicationId &&
            f.TenantId == c.TenantId && f.ObjectRef == c.Document.ObjectRef);

    private async Task<string?> PrepareAsync(Claim claim, CancellationToken token)
    {
        if (claim.File == null)
        {
            return null;
        }
        try
        {
            var bytes = await files.ReadAsync(claim.File, token);
            var error = FileChecks.Verify(claim.File, claim.Dispatch.Variant!, bytes);
            if (error != null)
            {
                return error;
            }
            var upload = claim.Media!;
            upload.MediaId = await media.UploadAsync(claim.File, bytes, token);
            upload.State = "Ready";
            await db.SaveChangesAsync(CancellationToken.None);
            return null;
        }
        catch (CatalogError e)
        {
            return e.Message;
        }
        catch (RequestFailedException e)
        {
            return e.Status switch { 404 => "DocumentMissing", 412 => "DocumentChanged", _ => "StorageUnavailable" };
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or
            JsonException or Azure.Identity.AuthenticationFailedException or InvalidOperationException)
        {
            return "StorageUnavailable";
        }
    }

    private async Task<string?> RecheckAsync(SendUtilityCommand c, Claim claim)
    {
        var d = claim.Dispatch;
        var now = await db.NowAsync();
        if (d.ExpiresAt <= now)
        {
            return "RequestExpired";
        }
        if (await RecoveryGate.PausedAsync(db, settings))
        {
            return "SenderPaused";
        }
        var product = await catalog.Registered.SingleOrDefaultAsync(p => p.ApplicationId == c.ApplicationId);
        var grant = await catalog.Grants.SingleOrDefaultAsync(g => g.Id == d.GrantId);
        var r = await catalog.FindAsync(d.RevisionId!.Value);
        if (AccessError(product, c) is string denied)
        {
            return denied;
        }
        if (grant == null ||
            grant.Epoch != d.GrantEpoch || grant.Current != d.RevisionId)
        {
            return "TemplateNotAssigned";
        }
        if (!catalog.Compatible(r, product!) || !Components.MatchesRequest(c, r))
        {
            return "TemplateUnavailable";
        }
        if (!MerchantMatches(c))
        {
            return "MerchantMismatch";
        }
        if (!LivePolicy.Allowed(settings, c, r.Id) || settings.Bindings[c.ApplicationId].Policy != "Allow" || d.PrepareUntil <= now)
        {
            return "SubmissionBlocked";
        }
        if (claim.File != null)
        {
            var file = await LookupAsync(c);
            if (file?.ETag != d.ObjectVersion || file?.Sha256 != claim.File.Sha256 || file?.Filename != claim.File.Filename ||
                file?.Length != claim.File.Length || file?.Mime != claim.File.Mime || claim.Media!.Expires <= now)
            {
                return "DocumentChanged";
            }
            return FileChecks.Check(file, d.Variant!, c.Document.Filename, settings);
        }
        return null;
    }

    private async Task<string> SubmitAsync(SendUtilityCommand c, Claim original, string? failure, CancellationToken token)
    {
        db.ChangeTracker.Clear();
        WhatsAppDispatch d;
        var now = await db.NowAsync();
        var attempt = new WhatsAppAttempt
        {
            DispatchId = original.Dispatch.Id,
            Number = 1,
            CallbackReference = Guid.NewGuid(),
            SenderId = settings.Sender.PhoneNumberId,
            StartedAt = now,
            LeaseUntil = now.AddMinutes(2)
        };
        Claim claim;
        object template;
        await using (var tx = await catalog.LockAsync())
        {
            d = await db.Set<WhatsAppDispatch>().SingleAsync(x => x.Id == original.Dispatch.Id);
            if (d.State != "Preparing" || d.Version != original.Dispatch.Version)
            {
                return d.State;
            }
            claim = original with
            {
                Dispatch = d,
                Record = await db.MessageProcessingRecords.SingleAsync(x => x.Id == d.ProcessingId),
                Media = await db.Set<MediaPreparation>().SingleOrDefaultAsync(x => x.DispatchId == d.Id && x.State != "Retired")
            };
            failure ??= await RecheckAsync(c, claim);
            if (failure == null && settings.Rules.Enabled)
            {
                var decision = await new Governance.Authorization(db, settings).AuthorizeAsync(c, attempt);
                if (decision.Due.HasValue)
                {
                    await DeferAsync(d, decision);
                    await catalog.CommitAsync(tx);
                    return d.State;
                }
                failure = decision.Reason;
            }
            if (settings.Rules.Enabled && failure == "SenderPaused")
            {
                await PauseAsync(d);
                await catalog.CommitAsync(tx);
                return d.State;
            }
            if (settings.Rules.Enabled && !CanReview(failure))
            {
                await db.Set<ReadyWork>().Where(x => x.DispatchId == d.Id).ExecuteDeleteAsync();
            }
            if (failure != null)
            {
                Complete(claim, "Blocked", failure, await db.NowAsync());
                await catalog.CommitAsync(tx);
                return failure;
            }
            template = Components.Build(claim.Revision!, Components.Map(c), claim.Media?.MediaId, claim.File?.Filename);
            d.NextEligibleAt = null;
            d.State = "Submitting";
            d.Version++;
            d.SimulatedHold = true;
            claim.Record.AttemptCount = 1;
            db.Add(attempt);
            await catalog.CommitAsync(tx);
        }
        return await PostAsync(c, claim, attempt, template, token);
    }

    private async Task<string> PostAsync(SendUtilityCommand c, Claim claim, WhatsAppAttempt attempt, object template,
        CancellationToken token)
    {
        var message = new WhatsAppMessage(c.MessageId, c.PhoneNumber, claim.Revision!.ProviderName, c.LanguageCode,
            null, c.CorrelationId, c.RequestedAtUtc.ToDateTimeOffset(), attempt.CallbackReference);
        var receipt = await Reporting.OperationsMetrics.SubmitAsync(submit, message, attempt, template, claim.Record, token);
        return await RecordAsync(claim, attempt, receipt, c);
    }

    private static void Complete(Claim claim, string state, string? reason, DateTimeOffset now)
    {
        var d = claim.Dispatch;
        d.NextEligibleAt = null;
        d.State = state;
        d.Reason = reason;
        d.Version++;
        d.SimulatedHold = state == "Held";
        claim.Record.Status = state switch
        {
            "Accepted" or "Simulated" => ProcessingStatus.Completed,
            "Held" => ProcessingStatus.Abandoned,
            _ => ProcessingStatus.Rejected
        };
        claim.Record.FailureReason = reason;
        claim.Record.ProcessedAt = claim.Record.UpdatedAt = now;
        if (claim.Media != null)
        {
            claim.Media.State = state switch
            {
                "Accepted" or "Simulated" => "Used",
                "Held" => "Held",
                _ => claim.Media.MediaId == null ? "NoReceipt" : "Cleanup"
            };
        }
    }

    private async Task<string> RecordAsync(Claim claim, WhatsAppAttempt attempt, WhatsAppReceipt receipt,
        SendUtilityCommand command)
    {
        attempt.Result = receipt.Outcome.ToString();
        attempt.ErrorCode = receipt.ErrorCode;
        attempt.ProviderId = receipt.ProviderId;
        attempt.AcceptedAt = receipt.AcceptedAt;
        attempt.ProviderStatus = receipt.ProviderStatus;
        attempt.ProviderCode = receipt.ProviderCode;
        attempt.ProviderSubcode = receipt.ProviderSubcode;
        attempt.TraceReference = receipt.TraceReference;
        try
        {
            await RecoveryGate.RecordIncidentAsync(db, settings, attempt);
            await FinishAsync(claim, attempt, receipt, command);
            await db.SaveChangesAsync(CancellationToken.None);
            return attempt.Result;
        }
        catch (Exception e) when (e is DbUpdateException or NpgsqlException or TimeoutException)
        {
            db.ChangeTracker.Clear();
            if (await DurableWhatsAppSender.PreserveReceiptAsync(db, attempt))
            {
                return "Accepted";
            }
            await DurableWhatsAppSender.HoldAsync(db, attempt.DispatchId, "ReceiptWriteFailed", CancellationToken.None);
            return await db.Set<WhatsAppDispatch>().Where(d => d.Id == attempt.DispatchId).Select(d => d.State).SingleAsync();
        }
    }
}
