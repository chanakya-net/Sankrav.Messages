using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Governance;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Reporting;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class ReportingBoundaryTests : GovernanceFixture
{
    [Fact]
    public async Task Invalid_statement_dimensions_and_amounts_never_freeze_the_sender()
    {
        using var s = new Scenario(true, trackTransactions: true);
        await SetupAsync(s);
        var close = new MonthlyClose(s.Db, s.Settings);
        var invoice = new Invoice(s.Settings.Sender.WabaId, App, new DateOnly(2026, 1, 1), 1, "INR", "reference",
            [new("base", 100)], 0, 0, 0, 100);
        const decimal limit = 1_000_000_000_000m;
        Invoice[] invalid =
        [
            invoice with { Reference = "" },
            invoice with { Month = invoice.Month.AddDays(1) },
            invoice with { Month = new DateOnly(1999, 12, 1) },
            invoice with { Month = new DateOnly(9999, 1, 1) },
            invoice with { Application = "not-registered" },
            invoice with { Revision = 0 },
            invoice with { Lines = [] },
            invoice with { Lines = new ChargeLine[10001] },
            invoice with { Lines = [null!] },
            invoice with { Lines = [new("", 100)] },
            invoice with { Lines = [new("base", -1)] },
            invoice with { Lines = [new("base", limit)] },
            invoice with { Lines = [new("base", limit - 1), new("extra", 1)] },
            invoice with { Tax = 0.000000001m },
            invoice with { Discount = -1 },
            invoice with { Discount = 101, Tax = 101 },
            invoice with { Adjustment = -limit },
            invoice with { Adjustment = limit },
            invoice with { Adjustment = 0.000000001m },
            invoice with { Total = -1 }
        ];
        foreach (var input in invalid)
        {
            var error = await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(input, "finance", false));
            error.Status.ShouldBe(400);
        }
        (await close.History.AnyAsync()).ShouldBeFalse();
        var preview = await close.ImportAsync(invoice with { Adjustment = -0.00000001m, Total = 99.99999999m }, "finance", true);
        preview.Payable.ShouldBe(99.99999999m);
    }

    [Fact]
    public async Task Unsafe_release_or_revision_rollback_preserves_the_frozen_statement()
    {
        using var s = new Scenario(true, trackTransactions: true);
        await SetupAsync(s);
        var close = new MonthlyClose(s.Db, s.Settings);
        var invoice = new Invoice(s.Settings.Sender.WabaId, App, new DateOnly(2026, 1, 1), 2, "INR", "reference",
            [new("base", 100)], 0, 0, 0, 100);
        await close.ImportAsync(invoice, "finance", false);
        var statement = await close.History.SingleAsync();
        foreach (var reason in new[] { " ", new string('x', 161), "line\nbreak", "https://example.test" })
        {
            var error = await Should.ThrowAsync<CatalogError>(() => close.ReleaseAsync(statement.Id, "finance", reason));
            error.Status.ShouldBe(400);
        }
        var missing = await Should.ThrowAsync<CatalogError>(() => close.ReleaseAsync(statement.Id + 1, "finance", "review"));
        missing.Status.ShouldBe(404);
        var stale = await Should.ThrowAsync<CatalogError>(() => close.ImportAsync(invoice with { Revision = 1 }, "finance", false));
        stale.Status.ShouldBe(409);
        (await close.History.SingleAsync()).Frozen.ShouldBeTrue();
        statement.ReleasedBy.ShouldBeNull();
    }

    [Theory]
    [InlineData("Blocked", "Suppressed", 1, 1, 0, 0)]
    [InlineData("Blocked", "PricingUnavailable", 1, 0, 1, 0)]
    [InlineData("Held", "Timeout", 0, 0, 0, 1)]
    public async Task Submission_outcomes_do_not_imply_delivery(string state, string reason, int blocked, int suppressed,
        int unpriced, int unknown)
    {
        using var s = new Scenario(true);
        await s.SendAsync(await SetupAsync(s));
        var request = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        request.State = state;
        request.Reason = reason;
        request.RevisionId = null;
        var funnel = new Funnel(request, new MessageProcessingRecord { CreatedAt = Now }, [], [], [], [], null, false);
        var row = funnel.Rows(1).Single(x => !x.Events);
        row.Revision.ShouldBe(request.TemplateRevision);
        row.Blocked.ShouldBe(blocked);
        row.Suppressed.ShouldBe(suppressed);
        row.Unpriced.ShouldBe(unpriced);
        row.Unknown.ShouldBe(unknown);
        row.Delivered.ShouldBe(0);
        row.Settled.ShouldBe(0);
    }

    [Fact]
    public async Task Failed_attempt_preserves_held_funds_and_uses_provider_day_for_events()
    {
        using var s = new Scenario(true);
        await s.SendAsync(await SetupAsync(s));
        var request = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var attempt = new WhatsAppAttempt
        {
            Number = 1,
            SenderId = "sender",
            ProviderId = "receipt",
            Result = "Accepted",
            StartedAt = Now
        };
        var hold = new Coverage { Attempt = 1, Amount = Price.Ceiling, Price = JsonSerializer.Serialize(Price with { Market = "IN" }) };
        var failure = new DeliveryItem
        {
            Id = "failed",
            Scope = s.Settings.Scope,
            Attempt = 1,
            Sender = "sender",
            ProviderId = "receipt",
            Kind = "failed",
            ProviderTime = Now,
            Received = Now.AddDays(1)
        };
        var funnel = new Funnel(request, new MessageProcessingRecord { CreatedAt = Now }, [attempt], [failure], [hold], [], null, false);
        var day = funnel.Rows(1).Single(x => x.Events);
        day.Market.ShouldBe("IN");
        day.Failed.ShouldBe(1);
        day.Held.ShouldBe(Price.Ceiling);
        day.Delivered.ShouldBe(0);
        day.Estimate.ShouldBe(0);
    }
}
