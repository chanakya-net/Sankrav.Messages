using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;
using static MessageBridge.Admin.Tests.Identity.IdentityInboxTests;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class IdentityReconciliationTests
{
    [Fact]
    public async Task SnapshotRepairsContiguousGapAndRetainsReplayWorkUntilMissingEventArrives()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync();
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(3, "ProfileChanged", new { profileVersion = 2 })), default));
        var cycle = await fixture.Work.ClaimAsync(default);
        Assert.NotNull(cycle);
        await fixture.Work.ApplySnapshotAsync(cycle!, new Snapshot([ChangeAt(1), ChangeAt(2), ChangeAt(3)]), default);
        var state = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.Equal(3, state.Position);
        Assert.False(state.Uncertain);
        Assert.Equal(2, await fixture.Db.Set<IdentitySnapshotPosition>().CountAsync());
        Assert.True(await fixture.Inbox.CommitAsync(
            fixture.Delivery(Event(1, "DeletionReviewRequested", new { caseId = "review-case" })), default));
        Assert.Single(fixture.Db.Set<IdentityDeletionReview>());
        Assert.Single(fixture.Db.Set<IdentitySnapshotPosition>());
    }

    [Fact]
    public async Task MissingRetainedHistoryQuarantinesInsteadOfSkippingHole()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync();
        var cycle = await fixture.Work.ClaimAsync(default);
        Assert.NotNull(cycle);
        await fixture.Work.ApplySnapshotAsync(cycle!, new Snapshot([ChangeAt(5)]), default);
        var state = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.True(state.Quarantined);
        Assert.Equal(0, state.Position);
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
    }

    [Fact]
    public async Task ReceiptsCommitInOrderAndLogoutTerminationDoesNotDependOnEcho()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var pending = await EstablishAsync(fixture);
        await fixture.Provisioning.RunAsync(["identity-approve", pending.RequestId!.Value.ToString("D"), "named-user",
            fixture.Settings.Scope, "deployer", "Independent verification"], TextWriter.Null, default);
        Assert.Equal("provisioning", (await EstablishAsync(fixture)).Outcome);
        var first = await fixture.Work.ClaimAsync(default);
        Assert.Equal("LinkEstablished", first!.Signal!.Type);
        await fixture.Work.FinishSignalAsync(first, new Receipt(first.Signal.Id.ToString("D"), true), false, default);
        await fixture.Work.ReleaseAsync(first, default);
        Assert.Equal("provisioning", (await EstablishAsync(fixture)).Outcome);
        var second = await fixture.Work.ClaimAsync(default);
        Assert.Equal("ProtectedBusinessHistoryEstablished", second!.Signal!.Type);
        await fixture.Work.FinishSignalAsync(second, new Receipt(second.Signal.Id.ToString("D"), true), false, default);
        await fixture.Work.ReleaseAsync(second, default);
        var admitted = await EstablishAsync(fixture);
        Assert.Equal("approved", admitted.Outcome);
        Assert.True(await fixture.Store.LogoutAsync(admitted.SessionId!.Value, fixture.Time.GetUtcNow(), default));
        var end = await fixture.Work.ClaimAsync(default);
        Assert.Equal(ReconciliationFixture.Sid, end!.Termination!.Sid);
        await fixture.Work.FinishTerminationAsync(end, new Receipt(end.Termination.Sid, true), false, default);
        Assert.Equal("committed", (await fixture.Db.Set<IdentityTerminationWork>().SingleAsync()).State);
        Assert.Equal("unavailable", (await EstablishAsync(fixture)).Outcome);
    }

    [Fact]
    public async Task LeaseExpiryAndDisabledGenerationCannotReactivateLink()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var pending = await EstablishAsync(fixture);
        await fixture.Provisioning.RunAsync(["identity-approve", pending.RequestId!.Value.ToString("D"), "named-user",
            fixture.Settings.Scope, "deployer", "Independent verification"], TextWriter.Null, default);
        Assert.Equal("provisioning", (await EstablishAsync(fixture)).Outcome);
        var first = await fixture.Work.ClaimAsync(default);
        Assert.NotNull(first!.Signal);
        Assert.Null(await fixture.Work.ClaimAsync(default));
        fixture.Time.Advance(TimeSpan.FromSeconds(91));
        var next = await fixture.Work.ClaimAsync(default);
        Assert.Equal(first.Signal!.Id, next!.Signal!.Id);
        await fixture.Work.FinishSignalAsync(first, new Receipt(first.Signal.Id.ToString("D"), true), false, default);
        Assert.Equal("pending", (await fixture.Db.Set<IdentitySignalWork>().SingleAsync()).State);
        await fixture.Provisioning.RunAsync(["identity-disable", "named-user", fixture.Settings.Scope, "deployer", "Operator disabled"],
            TextWriter.Null, default);
        await fixture.Work.FinishSignalAsync(next, new Receipt(next.Signal.Id.ToString("D"), true), false, default);
        Assert.Equal("disabled", (await fixture.Db.Set<OperatorIdentityLink>().SingleAsync()).State);
        Assert.Single(fixture.Db.Set<IdentitySignalWork>());
    }

    [Fact]
    public async Task ApplicationReportingIsOptInAndRetriesOriginalAppliedReceiptIndependentlyOfGaps()
    {
        await using var inactive = new ReconciliationFixture();
        var eventFact = Event(2, "ProfileChanged", new { profileVersion = 2 });
        Assert.True(await inactive.Inbox.CommitAsync(inactive.Delivery(eventFact), default));
        Assert.Null((await inactive.Work.ClaimAsync(default))!.Application);

        await using var fixture = new ReconciliationFixture(reportApplication: true);
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(eventFact), default));
        var claimed = await fixture.Work.ClaimAsync(default);
        Assert.NotNull(claimed!.Application);
        var applied = claimed.Application!.Applied;
        Assert.Equal(Guid.Parse(eventFact.Id), claimed.Application.EventId);
        await fixture.Work.FinishApplicationAsync(claimed, false, true, default);
        await fixture.Work.ReleaseAsync(claimed, default);
        var early = await fixture.Work.ClaimAsync(default);
        Assert.Null(early!.Application);
        await fixture.Work.ReleaseAsync(early, default);
        fixture.Time.Advance(TimeSpan.FromSeconds(3));
        var retry = await fixture.Work.ClaimAsync(default);
        Assert.Equal(claimed.Application.EventId, retry!.Application!.EventId);
        Assert.Equal(applied, retry.Application.Applied);
        await fixture.Work.FinishApplicationAsync(retry, true, false, default);
        var stored = await fixture.Db.Set<IdentityEventInbox>().SingleAsync();
        Assert.Equal("reported", stored.ApplicationState);
        Assert.Equal(2, stored.ApplicationAttempts);
        Assert.NotNull(stored.ReportedAt);
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Uncertain);
    }

    private static Sankrav.Identity.Contracts.Change ChangeAt(long position) =>
        new(position, ReconciliationFixture.Subject, 1, true, 1);

    private static Task<IdentityAdmission> EstablishAsync(ReconciliationFixture fixture) =>
        fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(), TimeSpan.FromHours(1), default);
}
