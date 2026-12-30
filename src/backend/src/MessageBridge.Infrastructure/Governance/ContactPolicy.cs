using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

public sealed class ContactPolicy(MessageBridgeDbContext db, CatalogSettings settings)
{
    internal static string Token(string key, string value) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(value)));

    private string Recipient(string key, string phone) =>
        Token(key, settings.Sender.PhoneNumberId + ":" + phone);

    private async Task LockRecipientAsync(string recipient)
    {
        if (db.Database.IsRelational() && db.Database.CurrentTransaction != null)
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({recipient}, 8))");
        }
    }

    public async Task RotateAsync(string actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (!settings.Rules.Enabled)
        {
            throw new CatalogError(409, "Governance disabled");
        }
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync();
        var changed = await IdentitySecret.RotateAsync(db, settings);
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = actor,
            Action = changed ? "Identity key rotated" : "Identity key verified"
        });
        await catalog.CommitAsync(tx);
    }

    internal static bool Phone(string phone) => phone is { Length: >= 8 and <= 16 } && phone[0] == '+' &&
        phone[1] != '0' && phone.Skip(1).All(char.IsAsciiDigit);

    private static bool ValidScope(ContactUpdate input, Product product)
    {
        if (input.Kind == "Withdraw" && input.Purpose == "*")
        {
            return input.Tenant == "*" || product.Allows(input.Tenant);
        }
        return input.Kind is "Grant" or "Withdraw" or "Cancel" &&
            product.Allows(input.Tenant) && UtilityWire.ValidId(input.Purpose);
    }

    public async Task UpdateAsync(string app, ContactUpdate input, int? version = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync();
        var now = await db.NowAsync();
        var product = await db.Set<Product>().SingleOrDefaultAsync(x => x.Scope == settings.Scope && x.ApplicationId == app);
        if (!settings.Rules.Enabled || product == null || !ValidScope(input, product) ||
            !UtilityWire.ValidId(input.EventId) || !UtilityWire.ValidId(input.Reference) ||
            input.Effective > now || input.Effective == default || input.Kind != "Cancel" && !Phone(input.Recipient))
        {
            throw new CatalogError(400, "Invalid contact update");
        }
        if (!product.Enabled && input.Kind == "Grant")
        {
            throw new CatalogError(403, "Product disabled");
        }
        if (!await ActiveAsync(catalog, app, version, now))
        {
            throw new CatalogError(403, "Credential inactive");
        }
        ValidateEvidence(input, now);
        var id = JsonSerializer.Serialize(new[] { app, input.EventId });
        var key = await IdentitySecret.LoadAsync(db, settings);
        var hash = Token(key, JsonSerializer.Serialize(input));
        var previous = await db.Set<ContactFact>().FindAsync(settings.Scope, id);
        if (previous != null)
        {
            if (previous.Fingerprint != hash)
            {
                throw new CatalogError(409, "Conflicting control event");
            }
            return;
        }
        var late = input.Kind == "Cancel" && await db.Set<WhatsAppDispatch>().AnyAsync(d => d.Scope == settings.Scope &&
            d.ApplicationId == app && d.TenantId == input.Tenant &&
            d.TransactionReference == input.Reference && d.Purpose == input.Purpose &&
            db.Set<WhatsAppAttempt>().Any(a => a.DispatchId == d.Id));
        db.Add(new ContactFact
        {
            Event = id,
            Scope = settings.Scope,
            App = app,
            Tenant = input.Tenant,
            Purpose = input.Purpose,
            Kind = input.Kind,
            Reference = input.Reference,
            Fingerprint = hash,
            Effective = input.Effective.ToUniversalTime(),
            Until = input.Until?.ToUniversalTime(),
            Notice = input.Notice,
            Source = input.Source,
            Renewal = input.Renewal,
            Recipient = input.Kind == "Cancel" ? "" : Recipient(key, input.Recipient),
            Recorded = now,
            Late = late
        });
        await catalog.CommitAsync(tx);
    }

    private static async Task<bool> ActiveAsync(TemplateCatalog catalog, string app, int? version, DateTimeOffset now) =>
        !version.HasValue || await catalog.Credentials.AnyAsync(k => k.ApplicationId == app && k.Version == version &&
            !k.Revoked && (k.Until == null || k.Until > now));

    private void ValidateEvidence(ContactUpdate input, DateTimeOffset now)
    {
        if (input.Kind == "Grant" && (input.Notice != settings.Rules.Notice || !UtilityWire.ValidId(input.Notice) ||
            !UtilityWire.ValidId(input.Source) || input.Until == null || input.Until <= now))
        {
            throw new CatalogError(400, "Invalid evidence");
        }
    }

    internal async Task<string?> CheckAsync(SendUtilityCommand c, DateTimeOffset now)
    {
        var rules = settings.Rules;
        var facts = db.Set<ContactFact>().Where(x => x.Scope == settings.Scope);
        if (rules.LinkedTemplates.Contains(c.TemplateId) && rules.Issuers.GetValueOrDefault(c.TransactionRef) != c.ApplicationId)
        {
            return "IssuerDenied";
        }
        if (await facts.AnyAsync(x => x.App == c.ApplicationId && x.Tenant == c.TenantId &&
            x.Kind == "Cancel" && x.Purpose == c.TemplateId && x.Reference == c.TransactionRef))
        {
            return "Cancelled";
        }
        var key = await IdentitySecret.LoadAsync(db, settings);
        var recipient = Recipient(key, c.PhoneNumber);
        await LockRecipientAsync(recipient);
        var stop = await BarrierAsync(c.ApplicationId, c.TenantId, c.TemplateId, recipient, key);
        var grants = facts.Where(x => x.App == c.ApplicationId && x.Tenant == c.TenantId && x.Purpose == c.TemplateId &&
            x.Recipient == recipient && x.Kind == "Grant" && x.Reference == c.ConsentRef);
        var grant = await grants.OrderByDescending(x => x.Effective).FirstOrDefaultAsync();
        if (stop != null && (grant == null || grant.Effective <= stop.Recorded || grant.Renewal != stop.Renewal ||
            await grants.AnyAsync(x => x.Recorded <= stop.Recorded)))
        {
            return "Suppressed";
        }
        return ValidateGrant(grant, rules, now);
    }

    public sealed record Lookup(string Tenant, string Purpose, string Recipient);
    public sealed record Barrier(string Renewal, DateTimeOffset Recorded);

    public async Task<Barrier?> RenewalAsync(string app, Lookup query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync(token);
        var product = await catalog.Products.SingleOrDefaultAsync(x => x.ApplicationId == app);
        if (!settings.Rules.Enabled || product == null || !product.Allows(query.Tenant) ||
            !UtilityWire.ValidId(query.Purpose) || !Phone(query.Recipient))
        {
            throw new CatalogError(400, "Invalid renewal scope");
        }
        var key = await IdentitySecret.LoadAsync(db, settings);
        var recipient = Recipient(key, query.Recipient);
        // A newly assigned purpose can opt in for the first time after a shared sender stop.
        if (!await catalog.Grants.AnyAsync(g => g.ApplicationId == app && g.Key == query.Purpose && g.Current != null) &&
            !await db.Set<ContactFact>().AnyAsync(x => x.Scope == settings.Scope && x.App == app &&
            x.Tenant == query.Tenant && x.Purpose == query.Purpose && x.Recipient == recipient && x.Kind == "Grant"))
        {
            throw new CatalogError(404, "Unknown permission");
        }
        return await BarrierAsync(app, query.Tenant, query.Purpose, recipient, key);
    }

    private async Task<Barrier?> BarrierAsync(string app, string tenant, string purpose, string recipient, string key)
    {
        // Bind the renewal to all events in each independent scope, including equal-time withdrawals.
        var events = await db.Set<ContactFact>().Where(x => x.Scope == settings.Scope &&
            x.Recipient == recipient && x.Kind == "Withdraw" && (x.App == "" || x.App == app &&
                (x.Tenant == "*" || x.Tenant == tenant && (x.Purpose == "*" || x.Purpose == purpose))))
            .OrderBy(x => x.Event).Select(x => new { x.Event, x.Recorded }).ToListAsync();
        if (events.Count == 0)
        {
            return null;
        }
        var binding = JsonSerializer.Serialize(new { app, tenant, purpose, recipient, events });
        return new Barrier(Token(key, binding), events.Max(x => x.Recorded));
    }

    private static string? ValidateGrant(ContactFact? grant, DispatchRules rules, DateTimeOffset now)
    {
        // A grant without an end date is never valid, so that turning off the age limit cannot make it permanent.
        return grant == null || grant.Notice != rules.Notice || grant.Until == null || grant.Until <= now ||
            grant.Effective > now || !rules.ConsentUntilEndDate && TooOld(grant, rules.ConsentDays, now) ? "ConsentRequired" : null;
    }

    private static bool TooOld(ContactFact grant, int days, DateTimeOffset now) =>
        days is <= 0 or > 36500 || grant.Effective <= now.AddDays(-days);

    internal async Task InboundAsync(string id, string phone, string? body, string? button)
    {
        var recipient = Recipient(await IdentitySecret.LoadAsync(db, settings), phone);
        await LockRecipientAsync(recipient);
        var identity = Encoding.UTF8.GetBytes(settings.Sender.PhoneNumberId + ":" + id);
        var key = "inbound:" + Convert.ToHexString(SHA256.HashData(identity));
        if (await db.Set<ContactFact>().FindAsync(settings.Scope, key) != null)
        {
            return;
        }
        var rules = settings.Rules;
        var phrase = body?.Normalize().Trim();
        var stop = !string.IsNullOrEmpty(phrase) && rules.StopPhrases.Any(p =>
            string.Equals(p.Normalize().Trim(), phrase, StringComparison.OrdinalIgnoreCase));
        var narrow = button == null ? null : rules.StopButtons.GetValueOrDefault(button);
        var parts = narrow?.Split('/') ?? [];
        var scoped = !stop && parts.Length == 3 && parts.All(UtilityWire.ValidId);
        var now = await db.NowAsync();
        db.Add(new ContactFact
        {
            Event = key,
            Scope = settings.Scope,
            Recipient = recipient,
            Fingerprint = key,
            Kind = stop || narrow != null ? "Withdraw" : "Support",
            Reference = key["inbound:".Length..],
            Recorded = now,
            Effective = now,
            App = scoped ? parts[0] : "",
            Tenant = scoped ? parts[1] : "",
            Purpose = scoped ? parts[2] : ""
        });
    }
}
