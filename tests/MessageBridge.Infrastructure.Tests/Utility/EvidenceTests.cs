using System.Text.Json;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V1;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class EvidenceTests
{
    [Fact]
    public async Task Opaque_match_survives_missing_receipt_and_follow_up_without_reference()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        var request = Scenario.Request(CatalogFixtures.Receipt);
        s.Responses.Enqueue("timeout");
        (await s.SendAsync(request)).ShouldBe("Held");
        var attempt = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        var now = DateTimeOffset.UtcNow;
        await ProjectAsync(s);
        var original = await s.Db.Set<DeliveryView>().SingleAsync();
        original.State.ShouldBe("Unknown");
        var item = Fact(s, attempt.CallbackReference, "sent");
        s.Db.Add(item);
        await ProjectAsync(s);
        original.State.ShouldBe("Sent");
        item.Match.ShouldBe("Matched");
        var read = Fact(s, null, "read");
        s.Db.Add(read);
        await ProjectAsync(s);
        original.State.ShouldBe("Read");
        var late = Fact(s, null, "delivered");
        s.Db.Add(late);
        await ProjectAsync(s);
        original.Version.ShouldBe(3);
        var mismatch = Fact(s, Guid.NewGuid(), "failed");
        attempt.ProviderId = "wamid.fixture";
        s.Db.Add(mismatch);
        await ProjectAsync(s);
        mismatch.Match.ShouldBe("Quarantined");
        var unmatched = Fact(s, null, "sent");
        unmatched.ProviderId = "missing";
        unmatched.Received = now.AddMinutes(-20);
        s.Db.Add(unmatched);
        await ProjectAsync(s);
        unmatched.Alerted.ShouldBeTrue();
        unmatched.DispatchId.ShouldBeNull();
        var latest = await s.Db.Set<DeliveryEvent>().OrderByDescending(x => x.Version).FirstAsync();
        var status = JsonSerializer.Deserialize<WhatsAppDeliveryStatusV1>(latest.Payload)!;
        status.ApplicationId.ShouldBe("retail");
        status.State.ShouldBe("Read");
        status.EventId.ShouldBe(latest.Id);
        status.MessageId.ShouldBe(request.MessageId);
        status.CorrelationId.ShouldBe(request.CorrelationId);
        status.TenantId.ShouldBe(request.TenantId);
        status.ProjectionVersion.ShouldBe(3);
        status.Environment.ShouldBe(s.Settings.Environment);
        status.OccurredAtUtc.ShouldBeGreaterThanOrEqualTo(now);
        status.Conflict.ShouldBeFalse();
        status.Reason.ShouldBeNull();
        latest.Payload.ShouldNotContain(request.PhoneNumber);
        s.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Late_receipts_are_immutable_and_multiple_provider_identifiers_raise_a_conflict()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        s.Responses.Enqueue("timeout");
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt));
        var receipt = await s.Db.Set<WhatsAppAttempt>().AsNoTracking().SingleAsync();
        (await DurableWhatsAppSender.PreserveReceiptAsync(s.Db, receipt)).ShouldBeFalse();
        receipt.Result = "Accepted";
        receipt.AcceptedAt = DateTimeOffset.UtcNow;
        receipt.ProviderId = "wamid.first";
        (await DurableWhatsAppSender.PreserveReceiptAsync(s.Db, receipt)).ShouldBeTrue();
        (await DurableWhatsAppSender.PreserveReceiptAsync(s.Db, receipt)).ShouldBeTrue();
        receipt.ProviderId = "wamid.other";
        (await DurableWhatsAppSender.PreserveReceiptAsync(s.Db, receipt)).ShouldBeFalse();
        await ProjectAsync(s);
        var view = await s.Db.Set<DeliveryView>().SingleAsync();
        view.State.ShouldBe("Accepted");
        view.Reason.ShouldBe("LateReceipt");
        receipt.Number++;
        receipt.CallbackReference = Guid.NewGuid();
        s.Db.Add(receipt);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).Version++;
        await ProjectAsync(s);
        view.Conflict.ShouldBeTrue();
        view.Reason.ShouldBe("MultipleProviderReceipts");
    }

    [Fact]
    public async Task Historical_holds_are_unverified_and_do_not_emit_events()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        s.Responses.Enqueue("timeout");
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt));
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).Legacy = true;
        await ProjectAsync(s);
        (await s.Db.Set<DeliveryView>().SingleAsync()).State.ShouldBe("Unverified");
        (await s.Db.Set<DeliveryEvent>().AnyAsync()).ShouldBeFalse();
        (await DeliveryProjection.RunAsync(s.Db, s.Settings, DateTimeOffset.UtcNow, default)).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivered_parent_flags_both_timelines_only_after_child_submission(bool submitted)
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        s.Responses.Enqueue("timeout");
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt));
        var first = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        var link = new DeliveryLink
        {
            Id = Guid.NewGuid(),
            ParentId = first.DispatchId,
            Scope = s.Settings.Scope,
            Reason = "reviewed",
            Actor = "alpha"
        };
        s.Db.Add(link);
        await s.Db.SaveChangesAsync();
        if (submitted)
        {
            var second = Scenario.Request(CatalogFixtures.Receipt);
            second.TransactionRef = link.Id.ToString();
            s.Responses.Enqueue("timeout");
            await s.SendAsync(second);
        }
        s.Db.Add(Fact(s, first.CallbackReference, "delivered"));
        await ProjectAsync(s);
        var views = await s.Db.Set<DeliveryView>().ToListAsync();
        views.Count.ShouldBe(submitted ? 2 : 1);
        views.All(v => v.Conflict == submitted).ShouldBeTrue();
        views.Single(v => v.DispatchId == first.DispatchId).State.ShouldBe("Delivered");
    }

    [Theory]
    [InlineData("Approved", "en_US", "Scheduled")]
    [InlineData("Approved", "fr_FR", "Quarantined")]
    [InlineData("Submitting", "en_US", "Refresh")]
    public async Task Template_refresh_matches_provider_language_and_defers_a_busy_revision(string status, string language, string match)
    {
        using var s = new Scenario(true);
        var revision = await s.SetupAsync(CatalogFixtures.Receipt);
        revision.Status = status;
        var now = DateTimeOffset.UtcNow;
        var item = new DeliveryItem
        {
            Scope = s.Settings.Scope,
            Kind = "Template",
            Match = "Refresh",
            Id = "event",
            ProviderId = revision.ProviderId,
            TemplateLocale = language,
            Due = now,
            Received = now
        };
        s.Db.Add(item);
        await s.Db.SaveChangesAsync();
        await s.Catalog.ScheduleAsync();
        item.Match.ShouldBe(match);
        if (status == "Submitting")
        {
            item.Due.ShouldBeGreaterThan(now);
        }
        (await s.Catalog.Operations.AnyAsync(o => o.Kind == "Sync")).ShouldBe(match == "Scheduled");
        (await s.Catalog.Operations.AnyAsync(o => o.Kind == "Create")).ShouldBeFalse();
    }

    [Fact]
    public async Task Running_sync_cannot_consume_a_new_template_webhook()
    {
        using var s = new Scenario(true);
        var revision = await s.SetupAsync(CatalogFixtures.Receipt);
        var active = await s.Catalog.QueueAsync(revision.Id, revision.Version, false, "system");
        active.State = "Running";
        var item = new DeliveryItem
        {
            Scope = s.Settings.Scope,
            Kind = "Template",
            Match = "Refresh",
            Id = "pause",
            ProviderId = revision.ProviderId,
            TemplateLocale = "en_US",
            Due = DateTimeOffset.UtcNow,
            Received = DateTimeOffset.UtcNow
        };
        s.Db.Add(item);
        await s.Db.SaveChangesAsync();
        await s.Catalog.ScheduleAsync();
        item.Match.ShouldBe("Refresh");
        item.Due.ShouldBeGreaterThan(item.Received);
        active.State = "Done";
        item.Due = DateTimeOffset.UtcNow;
        await s.Db.SaveChangesAsync();
        await s.Catalog.ScheduleAsync();
        item.Match.ShouldBe("Scheduled");
        (await s.Catalog.Operations.CountAsync(o => o.Kind == "Sync")).ShouldBe(2);
    }

    [Fact]
    public async Task Shadow_comparison_detects_drift_and_rebuild_emits_only_a_higher_correction()
    {
        using var s = new Scenario(true);
        await s.SetupAsync(CatalogFixtures.Receipt);
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt));
        await ProjectAsync(s);
        var view = await s.Db.Set<DeliveryView>().SingleAsync();
        view.State = "Failed";
        await Should.ThrowAsync<InvalidOperationException>(() => DeliveryProjection.RebuildAsync(s.Db, s.Settings, true, default));
        await s.Db.SaveChangesAsync();
        (await DeliveryProjection.RebuildAsync(s.Db, s.Settings, true, default)).ShouldBe((1, 1));
        (await s.Db.Set<DeliveryView>().SingleAsync()).State.ShouldBe("Failed");
        (await DeliveryProjection.RebuildAsync(s.Db, s.Settings, false, default)).ShouldBe((1, 1));
        (await DeliveryProjection.RebuildAsync(s.Db, s.Settings, false, default)).ShouldBe((1, 0));
        (await s.Db.Set<DeliveryView>().SingleAsync()).State.ShouldBe("Simulated");
        (await s.Db.Set<DeliveryEvent>().OrderBy(e => e.Version).Select(e => e.Version).ToArrayAsync()).ShouldBe([1, 2]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("legacy")]
    [InlineData("conflict")]
    [InlineData("mismatch")]
    [InlineData("current")]
    [InlineData("changed")]
    public async Task Repair_requires_verified_unchanged_evidence(string mode)
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        s.Responses.Enqueue("timeout");
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt));
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var attempt = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        if (mode != "missing")
        {
            await ProjectAsync(s);
            var view = await s.Db.Set<DeliveryView>().SingleAsync();
            view.Conflict = mode == "conflict";
            d.Legacy = mode == "legacy";
            attempt.Result = d.State = "Accepted";
            attempt.ProviderId = "receipt";
            if (mode == "current")
            {
                view.State = "Accepted";
                view.Reason = d.Reason;
            }
            if (mode == "mismatch")
            {
                var item = Fact(s, attempt.CallbackReference, "sent");
                item.DispatchId = d.Id;
                item.Attempt = 1;
                item.Match = "Matched";
                s.Db.Add(item);
            }
            await s.Db.SaveChangesAsync();
        }
        var decision = await DeliveryRepair.InspectAsync(s.Db, s.Settings, d.Id);
        decision.CanRepair.ShouldBe(mode == "changed");
        await Should.ThrowAsync<CatalogError>(() => DeliveryRepair.ApplyAsync(s.Db, s.Settings, d.Id,
            decision with { Revision = -1 }));
    }

    private static DeliveryItem Fact(Scenario s, Guid? reference, string kind) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Scope = s.Settings.Scope,
        Sender = s.Settings.Sender.PhoneNumberId,
        Reference = reference,
        ProviderId = "wamid.fixture",
        Kind = kind,
        Received = DateTimeOffset.UtcNow
    };

    private static async Task ProjectAsync(Scenario s)
    {
        await s.Db.SaveChangesAsync();
        await DeliveryProjection.RunAsync(s.Db, s.Settings, DateTimeOffset.UtcNow, default);
    }

    [Theory]
    [InlineData("Preparing", "Pending")]
    [InlineData("Blocked", "Suppressed")]
    [InlineData("Parked", "Failed")]
    [InlineData("Simulated", "Simulated")]
    public void Maps_local_states_without_claiming_delivery(string local, string expected) =>
        DeliveryProjection.Reduce(local, []).State.ShouldBe(expected);

    [Fact]
    public async Task Credential_rejection_pauses_only_the_sender_and_prevents_new_submissions()
    {
        using var s = new Scenario();
        await s.SetupAsync(CatalogFixtures.Receipt);
        s.Responses.Enqueue("""{"error":{"code":190}}""");
        (await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt))).ShouldBe("Rejected");
        (await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt))).ShouldBe("SenderPaused");
        (await RecoveryGate.PausedAsync(s.Db, s.Settings)).ShouldBeTrue();
        var incident = await s.Db.Set<SenderIncident>().SingleAsync();
        incident.Code.ShouldBe(190);
        s.Requests.Count.ShouldBe(1);
        await ProjectAsync(s);
        (await s.Db.Set<DeliveryView>().AnyAsync(v => v.Reason == "SenderPaused")).ShouldBeTrue();
        s.Settings.Sender.PhoneNumberId = "other";
        (await RecoveryGate.PausedAsync(s.Db, s.Settings)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("expired", "RequestExpired")]
    [InlineData("corrupt", "RetryInputUnavailable")]
    [InlineData("denied", "SubmissionBlocked")]
    public async Task Retry_fails_closed_when_inputs_change(string scenario, string expected)
    {
        using var s = new Scenario(true);
        await s.SetupAsync(CatalogFixtures.Receipt);
        var calls = 0;
        Task<WhatsAppReceipt> Submit(WhatsAppMessage message, object template, CancellationToken token)
        {
            calls++;
            return Task.FromResult(new WhatsAppReceipt(WhatsAppOutcome.Rejected, ProviderCode: 131056));
        }
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt), Submit);
        await ProjectAsync(s);
        (await s.Db.Set<DeliveryView>().SingleAsync()).State.ShouldBe("Pending");
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        (await s.Db.Set<WhatsAppAttempt>().SingleAsync()).NextEligibleAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        if (scenario == "expired")
        {
            d.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        }
        if (scenario == "corrupt")
        {
            (await s.Db.Set<ProtectedWhatsAppPayload>().SingleAsync()).Ciphertext = new byte[64];
        }
        if (scenario == "denied")
        {
            s.Binding.Policy = "Deny";
        }
        await s.Db.SaveChangesAsync();
        await s.Sender(Submit).RetryAsync(d.Id, default);
        await ProjectAsync(s);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).Reason.ShouldBe(expected);
        calls.ShouldBe(1);
    }
}
