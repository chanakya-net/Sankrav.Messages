using System.Diagnostics.Metrics;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

internal static class DispatchMetrics
{
    private static readonly Meter Meter = new("MessageBridge.Governance");
    private static readonly Gauge<double> Age = Meter.CreateGauge<double>("dispatch.due.age", "s");
    private static readonly Gauge<int> Denials = Meter.CreateGauge<int>("dispatch.denied");
    private static readonly Gauge<double> Utilization = Meter.CreateGauge<double>("dispatch.permits.used", "%");
    private static readonly Gauge<double> Held = Meter.CreateGauge<double>("dispatch.held", "INR");
    private static readonly Gauge<double> Freshness = Meter.CreateGauge<double>("dispatch.quote.freshness", "s");
    private static readonly Gauge<int> Divergence = Meter.CreateGauge<int>("dispatch.ledger.divergence");

    internal static async Task SampleAsync(MessageBridgeDbContext db, CatalogSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var dispatches = db.Set<WhatsAppDispatch>().Where(d => d.Scope == settings.Scope);
        var permits = db.Set<Permit>().Where(p => p.Scope == settings.Scope && p.Window == now.ToUnixTimeSeconds());
        foreach (var (app, limits) in settings.Rules.Limits)
        {
            var tag = new KeyValuePair<string, object?>("app", app);
            var first = await db.Set<ReadyWork>().Where(w => w.Scope == settings.Scope && w.App == app && w.Due <= now &&
                dispatches.Any(d => d.Id == w.DispatchId && (d.State == "Queued" || d.State == "Deferred")))
                .MinAsync(w => (DateTimeOffset?)w.Due, ct);
            Age.Record(first.HasValue ? (now - first.Value).TotalSeconds : 0, tag);
            var blocked = await dispatches.Where(d => d.ApplicationId == app && d.State == "Blocked")
                .GroupBy(d => d.Reason).Select(g => new { Reason = g.Key, Count = g.Count() }).ToListAsync(ct);
            foreach (var row in blocked)
            {
                Denials.Record(row.Count, tag, new("reason", row.Reason));
            }
            var used = await permits.Where(p => p.Bucket == "app:" + app).SumAsync(p => p.Count, ct);
            Utilization.Record(limits.Application > 0 ? 100d * used / limits.Application : 0, tag);
            var periods = new Accounts(db, settings).Periods(app);
            Divergence.Record(await periods.CountAsync(p => p.Freeze == "LedgerMismatch", ct), tag);
            var cutoff = now.AddDays(-1);
            var holds = db.Set<Coverage>().Where(h => h.Outcome == null && periods.Any(p => p.Id == h.Period));
            Held.Record((double)await holds.Where(h => h.Created < cutoff).SumAsync(h => h.Amount, ct), tag, new("age", "over24h"));
            Held.Record((double)await holds.Where(h => h.Created >= cutoff).SumAsync(h => h.Amount, ct), tag, new("age", "under24h"));
        }
        foreach (var rate in settings.Rules.Rates)
        {
            Freshness.Record((rate.FreshUntil - now).TotalSeconds, new KeyValuePair<string, object?>("rate", rate.Version));
        }
    }
}
