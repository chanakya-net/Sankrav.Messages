using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Catalog;

public sealed class CatalogSettings
{
    public string Environment { get; set; } = "local";
    public WhatsAppOptions Sender { get; set; } = new();
    public string Scope => $"{Environment}:{Sender.Mode}:{Sender.WabaId}";
    public string[] Locales { get; set; } = ["en-US", "en-GB"];
    public int FreshMinutes { get; set; } = 60;
    public int SyncMinutes { get; set; } = 15;
    public int MaxBytes { get; set; } = 10 * 1024 * 1024;
    public int Limit(string mime) => Math.Min(MaxBytes, (mime == "application/pdf" ? 10 : 5) * 1024 * 1024);
    public string MetaAppId { get; set; } = "";
    public Dictionary<string, Binding> Bindings { get; set; } = [];
    internal System.Collections.Concurrent.ConcurrentDictionary<string, Binding> Runtime { get; } = new(StringComparer.Ordinal);
    internal System.Collections.Concurrent.ConcurrentDictionary<(string App, int Version), string> Archived { get; } = new();
    internal string? StoredSecret(string app, int version) =>
        Route(app)?.Secret(version) ?? Archived.GetValueOrDefault((app, version));
    public string? ActiveSecret(string app, int version) => Runtime.GetValueOrDefault(app)?.Secret(version);
    internal Binding? Route(string app) => Bindings.GetValueOrDefault(app) ?? Runtime.GetValueOrDefault(app);
    internal string[] Routes() => [.. Bindings.Keys, .. Runtime.Keys];
    public Governance.DispatchRules Rules { get; set; } = new();
    public bool ProviderWrites { get; set; }
    public bool Simulation => Sender.Mode == WhatsAppMode.Simulated;

    public static CatalogSettings Load(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var settings = config.GetSection("Utility").Get<CatalogSettings>() ?? new();
        settings.Sender = config.GetSection(WhatsAppOptions.SectionName).Get<WhatsAppOptions>() ?? new();
        if (config.GetSection("Utility:Locales").Get<string[]>() is { Length: > 0 } locales)
        {
            settings.Locales = locales;
        }
        if (settings.SyncMinutes < 1 || settings.SyncMinutes >= settings.FreshMinutes ||
            settings.FreshMinutes > 1440 || settings.MaxBytes <= 0)
        {
            throw new InvalidOperationException("Invalid utility freshness or size limits.");
        }
        if (settings.Sender.Mode == WhatsAppMode.MetaDev &&
            (settings.Environment != "dev" || !settings.Rules.Enabled || settings.Rules.MigrationApplication != null ||
             settings.Bindings.Count != 0 || !Contracts.V2.UtilityWire.ValidId(settings.Rules.Notice) ||
             settings.Sender.DigestKey is not { Length: >= 32 } ||
             !settings.Rules.ConsentUntilEndDate && settings.Rules.ConsentDays is < 1 or > 36500 ||
             settings.Rules.SenderPerSecond <= 0 ||
             settings.Rules.RecipientPerMinute <= 0))
        {
            throw new InvalidOperationException("Dev Meta requires governed application-only routes and explicit consent controls.");
        }
        if (settings.Sender.Mode == WhatsAppMode.MetaLive && (settings.Environment != "production" ||
            !settings.Rules.Enabled || settings.Rules.MigrationApplication != null || !settings.Sender.Live.Identified(settings.Sender)))
        {
            throw new InvalidOperationException("Production requires a dedicated sender and governed routes.");
        }
        return settings;
    }
}

public sealed class Binding
{
    internal Dictionary<int, string> Secrets { get; init; } = [];
    internal bool Managed => Secrets.Count != 0;
    internal string? Secret(int version)
    {
        if (Managed)
        {
            return Secrets.GetValueOrDefault(version);
        }
        var name = version == KeyVersion ? KeyVariable : PreviousKeyVariables.GetValueOrDefault(version);
        return string.IsNullOrEmpty(name) ? null : System.Environment.GetEnvironmentVariable(name);
    }
    public string[] Tenants { get; set; } = [];
    public string[] Prefixes { get; set; } = [];
    public int KeyVersion { get; set; } = 1;
    public Dictionary<int, string> PreviousKeyVariables { get; set; } = [];
    public string KeyVariable { get; set; } = "";
    public string ManifestKeyVariable { get; set; } = "";
    public string RegistrationKeyVariable { get; set; } = "";
    public string Container { get; set; } = "";
    public string Prefix { get; set; } = "";
    public string Policy { get; set; } = "Deny";
}

public sealed class CatalogError(int status, string code, object? details = null, Exception? cause = null) : Exception(code, cause)
{
    public int Status { get; } = status;
    public object? Details { get; } = details;
}

public sealed record DraftEdit(Draft Draft, int Version = 0, string? Sample = null, string? Mime = null);
public sealed record Decision(Guid Revision, string Variant, int Version, string Action, string Reason, DateTimeOffset? Effective);

public sealed partial class TemplateCatalog(MessageBridgeDbContext db, CatalogSettings settings,
    IDataProtectionProvider? libraryKeys = null)
{
    public IQueryable<Revision> Revisions => db.Set<Revision>().Where(r => r.Scope == settings.Scope);
    public IQueryable<Product> Registered => db.Set<Product>().Where(p => p.Scope == settings.Scope);

    internal Task<bool> PricedAsync(string app) => Registered.AnyAsync(p => p.ApplicationId == app && p.UtilityPrice != null);

    public IQueryable<Product> Products => Registered.Where(p => p.Enabled);
    public IQueryable<Grant> Grants => db.Set<Grant>().Where(g => g.Scope == settings.Scope);
    public IQueryable<AuditEntry> History => db.Set<AuditEntry>().Where(a => a.Scope == settings.Scope);
    public IQueryable<CatalogOperation> Operations => db.Set<CatalogOperation>()
        .Where(o => db.Set<Revision>().Any(r => r.Scope == settings.Scope && r.Id == o.RevisionId));

    public async Task<Revision> FindAsync(Guid id) =>
        await Revisions.SingleOrDefaultAsync(r => r.Id == id) ?? throw new CatalogError(404, "Unknown revision");

    // Serialize short catalog changes with the dispatch cutoff. Never span provider or storage I/O.
    // Pass a caller's token only for work that changes nothing. A change must not depend on the caller staying connected.
    public async Task<IDbContextTransaction> LockAsync(CancellationToken token = default)
    {
        var tx = await db.Database.BeginTransactionAsync(token);
        try
        {
            if (db.Database.IsRelational())
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({settings.Scope}, 0))", token);
            }
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    internal async Task CommitAsync(IDbContextTransaction tx)
    {
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal void Audit(Revision r, string actor, string action, string? reason = null, Grant? g = null, Guid? before = null)
    {
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = actor,
            Action = action,
            Reason = reason,
            RevisionId = r.Id,
            Version = g?.Version ?? r.Version,
            ApplicationId = g?.ApplicationId,
            Before = before,
            After = g?.Current
        });
    }

    internal static void Reason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 160 || reason.Contains("://", StringComparison.Ordinal) ||
            reason.Any(char.IsControl))
        {
            throw new CatalogError(400, "Provide a short reason without links or customer details");
        }
    }

    private static void Check(bool condition)
    {
        if (!condition)
        {
            throw new CatalogError(409, "Version or state changed. Reload and compare before retrying.");
        }
    }
}
