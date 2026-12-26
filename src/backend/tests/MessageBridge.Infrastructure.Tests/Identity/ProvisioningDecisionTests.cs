using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Tests.Identity;

public sealed class ProvisioningDecisionTests
{
    private static IdentityScenario CreateSut() => new();

    [Fact]
    public async Task DisableThenEnableRequiresNewIndependentApprovalAndSignals()
    {
        await using var fixture = CreateSut();
        var original = await fixture.PrepareAsync();
        var first = await fixture.Establish();
        await fixture.Disable();
        await fixture.Disable();
        var disabled = await fixture.Db.Set<OperatorAccount>().SingleAsync();
        Assert.False(disabled.Enabled);
        Assert.Equal(original.AccountId, disabled.Id);
        await fixture.Enable();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Enable());
        var pending = await fixture.Establish();
        Assert.Equal("pending", pending.Outcome);
        Assert.Null(await fixture.Store.ReadAsync(first.SessionId!.Value, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Approve(pending.RequestId!.Value, "unrelated-alias"));
        await fixture.Approve(pending.RequestId!.Value);
        var renewed = await fixture.Db.Set<OperatorIdentityLink>().SingleAsync();
        Assert.Equal(original.Id, renewed.Id);
        Assert.Equal(original.AccountId, renewed.AccountId);
        Assert.Equal("approved", renewed.State);
        Assert.Null(renewed.LinkedAt);
        Assert.Null(renewed.ProtectedAt);
        Assert.True(renewed.Generation > original.Generation);
        Assert.Equal("provisioning", (await fixture.Establish()).Outcome);
        Assert.Equal(renewed.Generation, (await fixture.Db.Set<IdentitySignalWork>().SingleAsync()).Generation);
        Assert.Equal("local_operator_changed", (await fixture.Db.Set<OperatorSession>().SingleAsync()).RevocationReason);
    }

    [Fact]
    public async Task EnrollmentListingIsOpaqueAndDenyConsumesOnlyThePendingRequest()
    {
        await using var fixture = CreateSut();
        var first = await fixture.Establish();
        var other = await fixture.Establish(IdentityScenario.Login() with { Subject = "other-subject" });
        using var output = new StringWriter();
        await fixture.Provisioning.RunAsync(["identity-pending"], output, default);
        Assert.Contains(first.RequestId!.Value.ToString("D"), output.ToString(), StringComparison.Ordinal);
        Assert.Contains(other.RequestId!.Value.ToString("D"), output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("subject", output.ToString(), StringComparison.Ordinal);
        await fixture.Command("identity-deny", first.RequestId.Value.ToString("D"), fixture.Settings.Scope, "deployer", "Rejected proof");
        var denied = await fixture.Db.Set<IdentityEnrollment>().SingleAsync(r => r.Id == first.RequestId);
        Assert.Equal("denied", denied.State);
        Assert.Equal(IdentityScenario.Now, denied.Decided);
        Assert.Equal("pending", (await fixture.Db.Set<IdentityEnrollment>().SingleAsync(r => r.Id == other.RequestId)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Approve(first.RequestId.Value));
        Assert.Empty(fixture.Db.Set<OperatorAccount>());
        Assert.Single(fixture.Db.Set<AuditEntry>());
    }

    [Fact]
    public async Task ReconciliationRequiresVerifiedNonRegressingBaselineAndRevokesOldSessions()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var session = (await fixture.Establish()).SessionId!.Value;
        var stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        stream.Position = 8;
        stream.Lease = Guid.NewGuid();
        stream.LeaseUntil = IdentityScenario.Now.AddMinutes(2);
        await fixture.Db.SaveChangesAsync();
        string[] Reconcile(string baseline) => ["identity-reconcile", fixture.Settings.Scope, baseline, "deployer", "Verified baseline"];
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Command(Reconcile("-1")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Command(Reconcile("8")));
        stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        stream.Uncertain = true;
        stream.Quarantined = true;
        await fixture.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Command(Reconcile("7")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Command(Reconcile("11")));
        Assert.True((await fixture.Db.Set<IdentityStream>().SingleAsync()).Quarantined);
        await fixture.Command(Reconcile("10"));
        stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        Assert.Equal(10, stream.Position);
        Assert.Equal(10, stream.AcknowledgedBaseline);
        Assert.False(stream.Quarantined);
        Assert.True(stream.Uncertain);
        Assert.Null(stream.Lease);
        Assert.Null(stream.LeaseUntil);
        Assert.Equal("operator_reconcile", stream.GapReason);
        var old = await fixture.Db.Set<OperatorSession>().SingleAsync(s => s.Id == session);
        Assert.True(old.Revoked);
        Assert.Equal("operator_reconcile", old.RevocationReason);
    }

    [Fact]
    public async Task WorkSummaryCountsOnlyScopedWorkAndDoesNotDiscloseProviderIdentifiers()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var session = await fixture.Establish();
        Assert.True(await fixture.Store.LogoutAsync(session.SessionId!.Value, IdentityScenario.Now, default));
        var stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        stream.Uncertain = true;
        stream.Quarantined = true;
        stream.GapSince = IdentityScenario.Now;
        await fixture.Db.SaveChangesAsync();
        using var output = new StringWriter();
        await fixture.Provisioning.RunAsync(["identity-work"], output, default);
        Assert.Contains("Signals parked: 0", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("terminations pending: 1", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("gaps: 1; quarantined streams: 1", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("subject", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sid", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("deployer", "deployer", "Valid reason")]
    [InlineData("system", "named-user", "Valid reason")]
    [InlineData("deployer", "named-user", "x")]
    [InlineData("deployer", "named-user", "sensitive@example.test")]
    [InlineData("deployer", "named-user", "https://invalid.test")]
    [InlineData("deployer", "named-user", "control\ntext")]
    public async Task ApprovalRequiresIndependentNamedActorAndBoundedNonSensitiveReason(string actor, string alias, string reason)
    {
        await using var fixture = CreateSut();
        var pending = await fixture.Establish();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Command("identity-approve", pending.RequestId!.Value.ToString("D"),
            alias, fixture.Settings.Scope, actor, reason));
        Assert.Empty(fixture.Db.Set<OperatorAccount>());
    }

    [Fact]
    public async Task UnknownOrMalformedDeploymentCommandsNeverCreateAnAccount()
    {
        await using var fixture = CreateSut();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Command("unknown"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Disable());
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Enable());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Command("identity-reconcile", fixture.Settings.Scope, "0", "deployer", "Verified baseline"));
        Assert.Empty(fixture.Db.Set<OperatorAccount>());
    }
}
