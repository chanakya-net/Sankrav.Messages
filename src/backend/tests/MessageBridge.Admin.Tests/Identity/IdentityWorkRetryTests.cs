using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;
using static MessageBridge.Admin.Tests.Identity.IdentityInboxTests;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class IdentityWorkRetryTests
{
    [Fact]
    public async Task SignalTransientFailureRetriesSameIdAndConflictingReceiptQuarantines()
    {
        await using var fixture = new ReconciliationFixture();
        await SeedSignalAsync(fixture);
        var first = await fixture.Work.ClaimAsync(default);
        Assert.True(await fixture.Work.CanSendSignalAsync(first!, default));
        await fixture.Work.FinishSignalAsync(first!, null, false, default);
        await fixture.Work.ReleaseAsync(first!, default);
        var early = await fixture.Work.ClaimAsync(default);
        Assert.Null(early!.Signal);
        Assert.False(await fixture.Work.CanSendSignalAsync(early, default));
        await fixture.Work.FinishSignalAsync(early, null, false, default);
        await fixture.Work.ReleaseAsync(early, default);
        fixture.Time.Advance(TimeSpan.FromSeconds(3));
        var again = await fixture.Work.ClaimAsync(default);
        Assert.Equal(first!.Signal!.Id, again!.Signal!.Id);
        await fixture.Work.FinishSignalAsync(again, new Receipt("wrong", true), false, default);
        Assert.Equal("quarantined", (await fixture.Db.Set<IdentitySignalWork>().SingleAsync()).State);
        Assert.Null((await fixture.Db.Set<OperatorIdentityLink>().SingleAsync()).LinkedAt);
        await fixture.Work.ReleaseAsync(again, default);
    }

    [Fact]
    public async Task SignalThrottleSurvivesLeaseReleaseAndParksAfterTwelveFailures()
    {
        await using var fixture = new ReconciliationFixture();
        await SeedSignalAsync(fixture);
        for (var attempt = 1; attempt <= 12; attempt++)
        {
            var cycle = await fixture.Work.ClaimAsync(default);
            Assert.NotNull(cycle!.Signal);
            await fixture.Work.FinishSignalAsync(cycle, null, false, default, 300);
            await fixture.Work.ReleaseAsync(cycle, default);
            fixture.Time.Advance(TimeSpan.FromSeconds(299));
            var early = await fixture.Work.ClaimAsync(default);
            Assert.Null(early!.Signal);
            await fixture.Work.ReleaseAsync(early, default);
            fixture.Time.Advance(TimeSpan.FromSeconds(310));
        }
        Assert.Equal("parked", (await fixture.Db.Set<IdentitySignalWork>().SingleAsync()).State);
    }

    [Fact]
    public async Task TerminationFailureRetriesAndLostLeaseCannotCommitOldReceipt()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var session = await fixture.SeedSessionAsync();
        await fixture.Store.LogoutAsync(session.Id, fixture.Time.GetUtcNow(), default);
        var first = await fixture.Work.ClaimAsync(default);
        Assert.NotNull(first!.Termination);
        await fixture.Work.FinishTerminationAsync(first, null, false, default);
        await fixture.Work.ReleaseAsync(first, default);
        fixture.Time.Advance(TimeSpan.FromSeconds(3));
        var second = await fixture.Work.ClaimAsync(default);
        Assert.Equal(first.Termination!.Id, second!.Termination!.Id);
        await fixture.Work.FinishTerminationAsync(first, new Receipt(ReconciliationFixture.Sid, true), false, default);
        Assert.Equal("pending", (await fixture.Db.Set<IdentityTerminationWork>().SingleAsync()).State);
        await fixture.Work.FinishTerminationAsync(second, null, true, default);
        Assert.Equal("quarantined", (await fixture.Db.Set<IdentityTerminationWork>().SingleAsync()).State);
        await fixture.Work.ReleaseAsync(second, default);
    }

    [Fact]
    public async Task SnapshotPaginationKeepsGapUntilFinalPageAndCannotSkipMissingTail()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync();
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(3, "ProfileChanged", new { profileVersion = 3 })), default));
        var first = await fixture.Work.ClaimAsync(default);
        await fixture.Work.ApplySnapshotAsync(first!, new Snapshot([ChangeAt(1)], 1), default);
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Uncertain);
        await fixture.Work.ReleaseAsync(first!, default);
        var final = await fixture.Work.ClaimAsync(default);
        await fixture.Work.ApplySnapshotAsync(final!, new Snapshot([]), default);
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Quarantined);
        await fixture.Work.ReleaseAsync(final!, default);
    }

    [Fact]
    public async Task ExpiryRetiresLocalSessionsAndErasesExpiredAttemptsAndProofs()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var session = await fixture.SeedSessionAsync();
        var now = fixture.Time.GetUtcNow();
        fixture.Db.Add(new IdentityAttempt
        {
            Scope = fixture.Settings.Scope,
            HandleHash = "expired-attempt",
            Purpose = "login",
            Created = now,
            Expires = now.AddMinutes(1)
        });
        fixture.Db.Add(new IdentityProof
        {
            Scope = fixture.Settings.Scope,
            HandleHash = "expired-proof",
            Operation = "review",
            InputDigest = "digest",
            ResourceVersion = "1",
            RequestId = "request",
            SessionId = session.Id,
            LinkGeneration = 1,
            SecurityRevision = 1,
            Expires = now.AddMinutes(1)
        });
        await fixture.Db.SaveChangesAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(31));
        await fixture.Work.ExpireAsync(default);
        Assert.Empty(fixture.Db.Set<IdentityAttempt>());
        Assert.Empty(fixture.Db.Set<IdentityProof>());
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
    }

    [Fact]
    public async Task RepeatedConflictingApplicationReceiptsAreQuarantinedWithoutChangingAppliedEvent()
    {
        await using var fixture = new ReconciliationFixture(reportApplication: true);
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "ProfileChanged", new { profileVersion = 1 })), default));
        var inbox = await fixture.Db.Set<IdentityEventInbox>().SingleAsync();
        inbox.ApplicationAttempts = 9;
        await fixture.Db.SaveChangesAsync();
        var cycle = await fixture.Work.ClaimAsync(default);
        Assert.NotNull(cycle!.Application);
        await fixture.Work.FinishApplicationAsync(cycle, false, true, default);
        var result = await fixture.Db.Set<IdentityEventInbox>().SingleAsync();
        Assert.Equal("quarantined", result.ApplicationState);
        Assert.Equal(10, result.ApplicationAttempts);
        Assert.NotNull(result.Applied);
        Assert.Null(result.ReportedAt);
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Uncertain);
    }

    [Fact]
    public async Task ReleasingUnfinishedLeaseMakesAllWorkImmediatelyClaimableAndOldLeaseCannotCommit()
    {
        await using var fixture = new ReconciliationFixture(reportApplication: true);
        await SeedSignalAsync(fixture);
        fixture.Db.Add(new IdentityTerminationWork
        {
            Scope = fixture.Settings.Scope,
            Issuer = ReconciliationFixture.Issuer,
            Product = ReconciliationFixture.Product,
            Subject = ReconciliationFixture.Subject,
            Sid = ReconciliationFixture.Sid,
            Created = fixture.Time.GetUtcNow(),
            Due = fixture.Time.GetUtcNow()
        });
        await fixture.Db.SaveChangesAsync();
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "ProfileChanged", new { profileVersion = 2 })), default));
        var old = (await fixture.Work.ClaimAsync(default))!;
        Assert.NotNull(old.Signal);
        Assert.NotNull(old.Termination);
        Assert.NotNull(old.Application);
        await fixture.Work.ReleaseAsync(old, default);
        var current = (await fixture.Work.ClaimAsync(default))!;
        Assert.Equal(old.Signal!.Id, current.Signal!.Id);
        Assert.Equal(old.Termination!.Id, current.Termination!.Id);
        Assert.Equal(old.Application!.EventId, current.Application!.EventId);
        await fixture.Work.FinishApplicationAsync(old, true, false, default);
        await fixture.Work.FinishTerminationAsync(old, new Receipt(ReconciliationFixture.Sid, true), false, default);
        await fixture.Work.ApplySnapshotAsync(old, new Snapshot([ChangeAt(2)]), default);
        await fixture.Work.ReleaseAsync(old, default);
        Assert.Equal(current.Lease, (await fixture.Db.Set<IdentityStream>().SingleAsync()).Lease);
        Assert.Equal("pending", (await fixture.Db.Set<IdentityEventInbox>().SingleAsync()).ApplicationState);
        Assert.Equal("pending", (await fixture.Db.Set<IdentityTerminationWork>().SingleAsync()).State);
    }

    [Fact]
    public async Task StaleSignalGenerationIsQuarantinedBeforeExternalWork()
    {
        await using var fixture = new ReconciliationFixture();
        await SeedSignalAsync(fixture);
        await fixture.Provisioning.RunAsync(["identity-disable", "named-user", fixture.Settings.Scope, "deployer", "Operator disabled"],
            TextWriter.Null, default);
        var cycle = await fixture.Work.ClaimAsync(default);
        Assert.Null(cycle!.Signal);
        Assert.Equal("quarantined", (await fixture.Db.Set<IdentitySignalWork>().SingleAsync()).State);
    }

    private static Sankrav.Identity.Contracts.Change ChangeAt(long position) =>
        new(position, ReconciliationFixture.Subject, 1, true, 1);

    private static async Task SeedSignalAsync(ReconciliationFixture fixture)
    {
        await fixture.SeedStreamAsync();
        var pending = await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(),
            TimeSpan.FromHours(1), default);
        await fixture.Provisioning.RunAsync(["identity-approve", pending.RequestId!.Value.ToString("D"), "named-user",
            fixture.Settings.Scope, "deployer", "Independent review"], TextWriter.Null, default);
        await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(), TimeSpan.FromHours(1), default);
    }
}
