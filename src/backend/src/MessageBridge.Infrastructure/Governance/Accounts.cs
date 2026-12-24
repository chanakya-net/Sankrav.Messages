using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

public sealed record BudgetChange(Guid OperationId, int ExpectedVersion, DateTimeOffset Start, DateTimeOffset End,
    string Amount, string Reason)
{
    public string Currency { get; init; } = "INR";
    public string Kind { get; init; } = "Limit";
    public string RenewalScope { get; init; } = "CurrentPeriodOnly";
    public long? OriginalEntry { get; init; }
    public string? Evidence { get; init; }
    public bool Monthly { get; init; }
    public bool Paused { get; init; }
    public Guid? DispatchId { get; init; }
    public int? Attempt { get; init; }
    public bool Preview { get; init; }
}

internal sealed record Movement(string Operation, string Kind, string Actor, string Reason)
{
    internal decimal Limit { get; init; }
    internal decimal Held { get; init; }
    internal decimal Settled { get; init; }
    internal Coverage? Hold { get; init; }
    internal long? OriginalEntry { get; init; }
    internal string? Evidence { get; init; }
    internal string? Digest { get; init; }
}

// Serialize ledger mutations per application, including projection and the final dispatch cutoff.
public sealed partial class Accounts(MessageBridgeDbContext db, CatalogSettings settings)
{
    private static readonly int[] Thresholds = [80, 95, 100];

    internal IQueryable<Allocation> Periods(string app) =>
        db.Set<Allocation>().Where(p => p.Scope == settings.Scope && p.App == app);

    public async Task<Allocation?> ReadAsync(string app, DateTimeOffset at)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var period = await CurrentAsync(app, at);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return period;
    }

    internal async Task<Allocation?> CurrentAsync(string app, DateTimeOffset at)
    {
        await LockBudgetAsync(app);
        var set = Periods(app);
        var current = await set.SingleOrDefaultAsync(p => p.Start <= at && at < p.End);
        if (current != null)
        {
            return current;
        }
        var previous = await set.Where(p => p.End <= at).OrderByDescending(p => p.End).FirstOrDefaultAsync();
        var start = Month(at);
        var end = start.AddHours(5.5).AddMonths(1).AddHours(-5.5);
        if (previous?.Renewal is not decimal amount || await set.AnyAsync(p => p.Start < end && p.End > start))
        {
            return null;
        }
        var next = new Allocation
        {
            Scope = settings.Scope,
            App = app,
            Start = start,
            End = end,
            Renewal = amount,
            Paused = previous.Paused,
            PricingOnly = !settings.Rules.Enabled
        };
        db.Add(next);
        Post(next, new Movement("renewal", "Renewal", "system", "Monthly allocation") { Limit = amount });
        return next;
    }

    internal static DateTimeOffset Month(DateTimeOffset at)
    {
        var local = at.ToOffset(TimeSpan.FromMinutes(330));
        return new DateTimeOffset(local.Year, local.Month, 1, 0, 0, 0, local.Offset).ToUniversalTime();
    }

    internal Posting Post(Allocation period, Movement change)
    {
        var before = period.Available;
        var threshold = period.Threshold;
        period.Limit += change.Limit;
        period.Settled += change.Settled;
        period.Held += change.Held;
        period.Version++;
        period.PricingOnly &= !settings.Rules.Enabled;
        if (period.Available < 0)
        {
            period.Freeze ??= "Deficit";
        }
        var entry = new Posting
        {
            Period = period.Id,
            Operation = change.Operation,
            Actor = change.Actor,
            Kind = change.Kind,
            Reason = change.Reason,
            DispatchId = change.Hold?.DispatchId,
            Attempt = change.Hold?.Attempt,
            Price = change.Hold?.Price,
            Digest = change.Digest,
            OriginalEntry = change.OriginalEntry,
            Evidence = change.Evidence,
            AllocationDelta = change.Limit,
            HeldDelta = change.Held,
            SettledDelta = change.Settled,
            Before = before,
            After = period.Available,
            Recorded = DateTimeOffset.UtcNow,
            Alerts = Thresholds.Where(t => threshold < t && period.Threshold >= t).ToArray(),
            Receipt = JsonSerializer.Serialize(period)
        };
        db.Add(entry);
        return entry;
    }

    internal static decimal Validate(BudgetChange input)
    {
        if (input.OperationId == Guid.Empty || input.Currency != "INR" || input.Start >= input.End ||
            !decimal.TryParse(input.Amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
            amount >= 1_000_000_000_000m || amount.Scale > 8 || string.IsNullOrWhiteSpace(input.Reason) ||
            input.Reason.Length > 160 || input.Reason.Any(char.IsControl) || input.Reason.Contains("://", StringComparison.Ordinal) ||
            input.Kind is not ("Limit" or "Credit" or "Charge" or "Refund" or "Unfreeze" or "Settle") ||
            (input.Kind == "Unfreeze" ? amount != 0 : input.Kind is not ("Limit" or "Settle") && amount == 0))
        {
            throw new CatalogError(400, "Invalid budget operation");
        }
        if (input.Monthly && (input.Start != Month(input.Start) ||
            input.End != input.Start.ToUniversalTime().AddHours(5.5).AddMonths(1).AddHours(-5.5)))
        {
            throw new CatalogError(400, "Monthly periods start at midnight Asia/Kolkata");
        }
        return amount;
    }

    private static string OperationHash(BudgetChange input, string actor) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { input, actor })));

    public async Task<Allocation> ChangeAsync(string app, BudgetChange input, string actor)
    {
        ArgumentNullException.ThrowIfNull(input);
        var amount = Validate(input);
        if (input.RenewalScope is not ("CurrentPeriodOnly" or "CurrentAndFuture"))
        {
            throw new CatalogError(400, "Invalid renewal scope");
        }
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await db.Database.BeginTransactionAsync();
        await LockBudgetAsync(app);
        if (!UtilityWire.ValidApp(app) || !await catalog.Registered.AnyAsync(p => p.ApplicationId == app))
        {
            throw new CatalogError(404, "Unknown application");
        }
        var key = input.OperationId.ToString("N");
        var canonical = input with { Start = input.Start.ToUniversalTime(), End = input.End.ToUniversalTime() };
        var hash = OperationHash(canonical, actor);
        var periods = Periods(app);
        var prior = await db.Set<Posting>().SingleOrDefaultAsync(e => e.Operation == key && periods.Any(p => p.Id == e.Period));
        if (prior != null)
        {
            return prior.Digest == hash || prior.Digest == OperationHash(input, actor)
                ? JsonSerializer.Deserialize<Allocation>(prior.Receipt)! :
                throw new CatalogError(409, "Operation ID already used");
        }
        var start = canonical.Start;
        var end = canonical.End;
        var period = await periods.SingleOrDefaultAsync(p => p.Start == start);
        if (period == null)
        {
            if (input.Kind != "Limit" || await periods.AnyAsync(p => p.Start < end && p.End > start))
            {
                throw new CatalogError(409, "Missing or overlapping period");
            }
            period = new Allocation { Scope = settings.Scope, App = app, Start = start, End = end, PricingOnly = !settings.Rules.Enabled };
            db.Add(period);
        }
        if (period.Version != input.ExpectedVersion || period.End != end)
        {
            throw new CatalogError(409, "Refresh budget");
        }
        var movement = new Movement(key, input.Kind, actor, input.Reason) { Digest = hash };
        await EditAsync(period, input, movement, amount);
        if (input.Preview)
        {
            db.ChangeTracker.Clear();
            return period;
        }
        await catalog.CommitAsync(tx);
        return period;
    }

    /// <summary>Set the renewing balance inside the caller's transaction, keeping one-off credits in the current period.</summary>
    internal async Task SetMonthlyAsync(string app, decimal amount, string actor, string reason, DateTimeOffset now)
    {
        if (amount is <= 0 or >= 1_000_000_000m || decimal.Round(amount, 4) != amount)
        {
            throw new CatalogError(400, "Enter a monthly balance above zero with up to four decimals.");
        }
        var period = await CurrentAsync(app, now);
        var start = Month(now);
        var end = start.AddHours(5.5).AddMonths(1).AddHours(-5.5);
        if (period == null ? await Periods(app).AnyAsync(p => p.Start < end && p.End > start) : period.Start != start || period.End != end)
        {
            throw new CatalogError(409, "A custom balance period overlaps this month, so a monthly balance cannot start yet. " +
                "Adjust that period under Budgets until then.");
        }
        if (period == null)
        {
            period = new Allocation { Scope = settings.Scope, App = app, Start = start, End = end, PricingOnly = !settings.Rules.Enabled };
            db.Add(period);
        }
        if (period.Renewal == amount)
        {
            return;
        }
        // A limit lowered for this month only is replaced. A one-off credit above the renewing balance is kept.
        var credit = Math.Max(0m, period.Limit - (period.Renewal ?? period.Limit));
        var delta = amount + credit - period.Limit;
        if (period.Limit + delta < period.Held + period.Settled)
        {
            throw new CatalogError(409, "The monthly balance cannot be lower than the amount already used or reserved.");
        }
        period.Renewal = amount;
        Post(period, new Movement(Guid.NewGuid().ToString("N"), "Limit", actor, reason) { Limit = delta });
    }

    /// <summary>Whether this scope has balances to settle, from the global rules or from application prices.</summary>
    internal async Task<bool> ActiveAsync() => settings.Rules.Enabled ||
        await db.Set<Allocation>().AnyAsync(p => p.Scope == settings.Scope && p.PricingOnly);

    private async Task EditAsync(Allocation period, BudgetChange input, Movement movement, decimal amount)
    {
        if (input.Kind is "Charge" or "Refund")
        {
            movement = await CorrectionAsync(period, input, movement);
        }
        switch (input.Kind)
        {
            case "Limit":
                if (amount < period.Held + period.Settled)
                {
                    throw new CatalogError(409, "Below commitments");
                }
                period.Paused = input.Paused;
                if (period.Version == 0 || input.RenewalScope == "CurrentAndFuture")
                {
                    period.Renewal = input.Monthly ? amount : null;
                }
                movement = movement with { Limit = amount - period.Limit };
                break;
            case "Credit":
                movement = movement with { Limit = amount };
                break;
            case "Charge":
                movement = movement with { Settled = amount };
                break;
            case "Refund":
                if (amount > period.Settled)
                {
                    throw new CatalogError(409, "Refund exceeds settled spending");
                }
                movement = movement with { Settled = -amount };
                break;
            case "Settle":
                movement = await ResolveAsync(period, input, movement, amount);
                break;
            case "Unfreeze":
                if (period.Freeze == null || period.Available < 0 || !await MatchesAsync(period))
                {
                    throw new CatalogError(409, "Reconciliation required");
                }
                period.Freeze = null;
                break;
        }
        Post(period, movement);
    }

    internal async Task<bool> MatchesAsync(Allocation period)
    {
        var totals = await db.Set<Posting>().Where(e => e.Period == period.Id).GroupBy(e => e.Period)
            .Select(g => new
            {
                Limit = g.Sum(e => e.AllocationDelta),
                Held = g.Sum(e => e.HeldDelta),
                Settled = g.Sum(e => e.SettledDelta)
            }).SingleOrDefaultAsync();
        return totals != null && await CoverageMatchesAsync(period) && totals.Limit == period.Limit &&
            totals.Held == period.Held && totals.Settled == period.Settled &&
            await db.Set<Coverage>().Where(h => h.Period == period.Id && h.Outcome == null).SumAsync(h => h.Amount) == period.Held;
    }

    internal async Task VerifyAsync()
    {
        var apps = await db.Set<Allocation>().Where(p => p.Scope == settings.Scope).Select(p => p.App).Distinct().ToArrayAsync();
        foreach (var app in apps)
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await LockBudgetAsync(app);
            var periods = await Periods(app).ToListAsync();
            foreach (var period in periods)
            {
                if (!await MatchesAsync(period) && period.Freeze != "LedgerMismatch")
                {
                    period.Freeze = "LedgerMismatch";
                    Post(period, new Movement("freeze-" + period.Version, "Freeze", "system", period.Freeze));
                }
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
    }
}
