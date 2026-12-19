using System.Security.Cryptography;
using System.Text;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

// Rotate the wrapping key without needing the phone numbers of dormant or suppressed recipients.
internal sealed class IdentitySecret
{
    public required string Scope { get; init; }
    public required byte[] Wrapped { get; set; }
    public required string Version { get; set; }

    private static string WrappingKey(string key) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), "dispatch-identity-wrap"u8));

    private static string CurrentKey(CatalogSettings settings) => settings.Sender.DigestKey is { Length: >= 32 } key
        ? key : throw new InvalidOperationException("Missing identity key");

    private static string KeyVersion(string key) => ContactPolicy.Token(key, "dispatch-identity-version")[..16];

    private static IdentitySecret Wrap(string scope, byte[] secret, string key) => new()
    {
        Scope = scope,
        Version = KeyVersion(key),
        Wrapped = UtilityWire.Protect(secret, "identity:" + scope, WrappingKey(key)).Payload
    };

    private byte[] Unwrap(CatalogSettings settings)
    {
        var key = settings.Rules.PreviousDigestVariables.Select(Environment.GetEnvironmentVariable)
            .Prepend(CurrentKey(settings)).FirstOrDefault(k => k is { Length: >= 32 } && KeyVersion(k) == Version)
            ?? throw new InvalidOperationException("Identity key overlap required");
        return UtilityWire.Unprotect(new(Wrapped), "identity:" + Scope, WrappingKey(key));
    }

    private static async Task<IdentitySecret> LockedAsync(MessageBridgeDbContext db, CatalogSettings settings)
    {
        var scope = settings.Scope;
        if (db.Database.IsRelational())
        {
            if (db.Database.CurrentTransaction == null)
            {
                throw new InvalidOperationException("Identity initialization requires a transaction");
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({scope}, 9))");
        }
        var row = await db.Set<IdentitySecret>().SingleOrDefaultAsync(x => x.Scope == scope);
        if (row != null)
        {
            return row;
        }
        if (await db.Set<ContactFact>().AnyAsync(x => x.Scope == scope))
        {
            throw new InvalidOperationException("Missing identity material");
        }
        row = Wrap(scope, RandomNumberGenerator.GetBytes(32), CurrentKey(settings));
        db.Add(row);
        return row;
    }

    internal static async Task<string> LoadAsync(MessageBridgeDbContext db, CatalogSettings settings)
    {
        if (!settings.Rules.Enabled)
        {
            return CurrentKey(settings);
        }
        var row = await db.Set<IdentitySecret>().FindAsync(settings.Scope) ?? await LockedAsync(db, settings);
        return Convert.ToBase64String(row.Unwrap(settings));
    }

    internal static async Task<bool> RotateAsync(MessageBridgeDbContext db, CatalogSettings settings)
    {
        var row = await LockedAsync(db, settings);
        var key = CurrentKey(settings);
        var secret = row.Unwrap(settings);
        if (row.Version == KeyVersion(key))
        {
            return false;
        }
        var replacement = Wrap(settings.Scope, secret, key);
        row.Wrapped = replacement.Wrapped;
        row.Version = replacement.Version;
        return true;
    }
}

internal static class DispatchTime
{
    internal static Task<DateTimeOffset> NowAsync(this MessageBridgeDbContext db) =>
        db.Database.IsRelational()
            ? db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """).SingleAsync()
            : Task.FromResult(DateTimeOffset.UtcNow);
}
