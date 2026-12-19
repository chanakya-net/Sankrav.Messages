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
        var c = UtilityWire.Open(new UtilityEnvelope(job.Ciphertext), job.Route,
            Environment.GetEnvironmentVariable(binding.KeyVariable)!);
        if (job.Application != c.ApplicationId || !UtilityWire.ValidId(c.MessageId) || !UtilityWire.ValidId(c.TenantId))
        {
            throw new InvalidDataException("Invalid utility scope.");
        }
        var (claim, prior) = await IntakeAsync(c, binding);
        if (claim == null)
        {
            return prior!;
        }
        var failure = await PrepareAsync(claim, token);
        return await SubmitAsync(c, claim, failure, token);
    }

    private string Digest(byte[] bytes) =>
        "v1:" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.Sender.DigestKey!), bytes));

    private string RequestHash(SendUtilityCommand c)
    {
        var copy = c.Clone();
        copy.RequestedAtUtc = null;
        copy.ClearCorrelationId();
        if (copy.Document is { DeliveryMode: "" })
        {
            copy.Document.DeliveryMode = "Attachment";
        }
        return Digest(copy.ToByteArray());
    }

    private async Task<(Claim?, string?)> IntakeAsync(SendUtilityCommand c, Binding binding)
    {
        await using var tx = await catalog.LockAsync();
        var hash = RequestHash(c);
        var previous = await db.MessageProcessingRecords.SingleOrDefaultAsync(x =>
            x.MessageType == nameof(SendUtilityCommand) && x.MessageId == c.MessageId);
        if (previous != null)
        {
            var pin = await db.Set<WhatsAppDispatch>().SingleAsync(x => x.ProcessingId == previous.Id);
            if (pin.Scope == settings.Scope && previous.PayloadHash == hash)
            {
                return (null, pin.State);
            }
            await db.Set<WhatsAppDispatch>().Where(x => x.Id == pin.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Conflicts, x => x.Conflicts + 1));
            await tx.CommitAsync();
            return (null, "Conflict");
        }
        var now = DateTimeOffset.UtcNow;
        var valid = UtilityWire.Valid(c, now);
        var record = new MessageProcessingRecord
        {
            Id = Guid.NewGuid(),
            ApplicationId = c.ApplicationId,
            TenantId = c.TenantId,
            MessageId = c.MessageId,
            MessageType = nameof(SendUtilityCommand),
            CorrelationId = valid ? c.CorrelationId : null,
            Provider = "rabbitmq",
            PayloadHash = hash,
            Status = ProcessingStatus.Processing,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Add(record);
        var d = new WhatsAppDispatch
        {
            Id = Guid.NewGuid(),
            ProcessingId = record.Id,
            Scope = settings.Scope,
            ApplicationId = c.ApplicationId,
            TenantId = c.TenantId,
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
            Complete(claim, "Blocked", result.Item2);
        }
        await catalog.CommitAsync(tx);
        return result.Item2 == null ? result : (null, result.Item2);
    }

    private static string InvalidReason(SendUtilityCommand c, DateTimeOffset now) =>
        c.ExpiresAtUtc?.Seconds <= now.ToUnixTimeSeconds() ? "RequestExpired" : "InvalidComponents";

    private async Task<(Claim, string?)> ResolveAsync(SendUtilityCommand c, Binding binding, Claim claim)
    {
        var d = claim.Dispatch;
        var product = await catalog.Products.SingleOrDefaultAsync(p => p.ApplicationId == c.ApplicationId);
        if (product == null || !product.Tenants.Contains(c.TenantId))
        {
            return (claim, "DocumentDenied");
        }
        var grants = catalog.Grants.Where(g => g.ApplicationId == c.ApplicationId && g.Key == c.TemplateId &&
            g.Variant == d.Variant && g.Current != null);
        var grant = await grants.SingleOrDefaultAsync(g => g.Locale == c.LanguageCode);
        if (grant?.Current == null)
        {
            return (claim, await grants.AnyAsync() ? "LocaleUnavailable" : "TemplateNotAssigned");
        }
        var r = await catalog.FindAsync(grant.Current.Value);
        if (!catalog.Compatible(r, product) || (c.HasTemplateRevision && c.TemplateRevision != r.Number))
        {
            return (claim, "TemplateUnavailable");
        }
        d.GrantId = grant.Id;
        d.GrantEpoch = grant.Epoch;
        d.RevisionId = r.Id;
        d.TemplateRevision = $"{r.Key}:{r.Number}";
        var issue = TemplateSchema.Validate(r.Draft, Components.Map(c), product.Prefixes);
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
        if (binding.Policy is not ("Allow" or "DenyFinal") || !Allowed(c))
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
                Expires = DateTimeOffset.UtcNow.AddHours(1)
            };
            db.Add(upload);
        }
        return (claim with { File = file, Revision = r, Media = upload }, null);
    }

    private bool Allowed(SendUtilityCommand c) => settings.Simulation ||
        (settings.Sender.Mode == WhatsAppMode.MetaTest && c.PhoneNumber == settings.Sender.AllowedTestRecipient &&
            new WhatsAppOptionsValidator().Validate(null, settings.Sender).Succeeded);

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
        if (await RecoveryGate.PausedAsync(db, settings))
        {
            return "SenderPaused";
        }
        var product = await catalog.Products.SingleOrDefaultAsync(p => p.ApplicationId == c.ApplicationId);
        var grant = await catalog.Grants.SingleOrDefaultAsync(g => g.Id == d.GrantId);
        var r = await catalog.FindAsync(d.RevisionId!.Value);
        if (product == null || !product.Tenants.Contains(c.TenantId) || grant == null ||
            grant.Epoch != d.GrantEpoch || grant.Current != d.RevisionId)
        {
            return "TemplateNotAssigned";
        }
        if (!catalog.Compatible(r, product))
        {
            return "TemplateUnavailable";
        }
        if (d.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return "RequestExpired";
        }
        if (!Allowed(c) || settings.Bindings[c.ApplicationId].Policy != "Allow" || d.PrepareUntil <= DateTimeOffset.UtcNow)
        {
            return "SubmissionBlocked";
        }
        if (claim.File != null)
        {
            var file = await LookupAsync(c);
            if (file?.ETag != d.ObjectVersion || file?.Sha256 != claim.File.Sha256 || file?.Filename != claim.File.Filename ||
                file?.Length != claim.File.Length || file?.Mime != claim.File.Mime || claim.Media!.Expires <= DateTimeOffset.UtcNow)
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
        var attempt = new WhatsAppAttempt
        {
            DispatchId = original.Dispatch.Id,
            Number = 1,
            CallbackReference = Guid.NewGuid(),
            SenderId = settings.Sender.PhoneNumberId,
            StartedAt = DateTimeOffset.UtcNow,
            LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(2)
        };
        Claim claim;
        object template;
        await using (var tx = await catalog.LockAsync())
        {
            d = await db.Set<WhatsAppDispatch>().SingleAsync(x => x.Id == original.Dispatch.Id);
            if (d.State != "Preparing")
            {
                return d.State;
            }
            claim = original with
            {
                Dispatch = d,
                Record = await db.MessageProcessingRecords.SingleAsync(x => x.Id == d.ProcessingId),
                Media = await db.Set<MediaPreparation>().SingleOrDefaultAsync(x => x.DispatchId == d.Id)
            };
            failure ??= await RecheckAsync(c, claim);
            if (failure != null)
            {
                Complete(claim, "Blocked", failure);
                await catalog.CommitAsync(tx);
                return failure;
            }
            template = Components.Build(claim.Revision!, Components.Map(c), claim.Media?.MediaId, claim.File?.Filename);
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
        var receipt = await submit(message, template, token);
        return await RecordAsync(claim, attempt, receipt, c);
    }

    private static void Complete(Claim claim, string state, string? reason)
    {
        var d = claim.Dispatch;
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
        claim.Record.ProcessedAt = claim.Record.UpdatedAt = DateTimeOffset.UtcNow;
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
