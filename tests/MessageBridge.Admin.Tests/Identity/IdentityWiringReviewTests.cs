using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sankrav.Identity.Client;
using Sankrav.Identity.Contracts;
using static MessageBridge.Admin.Tests.Identity.IdentityInboxTests;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class IdentityWiringReviewTests
{
    [Fact]
    public async Task LaterInboxGapAfterSnapshotClaimIsRetriedRatherThanQuarantined()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var first = await fixture.Work.ClaimAsync(default);
        Assert.Equal(0, first!.KnownThrough);
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(2, "ProfileChanged", new { profileVersion = 2 })), default));
        await fixture.Work.ApplySnapshotAsync(first, new Snapshot([]), default);
        var state = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.True(state.Uncertain);
        Assert.False(state.Quarantined);
        await fixture.Work.ReleaseAsync(first, default);
        var next = await fixture.Work.ClaimAsync(default);
        Assert.Equal(2, next!.KnownThrough);
        await fixture.Work.ApplySnapshotAsync(next, new Snapshot([ChangeAt(1), ChangeAt(2)]), default);
        state = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.False(state.Uncertain);
        Assert.Equal(2, state.Position);
    }

    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 0, 2)]
    [InlineData(1, 2, 0)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    public async Task AccountStateRevisionIsIndependentOfCredentialRevisionAndEveryDeliveryOrder(int first, int second, int third)
    {
        await using var fixture = new ReconciliationFixture();
        var events = new[]
        {
            Event(1, "AccountDisabled", new { revision = 6 }),
            Event(2, "AccountEnabled", new { revision = 7 }),
            Event(3, "SecurityRevisionChanged", new { revision = 8 })
        };
        foreach (var item in new[] { events[first], events[second], events[third] })
        {
            Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(item), default));
        }
        var state = await fixture.Db.Set<IdentityProductSubject>().SingleAsync();
        Assert.Equal("active", state.State);
        Assert.Equal(7, state.StateRevision);
        Assert.Equal(8, state.RevisionFloor);
    }

    [Fact]
    public async Task ExplicitReconciliationPreservesDenialEvidenceAndAcceptsLateReplay()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync();
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(2, "AccountDisabled", new { revision = 2 })), default));
        var cycle = await fixture.Work.ClaimAsync(default);
        await fixture.Work.ApplySnapshotAsync(cycle!, new Snapshot([]), default);
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Quarantined);
        await SeedReconciliationLeasesAsync(fixture, cycle!.Lease);
        var verified = fixture.WithVerifier(new IdentityBaselineVerifier(new ProductClient { Baseline = 8 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verified.RunAsync(
            ["identity-reconcile", fixture.Settings.Scope, "9", "deployer", "Ahead of head"], TextWriter.Null, default));
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Quarantined);
        await verified.RunAsync(["identity-reconcile", fixture.Settings.Scope, "8", "deployer", "Verified baseline"],
            TextWriter.Null, default);
        var state = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.True(state.Uncertain);
        Assert.False(state.Quarantined);
        Assert.Equal(8, state.Position);
        Assert.Equal(8, state.AcknowledgedBaseline);
        Assert.Null((await fixture.Db.Set<IdentitySignalWork>().SingleAsync()).Lease);
        Assert.Null((await fixture.Db.Set<IdentityTerminationWork>().SingleAsync()).Lease);
        Assert.Null((await fixture.Db.Set<IdentityEventInbox>().SingleAsync()).ApplicationLease);
        Assert.Equal("inactive", (await fixture.Db.Set<IdentityProductSubject>().SingleAsync()).State);
        Assert.True(await fixture.Inbox.CommitAsync(
            fixture.Delivery(Event(3, "DeletionReviewRequested", new { caseId = "late-review" })), default));
        Assert.Single(fixture.Db.Set<IdentityDeletionReview>());
        Assert.True(state.Uncertain);
    }

    private static async Task SeedReconciliationLeasesAsync(ReconciliationFixture fixture, Guid lease)
    {
        var link = await fixture.Db.Set<OperatorIdentityLink>().SingleAsync();
        fixture.Db.Add(new IdentitySignalWork
        {
            Scope = fixture.Settings.Scope,
            Issuer = ReconciliationFixture.Issuer,
            Product = ReconciliationFixture.Product,
            Subject = ReconciliationFixture.Subject,
            LinkId = link.Id,
            Generation = link.Generation,
            Type = "LinkEstablished",
            Lease = lease,
            LeaseUntil = fixture.Time.GetUtcNow().AddSeconds(90)
        });
        fixture.Db.Add(new IdentityTerminationWork
        {
            Scope = fixture.Settings.Scope,
            Issuer = ReconciliationFixture.Issuer,
            Product = ReconciliationFixture.Product,
            Subject = ReconciliationFixture.Subject,
            Sid = ReconciliationFixture.Sid,
            Lease = lease,
            LeaseUntil = fixture.Time.GetUtcNow().AddSeconds(90)
        });
        var receipt = await fixture.Db.Set<IdentityEventInbox>().SingleAsync();
        receipt.ApplicationLease = lease;
        receipt.ApplicationLeaseUntil = fixture.Time.GetUtcNow().AddSeconds(90);
        await fixture.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task WorkerDrainsReceiptBurstWithOnlyOneHealthySnapshotAndRetainsOriginalAppliedTimes()
    {
        await using var fixture = new ReconciliationFixture(reportApplication: true);
        var events = Enumerable.Range(1, 40).Select(i => Event(i, "ProfileChanged", new { profileVersion = i })).ToArray();
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(events), default));
        var fake = new ProductClient();
        await using var services = new ServiceCollection()
            .AddScoped(_ => fixture.Work)
            .AddSingleton<IProductIdentityClient>(fake)
            .BuildServiceProvider();
        using var worker = new IdentityReconciliationWorker(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdentityReconciliationWorker>.Instance);
        Assert.True(await worker.DrainAsync(default));
        Assert.Equal(1, fake.Snapshots);
        Assert.Equal(32, fake.Receipts.Count);
        Assert.All(fake.Receipts, receipt => Assert.Equal(receipt.EventId, receipt.ReceiptId));
        Assert.Equal(32, await fixture.Db.Set<IdentityEventInbox>().CountAsync(e => e.ApplicationState == "reported"));
        Assert.False(await worker.DrainAsync(default));
        Assert.Equal(1, fake.Snapshots);
        Assert.Equal(40, fake.Receipts.Count);
        Assert.All(await fixture.Db.Set<IdentityEventInbox>().ToListAsync(), row => Assert.Equal("reported", row.ApplicationState));
    }

    [Fact]
    public async Task WorkerDrainsLinkAndProtectionThenTerminatesWithoutRepeatingHealthySnapshot()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var pending = await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(),
            TimeSpan.FromHours(1), default);
        await fixture.Provisioning.RunAsync(["identity-approve", pending.RequestId!.Value.ToString("D"), "named-user",
            fixture.Settings.Scope, "deployer", "Independent verification"], TextWriter.Null, default);
        await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(), TimeSpan.FromHours(1), default);
        var fake = new ProductClient();
        await using var services = Services(fixture, fake);
        using var worker = new IdentityReconciliationWorker(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.DrainAsync(default);
        Assert.Collection(fake.Signals, first => Assert.Equal("LinkEstablished", first),
            second => Assert.Equal("ProtectedBusinessHistoryEstablished", second));
        var admitted = await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(),
            TimeSpan.FromHours(1), default);
        Assert.Equal("approved", admitted.Outcome);
        Assert.True(await fixture.Store.LogoutAsync(admitted.SessionId!.Value, fixture.Time.GetUtcNow(), default));
        await worker.DrainAsync(default);
        Assert.Single(fake.Terminations);
        Assert.Equal(1, fake.Snapshots);
    }

    [Fact]
    public async Task WorkerContinuesAfterWrappedTransientDatabaseFailure()
    {
        await using var fixture = new ReconciliationFixture();
        var fake = new ProductClient { WrappedSnapshotFailure = true };
        await using var services = Services(fixture, fake);
        using var worker = new IdentityReconciliationWorker(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.StartAsync(default);
        await fake.SnapshotCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.False(worker.ExecuteTask!.IsCompleted);
        await worker.StopAsync(default);
    }

    [Fact]
    public async Task ReleaseDeadlineLeavesWorkClaimableAfterLeaseExpiry()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        await using var services = Services(fixture, new ProductClient());
        using var worker = new IdentityReconciliationWorker(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdentityReconciliationWorker>.Instance);
        var cycle = await fixture.Work.ClaimAsync(default);
        Assert.False(await worker.TryReleaseAsync(fixture.Work, cycle!, new CancellationToken(true)));
        Assert.Null(await fixture.Work.ClaimAsync(default));
        fixture.Time.Advance(TimeSpan.FromSeconds(91));
        Assert.NotEqual(cycle!.Lease, (await fixture.Work.ClaimAsync(default))!.Lease);
    }

    [Fact]
    public async Task StoppingWorkerDuringSnapshotReleasesLeasesWithIndependentToken()
    {
        await using var fixture = new ReconciliationFixture(reportApplication: true);
        await fixture.SeedStreamAsync();
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "ProfileChanged", new { profileVersion = 2 })), default));
        var fake = new ProductClient { BlockSnapshotUntilCancelled = true };
        await using var services = Services(fixture, fake);
        using var worker = new IdentityReconciliationWorker(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.StartAsync(default);
        await fake.SnapshotCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(default);
        Assert.Null((await fixture.Db.Set<IdentityStream>().SingleAsync()).Lease);
        Assert.Null((await fixture.Db.Set<IdentityEventInbox>().SingleAsync()).ApplicationLease);
    }

    [Fact]
    public async Task ProviderConflictsAreHandledByWorkerAndApplicationReceiptRemainsRetryable()
    {
        await using var fixture = new ReconciliationFixture(reportApplication: true);
        await fixture.SeedStreamAsync();
        var pending = await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(),
            TimeSpan.FromHours(1), default);
        await fixture.Provisioning.RunAsync(["identity-approve", pending.RequestId!.Value.ToString("D"), "named-user",
            fixture.Settings.Scope, "deployer", "Independent verification"], TextWriter.Null, default);
        await fixture.Store.EstablishAsync(fixture.Login, fixture.Status, fixture.Time.GetUtcNow(), TimeSpan.FromHours(1), default);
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
        var fake = new ProductClient { FailWrites = true, RejectSnapshot = true };
        await using var services = Services(fixture, fake);
        using var worker = new IdentityReconciliationWorker(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdentityReconciliationWorker>.Instance);
        await worker.DrainAsync(default);
        Assert.Equal("quarantined", (await fixture.Db.Set<IdentitySignalWork>().SingleAsync()).State);
        Assert.Equal("quarantined", (await fixture.Db.Set<IdentityTerminationWork>().SingleAsync()).State);
        var receipt = await fixture.Db.Set<IdentityEventInbox>().SingleAsync();
        Assert.Equal("pending", receipt.ApplicationState);
        Assert.Equal(1, receipt.ApplicationAttempts);
    }

    private static ServiceProvider Services(ReconciliationFixture fixture, ProductClient fake) =>
        new ServiceCollection().AddScoped(_ => fixture.Work).AddSingleton<IProductIdentityClient>(fake).BuildServiceProvider();

    private static Sankrav.Identity.Contracts.Change ChangeAt(long position) =>
        new(position, ReconciliationFixture.Subject, 1, true, 1);

    private sealed class ProductClient : IProductIdentityClient
    {
        internal long Baseline { get; init; }
        internal int Snapshots { get; private set; }
        internal List<ApplicationReceipt> Receipts { get; } = [];
        internal List<string> Signals { get; } = [];
        internal List<string> Terminations { get; } = [];
        internal bool WrappedSnapshotFailure { get; init; }
        internal bool BlockSnapshotUntilCancelled { get; init; }
        internal bool RejectSnapshot { get; init; }
        internal bool FailWrites { get; init; }
        internal TaskCompletionSource SnapshotCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<StatusCheck> CheckAsync(StatusRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<Receipt> SignalAsync(Signal request, CancellationToken cancellationToken)
        {
            Signals.Add(request.Type);
            if (FailWrites)
            {
                throw new IdentityClientException("conflict", 409);
            }
            return Task.FromResult(new Receipt(request.Id, true));
        }
        public Task<Receipt> TerminateAsync(Sankrav.Identity.Contracts.Binding request, CancellationToken cancellationToken)
        {
            Terminations.Add(request.Sid);
            if (FailWrites)
            {
                throw new IdentityClientException("conflict", 409);
            }
            return Task.FromResult(new Receipt(request.Sid, true));
        }
        public Task<Snapshot> ReadSnapshotAsync(SnapshotRequest request, CancellationToken cancellationToken)
        {
            Snapshots++;
            SnapshotCalled.TrySetResult();
            if (WrappedSnapshotFailure)
            {
                throw new InvalidOperationException("Synthetic failure", new TimeoutException());
            }
            if (RejectSnapshot)
            {
                throw new IdentityClientException("unavailable");
            }
            if (BlockSnapshotUntilCancelled)
            {
                return WaitForCancellationAsync(cancellationToken);
            }
            return Task.FromResult(new Snapshot(request.Limit == 1 && request.After + 1 == Baseline
                ? [ChangeAt(Baseline)] : []));
        }
        private static async Task<Snapshot> WaitForCancellationAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new Snapshot([]);
        }

        public Task ApplyReceiptAsync(ApplicationReceipt request, CancellationToken cancellationToken)
        {
            Receipts.Add(request);
            if (FailWrites)
            {
                throw new IdentityClientException("conflict", 409);
            }
            return Task.CompletedTask;
        }
    }
}
