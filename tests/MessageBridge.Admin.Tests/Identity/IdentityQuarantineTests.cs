using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;
using static MessageBridge.Admin.Tests.Identity.IdentityInboxTests;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class IdentityQuarantineTests
{
    [Fact]
    public async Task QuarantinedStreamDoesNotPollOrApplyInFlightSnapshotOrOverwriteReason()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync();
        var denied = Event(1, "AccountDisabled", new { revision = 2 });
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(denied), default));
        var inFlight = (await fixture.Work.ClaimAsync(default))!;
        Assert.False(await fixture.Inbox.CommitAsync(
            fixture.Delivery(Event(1, "AccountEnabled", new { revision = 3 })), default));
        await fixture.Work.ApplySnapshotAsync(inFlight, new Snapshot([ActiveAt(2, 3)]), default);
        var state = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.True(state.Quarantined);
        Assert.Equal("conflicting_delivery", state.GapReason);
        Assert.Equal(1, state.Position);
        Assert.Equal("inactive", (await fixture.Db.Set<IdentityProductSubject>().SingleAsync()).State);
        await fixture.Work.ReleaseAsync(inFlight, default);
        var next = (await fixture.Work.ClaimAsync(default))!;
        Assert.False(next.SnapshotDue);
    }

    [Fact]
    public async Task SnapshotWithLaterGapDoesNotApplyEarlierActiveFact()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync();
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "AccountDisabled", new { revision = 2 })), default));
        var cycle = (await fixture.Work.ClaimAsync(default))!;
        await fixture.Work.ApplySnapshotAsync(cycle, new Snapshot([ActiveAt(2, 3), ActiveAt(4, 4)]), default);
        var stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        var subject = await fixture.Db.Set<IdentityProductSubject>().SingleAsync();
        Assert.True(stream.Quarantined);
        Assert.Equal("snapshot_gap", stream.GapReason);
        Assert.Equal(1, stream.Position);
        Assert.Equal("inactive", subject.State);
        Assert.Equal(2, subject.RevisionFloor);
    }

    [Fact]
    public async Task DisplacedSubjectCannotEnrollAgainstAccountWithAnotherCurrentLink()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var session = await fixture.SeedSessionAsync();
        fixture.Db.Add(new OperatorIdentityLink
        {
            Scope = fixture.Settings.Scope,
            Issuer = ReconciliationFixture.Issuer,
            Product = ReconciliationFixture.Product,
            Subject = "displaced-subject",
            AccountId = session.Account.Id,
            Generation = 1,
            State = "disabled"
        });
        session.Account.Generation = 2;
        await fixture.Db.SaveChangesAsync();
        var result = await fixture.Store.EstablishAsync(fixture.Login with { Subject = "displaced-subject" },
            fixture.Status, fixture.Time.GetUtcNow(), TimeSpan.FromHours(1), default);
        Assert.Equal("denied", result.Outcome);
        Assert.Empty(fixture.Db.Set<IdentityEnrollment>());
    }

    private static Sankrav.Identity.Contracts.Change ActiveAt(long position, long revision) =>
        new(position, ReconciliationFixture.Subject, revision, true, 1);
}
