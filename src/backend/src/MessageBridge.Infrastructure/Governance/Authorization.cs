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

    private List<Rate> ApplicableRates(SendUtilityCommand c, DateTimeOffset now) =>
        settings.Rules.Rates.Where(r => r.Start <= now && now < r.End && r.FreshUntil > now &&
            string.Equals(r.Category, UtilityWire.Category(c), StringComparison.OrdinalIgnoreCase) &&
            r.Prefix.Length > 1 && c.PhoneNumber.StartsWith(r.Prefix, StringComparison.Ordinal)).ToList();

    internal async Task<AuthorizationResult> AuthorizeAsync(SendUtilityCommand c, WhatsAppAttempt? attempt)
    {
        if (!settings.Rules.Enabled)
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
        var reason = await new ContactPolicy(db, settings).CheckAsync(c, now);
        if (reason != null)
        {
            return new(reason);
        }
        var rates = ApplicableRates(c, now);
        if (rates.Count != 1 || Quote(rates[0]) is not decimal amount ||
            settings.Sender.Mode == Providers.WhatsAppMode.MetaLive && !LiveRate(rates[0]))
        {
            return new("PricingUnavailable");
        }
        var period = await accounts.CurrentAsync(c.ApplicationId, now);
        if (period == null || period.Paused || period.Limit <= 0 || period.Available < amount || period.Freeze != null ||
            await accounts.Periods(c.ApplicationId).AnyAsync(p => p.Freeze != null))
        {
            return new("BudgetExceeded");
        }
        var due = await new DistributedPermits(db, settings).AcquireAsync(c, now, attempt != null);
        if (due.HasValue)
        {
            return new("CapacityDeferred", due);
        }
        if (attempt != null)
        {
            attempt.StartedAt = now;
            attempt.LeaseUntil = now.AddMinutes(2);
            var hold = new Coverage
            {
                DispatchId = attempt.DispatchId,
                Attempt = attempt.Number,
                Amount = amount,
                Period = period.Id,
                Price = JsonSerializer.Serialize(rates[0]),
                Created = now
            };
            db.Add(hold);
            accounts.Post(period, new Movement("hold-" + attempt.CallbackReference, "Hold", "worker", "Submission")
            {
                Held = amount,
                Hold = hold
            });
        }
        return new();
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
