using System.Diagnostics.Metrics;
using System.Collections.Concurrent;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

[Collection("Governance meter")]
public sealed class GovernanceMetricsTests : GovernanceFixture
{
    [Fact]
    public async Task Metrics_distinguish_due_work_denials_and_stale_balances_without_recipient_labels()
    {
        using var s = new Scenario(true);
        var c = await SetupAsync(s);
        (await s.SendAsync(c)).ShouldBe("Queued");
        var db = s.Db;
        var d = await db.Set<WhatsAppDispatch>().SingleAsync();
        var due = (await db.Set<ReadyWork>().SingleAsync()).Due;
        var measurements = new ConcurrentDictionary<string, double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "MessageBridge.Governance")
            {
                owner.EnableMeasurementEvents(instrument);
            }
        };
        void Observe(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            foreach (var tag in tags)
            {
                tag.Key.ShouldBeOneOf("app", "rate", "age", "reason");
                tag.Value?.ToString()?.ShouldNotContain(c.PhoneNumber);
            }
            measurements[instrument.Name] = value;
        }
        listener.SetMeasurementEventCallback<double>(Observe);
        listener.SetMeasurementEventCallback<int>((i, v, tags, state) => Observe(i, v, tags, state));
        listener.Start();
        await DispatchMetrics.SampleAsync(db, s.Settings, due.AddSeconds(10), default);
        measurements["dispatch.due.age"].ShouldBe(10);
        measurements["dispatch.quote.freshness"].ShouldBeGreaterThan(0);
        measurements["dispatch.held"].ShouldBe(0);
        d.State = "Blocked";
        d.Reason = "PricingUnavailable";
        (await db.Set<Allocation>().SingleAsync()).Freeze = "LedgerMismatch";
        s.Settings.Rules.Limits[App] = new Capacity(0, 0);
        await db.SaveChangesAsync();
        await DispatchMetrics.SampleAsync(db, s.Settings, due.AddSeconds(20), default);
        measurements["dispatch.due.age"].ShouldBe(0);
        measurements["dispatch.denied"].ShouldBe(1);
        measurements["dispatch.ledger.divergence"].ShouldBe(1);
        measurements["dispatch.permits.used"].ShouldBe(0);
    }

    [Fact]
    public async Task Pricing_and_funding_must_be_unambiguous_before_reservation()
    {
        using var s = new Scenario(true, true);
        var command = await SetupAsync(s, amount: null);
        var accounts = new Accounts(s.Db, s.Settings);
        await Should.ThrowAsync<CatalogError>(() => accounts.SummaryAsync("unknown"));
        var rules = s.Settings.Rules;
        rules.Rates = [Price, Price with { Version = "alternate" }, Price with { Currency = "USD" }];
        var summary = JsonSerializer.SerializeToElement(await accounts.SummaryAsync(App));
        summary.GetProperty("Rates")[0].GetProperty("Remaining").ValueKind.ShouldBe(JsonValueKind.Null);
        var auth = new Authorization(s.Db, s.Settings);
        async Task<string?> CheckAsync()
        {
            await using var tx = await s.Catalog.LockAsync();
            return (await auth.AuthorizeAsync(command, null)).Reason;
        }
        (await CheckAsync()).ShouldBe("PricingUnavailable");
        rules.Rates = [Price with { Currency = "USD" }];
        (await CheckAsync()).ShouldBe("PricingUnavailable");
        rules.Rates = [Price];
        (await CheckAsync()).ShouldBe("BudgetExceeded");
        var period = await accounts.ChangeAsync(App, Budget("0.1"), "staff");
        (await CheckAsync()).ShouldBe("BudgetExceeded");
        await accounts.ChangeAsync(App, Budget("100", 1) with { Paused = true }, "staff");
        (await CheckAsync()).ShouldBe("BudgetExceeded");
        period.Paused = false;
        period.Freeze = "LedgerMismatch";
        await s.Db.SaveChangesAsync();
        (await CheckAsync()).ShouldBe("BudgetExceeded");
        command.ExpiresAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(Now.AddMinutes(-1));
        (await CheckAsync()).ShouldBe("RequestExpired");
        rules.Enabled = false;
        (await CheckAsync()).ShouldBeNull();
        (await s.Db.Set<Coverage>().AnyAsync()).ShouldBeFalse();
    }
}
