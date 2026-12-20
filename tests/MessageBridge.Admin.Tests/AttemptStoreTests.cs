using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class AttemptStoreTests
{
    [Fact]
    public async Task Claim_stage_take_and_cancel_are_one_way_and_expiry_bounded()
    {
        await using var host = new AdminHost();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<OperatorAttemptStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        (await store.ClaimAsync("missing", now, default)).ShouldBeNull();
        (await store.TakeAsync("missing", now, default)).ShouldBeNull();
        (await store.StageAsync("missing", "evidence", now.AddMinutes(1), default)).ShouldBeFalse();
        await store.CancelAsync("missing", default);
        await store.CreateAsync("first", "opaque-attempt", now.AddMinutes(5), default);
        (await store.StageAsync("first", "premature", now.AddMinutes(1), default)).ShouldBeFalse();
        (await store.ClaimAsync("first", now, default)).ShouldBe("opaque-attempt");
        (await store.ClaimAsync("first", now, default)).ShouldBeNull();
        (await store.StageAsync("first", "overlong", now.AddMinutes(6), default)).ShouldBeFalse();
        (await store.StageAsync("first", "expired", now, default)).ShouldBeFalse();
        (await store.StageAsync("first", "opaque-evidence", now.AddMinutes(1), default)).ShouldBeTrue();
        (await store.StageAsync("first", "replacement", now.AddSeconds(30), default)).ShouldBeFalse();
        (await store.TakeAsync("first", now, default)).ShouldBe("opaque-evidence");
        store.CompletedAttemptId.ShouldNotBeNull();
        (await store.TakeAsync("first", now, default)).ShouldBeNull();

        await store.CreateAsync("second", "cancelled-attempt", now.AddMinutes(5), default);
        await store.CancelAsync("second", default);
        (await store.ClaimAsync("second", clock.GetUtcNow(), default)).ShouldBeNull();
        var db = services.GetRequiredService<MessageBridgeDbContext>();
        var entries = await db.Set<IdentityAttempt>().ToListAsync();
        entries.Count.ShouldBe(2);
        entries.All(row => row.ProtectedPayload == null).ShouldBeTrue();
    }
}
