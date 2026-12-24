using System.Text.Json;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;

namespace MessageBridge.Infrastructure.Reporting;

internal sealed record Funnel(WhatsAppDispatch Request, MessageProcessingRecord Record, List<WhatsAppAttempt> Attempts,
    List<DeliveryItem> Facts, List<Coverage> Holds, List<Posting> Entries, DeliveryLink? Link, bool LinkedConflict)
{
    private static DateOnly Local(DateTimeOffset at) => DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromMinutes(330)).Date);
    private static DateTimeOffset Time(DeliveryItem item) => item.ProviderTime ?? item.Received;

    internal IEnumerable<ReportRow> Rows(long generation)
    {
        var result = DeliveryProjection.Evaluate(new(Request, Record, Facts, Attempts, LinkedConflict));
        var prices = Holds.ToDictionary(h => h.Attempt, h => JsonSerializer.Deserialize<Rate>(h.Price));
        var rate = prices.Values.FirstOrDefault();
        var detail = JsonSerializer.Serialize(new
        {
            destination = "••••",
            attempts = Attempts.Select(a => new
            {
                a.Number,
                a.StartedAt,
                a.Result,
                a.AcceptedAt,
                a.ErrorCode,
                a.ProviderCode,
                reference = a.CallbackReference,
                price = prices.GetValueOrDefault(a.Number),
                coverage = Holds.Where(h => h.Attempt == a.Number).Select(h => new { h.Period, h.Amount, h.Cost, h.CostTax, h.Outcome }),
                postings = Entries.Where(e => e.Attempt == a.Number).Select(e => new { e.Id, e.Recorded, e.SettledDelta })
            }),
            evidence = Facts.OrderBy(Time).Select(i => new { i.Attempt, i.Kind, i.Code, i.ProviderTime, i.Received, i.Billable }),
            recovery = Link?.Id
        }, JsonSerializerOptions.Web);
        var physical = Attempts.Select(Measure).ToList();
        var submitted = Local(Record.CreatedAt);
        var days = Facts.Select(i => Local(Time(i))).Concat(Attempts.Select(a => Local(a.StartedAt)))
            .Concat(physical.Where(p => p.Accepted.HasValue).Select(p => Local(p.Accepted!.Value)))
            .Concat(Entries.Select(e => Local(e.Recorded))).Append(submitted).Distinct();
        foreach (var day in days.Cast<DateOnly?>().Prepend(null))
        {
            bool Include(DateTimeOffset? at) => at.HasValue && (day == null || Local(at.Value) == day);
            var original = Include(Record.CreatedAt);
            var blocked = original && Request.State == "Blocked";
            yield return new ReportRow
            {
                Scope = Request.Scope!,
                Dispatch = Request.Id,
                Generation = generation,
                Day = day ?? submitted,
                Events = day.HasValue,
                Submitted = Record.CreatedAt,
                Application = Request.ApplicationId,
                Tenant = Request.TenantId,
                Correlation = Record.CorrelationId,
                Revision = Request.RevisionId?.ToString() ?? Request.TemplateRevision,
                Market = MarketOf(rate),
                Processing = Request.State,
                Status = blocked ? "Blocked" : result.State,
                Reason = result.Reason,
                Conflict = result.Conflict || Request.Conflicts > 0,
                Requested = original ? 1 : 0,
                Accepted = physical.Count(p => Include(p.Accepted)),
                Sent = physical.Count(p => Include(p.Sent)),
                Delivered = physical.Count(p => Include(p.Delivered)),
                Read = physical.Count(p => Include(p.Read)),
                Failed = physical.Count(p => Include(p.Failed)),
                Blocked = blocked ? 1 : 0,
                Suppressed = blocked && Request.Reason == "Suppressed" ? 1 : 0,
                Pending = original && IsPending(result.State) ? 1 : 0,
                Unknown = original && result.State == "Unknown" ? 1 : 0,
                Retries = Attempts.Skip(1).Count(a => Include(a.StartedAt)),
                Held = physical.Where(p => Include(p.StartedAt)).Sum(p => p.Held),
                Estimate = physical.Where(p => Include(p.Delivered)).Sum(p => p.Estimate ?? 0),
                Unpriced = physical.Count(p => Include(p.Delivered) && p.Estimate == null) +
                    (original && Request.Reason == "PricingUnavailable" ? 1 : 0),
                Settled = Entries.Where(e => Include(e.Recorded)).Sum(e => e.SettledDelta),
                Detail = detail
            };
        }
    }

    private sealed record Physical(DateTimeOffset? Accepted, DateTimeOffset? Sent, DateTimeOffset? Delivered,
        DateTimeOffset? Read, DateTimeOffset? Failed, decimal? Estimate, decimal Held, DateTimeOffset StartedAt);

    private static string? MarketOf(Rate? rate) => string.IsNullOrEmpty(rate?.Market) ? rate?.Prefix : rate.Market;

    private static bool IsPending(string status) => status is "Queued" or "Pending" or "Deferred" or "Submitting";

    private Physical Measure(WhatsAppAttempt a)
    {
        var items = Facts.Where(i => i.Attempt == a.Number && i.Sender == a.SenderId &&
            (a.ProviderId == null || i.ProviderId == a.ProviderId)).ToList();
        var delivered = items.Where(i => i.Kind is "read" or "delivered").Min(i => (DateTimeOffset?)Time(i));
        var hold = Holds.SingleOrDefault(h => h.Attempt == a.Number);
        return new Physical(
            Accepted: a.ProviderId != null && a.Result == "Accepted" ? a.AcceptedAt ?? a.StartedAt : (DateTimeOffset?)null,
            Sent: items.Where(i => i.Kind is "read" or "delivered" or "sent").Min(i => (DateTimeOffset?)Time(i)),
            Delivered: delivered,
            Read: items.Where(i => i.Kind == "read").Min(i => (DateTimeOffset?)Time(i)),
            Failed: delivered == null ? items.Where(i => i.Kind == "failed").Min(i => (DateTimeOffset?)Time(i)) : null,
            Estimate: hold?.Outcome == "Free" ? 0 : hold?.Amount,
            Held: hold?.Outcome == null ? hold?.Amount ?? 0 : 0,
            StartedAt: a.StartedAt);
    }
}
