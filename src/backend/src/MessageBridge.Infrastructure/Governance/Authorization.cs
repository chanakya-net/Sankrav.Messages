using System.Text.Json;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

internal sealed record AuthorizationResult(string? Reason = null, DateTimeOffset? Due = null);

internal sealed class Authorization(MessageBridgeDbContext db, CatalogSettings settings)
{
    internal static decimal? Quote(Rate rate)
    {
        if (rate.Currency != "INR" || rate.Ceiling is < 0 or >= 1_000_000_000_000m ||
            rate.Fee is < 0 or >= 1_000_000_000_000m || rate.TaxPercent is < 0 or > 100 ||
            rate.Ceiling.Scale > 8 || rate.Fee.Scale > 8 || rate.TaxPercent.Scale > 8 || !UtilityWire.ValidId(rate.Version))
        {
            return null;
        }
        var cost = (rate.Ceiling + rate.Fee) * (1 + rate.TaxPercent / 100);
        return cost >= 1_000_000_000_000m ? null : decimal.Ceiling(cost * 100000000m) / 100000000m;
    }

    private static bool LiveRate(Rate rate) => rate.Category is "Utility" or "Authentication" or "Marketing" &&
        UtilityWire.ValidId(rate.Market) &&
        UtilityWire.ValidId(rate.Tier) && UtilityWire.ValidId(rate.Source) && rate.Source != "Configured" &&
        rate.TaxPercent == 0 && rate.Fee == 0;

    private Task<bool> FrozenAsync(string app) =>
        db.Set<Reporting.Statement>().AnyAsync(s => s.Scope == settings.Scope && s.Frozen &&
            (s.Application == "" || s.Application == app));

    // Overlapping rates are ambiguous, so they are treated as unavailable.
    private Rate? Configured(SendUtilityCommand c, DateTimeOffset now)
    {
        var rates = settings.Rules.Rates.Where(r => r.Start <= now && now < r.End && r.FreshUntil > now &&
            string.Equals(r.Category, UtilityWire.Category(c), StringComparison.OrdinalIgnoreCase) &&
            r.Prefix.Length > 1 && c.PhoneNumber.StartsWith(r.Prefix, StringComparison.Ordinal)).ToList();
        return rates.Count == 1 ? rates[0] : null;
    }

    internal async Task<AuthorizationResult> AuthorizeAsync(SendUtilityCommand c, WhatsAppAttempt? attempt)
    {
        var product = await db.Set<Product>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Scope == settings.Scope && p.ApplicationId == c.ApplicationId);
        if (!settings.Rules.Enabled && product?.Priced != true)
        {
            return new();
        }
        if (db.Database.CurrentTransaction == null)
        {
            throw new InvalidOperationException("Authorization requires the dispatch transaction");
        }
        var accounts = new Accounts(db, settings);
        await accounts.LockBudgetAsync(c.ApplicationId);
        var now = await db.NowAsync();
        if (c.ExpiresAtUtc.ToDateTimeOffset() <= now)
        {
            return new("RequestExpired");
        }
        if (await FrozenAsync(c.ApplicationId))
        {
            return new("StatementFrozen");
        }
        if (settings.Rules.Enabled && await new ContactPolicy(db, settings).CheckAsync(c, now) is string reason)
        {
            return new(reason);
        }
        if (await PriceAsync(product, c, now) is not Charge charge)
        {
            return new("PricingUnavailable");
        }
        var period = await accounts.CurrentAsync(c.ApplicationId, now);
        if (period == null || period.Paused || period.Limit <= 0 || period.Available < charge.Amount || period.Freeze != null ||
            await accounts.Periods(c.ApplicationId).AnyAsync(p => p.Freeze != null))
        {
            return new("BudgetExceeded");
        }
        var due = settings.Rules.Enabled ? await new DistributedPermits(db, settings).AcquireAsync(c, now, attempt != null) : null;
        if (due.HasValue)
        {
            return new("CapacityDeferred", due);
        }
        if (attempt != null)
        {
            Reserve(accounts, period, attempt, charge, now);
        }
        return new();
    }

    private sealed record Charge(decimal Amount, Rate Rate, MetaRate? Cost);

    private async Task<Charge?> PriceAsync(Product? product, SendUtilityCommand c, DateTimeOffset now)
    {
        var sale = product?.Priced == true ? await new ApplicationPrices(db, settings).QuoteAsync(product, c, now) : null;
        var rate = product?.Priced == true ? sale?.Rate : Configured(c, now);
        return rate == null || Quote(rate) is not decimal amount ||
            settings.Sender.Mode == Providers.WhatsAppMode.MetaLive && !LiveRate(rate) ? null : new(amount, rate, sale?.Cost);
    }

    private void Reserve(Accounts accounts, Allocation period, WhatsAppAttempt attempt, Charge charge, DateTimeOffset now)
    {
        attempt.StartedAt = now;
        attempt.LeaseUntil = now.AddMinutes(2);
        var hold = new Coverage
        {
            DispatchId = attempt.DispatchId,
            Attempt = attempt.Number,
            Amount = charge.Amount,
            Period = period.Id,
            Price = JsonSerializer.Serialize(charge.Rate),
            Cost = charge.Cost?.Price,
            CostTax = charge.Cost?.Tax,
            Created = now
        };
        db.Add(hold);
        accounts.Post(period, new Movement("hold-" + attempt.CallbackReference, "Hold", "worker", "Submission")
        {
            Held = charge.Amount,
            Hold = hold
        });
    }
}

internal sealed class DistributedPermits(MessageBridgeDbContext db, CatalogSettings settings)
{
    internal async Task<DateTimeOffset?> AcquireAsync(SendUtilityCommand c, DateTimeOffset now, bool consume)
    {
        var rules = settings.Rules;
        if (!rules.Limits.TryGetValue(c.ApplicationId, out var limits) && !c.ApplicationOnly)
        {
            return now.AddSeconds(5);
        }
        var recipient = ContactPolicy.Token(await IdentitySecret.LoadAsync(db, settings), c.PhoneNumber);
        var buckets = new (string Name, int Limit, int Seconds)[]
        {
            ("sender", rules.SenderPerSecond, 1), ("app:" + c.ApplicationId, limits?.Application ?? rules.SenderPerSecond, 1),
            (JsonSerializer.Serialize(new[] { c.ApplicationId, c.TenantId }), limits?.Merchant ?? rules.SenderPerSecond, 1),
            ("recipient:" + recipient, rules.RecipientPerMinute, 60)
        };
        var names = buckets.Select(b => b.Name).ToArray();
        var current = await db.Set<Permit>().Where(p => p.Scope == settings.Scope && names.Contains(p.Bucket))
            .ToDictionaryAsync(p => p.Bucket);
        var pending = new List<(Permit Row, long Window)>();
        long latest = 0;
        foreach (var (name, limit, seconds) in buckets)
        {
            var window = now.ToUnixTimeSeconds() / seconds;
            var row = current.GetValueOrDefault(name) ?? new Permit { Scope = settings.Scope, Bucket = name };
            if (limit <= 0 || row.Window == window && row.Count >= limit)
            {
                latest = Math.Max(latest, (window + 1) * seconds);
            }
            pending.Add((row, window));
        }
        if (latest > 0)
        {
            return DateTimeOffset.FromUnixTimeSeconds(latest);
        }
        if (consume)
        {
            foreach (var (row, window) in pending)
            {
                if (!current.ContainsKey(row.Bucket))
                {
                    db.Add(row);
                }
                row.Count = row.Window == window ? row.Count + 1 : 1;
                row.Window = window;
            }
        }
        return null;
    }
}
