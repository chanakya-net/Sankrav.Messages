using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class IdentityInboxTests
{
    [Fact]
    public async Task RepeatedSidRevocationsAreAppliedBeforeGapRepairAndExactDuplicatesAreAcknowledged()
    {
        await using var fixture = new ReconciliationFixture();
        var session = await fixture.SeedSessionAsync();
        var first = Event(2, "SessionRevoked", new { sid = ReconciliationFixture.Sid });
        var second = Event(3, "SessionRevoked", new { sid = ReconciliationFixture.Sid });
        var delivery = fixture.Delivery(first, second);
        Assert.True(await fixture.Inbox.CommitAsync(delivery, default));
        Assert.True(await fixture.Inbox.CommitAsync(delivery, default));
        Assert.Single(fixture.Db.Set<IdentitySessionTombstone>());
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync(s => s.Id == session.Id)).Revoked);
        var stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.True(stream.Uncertain);
        Assert.Equal(0, stream.Position);
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "ProfileChanged", new { profileVersion = 2 })), default));
        Assert.Equal(3, stream.Position);
        Assert.True(stream.Uncertain);
        Assert.Null(stream.LastSnapshotAt);
        var reconciliation = (await fixture.Work.ClaimAsync(default))!;
        await fixture.Work.ApplySnapshotAsync(reconciliation, new Snapshot([]), default);
        Assert.False((await fixture.Db.Set<IdentityStream>().SingleAsync()).Uncertain);
    }

    [Fact]
    public async Task ConflictingEventIdOrPositionQuarantinesAndRevokesSessions()
    {
        await using var fixture = new ReconciliationFixture();
        var session = await fixture.SeedSessionAsync();
        var first = Event(1, "ProfileChanged", new { profileVersion = 1 });
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(first), default));
        Assert.False(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "ProfileChanged", new { profileVersion = 2 })), default));
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Quarantined);
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync(s => s.Id == session.Id)).Revoked);
        Assert.Single(fixture.Db.Set<IdentityEventInbox>());
    }

    [Fact]
    public async Task NewerEnableCannotBeOverwrittenByStaleDisableAndClosureIsTerminal()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync(revision: 4);
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(2, "AccountEnabled", new { revision = 4 })), default));
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "AccountDisabled", new { revision = 3 })), default));
        var subject = await fixture.Db.Set<IdentityProductSubject>().SingleAsync();
        Assert.Equal("active", subject.State);
        Assert.Equal(4, subject.RevisionFloor);
        Assert.False((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(3, "AccountClosed", new { revision = 5 })), default));
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(4, "AccountEnabled", new { revision = 6 })), default));
        Assert.Equal("closed", subject.State);
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
    }

    [Fact]
    public async Task LogoutReplaysAreHarmlessAndSubjectLogoutFencesInFlightAuthentication()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        await fixture.SeedSessionAsync();
        var timestamp = fixture.Time.GetUtcNow().ToUnixTimeSeconds();
        var logout = new Logout(ReconciliationFixture.Issuer, ReconciliationFixture.Client, timestamp, timestamp + 60, "jti-1",
            new Dictionary<string, JsonElement>
            {
                ["http://schemas.openid.net/event/backchannel-logout"] = JsonSerializer.SerializeToElement(new { })
            },
            ReconciliationFixture.Subject);
        Assert.True(await fixture.Inbox.LogoutAsync(logout, default));
        Assert.True(await fixture.Inbox.LogoutAsync(logout, default));
        Assert.False(await fixture.Inbox.LogoutAsync(logout with { Sub = "different" }, default));
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
        Assert.Equal("unavailable", (await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(),
            TimeSpan.FromHours(1), default)).Outcome);
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("approved", (await fixture.Store.EstablishAsync(fixture.Login with { Sid = "new-sid" }, fixture.Status,
            fixture.Time.GetUtcNow(), TimeSpan.FromHours(1), default)).Outcome);
    }

    internal static LifecycleEvent Event(long position, string type, object payload) =>
        new(Guid.NewGuid().ToString("D"), position, 1, ReconciliationFixture.Subject, type, 1, JsonSerializer.SerializeToElement(payload));
}
