using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

public sealed partial class Accounts
{
    public async Task<object> ContactHistoryAsync() =>
        await db.Set<ContactFact>().Where(f => f.Scope == settings.Scope).OrderByDescending(f => f.Recorded)
            .Select(f => new { f.App, f.Tenant, f.Kind, f.Purpose, f.Effective, f.Until, f.Recorded, f.Late }).Take(100).ToListAsync();

    public async Task<List<Posting>> HistoryAsync(string app, Guid period, long after, long through)
    {
        var periods = Periods(app);
        if (!await periods.AnyAsync(p => p.Id == period))
        {
            throw new CatalogError(404, "Unknown period");
        }
        return await db.Set<Posting>().AsNoTracking().Where(p => p.Period == period && p.Id > after && p.Id <= through)
            .OrderBy(p => p.Id).Take(51).ToListAsync();
    }

    public async Task<object> SummaryAsync(string app)
    {
        var product = await new TemplateCatalog(db, settings).Registered.AsNoTracking()
            .SingleOrDefaultAsync(p => p.ApplicationId == app) ?? throw new CatalogError(404, "Unknown application");
        var now = await db.NowAsync();
        var current = await ReadAsync(app, now);
        var periods = Periods(app);
        var freezes = await periods.Where(x => x.Freeze != null).Select(x => new { x.Id, x.Freeze, x.Available }).ToListAsync();
        var pending = await db.Set<Coverage>().Where(h => h.Outcome == null && periods.Any(p => p.Id == h.Period))
            .OrderBy(h => h.Created).Take(100).Select(h => new { h.Period, h.DispatchId, h.Attempt, h.Amount, h.Created }).ToListAsync();
        var prices = await db.Set<WhatsAppDispatch>().CountAsync(d => d.Scope == settings.Scope && d.ApplicationId == app &&
            d.State == "Blocked" && d.Reason == "PricingUnavailable");
        var rates = (await RatesAsync(product, now)).Select(r => new
        {
            r.Rate.Category,
            r.Rate.Prefix,
            r.Rate.Version,
            Price = Authorization.Quote(r.Rate),
            Cost = r.Cost?.Price + r.Cost?.Tax
        })
            .Select(r => new
            {
                r.Category,
                r.Prefix,
                r.Version,
                r.Price,
                r.Cost,
                Insufficient = current != null && r.Price > current.Available,
                Remaining = current != null && r.Price > 0 ? decimal.Floor(Math.Max(0, current.Available) / r.Price.Value) : (decimal?)null
            }).ToList();
        return new
        {
            Rates = rates,
            product.Priced,
            Enforced = settings.Rules.Enabled || product.Priced,
            Currency = "INR",
            Timezone = "Asia/Kolkata",
            Period = current,
            AsOf = now,
            NextReset = current?.Renewal == null ? (DateTimeOffset?)null : current.End,
            Freezes = freezes,
            OldestReservations = pending,
            PricingUnavailable = prices
        };
    }

    private async Task<List<(Rate Rate, MetaRate? Cost)>> RatesAsync(Product product, DateTimeOffset now)
    {
        if (!product.Priced)
        {
            return settings.Rules.Rates.Where(r => r.Start <= now && now < r.End && r.FreshUntil > now)
                .Select(r => (r, (MetaRate?)null)).ToList();
        }
        var costs = await new MetaRates(db, settings).CurrentAsync(now);
        return costs.Values.Select(m =>
            (ApplicationPrices.Describe(product, m.Category, product.Price(m.Category)!.Value, now), (MetaRate?)m)).ToList();
    }

    public async Task ReviewAsync(string app, Guid id, string actor, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 160 || reason.Any(char.IsControl) ||
            !settings.Rules.Enabled && !await new TemplateCatalog(db, settings).PricedAsync(app))
        {
            throw new CatalogError(400, "Review reason required");
        }
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync();
        var d = await db.Set<WhatsAppDispatch>().SingleOrDefaultAsync(x => x.Id == id && x.Scope == settings.Scope &&
            x.ApplicationId == app && x.State == "Blocked" && (x.Reason == "BudgetExceeded" || x.Reason == "PricingUnavailable"));
        var now = await db.NowAsync();
        if (d == null || d.ExpiresAt <= now || await db.Set<WhatsAppAttempt>().AnyAsync(a => a.DispatchId == id) ||
            !await db.Set<ReadyWork>().AnyAsync(x => x.DispatchId == id))
        {
            throw new CatalogError(409, "Not eligible for review");
        }
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = actor,
            ApplicationId = app,
            Action = "Review " + id.ToString("N"),
            Reason = reason
        });
        d.Version++;
        var processing = await db.MessageProcessingRecords.SingleAsync(r => r.Id == d.ProcessingId);
        processing.Status = Domain.Processing.ProcessingStatus.Processing;
        processing.FailureReason = null;
        processing.ProcessedAt = null;
        processing.UpdatedAt = now;
        var media = await db.Set<MediaPreparation>().SingleOrDefaultAsync(m => m.DispatchId == id && m.State != "Retired");
        if (media != null)
        {
            media.State = "Retired";
            db.Add(new MediaPreparation
            {
                DispatchId = id,
                Digest = media.Digest,
                Sender = media.Sender,
                Expires = now.AddHours(1)
            });
        }
        d.State = "Queued";
        d.Reason = null;
        await catalog.CommitAsync(tx);
    }
}
