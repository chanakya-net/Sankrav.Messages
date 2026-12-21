using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Tests.Identity;

public sealed class AdmissionBoundaryTests
{
    private static IdentityScenario CreateSut() => new();

    [Fact]
    public async Task DisabledOrAlreadyMappedAliasCannotBeApprovedForAnotherIdentity()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var other = await fixture.Establish(IdentityScenario.Login() with { Subject = "different" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Approve(other.RequestId!.Value));
        await fixture.Disable();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Approve(other.RequestId!.Value));
        Assert.Single(fixture.Db.Set<OperatorIdentityLink>());
    }

    [Fact]
    public async Task ReconciliationSpendsUnfinishedAttemptsButPreservesOtherScope()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var pending = Attempt(fixture.Settings.Scope);
        var foreign = Attempt("another-scope");
        var stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        stream.Uncertain = true;
        fixture.Db.AddRange(pending, foreign);
        await fixture.Db.SaveChangesAsync();
        await fixture.Command("identity-reconcile", fixture.Settings.Scope, "0", "deployer", "Verified baseline");
        var consumed = await fixture.Db.Set<IdentityAttempt>().SingleAsync(a => a.Id == pending.Id);
        Assert.Null(consumed.ProtectedPayload);
        Assert.Equal(IdentityScenario.Now, consumed.Expires);
        var untouched = await fixture.Db.Set<IdentityAttempt>().SingleAsync(a => a.Id == foreign.Id);
        Assert.Equal("encrypted-fixture", untouched.ProtectedPayload);
        Assert.True(untouched.Expires > IdentityScenario.Now);
    }

    [Fact]
    public async Task ConfiguredClockClampsFutureStatusAndRejectsLowerContactAtSameTimestamp()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var id = (await fixture.Establish()).SessionId!.Value;
        var clock = new FixedClock();
        var store = new IdentityOperatorStore(fixture.Db, fixture.Settings, fixture.Config, clock);
        Assert.True(await store.ApplyStatusAsync(id, IdentityScenario.Status() with
        {
            ContactVersion = 3,
            EvaluatedAt = IdentityScenario.Now.AddSeconds(30)
        }, IdentityScenario.Now.AddMinutes(2), default));
        Assert.True(await store.ApplyStatusAsync(id, IdentityScenario.Status() with { ContactVersion = 2 },
            IdentityScenario.Now.AddMinutes(2), default));
        var stored = await fixture.Db.Set<OperatorSession>().SingleAsync();
        Assert.Equal(3, stored.ContactVersion);
        Assert.Equal(IdentityScenario.Now, stored.StatusVerifiedAt);
        Assert.True(await store.ValidateForCommitAsync(id, IdentityScenario.Now.AddHours(1), TimeSpan.FromMinutes(30), default));
    }

    [Fact]
    public async Task MissingProductOrClientCannotBeTreatedAsConfiguredDeployment()
    {
        await using var fixture = CreateSut();
        fixture.Config["OperatorIdentity:Product"] = null;
        Assert.True(await fixture.Store.GapAsync(default));
        fixture.Config["OperatorIdentity:Product"] = IdentityScenario.Product;
        fixture.Config["OperatorIdentity:ClientId"] = null;
        Assert.Equal("denied", (await fixture.Establish()).Outcome);
        var provisioning = new IdentityProvisioning(fixture.Db, fixture.Settings, new FixedClock());
        await Assert.ThrowsAsync<ArgumentException>(() => provisioning.RunAsync(
            ["identity-reconcile", fixture.Settings.Scope, "0", "deployer", "Verified baseline"], TextWriter.Null, default));
    }

    [Fact]
    public async Task RelationalCommitRequiresCallerTransactionBeforeDatabaseAccess()
    {
        await using var fixture = CreateSut();
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>()
            .UseNpgsql("Host=localhost;Port=1;Database=fixture;Username=fixture;Password=fixture").Options;
        await using var relational = new MessageBridgeDbContext(options);
        var store = new IdentityOperatorStore(relational, fixture.Settings, fixture.Config);
        Assert.False(await store.ValidateForCommitAsync(Guid.NewGuid(), IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
    }

    private static IdentityAttempt Attempt(string scope) => new()
    {
        Scope = scope,
        HandleHash = Guid.NewGuid().ToString("N"),
        ProtectedPayload = "encrypted-fixture",
        Purpose = "login",
        Created = IdentityScenario.Now,
        Expires = IdentityScenario.Now.AddMinutes(5)
    };

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => IdentityScenario.Now;
    }
}
