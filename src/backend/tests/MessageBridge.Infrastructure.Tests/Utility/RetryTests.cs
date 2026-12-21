using MessageBridge.Application.Providers;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests.Utility;

public sealed class RetryTests
{
    private static readonly WhatsAppReceipt Throttle = new(WhatsAppOutcome.Rejected, ProviderCode: 130429);

    [Theory]
    [InlineData("rotated")]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("exhausted")]
    [InlineData("unconfirmed")]
    [InlineData("grant")]
    [InlineData("revision")]
    [InlineData("tenant")]
    [InlineData("message")]
    [InlineData("fingerprint")]
    [InlineData("no-key")]
    public async Task Recheck_all_dependencies_before_retrying(string mutation)
    {
        using var s = new Scenario(true);
        await s.SetupAsync(CatalogFixtures.Receipt);
        var calls = 0;
        Task<WhatsAppReceipt> Submit(WhatsAppMessage message, object template, CancellationToken token)
        {
            calls++;
            return Task.FromResult(Throttle);
        }
        await s.SendAsync(Scenario.Request(CatalogFixtures.Receipt), Submit);
        var d = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var record = await s.Db.MessageProcessingRecords.SingleAsync();
        var payload = await s.Db.Set<ProtectedWhatsAppPayload>().SingleAsync();
        var attempt = await s.Db.Set<WhatsAppAttempt>().SingleAsync();
        attempt.NextEligibleAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var key = s.Binding.KeyVariable;
        switch (mutation)
        {
            case "rotated":
                s.Binding.KeyVersion++;
                break;
            case "missing":
                s.Db.Remove(payload);
                break;
            case "expired":
                payload.ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1);
                break;
            case "exhausted":
                s.Db.Remove(attempt);
                s.Db.Add(new WhatsAppAttempt
                {
                    DispatchId = d.Id,
                    Number = 4,
                    SenderId = attempt.SenderId,
                    NextEligibleAt = attempt.NextEligibleAt
                });
                break;
            case "unconfirmed":
                attempt.Result = "Held";
                break;
            case "grant":
                d.GrantId = Guid.NewGuid();
                break;
            case "revision":
                d.RevisionId = Guid.NewGuid();
                break;
            case "tenant":
                d.TenantId = "other";
                break;
            case "message":
                record.MessageId = "other";
                break;
            case "fingerprint":
                record.PayloadHash = "other";
                break;
            case "no-key":
                s.Binding.KeyVariable = Guid.NewGuid().ToString();
                break;
        }
        await s.Db.SaveChangesAsync();
        await s.Sender(Submit).RetryAsync(d.Id, default);
        s.Binding.KeyVariable = key;
        calls.ShouldBe(1);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe("Blocked");
    }

    [Fact]
    public void Only_explicit_temporary_refusal_can_schedule_with_provider_minimum()
    {
        var now = DateTimeOffset.UtcNow;
        UtilityDelivery.RetryTime(Throttle, 1, now, default).ShouldBe(now.AddMinutes(1));
        UtilityDelivery.RetryTime(Throttle, 2, now, default).ShouldBe(now.AddMinutes(5));
        UtilityDelivery.RetryTime(Throttle, 3, now, default).ShouldBe(now.AddMinutes(30));
        UtilityDelivery.RetryTime(Throttle, 4, now, default).ShouldBeNull();
        var minimum = Throttle with { RetryAfter = now.AddMinutes(10) };
        UtilityDelivery.RetryTime(minimum, 1, now, default).ShouldBe(minimum.RetryAfter);
        UtilityDelivery.RetryTime(Throttle with { ProviderId = "accepted" }, 1, now, default).ShouldBeNull();
        UtilityDelivery.RetryTime(Throttle with { ProviderCode = 131026 }, 1, now, default).ShouldBeNull();
        UtilityDelivery.RetryTime(Throttle with { Outcome = WhatsAppOutcome.Held }, 1, now, default).ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pause_preserves_the_retry_and_key_rotation_requires_the_original_key(bool retainKey)
    {
        using var s = new Scenario(true);
        await s.SetupAsync(CatalogFixtures.Receipt);
        var request = Scenario.Request(CatalogFixtures.Receipt);
        var calls = 0;
        Task<WhatsAppReceipt> Submit(WhatsAppMessage message, object template, CancellationToken token) =>
            Task.FromResult(++calls == 1 ? Throttle : new WhatsAppReceipt(WhatsAppOutcome.Simulated));
        await s.SendAsync(request, Submit);
        var dispatch = await s.Db.Set<WhatsAppDispatch>().SingleAsync();
        var incident = new SenderIncident { Id = Guid.NewGuid(), Scope = s.Settings.Scope, Sender = s.Settings.Sender.PhoneNumberId };
        s.Db.Add(incident);
        (await s.Db.Set<WhatsAppAttempt>().SingleAsync()).NextEligibleAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await s.Db.SaveChangesAsync();
        await s.Sender(Submit).RetryAsync(dispatch.Id, default);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe("RetryScheduled");
        (await s.Db.Set<WhatsAppAttempt>().SingleAsync()).NextEligibleAt.ShouldNotBeNull();
        (await s.Db.Set<ProtectedWhatsAppPayload>().SingleAsync()).KeyVersion.ShouldBe(1);
        (await s.Db.MessageProcessingRecords.SingleAsync()).ProcessedAt.ShouldBeNull();
        calls.ShouldBe(1);
        var binding = s.Settings.Bindings[request.ApplicationId];
        binding.KeyVersion++;
        if (retainKey)
        {
            binding.PreviousKeyVariables[1] = binding.KeyVariable;
        }
        (await s.Db.Set<SenderIncident>().SingleAsync()).Resumed = DateTimeOffset.UtcNow;
        await s.Db.SaveChangesAsync();
        await s.Sender(Submit).RetryAsync(dispatch.Id, default);
        calls.ShouldBe(retainKey ? 2 : 1);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe(retainKey ? "Simulated" : "Blocked");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refusals_are_bounded_and_MetaTest_never_repeats_a_confirmed_send(bool simulated)
    {
        using var s = new Scenario(simulated);
        await s.SetupAsync(CatalogFixtures.Receipt);
        var request = Scenario.Request(CatalogFixtures.Receipt);
        var calls = new List<Guid>();
        Task<WhatsAppReceipt> Submit(WhatsAppMessage message, object template, CancellationToken token)
        {
            calls.Add(message.CallbackReference);
            return Task.FromResult(Throttle);
        }
        await s.SendAsync(request, Submit);
        var id = (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).Id;
        await s.Sender(Submit).RetryAsync(id, default);
        await s.SendAsync(request, Submit);
        calls.Count.ShouldBe(1);
        for (var i = 0; i < 5; i++)
        {
            var previous = await s.Db.Set<WhatsAppAttempt>().OrderByDescending(x => x.Number).FirstAsync();
            if (previous.NextEligibleAt.HasValue)
            {
                previous.NextEligibleAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                await s.Db.SaveChangesAsync();
            }
            await s.Sender(Submit).RetryAsync(id, default);
        }
        calls.Count.ShouldBe(simulated ? 4 : 1);
        calls.Distinct().Count().ShouldBe(calls.Count);
        (await s.Db.Set<ProtectedWhatsAppPayload>().CountAsync()).ShouldBe(0);
        (await s.Db.Set<WhatsAppDispatch>().SingleAsync()).State.ShouldBe(simulated ? "Parked" : "Rejected");
    }
}
