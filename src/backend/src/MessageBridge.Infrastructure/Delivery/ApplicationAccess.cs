using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed partial class UtilityDelivery
{
    private int? _version;

    private Task<string?> AccessErrorAsync(Product? product, SendUtilityCommand c, WhatsAppDispatch dispatch) =>
        new ApplicationAccess(db, catalog, settings).CheckAsync(product, c, dispatch);

    private bool CanSubmit(SendUtilityCommand c, WhatsAppDispatch d, DateTimeOffset now) =>
        Providers.LivePolicy.Allowed(settings, c, d.RevisionId!.Value) &&
        settings.Route(c.ApplicationId)?.Policy == "Allow" && d.PrepareUntil > now;
}

internal sealed class ApplicationAccess(MessageBridgeDbContext db, TemplateCatalog catalog, CatalogSettings settings)
{
    // Try the warm keys first, including the overlap key. Only a cache miss can wait for
    // reconciliation. The Worker never requests a Vault operation from the message handler.
    internal static async Task<(byte[] Bytes, int Version, Binding Binding)> OpenEnvelopeAsync(
        MessageBridgeDbContext store, CatalogSettings config, string app, UtilityEnvelope envelope, string route,
        CancellationToken ct)
    {
        while (true)
        {
            var binding = config.Route(app);
            try
            {
                if (binding != null)
                {
                    var bytes = UtilityRoutes.OpenBytes(envelope, route, binding, out var version);
                    return (bytes, version, binding);
                }
            }
            catch (System.Security.Cryptography.CryptographicException) when (binding?.Managed == true)
            {
                // A peer may have activated a new broker credential ahead of this replica.
            }
            var now = await Governance.DispatchTime.NowAsync(store);
            var active = await store.Set<ApplicationKey>().AsNoTracking().Where(k => k.Scope == config.Scope &&
                k.ApplicationId == app && !k.Revoked && (k.Until == null || k.Until > now)).Select(k => k.Version).ToArrayAsync(ct);
            if (active.All(v => binding?.Secret(v) != null))
            {
                throw new System.Security.Cryptography.CryptographicException("Unknown application key.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    internal static async Task<(SendUtilityCommand Command, int Version, Binding Binding)?> OpenAsync(
        MessageBridgeDbContext store, CatalogSettings config, MessageBridge.Application.Templates.UtilityJob job, CancellationToken ct)
    {
        try
        {
            var (bytes, version, binding) = await OpenEnvelopeAsync(store, config, job.Application, new(job.Ciphertext), job.Route, ct);
            var c = SendUtilityCommand.Parser.ParseFrom(bytes);
            if (job.Application != c.ApplicationId || !UtilityWire.ValidId(c.MessageId) || binding.Managed != c.ApplicationOnly ||
                (c.ApplicationOnly ? c.TenantId.Length != 0 : !UtilityWire.ValidId(c.TenantId)))
            {
                throw new InvalidDataException("Invalid utility scope.");
            }
            return (c, version, binding);
        }
        catch (Exception ex) when (!config.Bindings.ContainsKey(job.Application) &&
            ex is System.Security.Cryptography.CryptographicException or InvalidDataException or
                Google.Protobuf.InvalidProtocolBufferException)
        {
            store.Add(new AuditEntry
            {
                Scope = config.Scope,
                ApplicationId = job.Application,
                Actor = "worker",
                Action = "Authentication failed",
                Reason = "Invalid application credentials or envelope"
            });
            await store.SaveChangesAsync(ct);
            return null;
        }
    }

    internal async Task<string?> CheckAsync(Product? product, SendUtilityCommand c, WhatsAppDispatch dispatch)
    {
        if (product == null || !product.Enabled)
        {
            return settings.Rules.Enabled || c.ApplicationOnly ? "ApplicationDisabled" : "DocumentDenied";
        }
        if (!product.Allows(c.TenantId) || c.ApplicationOnly != (product.CredentialVersion > 0))
        {
            return settings.Rules.Enabled ? "MerchantDenied" : "DocumentDenied";
        }
        if (!c.ApplicationOnly)
        {
            return null;
        }
        var now = await Governance.DispatchTime.NowAsync(db);
        if (c.RequestedAtUtc.ToDateTimeOffset() <= product.AcceptAfter ||
            !await catalog.Credentials.AsNoTracking().AnyAsync(k => k.ApplicationId == c.ApplicationId &&
                k.Version == dispatch.CredentialVersion && !k.Revoked &&
                (dispatch.GrantId != null || k.Until == null || k.Until > now)))
        {
            return "CredentialInactive";
        }
        // Rate limits are enforced under the submission lock. Intake queues valid bursts.
        return dispatch.GrantId == null ? null : await LimitAsync(product, c.ApplicationId, now);
    }

    private async Task<string?> LimitAsync(Product product, string app, DateTimeOffset now)
    {
        if (product.PerSecond == null && product.PerDay == null && product.PerMonth == null)
        {
            return null;
        }

        // The dispatch transaction holds the catalog advisory lock across the final check and attempt insert.
        var attempts = from a in db.Set<WhatsAppAttempt>()
                       join d in db.Set<WhatsAppDispatch>() on a.DispatchId equals d.Id
                       where d.ApplicationId == app && d.Scope == settings.Scope
                       select a.StartedAt;
        var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var month = day.AddDays(1 - day.Day);
        if (product.PerSecond is int secondLimit && await attempts.CountAsync(t => t > now.AddSeconds(-1)) >= secondLimit)
        {
            return "ApplicationRateLimited";
        }
        if (product.PerDay is int dayLimit && await attempts.CountAsync(t => t >= day) >= dayLimit ||
            product.PerMonth is int monthLimit && await attempts.CountAsync(t => t >= month) >= monthLimit)
        {
            return "ApplicationLimitReached";
        }
        return null;
    }

}

internal sealed partial class UtilityDelivery
{
    internal bool MerchantMatches(SendUtilityCommand c)
    {
        if (c.ApplicationOnly || !settings.Rules.Enabled)
        {
            return true;
        }
        if (UtilityWire.Category(c) == "AUTHENTICATION")
        {
            // Meta's preset cannot include a merchant field. Still require a configured merchant for this tenant.
            return settings.Rules.Merchants.TryGetValue(c.ApplicationId, out var registered) &&
                registered.TryGetValue(c.TenantId, out var merchantName) && !string.IsNullOrWhiteSpace(merchantName);
        }
        var parameter = settings.Rules.MerchantParameters.GetValueOrDefault(c.TemplateId, "merchant");
        var fields = parameter.StartsWith("header.", StringComparison.Ordinal) ? c.HeaderParameters : c.BodyParameters;
        var fieldName = parameter.StartsWith("header.", StringComparison.Ordinal) ? parameter[7..] : parameter;
        var merchant = fields.Where(p => p.Name == fieldName).ToArray();
        return merchant.Length == 1 && settings.Rules.Merchants.TryGetValue(c.ApplicationId, out var merchants) &&
            merchants.TryGetValue(c.TenantId, out var name) && merchant.All(p => p.Value == name);
    }

}
