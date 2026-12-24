using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

public sealed partial class Accounts
{
    internal async Task LockBudgetAsync(string app)
    {
        if (db.Database.IsRelational())
        {
            var key = settings.Scope + ":" + app;
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 7))");
        }
    }

    private async Task<Movement> CorrectionAsync(Allocation period, BudgetChange input, Movement movement)
    {
        if (!Contracts.V2.UtilityWire.ValidId(input.Evidence) || input.DispatchId.HasValue != input.Attempt.HasValue)
        {
            throw new Catalog.CatalogError(400, "Provide correction evidence and a complete attempt reference");
        }
        Coverage? hold = null;
        if (input.DispatchId.HasValue)
        {
            hold = await db.Set<Coverage>().SingleOrDefaultAsync(h => h.Period == period.Id &&
                h.DispatchId == input.DispatchId && h.Attempt == input.Attempt) ??
                throw new Catalog.CatalogError(409, "Unknown attempt");
        }
        if (input.OriginalEntry.HasValue)
        {
            var original = await db.Set<Posting>().SingleOrDefaultAsync(p => p.Period == period.Id && p.Id == input.OriginalEntry);
            if (original == null || input.DispatchId != null &&
                (original.DispatchId != input.DispatchId || original.Attempt != input.Attempt))
            {
                throw new Catalog.CatalogError(409, "Unknown original posting");
            }
            if (hold == null && original.DispatchId != null)
            {
                hold = await db.Set<Coverage>().SingleAsync(h => h.Period == period.Id &&
                    h.DispatchId == original.DispatchId && h.Attempt == original.Attempt);
            }
        }
        else if (await db.Set<Reporting.Statement>().AnyAsync(s => s.Scope == settings.Scope && s.Frozen &&
            (s.Application == "" || s.Application == period.App)))
        {
            throw new Catalog.CatalogError(409, "Link the original ledger entry during statement review");
        }
        return movement with { Evidence = input.Evidence, OriginalEntry = input.OriginalEntry, Hold = hold };
    }

    private async Task<bool> CoverageMatchesAsync(Allocation period)
    {
        var holds = db.Set<Coverage>().Where(h => h.Period == period.Id);
        var entries = db.Set<Posting>().Where(p => p.Period == period.Id);
        var dispatches = db.Set<WhatsAppDispatch>().Where(d => (d.Governed || d.Priced) &&
            d.Scope == period.Scope && d.ApplicationId == period.App);
        // Assign a gap to the preceding period, or the first period for attempts predating all allocations.
        var periods = Periods(period.App);
        var first = !await periods.AnyAsync(p => p.Start < period.Start);
        var next = await periods.Where(p => p.Start > period.Start).MinAsync(p => (DateTimeOffset?)p.Start);
        var orphan = await db.Set<WhatsAppAttempt>().AnyAsync(a => (first || a.StartedAt >= period.Start) &&
            (next == null || a.StartedAt < next) && dispatches.Any(d => d.Id == a.DispatchId) &&
            (a.StartedAt < period.Start || a.StartedAt >= period.End ||
                !holds.Any(h => h.DispatchId == a.DispatchId && h.Attempt == a.Number)));
        return !orphan && !await holds.AnyAsync(h =>
            entries.Count(e => e.DispatchId == h.DispatchId && e.Attempt == h.Attempt &&
                e.Kind == "Hold" && e.HeldDelta == h.Amount) != 1 ||
            entries.Count(e => e.DispatchId == h.DispatchId && e.Attempt == h.Attempt &&
                (e.Kind == "Close" || e.Kind == "Settle") && e.HeldDelta == -h.Amount) != (h.Outcome == null ? 0 : 1));
    }

    internal async Task ApplyAsync(DeliveryProjection.Evidence evidence)
    {
        var id = evidence.Dispatch.Id;
        if (evidence.LinkedConflict || evidence.Facts.Select(f => f.ProviderId).Distinct().Skip(1).Any())
        {
            return;
        }
        var holds = await db.Set<Coverage>().Where(h => h.DispatchId == id && h.Outcome == null).ToListAsync();
        foreach (var hold in holds)
        {
            var attempt = evidence.Attempts.Single(a => a.Number == hold.Attempt);
            var items = evidence.Facts.Where(f => f.Attempt == attempt.Number).ToList();
            if (attempt.ProviderId != null && items.Any(i => i.ProviderId != attempt.ProviderId))
            {
                continue;
            }
            var billing = items.Where(i => i.Kind is "delivered" or "read" && i.Billable.HasValue)
                .Select(i => i.Billable).Distinct().ToList();
            if (billing.Count == 1)
            {
                await CloseAsync(hold, billing[0] == true ? "Billable" : "Free");
            }
            else if (attempt.Result == "Rejected" && attempt.ProviderId == null && items.Count == 0)
            {
                await CloseAsync(hold, "Rejected");
            }
        }
    }

    private async Task<Movement> ResolveAsync(Allocation period, BudgetChange input, Movement movement, decimal amount)
    {
        var hold = await db.Set<Coverage>().SingleOrDefaultAsync(h => h.DispatchId == input.DispatchId &&
            h.Attempt == input.Attempt && h.Period == period.Id && h.Outcome == null);
        if (hold == null || !await db.Set<DeliveryItem>().AnyAsync(i => i.Scope == settings.Scope &&
            i.DispatchId == hold.DispatchId && i.Attempt == hold.Attempt && i.Match == "Matched" &&
            (i.Kind == "delivered" || i.Kind == "read")))
        {
            throw new Catalog.CatalogError(409, "Unresolved delivery or closed reservation");
        }
        hold.Outcome = "Reconciled";
        if (amount > hold.Amount)
        {
            period.Freeze ??= "UncoveredCharge";
        }
        return movement with { Held = -hold.Amount, Settled = amount, Hold = hold };
    }

    private async Task CloseAsync(Coverage hold, string outcome)
    {
        var period = await db.Set<Allocation>().SingleAsync(p => p.Id == hold.Period && p.Scope == settings.Scope);
        hold.Outcome = outcome;
        var operation = $"close-{hold.DispatchId:N}-{hold.Attempt}";
        Post(period, new Movement(operation, "Close", "evidence", outcome)
        {
            Held = -hold.Amount,
            Settled = outcome == "Billable" ? hold.Amount : 0,
            Hold = hold
        });
    }
}
