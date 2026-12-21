using System.Text.Json;
using MessageBridge.Application.Persistence;
using MessageBridge.Domain.Processing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Infrastructure.Persistence;

public sealed class MessageProcessingStore(MessageBridgeDbContext dbContext) : IMessageProcessingStore
{
    public async Task<CreateMessageProcessingResult> CreateAsync(
        CreateMessageProcessingRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = DateTimeOffset.UtcNow;
        var record = new MessageProcessingRecord
        {
            Id = Guid.NewGuid(),
            MessageId = request.MessageId,
            ApplicationId = request.ProviderMetadata.GetValueOrDefault("application"),
            TenantId = request.ProviderMetadata.GetValueOrDefault("tenant"),
            CorrelationId = request.ProviderMetadata.GetValueOrDefault("correlation"),
            MessageType = request.MessageType,
            Status = ProcessingStatus.Received,
            PayloadHash = request.PayloadHash,
            Provider = request.Provider,
            ProviderMetadata = CreateMetadataDocument(request.ProviderMetadata),
            AttemptCount = 1,
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.MessageProcessingRecords.Add(record);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return new CreateMessageProcessingResult(CreateMessageProcessingOutcome.Created, ToSnapshot(record));
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            DetachEntries(exception);
            var existing = await GetAsync(request.MessageId, request.MessageType, cancellationToken);
            if (existing is null)
            {
                await Task.Delay(100, cancellationToken);
                existing = await GetRequiredAsync(request.MessageId, request.MessageType, cancellationToken);
            }
            return new CreateMessageProcessingResult(CreateMessageProcessingOutcome.Duplicate, existing);
        }
    }

    public async Task<MessageProcessingSnapshot?> GetAsync(
        string messageId,
        string messageType,
        CancellationToken cancellationToken = default)
    {
        var record = await dbContext.MessageProcessingRecords
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.DispatchScope == null && item.MessageId == messageId && item.MessageType == messageType,
                cancellationToken);

        return record is null ? null : ToSnapshot(record);
    }

    public async Task<MessageProcessingSnapshot> UpdateStatusAsync(
        string messageId,
        string messageType,
        ProcessingStatus status,
        string? failureReason = null,
        CancellationToken cancellationToken = default)
    {
        var record = await dbContext.MessageProcessingRecords.SingleAsync(
            item => item.DispatchScope == null && item.MessageId == messageId && item.MessageType == messageType,
            cancellationToken);

        if (status == ProcessingStatus.Failed && (record.Status is ProcessingStatus.Completed or ProcessingStatus.Rejected
            or ProcessingStatus.Abandoned || await dbContext.Set<WhatsAppDispatch>().AnyAsync(d => d.ProcessingId == record.Id &&
                (d.State == "Accepted" || d.State == "RetryScheduled" || (d.State == "Held" && failureReason != "WhatsApp.Held")),
                cancellationToken)))
        {
            return ToSnapshot(record);
        }
        record.Status = status;
        record.FailureReason = failureReason;
        record.UpdatedAt = DateTimeOffset.UtcNow;
        record.ProcessedAt = status is ProcessingStatus.Completed
            or ProcessingStatus.Failed
            or ProcessingStatus.Abandoned
            or ProcessingStatus.Rejected
            ? record.UpdatedAt
            : null;

        await dbContext.SaveChangesAsync(cancellationToken);
        return ToSnapshot(record);
    }

    private static JsonDocument CreateMetadataDocument(IReadOnlyDictionary<string, string?> metadata)
    {
        return JsonDocument.Parse(JsonSerializer.Serialize(metadata));
    }

    private static void DetachEntries(DbUpdateException exception)
    {
        foreach (var entry in exception.Entries)
        {
            entry.State = EntityState.Detached;
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
    }

    private static MessageProcessingSnapshot ToSnapshot(MessageProcessingRecord record)
    {
        var metadata = JsonSerializer.Deserialize<Dictionary<string, string?>>(
            record.ProviderMetadata.RootElement.GetRawText()) ?? [];

        return new MessageProcessingSnapshot(
            record.Id,
            record.MessageId,
            record.MessageType,
            record.Status,
            record.PayloadHash,
            record.Provider,
            metadata,
            record.FailureReason,
            record.AttemptCount,
            record.CreatedAt,
            record.UpdatedAt,
            record.ProcessedAt);
    }

    private async Task<MessageProcessingSnapshot> GetRequiredAsync(
        string messageId,
        string messageType,
        CancellationToken cancellationToken)
    {
        return await GetAsync(messageId, messageType, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Expected existing processing record for '{messageId}' and '{messageType}'.");
    }
}
