using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class GovernanceFinanceTests : GovernanceFixture
{
    [Fact]
    public void Quote_requires_a_bounded_inr_price_and_rounds_the_final_cost_up()
    {
        const decimal limit = 1_000_000_000_000m;
        const decimal tiny = 0.000000001m;
        foreach (var bad in new[]
        {
            Price with { Currency = "USD" }, Price with { Version = "" }, Price with { Ceiling = -1 },
            Price with { Ceiling = limit }, Price with { Fee = -1 }, Price with { Fee = limit },
            Price with { TaxPercent = -1 }, Price with { TaxPercent = 101 },
            Price with { Ceiling = tiny }, Price with { Fee = tiny }, Price with { TaxPercent = tiny },
            Price with { Ceiling = limit - 1, Fee = 1 }
        })
        {
            Authorization.Quote(bad).ShouldBeNull();
        }
        Authorization.Quote(Price with { Ceiling = 0.00000001m, Fee = 0.1m, TaxPercent = 18 }).ShouldBe(0.11800002m);
    }

    [Fact]
    public void Monthly_requests_require_boundary_instants_valid_operations_and_non_sensitive_reasons()
    {
        var b = Budget();
        foreach (var bad in new[]
        {
            b with { OperationId = Guid.Empty }, b with { End = b.Start }, b with { Start = b.Start.AddTicks(1) },
            b with { End = b.End.AddDays(1) }, b with { Reason = new string('a', 161) }, b with { Reason = "a\nb" },
            b with { Reason = "https://example.org" }, b with { Kind = "Reset" }, b with { Kind = "Unfreeze" },
            b with { Kind = "Charge", Amount = "0" }
        })
        {
            Should.Throw<CatalogError>(() => Accounts.Validate(bad)).Status.ShouldBe(400);
        }
        var midnight = new DateTimeOffset(2026, 3, 31, 18, 30, 0, TimeSpan.Zero);
        Accounts.Month(midnight).ShouldBe(midnight);
        Accounts.Month(midnight.AddTicks(-1)).ShouldBe(new DateTimeOffset(2026, 2, 28, 18, 30, 0, TimeSpan.Zero));
        Accounts.Validate(b with { Kind = "Settle", Amount = "0" }).ShouldBe(0);
    }

    [Fact]
    public async Task Budget_replays_return_the_original_receipt_and_corrections_preserve_monthly_renewal()
    {
        using var s = new Scenario(true);
        await SetupAsync(s);
        var a = new Accounts(s.Db, s.Settings);
        Task<Allocation> Apply(BudgetChange b) => a.ChangeAsync(App, b, "staff");
        var charge = Budget("97", 1, "Charge");
        var preview = await Apply(charge with { Preview = true });
        preview.Threshold.ShouldBe(95);
        var period = await Apply(charge);
        period.Available.ShouldBe(3);
        var entry = (await a.HistoryAsync(App, period.Id, 0, long.MaxValue)).Last();
        entry.Alerts.ShouldBe([80, 95]);
        var refund = Budget("2", 2, "Refund") with { OriginalEntry = entry.Id };
        await Apply(refund);
        period.Available.ShouldBe(5);
        var offset = TimeSpan.FromMinutes(330);
        (await Apply(charge with { Start = charge.Start.ToOffset(offset), End = charge.End.ToOffset(offset) })).Available.ShouldBe(3);
        await Should.ThrowAsync<CatalogError>(() => Apply(charge with { Amount = "99" }));
        await Should.ThrowAsync<CatalogError>(() => Apply(Budget("90", 3)));
        await Should.ThrowAsync<CatalogError>(() => Apply(Budget("1", 3, "Unfreeze")));
        await Should.ThrowAsync<CatalogError>(() => Apply(Budget("0", 3, "Unfreeze")));
        await Apply(Budget("6", 3, "Charge"));
        period.Freeze.ShouldBe("Deficit");
        period.Threshold.ShouldBe(100);
        await Should.ThrowAsync<CatalogError>(() => Apply(Budget("0", 4, "Unfreeze")));
        await Apply(Budget("20", 4, "Credit"));
        await Apply(Budget("0", 5, "Unfreeze"));
        period.Freeze.ShouldBeNull();
        period.Renewal.ShouldBe(100);
        var next = (await a.ReadAsync(App, period.End)).ShouldNotBeNull();
        next.Available.ShouldBe(100);
        next.Start.ShouldBe(period.End);
        (await a.ReadAsync(App, next.Start))!.Id.ShouldBe(next.Id);
        await Should.ThrowAsync<CatalogError>(() => a.HistoryAsync("garage", period.Id, 0, 10));
    }

    [Fact]
    public async Task Invalid_or_stale_corrections_do_not_change_commitments_or_freeze_history()
    {
        using var s = new Scenario(true);
        await SetupAsync(s);
        var a = new Accounts(s.Db, s.Settings);
        var period = await a.Periods(App).SingleAsync();
        var change = Budget("1", 1, "Charge");
        foreach (var bad in new[]
        {
            change with { Evidence = null }, change with { OriginalEntry = long.MaxValue }, change with { Attempt = 1 },
            change with { Attempt = 1, DispatchId = Guid.NewGuid() }, change with { Kind = "Refund" },
            change with { ExpectedVersion = 20 }, change with { RenewalScope = "other" },
            change with { Monthly = false, End = change.End.AddDays(1) },
            change with { Monthly = false, Start = change.Start.AddDays(1), Kind = "Limit" }
        })
        {
            await Should.ThrowAsync<CatalogError>(() => a.ChangeAsync(App, bad, "staff"));
        }
        await Should.ThrowAsync<CatalogError>(() => a.ChangeAsync("unknown", change, "staff"));
        await Should.ThrowAsync<CatalogError>(() => a.ChangeAsync("garage", change, "staff"));
        period.Version.ShouldBe(1);
        var edit = Budget("120", 1) with { RenewalScope = "CurrentAndFuture", Monthly = false };
        await a.ChangeAsync(App, edit, "staff");
        (await a.ReadAsync(App, period.End)).ShouldBeNull();
        period.Settled = 121;
        await s.Db.SaveChangesAsync();
        await a.VerifyAsync();
        await a.VerifyAsync();
        period.Freeze.ShouldBe("LedgerMismatch");
        (await s.Db.Set<Posting>().CountAsync(p => p.Kind == "Freeze")).ShouldBe(1);
    }

    private static async Task<DeliveryProjection.Evidence> ReserveAsync(Scenario s)
    {
        var c = await SetupAsync(s);
        (await s.SendAsync(c)).ShouldBe("Queued");
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var attempt = new WhatsAppAttempt { DispatchId = d.Id, Number = 1, SenderId = "123456", Result = "Accepted" };
        await using var tx = await s.Catalog.LockAsync();
        var result = await new Authorization(s.Db, s.Settings).AuthorizeAsync(c, attempt);
        result.Reason.ShouldBeNull();
        s.Db.Add(attempt);
        await s.Catalog.CommitAsync(tx);
        return new(d, await s.Db.MessageProcessingRecords.SingleAsync(), [], [attempt], false);
    }

    [Theory]
    [InlineData("paid", "Billable")]
    [InlineData("free", "Free")]
    [InlineData("rejection", "Rejected")]
    [InlineData("conflicting-price", null)]
    [InlineData("unknown", null)]
    [InlineData("provider", null)]
    [InlineData("ambiguous", null)]
    [InlineData("conflict", null)]
    public async Task Settlement_requires_unambiguous_billing_or_definitive_rejection(string outcome, string? expected)
    {
        using var s = new Scenario(true, true);
        var e = await ReserveAsync(s);
        var a = new Accounts(s.Db, s.Settings);
        var attempt = e.Attempts.Single();
        DeliveryItem Item(string id, bool? billable) => new()
        {
            Scope = s.Settings.Scope,
            Id = Guid.NewGuid().ToString(),
            Attempt = 1,
            ProviderId = id,
            Kind = "read",
            Billable = billable
        };
        if (outcome == "rejection")
        {
            attempt.Result = "Rejected";
        }
        else
        {
            attempt.ProviderId = outcome == "provider" ? "different" : "id";
            e.Facts.Add(Item("id", outcome == "unknown" ? null : outcome != "free"));
            if (outcome is "conflicting-price" or "ambiguous")
            {
                e.Facts.Add(Item(outcome == "ambiguous" ? "other" : "id", false));
            }
        }
        e = e with { LinkedConflict = outcome == "conflict" };
        await a.ApplyAsync(e);
        await s.Db.SaveChangesAsync();
        await a.ApplyAsync(e);
        await s.Db.SaveChangesAsync();
        var period = await a.Periods(App).SingleAsync();
        (await s.Db.Set<Coverage>().SingleAsync()).Outcome.ShouldBe(expected);
        period.Held.ShouldBe(expected == null ? Price.Ceiling : 0);
        period.Settled.ShouldBe(outcome == "paid" ? Price.Ceiling : 0);
        (await a.MatchesAsync(period)).ShouldBeTrue();
    }

    [Fact]
    public async Task Manual_settlement_needs_matched_delivery_and_preserves_overrun_evidence()
    {
        using var s = new Scenario(true, true);
        var e = await ReserveAsync(s);
        var a = new Accounts(s.Db, s.Settings);
        var hold = await s.Db.Set<Posting>().SingleAsync(p => p.Kind == "Hold");
        var settle = Budget("1", 2, "Settle") with { DispatchId = e.Dispatch.Id, Attempt = 1 };
        await Should.ThrowAsync<CatalogError>(() => a.ChangeAsync(App, settle, "staff"));
        s.Db.Add(new DeliveryItem
        {
            Id = "id",
            Scope = s.Settings.Scope,
            DispatchId = e.Dispatch.Id,
            Attempt = 1,
            Kind = "delivered",
            Match = "Matched"
        });
        await s.Db.SaveChangesAsync();
        var period = await a.ChangeAsync(App, settle, "staff");
        period.Freeze.ShouldBe("UncoveredCharge");
        period.Held.ShouldBe(0);
        period.Settled.ShouldBe(1);
        var refund = Budget("1", period.Version, "Refund") with { DispatchId = e.Dispatch.Id, Attempt = 1, OriginalEntry = hold.Id };
        await a.ChangeAsync(App, refund, "staff");
        (await a.MatchesAsync(period)).ShouldBeTrue();
        (await s.Db.Set<Posting>().SingleAsync(p => p.Kind == "Refund")).OriginalEntry.ShouldBe(hold.Id);
    }
}
