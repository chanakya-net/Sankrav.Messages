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

    // Set only on the request-scoped Admin context after online validation. Never installed for dispatch or machine routes.
    public Func<CancellationToken, Task>? CheckOperatorCommit { get; set; }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (CheckOperatorCommit == null)
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        if (!Database.IsRelational() || Database.CurrentTransaction != null)
        {
            await CheckOperatorCommit(cancellationToken);
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        await using var transaction = await Database.BeginTransactionAsync(cancellationToken);
        await CheckOperatorCommit(cancellationToken);
        var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return count;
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
        Identity.IdentityModel.Configure(modelBuilder);
        modelBuilder.ApplyConfiguration(new MessageProcessingRecordConfiguration());
    }
}
