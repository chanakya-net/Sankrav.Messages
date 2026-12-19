using System.Security.Cryptography;
using System.Text;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Delivery;

public static class RecoveryGate
{
    public static Task<bool> PausedAsync(MessageBridgeDbContext db, CatalogSettings settings)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(settings);
        return db.Set<SenderIncident>().AnyAsync(x => x.Scope == settings.Scope && x.Sender == settings.Sender.PhoneNumberId &&
            x.Resumed == null);
    }

    internal static async Task RecordIncidentAsync(MessageBridgeDbContext db, CatalogSettings? settings, WhatsAppAttempt attempt)
    {
        if (settings == null || attempt.Result != "Rejected" || attempt.ProviderCode is not (10 or 190 or 200 or 131031 or 131005))
        {
            return;
        }
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        if (db.Database.IsRelational())
        {
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sender_incident ("Id","Scope","Sender","Code","Opened")
                VALUES ({id},{settings.Scope},{attempt.SenderId},{attempt.ProviderCode},{now}) ON CONFLICT DO NOTHING
                """);
            if (inserted == 1)
            {
                DeliveryWorker.IncidentOpened.Add(1);
            }
        }
        else if (!await PausedAsync(db, settings))
        {
            db.Add(new SenderIncident
            {
                Id = id,
                Sender = attempt.SenderId,
                Scope = settings.Scope,
                Code = attempt.ProviderCode.Value,
                Opened = now
            });
        }
    }

    public static async Task<bool> EligibleAsync(MessageBridgeDbContext db, CatalogSettings settings, WhatsAppDispatch parent,
        int revision, string actor)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(parent);
        if (!Configured(settings, parent) || await PausedAsync(db, settings))
        {
            return false;
        }
        return await EvidenceAsync(db, settings, parent, revision, actor);
    }

    private static bool Configured(CatalogSettings settings, WhatsAppDispatch parent)
    {
        var sender = settings.Sender;
        if (sender.Mode != WhatsAppMode.MetaTest || settings.Environment != "metatest" || parent.Scope != settings.Scope ||
            parent.Legacy || parent.Policy != "MetaTest" || parent.State != "Held" || parent.ExpiresAt <= DateTimeOffset.UtcNow ||
            parent.TenantId != "test-shop" || parent.TemplateRevision != "hello_world:1" || parent.Variant != null ||
            parent.ApplicationId != "phase1-test" || parent.Locale != "en-US" || parent.Conflicts != 0 ||
            new WhatsAppOptionsValidator().Validate(null, sender).Failed ||
            !settings.Bindings.TryGetValue("metatest", out var binding) || binding.Policy != "Allow" ||
            !binding.Tenants.Contains(parent.TenantId))
        {
            return false;
        }
        return true;
    }

    private static async Task<bool> EvidenceAsync(MessageBridgeDbContext db, CatalogSettings settings, WhatsAppDispatch parent,
        int revision, string actor)
    {
        var sender = settings.Sender;
        var phone = Encoding.UTF8.GetBytes(sender.AllowedTestRecipient);
        var digest = "v1:" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(sender.DigestKey!), phone));
        return parent.DestinationDigest == digest &&
            await db.Set<OperatorAccount>().AnyAsync(a => a.Scope == settings.Scope && a.Login == actor && a.Enabled) &&
            await db.Set<AuditEntry>().AnyAsync(a => a.Scope == settings.Scope && a.Actor == actor && a.RevisionId == null &&
                a.Id.ToString() == parent.TransactionReference && a.Action == "Test send requested") &&
            await db.Set<DeliveryView>().AnyAsync(v => v.DispatchId == parent.Id && v.Revision == revision &&
                v.SourceVersion == parent.Version && v.State == "Unknown" && !v.Conflict) &&
            await db.Set<WhatsAppAttempt>().AnyAsync(a => a.DispatchId == parent.Id && a.SenderId == sender.PhoneNumberId &&
                a.Result == "Held" && a.ProviderId == null) &&
            !await db.Set<DeliveryItem>().AnyAsync(i => i.Scope == settings.Scope && (i.DispatchId == parent.Id ||
                (i.Sender == sender.PhoneNumberId && i.Match == "Waiting"))) &&
            !await db.Set<DeliveryLink>().AnyAsync(l => l.Id.ToString() == parent.TransactionReference);
    }

    internal static async Task<string?> BlockReasonAsync(MessageBridgeDbContext db, CatalogSettings? settings, WhatsAppDispatch child)
    {
        if (settings == null || settings.Sender.Mode != WhatsAppMode.MetaTest)
        {
            return null;
        }
        if (await PausedAsync(db, settings))
        {
            return "SenderPaused";
        }
        if (!Guid.TryParse(child.TransactionReference, out var id))
        {
            return null;
        }
        var link = await db.Set<DeliveryLink>().FindAsync(id);
        if (link == null)
        {
            return null;
        }
        await DeliveryProjection.LockAsync(db, link.ParentId);
        var parent = await db.Set<WhatsAppDispatch>().FindAsync(link.ParentId);
        return parent == null || child.DestinationDigest != parent.DestinationDigest ||
            child.TemplateRevision != parent.TemplateRevision || child.TenantId != parent.TenantId ||
            !await EligibleAsync(db, settings, parent, link.Revision, link.Actor) ? "RecoveryBlocked" : null;
    }
}
