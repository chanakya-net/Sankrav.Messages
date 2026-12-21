using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MessageBridge.Infrastructure.Identity;

public static class IdentityLock
{
    public static async Task<IDbContextTransaction> BeginAsync(MessageBridgeDbContext db, string scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await AcquireAsync(db, scope, ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public static async Task AcquireAsync(MessageBridgeDbContext db, string scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Database.IsRelational())
        {
            // Leaf lock. Operator commits take it after any business locks. Identity-only work never takes a business lock.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({scope}, 10))", ct);
        }
    }
}
