using MessageBridge.Application.Providers;
using System.Diagnostics;
using System.Text.Json;
using System.Diagnostics.Metrics;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Reporting;

internal static class OperationsMetrics
{
    private static readonly Meter Meter = new("MessageBridge.Delivery");
    private static readonly Gauge<int> Conflicts = Meter.CreateGauge<int>("delivery.conflicts");
    private static readonly Gauge<int> Unknown = Meter.CreateGauge<int>("delivery.unknown");
    private static readonly Gauge<int> Paused = Meter.CreateGauge<int>("delivery.templates.paused");
    private static readonly Gauge<double> Variance = Meter.CreateGauge<double>("finance.variance", "INR");
    private static readonly Gauge<int> Freezes = Meter.CreateGauge<int>("finance.freezes");
    private static readonly Gauge<double> Age = Meter.CreateGauge<double>("report.age", "s");
    private static readonly Gauge<double> Withdrawal = Meter.CreateGauge<double>("dispatch.withdrawal.lag", "s");
    internal static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("provider.duration", "s");
    internal static readonly ActivitySource Traces = new("MessageBridge.Delivery");

    internal static Activity? Receive(string? parent) =>
        ActivityContext.TryParse(parent, null, true, out var context)
            ? Traces.StartActivity("utility.receive", ActivityKind.Consumer, context)
            : Traces.StartActivity("utility.receive", ActivityKind.Consumer);

    internal static JsonDocument Capture() =>
        JsonSerializer.SerializeToDocument(new { traceparent = Activity.Current?.Id });

    internal static Activity? Resume(string name, JsonDocument? metadata)
    {
        if (metadata?.RootElement.ValueKind == JsonValueKind.Object &&
            metadata.RootElement.TryGetProperty("traceparent", out var parent) && parent.ValueKind == JsonValueKind.String &&
            ActivityContext.TryParse(parent.GetString(), null, out var context))
        {
            return Traces.StartActivity(name, ActivityKind.Producer, context);
        }
        return Traces.StartActivity(name, ActivityKind.Producer);
    }

    internal static async Task<WhatsAppReceipt> SubmitAsync(Delivery.SubmitUtility submit, WhatsAppMessage message,
        WhatsAppAttempt attempt, object template, MessageProcessingRecord record, CancellationToken token)
    {
        using var span = Resume("utility.submit", record.ProviderMetadata);
        span?.SetTag("messaging.dispatch", attempt.DispatchId);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var receipt = await submit(message, template, token);
        Duration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
            new("outcome", receipt.Outcome.ToString()), new("code", receipt.ProviderCode ?? 0));
        return receipt;
    }

    internal static async Task SampleAsync(MessageBridgeDbContext db, CatalogSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var scope = settings.Scope;
        var scoped = db.Set<WhatsAppDispatch>().Where(d => d.Scope == scope);
        var views = db.Set<DeliveryView>().Where(v => scoped.Any(d => d.Id == v.DispatchId));
        Conflicts.Record(await views.CountAsync(v => v.Conflict, ct));
        Unknown.Record(await views.CountAsync(v => v.State == "Unknown", ct));
        Paused.Record(await db.Set<Revision>().CountAsync(r => r.Scope == scope && (r.Stop != null || r.Status == "Paused"), ct));
        var statements = db.Set<Statement>().Where(s => s.Scope == scope);
        var frozen = statements.Where(s => s.Frozen);
        Freezes.Record(await frozen.Select(s => new { s.Application, s.Month }).Distinct().CountAsync(ct));
        var latest = statements.Where(s =>
            frozen.Any(t => t.Month == s.Month && t.Application == s.Application) &&
            !statements.Any(t => t.Month == s.Month && t.Application == s.Application && t.Revision > s.Revision));
        Variance.Record((double)await latest.SumAsync(s => Math.Abs(s.Variance), ct));
        var mark = await db.Set<Checkpoint>().AsNoTracking().SingleOrDefaultAsync(x => x.Scope == scope, ct);
        Age.Record(mark == null ? -1 : (now - (mark.Oldest ?? mark.AsOf)).TotalSeconds);
        var cutoff = now.AddMinutes(-15);
        var lag = await db.Set<Governance.ContactFact>().Where(f => f.Scope == scope && f.Kind == "Withdraw" && f.Recorded > cutoff)
            .Select(f => new { f.Recorded, f.Effective }).OrderByDescending(f => f.Recorded).Take(1000).ToListAsync(ct);
        Withdrawal.Record(lag.Count == 0 ? 0 : lag.Max(f => (f.Recorded - f.Effective).TotalSeconds));
    }
}
