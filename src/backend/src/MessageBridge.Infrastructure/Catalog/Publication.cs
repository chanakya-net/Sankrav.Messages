using MessageBridge.Application.Templates;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Catalog;

public sealed partial class TemplateCatalog
{
    public async Task<Grant> PublishAsync(string app, string key, string locale, Decision change, string actor)
    {
        ArgumentNullException.ThrowIfNull(change);
        Reason(change.Reason);
        await using var tx = await LockAsync();
        var r = await FindAsync(change.Revision);
        var p = await Products.SingleOrDefaultAsync(a => a.ApplicationId == app) ?? throw new CatalogError(404, "Unknown product");
        Check(r.Key == key && r.Locale == locale && r.Variant == change.Variant);
        var g = await Grants.SingleOrDefaultAsync(x => x.ApplicationId == app && x.Key == key &&
            x.Locale == locale && x.Variant == r.Variant);
        if (g == null)
        {
            g = new Grant { Scope = settings.Scope, ApplicationId = app, Key = key, Locale = locale, Variant = r.Variant };
            db.Add(g);
        }
        Check(g.Version == change.Version);
        var before = g.Current;
        var hadSchedule = g.Scheduled != null;
        g.Version++;
        g.Effective = null;
        g.Scheduled = null;
        g.ScheduleStatus = null;
        g.ScheduledBy = null;
        if (change.Action == "Withdraw")
        {
            Check(g.Current != null || hadSchedule);
            g.Current = null;
            g.Epoch++;
        }
        else
        {
            Check(change.Action == "Publish" && Compatible(r, p));
            if (change.Effective > DateTimeOffset.UtcNow)
            {
                g.Scheduled = r.Id;
                g.Effective = change.Effective.Value.ToUniversalTime();
                g.ScheduleStatus = "Scheduled";
                g.ScheduledBy = actor;
            }
            else
            {
                g.Current = r.Id;
            }
        }
        Audit(r, actor, g.ScheduleStatus ?? change.Action, change.Reason, g, before);
        await CommitAsync(tx);
        return g;
    }

    public bool Compatible(Revision r, Product p)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(p);
        return p.Enabled && r.Eligible(DateTimeOffset.UtcNow, settings.FreshMinutes) && settings.Locales.Contains(r.Locale) &&
            r.Draft.Buttons.All(b => b.Type != "URL" || TemplateSchema.Trusted(b.Prefix, p.Prefixes));
    }

    public async Task ActivateAsync()
    {
        await using var tx = await LockAsync();
        var now = DateTimeOffset.UtcNow;
        var scheduled = await Grants.Where(g => g.Scheduled != null && g.Effective <= now).OrderBy(g => g.Effective).Take(50).ToListAsync();
        foreach (var g in scheduled)
        {
            var r = await FindAsync(g.Scheduled!.Value);
            var p = await Products.SingleOrDefaultAsync(a => a.ApplicationId == g.ApplicationId);
            var before = g.Current;
            g.ScheduleStatus = "Blocked at activation";
            if (p != null && Compatible(r, p))
            {
                g.Current = r.Id;
                g.ScheduleStatus = "Activated";
            }
            g.Version++;
            g.Scheduled = null;
            Audit(r, g.ScheduledBy!, g.ScheduleStatus, null, g, before);
        }
        await CommitAsync(tx);
    }

    public async Task StopAsync(Guid id, int version, string actor, string reason, bool retire)
    {
        Reason(reason);
        await using var tx = await LockAsync();
        var r = await FindAsync(id);
        Check(r.Version == version && r.Stop != "Retired");
        r.Stop = retire ? "Retired" : "Disabled";
        r.Version++;
        r.Changed = DateTimeOffset.UtcNow;
        r.Sample = null;
        Audit(r, actor, r.Stop, reason);
        await CommitAsync(tx);
    }

    public async Task<object[]> ManifestAsync(string app)
    {
        var p = await Products.SingleOrDefaultAsync(x => x.ApplicationId == app);
        if (p == null)
        {
            return [];
        }
        var ids = Grants.Where(g => g.ApplicationId == app).Select(g => g.Current);
        var mapped = await Revisions.Where(r => ids.Contains(r.Id)).ToListAsync();
        return [.. mapped.Where(r => Compatible(r, p)).Select(r => new
        {
            r.Key,
            r.Locale,
            r.Variant,
            r.Number,
            r.Draft.Category,
            r.Draft.Authentication,
            r.Draft.Named,
            Header = r.Draft.HeaderFields.Select(f => new { f.Name, f.Type, f.Limit }),
            Body = r.Draft.BodyFields.Select(f => new { f.Name, f.Type, f.Limit }),
            Buttons = r.Draft.Buttons.Select(b => new { b.Index, b.Type, b.Prefix, b.Limit })
        })];
    }
}
