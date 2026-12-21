using MessageBridge.Application.Providers;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class RecoveryGuardTests
{
    [Theory]
    [InlineData("ready", "Simulated")]
    [InlineData("deleted", "Blocked")]
    [InlineData("replaced", "Blocked")]
    [InlineData("expired", "Blocked")]
    [InlineData("missing", "Blocked")]
    [InlineData("changed", "Blocked")]
    [InlineData("evidence", "Blocked")]
    [InlineData("accepted", "Blocked")]
    [InlineData("not-throttled", "Blocked")]
    [InlineData("different-sender", "Blocked")]
    [InlineData("revoked", "Blocked")]
    [InlineData("deadline", "Blocked")]
    public async Task Only_unchanged_protected_invoice_can_be_retried(string scenario, string expected)
    {
        using var s = new Scenario(true);
        var draft = CatalogFixtures.Receipt with { Variant = "Attachment" };
        await s.SetupAsync(draft);
        await s.Catalog.RegisterAsync("retail", s.File());
        var c = Scenario.Request(draft);
        var calls = new List<object>();
        Task<WhatsAppReceipt> Submit(WhatsAppMessage message, object template, CancellationToken token)
        {
            calls.Add(template);
            return Task.FromResult(calls.Count == 1 ? new WhatsAppReceipt(WhatsAppOutcome.Rejected, ProviderCode: 130429)
            {
                RetryAfter = scenario == "deadline" ? DateTimeOffset.UtcNow.AddDays(1) : null
            } : new WhatsAppReceipt(WhatsAppOutcome.Simulated));
        }
        await s.SendAsync(c, Submit);
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var media = await s.Db.Set<MediaPreparation>().SingleAsync();
        var previous = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        previous.NextEligibleAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        switch (scenario)
        {
            case "deleted":
                media.State = "Deleted";
                break;
            case "replaced":
                s.Db.Entry(media).Property(m => m.Digest).CurrentValue = "other";
                break;
            case "expired":
                media.Expires = DateTimeOffset.UtcNow.AddMinutes(-1);
                break;
            case "missing":
                media.MediaId = null;
                break;
            case "changed":
                d.RequestDigest = "other";
                break;
            case "evidence":
                s.Db.Add(new DeliveryItem { Id = "fact", Scope = s.Settings.Scope, DispatchId = d.Id, Kind = "delivered" });
                break;
            case "accepted":
                previous.ProviderId = "accepted";
                break;
            case "not-throttled":
                previous.ProviderCode = 131026;
                break;
            case "different-sender":
                previous.SenderId = "other";
                break;
            case "revoked":
                s.Settings.Bindings.Clear();
                break;
        }
        await s.Db.SaveChangesAsync();
        await s.Sender(Submit).RetryAsync(d.Id, default);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe(expected);
        calls.Count.ShouldBe(scenario == "ready" ? 2 : 1);
        s.Reads.ShouldBe(1);
    }

    [Fact]
    public async Task Linked_dispatch_checks_parent_identity_and_sender_pause_before_crossing_submission_boundary()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        s.Responses.Enqueue("timeout");
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt));
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        (await RecoveryGate.BlockReasonAsync(s.Db, null, d)).ShouldBeNull();
        (await RecoveryGate.BlockReasonAsync(s.Db, s.Settings, d)).ShouldBeNull();
        var linkId = Guid.NewGuid();
        d.TransactionReference = linkId.ToString();
        (await RecoveryGate.BlockReasonAsync(s.Db, s.Settings, d)).ShouldBeNull();
        var link = new DeliveryLink { Id = linkId, Scope = s.Settings.Scope, ParentId = Guid.NewGuid(), Reason = "Test", Actor = "alpha" };
        s.Db.Add(link);
        await s.Db.SaveChangesAsync();
        (await RecoveryGate.BlockReasonAsync(s.Db, s.Settings, d)).ShouldBe("RecoveryBlocked");
        link.ParentId = d.Id;
        (await RecoveryGate.BlockReasonAsync(s.Db, s.Settings, d)).ShouldBe("RecoveryBlocked");
        s.Db.Add(new SenderIncident { Scope = s.Settings.Scope, Sender = s.Settings.Sender.PhoneNumberId });
        await s.Db.SaveChangesAsync();
        (await RecoveryGate.BlockReasonAsync(s.Db, s.Settings, d)).ShouldBe("SenderPaused");
    }
}
