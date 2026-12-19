using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V1;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MessageBridge.Infrastructure.Providers;

public sealed class DurableWhatsAppSender(
    IDbContextFactory<MessageBridgeDbContext> factory,
    IDataProtectionProvider protection,
    IOptions<WhatsAppOptions> settings,
    Func<MetaCloudApiSender> createSender) : IWhatsAppMessageSender
{
    public async Task<WhatsAppReceipt> SendAsync(WhatsAppMessage message, string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var options = settings.Value;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var processing = await db.MessageProcessingRecords.AsNoTracking().SingleAsync(r =>
            r.MessageType == nameof(SendWhatsAppMessageCommand) && r.MessageId == message.MessageId &&
            r.TenantId == tenantId && r.ApplicationId != null, cancellationToken);
        var existing = await db.Set<WhatsAppDispatch>().AsNoTracking()
            .SingleOrDefaultAsync(d => d.ProcessingId == processing.Id, cancellationToken);
        if (existing != null)
        {
            return await ReadOutcomeAsync(db, existing.Id, cancellationToken);
        }

        var (dispatch, attempt) = CreateClaim(message, tenantId, processing, options);
        db.Add(dispatch);
        db.Add(attempt);
        ProtectedWhatsAppPayload? payload = null;
        if (options.Mode == WhatsAppMode.MetaTest)
        {
            payload = new ProtectedWhatsAppPayload
            {
                DispatchId = dispatch.Id,
                Ciphertext = protection.CreateProtector("MessageBridge.Retry.v1", dispatch.Id.ToString("N"))
                    .Protect(JsonSerializer.SerializeToUtf8Bytes(message)),
                ExpiresAt = dispatch.ExpiresAt
            };
            db.Add(payload);
        }

        // No transaction spans HTTP. Only the unique claim owner can cross the network boundary.
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return new(WhatsAppOutcome.Held, "WhatsApp.ConcurrentClaim");
        }

        var receipt = await createSender().SendAsync(message with { CallbackReference = attempt.CallbackReference },
            tenantId, cancellationToken);
        dispatch.State = attempt.Result = receipt.Outcome.ToString();
        dispatch.Version++;
        attempt.ProviderId = receipt.ProviderId;
        attempt.AcceptedAt = receipt.AcceptedAt;
        attempt.ProviderStatus = receipt.ProviderStatus;
        attempt.ErrorCode = receipt.ErrorCode;
        attempt.ProviderCode = receipt.ProviderCode;
        attempt.ProviderSubcode = receipt.ProviderSubcode;
        attempt.TraceReference = receipt.TraceReference;
        if (payload != null)
        {
            db.Remove(payload);
        }

        // Finish recording the outcome even when the consumer was cancelled during HTTP.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await db.SaveChangesAsync(deadline.Token);
            return receipt;
        }
        catch (Exception e) when (e is DbUpdateException or NpgsqlException or OperationCanceledException or TimeoutException)
        {
            // A commit may have succeeded. Never overwrite a stored receipt or repeat the POST.
            await using var recovery = await factory.CreateDbContextAsync(CancellationToken.None);
            await HoldAsync(recovery, dispatch.Id, "WhatsApp.ReceiptWriteFailed", CancellationToken.None);
            return await ReadOutcomeAsync(recovery, dispatch.Id, CancellationToken.None);
        }
    }

    private static (WhatsAppDispatch, WhatsAppAttempt) CreateClaim(
        WhatsAppMessage message, string tenantId, MessageProcessingRecord processing, WhatsAppOptions options)
    {
        var now = DateTimeOffset.UtcNow;
        var dispatch = new WhatsAppDispatch
        {
            Id = Guid.NewGuid(),
            ProcessingId = processing.Id,
            ApplicationId = processing.ApplicationId!,
            TenantId = tenantId,
            TransactionReference = message.MessageId,
            DestinationDigest = options.Mode == WhatsAppMode.MetaTest
                ? "v1:" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.DigestKey!),
                    Encoding.UTF8.GetBytes(message.RecipientPhoneNumber)))
                : "withheld",
            TemplateRevision = message.TemplateName + ":1",
            Locale = message.TemplateLanguage,
            Policy = options.Mode.ToString(),
            ExpiresAt = message.RequestedAtUtc.AddDays(1)
        };
        var attempt = new WhatsAppAttempt
        {
            DispatchId = dispatch.Id,
            Number = 1,
            CallbackReference = Guid.NewGuid(),
            SenderId = options.PhoneNumberId,
            StartedAt = now,
            LeaseUntil = now.AddSeconds(options.TimeoutSeconds + 60)
        };
        return (dispatch, attempt);
    }

    private static async Task<WhatsAppReceipt> ReadOutcomeAsync(MessageBridgeDbContext db, Guid id, CancellationToken token)
    {
        var attempt = await db.Set<WhatsAppAttempt>().AsNoTracking()
            .SingleAsync(a => a.DispatchId == id && a.Number == 1, token);
        return Enum.TryParse<WhatsAppOutcome>(attempt.Result, out var state)
            ? new(state, attempt.ErrorCode, attempt.ProviderId, attempt.AcceptedAt, attempt.ProviderStatus,
                attempt.ProviderCode, attempt.ProviderSubcode, attempt.TraceReference)
            : new(WhatsAppOutcome.Held, "WhatsApp.Uncertain");
    }

    internal static async Task HoldAsync(MessageBridgeDbContext db, Guid dispatchId, string code, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var changed = await db.Set<WhatsAppDispatch>()
            .Where(d => d.Id == dispatchId && d.State == "Submitting")
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.State, "Held")
                .SetProperty(d => d.Version, d => d.Version + 1), token);
        if (changed == 1)
        {
            await db.Set<WhatsAppAttempt>().Where(a => a.DispatchId == dispatchId && a.Result == "Submitting")
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Result, "Held").SetProperty(a => a.ErrorCode, code), token);
            var typed = db.Set<WhatsAppDispatch>().Where(d => d.Id == dispatchId && d.Scope != null);
            await typed.ExecuteUpdateAsync(u => u.SetProperty(d => d.Reason, code), token);
            await db.MessageProcessingRecords.Where(record => typed.Any(d => d.ProcessingId == record.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(record => record.Status, Domain.Processing.ProcessingStatus.Abandoned)
                    .SetProperty(record => record.FailureReason, code)
                    .SetProperty(record => record.ProcessedAt, DateTimeOffset.UtcNow), token);
            await db.Set<Catalog.MediaPreparation>().Where(m => m.DispatchId == dispatchId)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.State, "Held"), token);
            await db.Set<ProtectedWhatsAppPayload>().Where(p => p.DispatchId == dispatchId).ExecuteDeleteAsync(token);
        }
        await transaction.CommitAsync(token);
    }
}
