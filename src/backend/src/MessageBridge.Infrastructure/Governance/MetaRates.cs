using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

/// <summary>What Meta charges for one delivered message, before tax. Rows are append-only: the latest start date wins.</summary>
public sealed class MetaRate
{
    public long Id { get; init; }
    public required string Scope { get; init; }
    public required string Prefix { get; init; }
    public required string Category { get; init; }
    public decimal Price { get; init; }
    public decimal TaxPercent { get; init; }
    public DateTimeOffset Start { get; init; }
    public required string Actor { get; init; }
    public required string Reason { get; init; }
    public DateTimeOffset Recorded { get; init; }

    public decimal Tax => decimal.Ceiling(Price * TaxPercent * 1_000_000m) / 100_000_000m;

    /// <summary>The lowest price an application may be charged: Meta's rate plus tax, rounded up to four decimals.</summary>
    public decimal Minimum => decimal.Ceiling((Price + Tax) * 10_000m) / 10_000m;
}

public sealed record MetaRateEdit(string Category, decimal Price, decimal TaxPercent, DateOnly Start, string Reason);

/// <summary>Application selling prices per delivered message, tax included. The balance is optional once it has been set.</summary>
public sealed record ApplicationPricing(decimal Utility, decimal Authentication, decimal Marketing, decimal? MonthlyBalance = null);

public sealed class MetaRates(MessageBridgeDbContext db, CatalogSettings settings)
{
    // Prices apply to India only. Messages to other countries stay blocked for priced applications.
    public const string Prefix = "+91";
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    // Meta's published INR rate card for India, effective 1 October 2026, with 18% GST.
    private static readonly (string Category, decimal Price)[] Published =
        [("Utility", 0.115m), ("Authentication", 0.115m), ("Marketing", 0.8631m)];

    private IQueryable<MetaRate> Recorded => db.Set<MetaRate>().AsNoTracking()
        .Where(r => r.Scope == settings.Scope && r.Prefix == Prefix);

    private IEnumerable<MetaRate> Defaults() => Published.Select(p => new MetaRate
    {
        Scope = settings.Scope,
        Prefix = Prefix,
        Category = p.Category,
        Price = p.Price,
        TaxPercent = 18,
        Start = new DateTimeOffset(2026, 10, 1, 0, 0, 0, India).ToUniversalTime(),
        Actor = "system",
        Reason = "Meta rate card for India"
    });

    private static MetaRate Latest(List<MetaRate> rates, string category, DateTimeOffset at) =>
        rates.Where(r => r.Category == category && r.Start <= at).OrderByDescending(r => r.Start).ThenByDescending(r => r.Id)
            .FirstOrDefault() ?? rates.Where(r => r.Category == category).MinBy(r => r.Start)!;

    internal async Task<Dictionary<string, MetaRate>> CurrentAsync(DateTimeOffset at)
    {
        List<MetaRate> rates = [.. await Recorded.Where(r => r.Start <= at).ToListAsync(), .. Defaults()];
        return Published.ToDictionary(p => p.Category, p => Latest(rates, p.Category, at));
    }

    public async Task<object> ListAsync()
    {
        var now = await db.NowAsync();
        List<MetaRate> rates = [.. await Recorded.ToListAsync(), .. Defaults()];
        var current = Published.Select(p => Latest(rates, p.Category, now)).ToArray();
        return new
        {
            Prefix,
            Current = current.Select(View),
            History = rates.Where(r => !current.Contains(r)).OrderByDescending(r => r.Start).ThenByDescending(r => r.Id)
                .Take(100).Select(View)
        };
    }

    private static object View(MetaRate r) =>
        new { r.Category, r.Price, r.TaxPercent, r.Tax, r.Minimum, r.Start, r.Actor, r.Reason };

    public async Task AddAsync(MetaRateEdit edit, string actor)
    {
        ArgumentNullException.ThrowIfNull(edit);
        TemplateCatalog.Reason(edit.Reason);
        if (!Published.Any(p => p.Category == edit.Category) || edit.Price is <= 0 or >= 10_000m || edit.Price.Scale > 8 ||
            edit.TaxPercent is < 0 or > 100 || edit.TaxPercent.Scale > 2 || edit.Start.Year is < 2026 or > 2100)
        {
            throw new CatalogError(400, "Check the category, Meta rate, GST percentage and start date.");
        }
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync();
        var now = await db.NowAsync();
        var start = new DateTimeOffset(edit.Start.ToDateTime(TimeOnly.MinValue), India).ToUniversalTime();
        if (start < (await CurrentAsync(now))[edit.Category].Start)
        {
            throw new CatalogError(409, "A newer rate is already in effect. Choose its start date or a later one.");
        }
        db.Add(new MetaRate
        {
            Scope = settings.Scope,
            Prefix = Prefix,
            Category = edit.Category,
            Price = edit.Price,
            TaxPercent = edit.TaxPercent,
            Start = start,
            Actor = actor,
            Reason = edit.Reason,
            Recorded = now
        });
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = actor,
            Action = FormattableString.Invariant(
                $"Meta rate {edit.Category} INR {edit.Price} plus {edit.TaxPercent}% GST from {edit.Start:yyyy-MM-dd}"),
            Reason = edit.Reason
        });
        await catalog.CommitAsync(tx);
    }
}
