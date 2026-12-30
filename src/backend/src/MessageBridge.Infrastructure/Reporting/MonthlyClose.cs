using System.Security.Cryptography;
using System.Text.Json;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Reporting;

public sealed record ChargeLine(string Key, decimal Amount);
public sealed record Invoice(string Account, string Application, DateOnly Month, int Revision, string Currency,
    string Reference, ChargeLine[] Lines, decimal Discount, decimal Adjustment, decimal Tax, decimal Total);
public sealed record Comparison(decimal Charges, decimal Ledger, decimal Pending, decimal Variance, decimal Payable, decimal Estimate);

public sealed class MonthlyClose(MessageBridgeDbContext db, CatalogSettings settings)
{
    public IQueryable<Statement> History => db.Set<Statement>().Where(x => x.Scope == settings.Scope);

    private static bool Amount(decimal value) => value is >= 0 and < 1_000_000_000_000m && value.Scale <= 8;

    private static bool Signed(decimal value) => value > -1_000_000_000_000m && value < 1_000_000_000_000m && value.Scale <= 8;

    private void Validate(Invoice input)
    {
        if (input.Currency != "INR" || input.Account != settings.Sender.WabaId || !UtilityWire.ValidId(input.Account) ||
            !UtilityWire.ValidId(input.Reference) || input.Revision < 1 || input.Month.Day != 1 || input.Month.Year is < 2000 or > 9998 ||
            input.Lines == null || input.Lines.Length is < 1 or > 10000 ||
            input.Lines.Any(l => l == null || !UtilityWire.ValidId(l.Key) || !Amount(l.Amount)) ||
            input.Lines.DistinctBy(l => l.Key).Count() != input.Lines.Length ||
            !Amount(input.Discount) || !Amount(input.Tax) || !Signed(input.Adjustment) || !Amount(input.Total))
        {
            throw new CatalogError(400, "Check statement account, month, currency, revision and unique line keys");
        }
        var charges = input.Lines.Sum(l => l.Amount);
        if (!Amount(charges) || input.Discount > charges || charges - input.Discount + input.Adjustment + input.Tax != input.Total)
        {
            throw new CatalogError(400, "Statement totals do not balance");
        }
    }

    private async Task<Comparison> CompareAsync(Invoice input)
    {
        Validate(input);
        var apps = await new TemplateCatalog(db, settings).Registered
            .Where(x => input.Application == "" || x.ApplicationId == input.Application)
            .OrderBy(x => x.ApplicationId).Select(x => x.ApplicationId).ToArrayAsync();
        if (apps.Length == 0)
        {
            throw new CatalogError(400, "Unknown application");
        }
        var accounts = new Accounts(db, settings);
        foreach (var app in apps)
        {
            await accounts.LockBudgetAsync(app);
        }
        var start = new DateTimeOffset(input.Month.ToDateTime(TimeOnly.MinValue), TimeSpan.FromMinutes(330));
        var end = start.AddMonths(1).ToUniversalTime();
        start = start.ToUniversalTime();
        var periods = await db.Set<Allocation>().Where(p => p.Scope == settings.Scope && apps.Contains(p.App) &&
            p.Start < end && p.End > start).ToListAsync();
        if (periods.Any(p => p.Start < start || p.End > end))
        {
            throw new CatalogError(409, "Overlapping allocation requires finer statement evidence");
        }
        foreach (var period in periods)
        {
            if (!await accounts.MatchesAsync(period))
            {
                throw new CatalogError(409, "Ledger verification required");
            }
        }
        var ids = periods.Select(p => p.Id).ToArray();
        var ledger = await db.Set<Posting>().Where(p => ids.Contains(p.Period)).SumAsync(p => p.SettledDelta);
        var holds = db.Set<Coverage>().Where(h => ids.Contains(h.Period));
        ledger += await MarginAsync(holds);
        var estimate = await holds.Where(h => h.Outcome == "Billable" || h.Outcome == "Reconciled").SumAsync(h => h.Cost ?? h.Amount);
        var pending = await holds.Where(h => h.Outcome == null).SumAsync(h => h.Cost ?? h.Amount);
        var charges = input.Lines.Sum(l => l.Amount);
        return new(charges, ledger, pending, charges - ledger, input.Total, estimate);
    }

    // Meta bills its own rate, not the price an application pays. Compare priced messages at Meta's cost so margin is not a variance.
    // Charging or refunding a whole message adds or removes that cost. Any other correction adjusts Meta's cost by its own amount.
    private Task<decimal> MarginAsync(IQueryable<Coverage> holds) =>
        (from h in holds
         from p in db.Set<Posting>()
         where h.Cost != null && p.Period == h.Period && p.DispatchId == h.DispatchId && p.Attempt == h.Attempt
         group new { p.SettledDelta, Fix = p.Kind == "Charge" || p.Kind == "Refund" ? p.SettledDelta : 0m }
             by new { h.DispatchId, h.Attempt, h.Amount, Cost = h.Cost!.Value } into g
         select new { g.Key.Amount, g.Key.Cost, Net = g.Sum(x => x.SettledDelta), Fix = g.Sum(x => x.Fix) })
            .Where(x => x.Net != 0)
            .SumAsync(x => (x.Net == x.Amount ? x.Cost : (x.Net - x.Fix > 0 ? x.Cost : 0m) + x.Fix) - x.Net);

    public async Task<Comparison> ImportAsync(Invoice input, string actor, bool preview, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync(preview ? token : default);
        var comparison = await CompareAsync(input);
        var source = JsonSerializer.Serialize(input, JsonSerializerOptions.Web);
        var fingerprint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source)));
        var revisions = History.Where(s => s.Application == input.Application && s.Month == input.Month);
        var existing = await revisions.SingleOrDefaultAsync(s => s.Revision == input.Revision);
        if (existing != null ? existing.Fingerprint != fingerprint : await revisions.AnyAsync(s => s.Revision > input.Revision))
        {
            throw new CatalogError(409, "Supply a new statement revision");
        }
        if (preview || existing != null)
        {
            return comparison;
        }
        var freeze = comparison.Variance != 0 || comparison.Pending != 0;
        db.Add(new Statement
        {
            Scope = settings.Scope,
            Application = input.Application,
            Month = input.Month,
            Revision = input.Revision,
            Source = source,
            Fingerprint = fingerprint,
            Recorded = await db.NowAsync(),
            Ledger = comparison.Ledger,
            Pending = comparison.Pending,
            Variance = comparison.Variance,
            Payable = comparison.Payable,
            Actor = actor,
            Frozen = freeze
        });
        Audit(actor, input, freeze ? "Finance review required" : "Statement imported", input.Reference);
        await catalog.CommitAsync(tx);
        return comparison;
    }

    public async Task ReleaseAsync(long id, string actor, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 160 || reason.Any(char.IsControl) ||
            reason.Contains("://", StringComparison.Ordinal))
        {
            throw new CatalogError(400, "Provide a safe reason");
        }
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync();
        var selected = await History.SingleOrDefaultAsync(s => s.Id == id) ?? throw new CatalogError(404, "Unknown statement");
        var group = History.Where(s => s.Application == selected.Application && s.Month == selected.Month);
        if (await group.AnyAsync(s => s.Revision > selected.Revision))
        {
            throw new CatalogError(409, "Review the latest revision");
        }
        var frozen = await group.Where(s => s.Frozen).ToArrayAsync();
        if (frozen.Length == 0)
        {
            throw new CatalogError(409, "No active statement freeze");
        }
        var input = JsonSerializer.Deserialize<Invoice>(selected.Source, JsonSerializerOptions.Web)!;
        var check = await CompareAsync(input);
        if (check.Variance != 0 || check.Pending != 0 || await db.Set<Allocation>().AnyAsync(p => p.Scope == settings.Scope &&
            (input.Application == "" || p.App == input.Application) && (p.Freeze != null || p.Limit < p.Held + p.Settled)))
        {
            throw new CatalogError(409, "Resolve outstanding coverage and variance first");
        }
        var released = await db.NowAsync();
        foreach (var item in frozen)
        {
            item.Frozen = false;
            item.ReleasedBy = actor;
            item.Released = released;
            item.Reason = reason;
        }
        Audit(actor, input, "Statement released", reason);
        await catalog.CommitAsync(tx);
    }

    private void Audit(string actor, Invoice invoice, string action, string reason) => db.Add(new AuditEntry
    {
        Scope = settings.Scope,
        Actor = actor,
        ApplicationId = invoice.Application,
        Action = action + " " + invoice.Reference,
        Reason = reason
    });
}
