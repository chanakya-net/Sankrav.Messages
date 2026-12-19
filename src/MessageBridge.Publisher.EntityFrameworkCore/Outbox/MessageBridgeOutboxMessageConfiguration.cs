using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MessageBridge.Publisher.EntityFrameworkCore.Outbox;

public sealed class MessageBridgeOutboxMessageConfiguration : IEntityTypeConfiguration<MessageBridgeOutboxMessage>
{
    public void Configure(EntityTypeBuilder<MessageBridgeOutboxMessage> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("MessageBridgeOutboxMessages");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.MessageId).IsRequired();
        builder.Property(x => x.CorrelationId).IsRequired();
        builder.Property(x => x.ExchangeName).IsRequired();
        builder.Property(x => x.RoutingKey).IsRequired();
        builder.Property(x => x.Headers).IsRequired();
        builder.Property(x => x.Payload).IsRequired();
        builder.Property(x => x.CreatedAtUtc).IsRequired();
        builder.Property(x => x.PublishedAtUtc);

        builder.Property(x => x.LeaseId).IsConcurrencyToken();
        builder.Property(x => x.PublishedAtUtc).IsConcurrencyToken();
        builder.HasIndex(x => new { x.PublishedAtUtc, x.NextAttemptUtc, x.LeaseUntilUtc });
        builder.HasIndex(x => x.MessageId).IsUnique().HasFilter("\"DispatchScope\" IS NULL");
        builder.HasIndex(x => new { x.DispatchScope, x.MessageId }).IsUnique();
        builder.HasIndex(x => new { x.PublishedAtUtc, x.CreatedAtUtc });
        builder.HasIndex(x => x.CreatedAtUtc);
    }
}
