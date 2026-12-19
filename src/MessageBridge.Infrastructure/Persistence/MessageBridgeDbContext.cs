using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Persistence;

public sealed class MessageBridgeDbContext(DbContextOptions<MessageBridgeDbContext> options) : DbContext(options)
{
    // Only design-time contexts own the data source. The runtime container owns its shared instance.
    internal Npgsql.NpgsqlDataSource? OwnedDataSource { get; init; }

    public override void Dispose()
    {
        base.Dispose();
        OwnedDataSource?.Dispose();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (OwnedDataSource is not null)
        {
            await OwnedDataSource.DisposeAsync();
        }
    }

    public DbSet<MessageProcessingRecord> MessageProcessingRecords => Set<MessageProcessingRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        WhatsAppDispatch.Configure(modelBuilder);
        Governance.GovernanceModel.Configure(modelBuilder);
        Reporting.ReportModel.Configure(modelBuilder);
        DeliveryItem.Configure(modelBuilder);
        Catalog.CatalogModel.Configure(modelBuilder);
        modelBuilder.ApplyConfiguration(new MessageProcessingRecordConfiguration());
    }
}
