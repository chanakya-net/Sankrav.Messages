using MessageBridge.Contracts.V1;
using MessageBridge.Contracts.V2;
using MessageBridge.Domain.Processing;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

// A v1 envelope has no affirmative consent, transaction occurrence or trusted business deadline.
// Preserve a migration receipt only. Never infer these facts or forward it to a message endpoint.
internal sealed class LegacyIntake(MessageBridgeDbContext db, CatalogSettings settings)
{
    internal async Task ReceiveAsync(string application, SendWhatsAppMessageCommand input)
    {
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync();
        var owner = await catalog.Products.SingleOrDefaultAsync(p => p.ApplicationId == application);
        if (!settings.Rules.Enabled || settings.Rules.MigrationApplication != application || owner == null ||
            !owner.Tenants.Contains(input.TenantId) || !UtilityWire.ValidId(input.MessageId))
        {
            throw new InvalidDataException("Quarantine unverified migration input");
        }
        const string type = "LegacyUtilityMigration";
        var exists = await db.MessageProcessingRecords.AnyAsync(r => r.DispatchScope == settings.Scope &&
            r.ApplicationId == application && r.TenantId == input.TenantId && r.MessageType == type && r.MessageId == input.MessageId);
        if (exists)
        {
            return;
        }
        var now = DateTimeOffset.UtcNow;
        db.Add(new MessageProcessingRecord
        {
            Id = Guid.NewGuid(),
            DispatchScope = settings.Scope,
            ApplicationId = application,
            TenantId = input.TenantId,
            MessageType = type,
            MessageId = input.MessageId,
            Status = ProcessingStatus.Rejected,
            FailureReason = "LegacyEvidenceRequired",
            CreatedAt = now,
            UpdatedAt = now,
            ProcessedAt = now
        });
        await catalog.CommitAsync(tx);
    }
}
