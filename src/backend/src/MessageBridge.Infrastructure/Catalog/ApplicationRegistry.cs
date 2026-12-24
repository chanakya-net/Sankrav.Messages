using System.Security.Cryptography;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Catalog;

public sealed record ApplicationEdit(string Name, string Description, bool Enabled, string Reason,
    int? PerSecond = null, int? PerDay = null, int? PerMonth = null, string[]? Prefixes = null, int Version = 0, int SettingsVersion = 0)
{
    /// <summary>Required when creating an application. Omit it on an edit to keep the current prices and balance.</summary>
    public Governance.ApplicationPricing? Pricing { get; init; }
}
public sealed record CredentialChange(int Version, string Reason);
public sealed record Handoff(string App, string Environment, int Version, string BrokerUser, string BrokerPassword,
    string EncryptionKey, string ManifestToken, string ControlToken)
{
    public override string ToString() => $"{App} credentials v{Version}";
}

public sealed partial class TemplateCatalog
{
    public IQueryable<ApplicationKey> Credentials => db.Set<ApplicationKey>().Where(k => k.Scope == settings.Scope);

    public async Task<Handoff?> ManageAsync(string app, ApplicationEdit edit, string action, string actor,
        IApplicationProtector protector, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(protector);
        Reason(edit.Reason);
        if (!UtilityWire.ValidApp(app) || settings.Bindings.ContainsKey(app) || app == "metatest")
        {
            throw new CatalogError(400, "Choose a unique lowercase ID starting with a letter, up to 40 characters.");
        }
        var create = action == "create";
        var issue = create || action == "rotate";
        if (create || action == "edit")
        {
            ValidateEdit(edit);
        }
        var version = checked(edit.Version + 1);
        var handoff = issue ? new Handoff(app, settings.Environment, version, "mb-" + Guid.NewGuid().ToString("N"),
            Token(), Token(), Token(), Token()) : null;
        // Do not hold the dispatch lock during a remote wrapping operation.
        var key = handoff == null ? null : await ProtectAsync(handoff, protector, ct);
        await using var tx = await LockAsync();
        var product = await Registered.SingleOrDefaultAsync(p => p.ApplicationId == app, ct);
        if (create)
        {
            if (product != null || edit.Version != 0)
            {
                throw new CatalogError(409, "This application ID is already registered.");
            }
            product = new Product { Scope = settings.Scope, ApplicationId = app, Enabled = edit.Enabled };
            db.Add(product);
        }
        if (product == null || !create && product.CredentialVersion == 0 || product.CredentialVersion != edit.Version)
        {
            throw new CatalogError(409, "Application changed. Refresh and try again.");
        }
        var now = DateTimeOffset.UtcNow;
        if (create || action == "edit")
        {
            Apply(product, edit);
            await new Governance.ApplicationPrices(db, settings).SaveAsync(product, edit.Pricing, actor, edit.Reason);
        }
        else if (action is "rotate" or "revoke")
        {
            await RetireAsync(app, action, now, ct);
            if (action == "revoke")
            {
                product.Enabled = false;
            }
        }
        else
        {
            throw new CatalogError(400, "Unknown application operation.");
        }
        if (key != null)
        {
            product.CredentialVersion = version;
            db.Add(key);
        }
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = actor,
            ApplicationId = app,
            Version = product.CredentialVersion,
            Action = "Application " + action,
            Reason = edit.Reason
        });
        await CommitAsync(tx);
        return handoff;
    }

    private static void Apply(Product product, ApplicationEdit edit)
    {
        if (product.SettingsVersion != edit.SettingsVersion)
        {
            throw new CatalogError(409, "Settings changed. Refresh and try again.");
        }
        product.SettingsVersion++;
        product.DisplayName = edit.Name.Trim();
        product.Description = edit.Description.Trim();
        product.PerSecond = edit.PerSecond;
        product.PerDay = edit.PerDay;
        product.PerMonth = edit.PerMonth;
        product.Prefixes = (edit.Prefixes ?? []).Distinct(StringComparer.Ordinal).ToArray();
    }

    private async Task RetireAsync(string app, string action, DateTimeOffset now, CancellationToken ct)
    {
        var previous = await Credentials.Where(k => k.ApplicationId == app && !k.Revoked).ToListAsync(ct);
        foreach (var old in previous)
        {
            if (action == "revoke")
            {
                old.Revoked = true;
            }
            else
            {
                old.Until ??= now.AddMinutes(15);
            }
        }
    }

    private static string Token() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static void ValidateEdit(ApplicationEdit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.Name) || edit.Name.Length > 80 || edit.Name.Any(char.IsControl) ||
            edit.Description == null || edit.Description.Length > 240 || edit.Description.Any(char.IsControl) ||
            edit.PerSecond is < 1 or > 100000 || edit.PerDay is < 1 || edit.PerMonth is < 1 ||
            edit.PerDay > edit.PerMonth || edit.Prefixes is { Length: > 20 } ||
            edit.Prefixes?.Any(p => !TemplateSchema.Trusted(p, edit.Prefixes)) == true)
        {
            throw new CatalogError(400, "Check the name, positive limits, and HTTPS prefixes ending with a slash.");
        }
    }

    private async Task<ApplicationKey> ProtectAsync(Handoff h, IApplicationProtector protector, CancellationToken ct)
    {
        var key = new ApplicationKey
        {
            Scope = settings.Scope,
            ApplicationId = h.App,
            Version = h.Version,
            BrokerUser = h.BrokerUser,
            ReadHash = ApplicationKey.Hash(h.ManifestToken),
            ControlHash = ApplicationKey.Hash(h.ControlToken),
            BrokerHash = ApplicationKey.PasswordHash(h.BrokerPassword),
            Master = protector.Master,
            Created = DateTimeOffset.UtcNow,
            Wrapped = []
        };
        var material = new byte[64];
        key.Context().CopyTo(material, 0);
        Convert.TryFromBase64String(h.EncryptionKey, material.AsSpan(32), out _);
        try
        {
            key.Wrapped = await protector.WrapAsync(material, ct);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
    }

    public async Task<string?> IdentifyAsync(string token, bool control)
    {
        var hash = ApplicationKey.Hash(token);
        var now = DateTimeOffset.UtcNow;
        return await Credentials.AsNoTracking()
            .Where(k => !k.Revoked && (k.Until == null || k.Until > now) && (control ? k.ControlHash == hash : k.ReadHash == hash))
            .Select(k => k.ApplicationId).SingleOrDefaultAsync();
    }
}
