using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class ActivationTests
{
    private sealed class Assignment : IIdentityAssignment
    {
        public long? Generation { get; set; } = 7;
    }

    private static async Task<IdentityAdmission> SignInAsync(ReconciliationFixture f, long generation = 7,
        DateTimeOffset? started = null)
    {
        f.Time.Advance(TimeSpan.FromSeconds(1));
        var now = f.Time.GetUtcNow();
        var attempt = new IdentityAttempt
        {
            Scope = f.Settings.Scope,
            HandleHash = Guid.NewGuid().ToString(),
            Purpose = "login",
            Created = started ?? now,
            Completed = now,
            Expires = now.AddMinutes(3)
        };
        f.Db.Add(attempt);
        await f.Db.SaveChangesAsync();
        var login = f.Login with { AssignmentGeneration = generation, AttemptId = attempt.Id };
        return await f.Store.EstablishAsync(login, f.Status, now, TimeSpan.FromMinutes(30), default);
    }

    private static Task DecideAsync(ReconciliationFixture f, Assignment assignment, Guid id, string action = "identity-approve-test")
    {
        var command = new IdentityProvisioning(f.Db, f.Settings, f.Time, f.Config, assignment: assignment);
        return command.RunAsync([action, id.ToString(), f.Settings.Scope, "deployment-ops", "Controlled activation"],
            TextWriter.Null, default);
    }

    private static async Task<Guid> RequestAsync(ReconciliationFixture f)
    {
        await f.SeedStreamAsync();
        f.Config["OperatorIdentity:ActivationUntil"] = f.Time.GetUtcNow().AddMinutes(20).ToString("O");
        var pending = await SignInAsync(f);
        Assert.Equal("verification-pending", pending.Outcome);
        Assert.Empty(f.Db.Set<IdentityEnrollment>());
        return pending.RequestId!.Value;
    }

    [Fact]
    public async Task VerificationCanReportOnlyAfterLinkAndNeverIssuesAnOperatorSession()
    {
        await using var f = new ReconciliationFixture(true);
        var assignment = new Assignment();
        var id = await RequestAsync(f);
        await DecideAsync(f, assignment, id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DecideAsync(f, assignment, id));
        Assert.Equal("provisioning", (await SignInAsync(f)).Outcome);
        var work = new IdentityWorkStore(f.Db, f.Settings, f.Config, f.Time, assignment);
        var cycle = (await work.ClaimAsync(default))!;
        Assert.True(await work.CanSendSignalAsync(cycle, default));
        Assert.Equal("LinkEstablished", cycle.Signal!.Type);
        await work.FinishSignalAsync(cycle, new Receipt(cycle.Signal.Id.ToString("D"), true), false, default);
        await work.ReleaseAsync(cycle, default);
        var result = await SignInAsync(f);
        Assert.Equal("verified", result.Outcome);
        Assert.Null(result.SessionId);
        Assert.Equal("denied", (await SignInAsync(f)).Outcome);
        Assert.Empty(f.Db.Set<OperatorAccount>());
        Assert.Empty(f.Db.Set<OperatorSession>());
        Assert.Empty(f.Db.Set<OperatorIdentityLink>());
        Assert.Single(f.Db.Set<IdentitySignalWork>());
        var delivery = f.Delivery(IdentityInboxTests.Event(1, "AccountClosed", new { revision = 2 }));
        Assert.True(await f.Inbox.CommitAsync(delivery, default));
        Assert.NotNull((await f.Db.Set<IdentityActivation>().SingleAsync()).Ended);
    }

    [Fact]
    public async Task ApprovedTestCannotBecomeAnOrdinaryEnrollmentAfterWindowCloses()
    {
        await using var f = new ReconciliationFixture();
        var id = await RequestAsync(f);
        await DecideAsync(f, new Assignment(), id);
        f.Config["OperatorIdentity:ActivationUntil"] = null;
        Assert.Equal("denied", (await SignInAsync(f)).Outcome);
        Assert.Empty(f.Db.Set<IdentityEnrollment>());
    }

    [Theory]
    [InlineData("Issuer", "https://other.test")]
    [InlineData("Product", "other-product")]
    [InlineData("ClientId", "other-client")]
    [InlineData("ActivationUntil", null)]
    [InlineData("AdmissionPaused", "true")]
    public async Task ApprovalRequiresOriginalDeploymentAndOpenAdmissions(string setting, string? value)
    {
        await using var f = new ReconciliationFixture();
        var id = await RequestAsync(f);
        f.Config["OperatorIdentity:" + setting] = value;
        await Assert.ThrowsAsync<InvalidOperationException>(() => DecideAsync(f, new Assignment(), id));
        Assert.Null((await f.Db.Set<IdentityActivation>().SingleAsync()).Approved);
        Assert.Empty(f.Db.Set<IdentitySignalWork>());
    }

    [Fact]
    public async Task UnknownOrCancelledReferenceCannotBeApproved()
    {
        await using var f = new ReconciliationFixture();
        var id = await RequestAsync(f);
        var assignment = new Assignment();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DecideAsync(f, assignment, Guid.NewGuid()));
        await DecideAsync(f, assignment, id, "identity-cancel-test");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DecideAsync(f, assignment, id));
        Assert.Null((await f.Db.Set<IdentityActivation>().SingleAsync()).Approved);
    }

    [Fact]
    public async Task ShortWindowCapsGrantAndRequiresANewAttemptAfterApproval()
    {
        await using var f = new ReconciliationFixture();
        await f.SeedStreamAsync();
        var until = f.Time.GetUtcNow().AddMinutes(2);
        f.Config["OperatorIdentity:ActivationUntil"] = until.ToString("O");
        var request = await SignInAsync(f);
        Assert.Equal(until, (await f.Db.Set<IdentityActivation>().SingleAsync()).Expires);
        var started = f.Time.GetUtcNow();
        var assignment = new Assignment();
        await DecideAsync(f, assignment, request.RequestId!.Value);
        Assert.Equal("denied", (await SignInAsync(f, started: started)).Outcome);
        Assert.Empty(f.Db.Set<IdentitySignalWork>());
        Assert.Equal("provisioning", (await SignInAsync(f)).Outcome);
        Assert.Equal("provisioning", (await SignInAsync(f)).Outcome);
        Assert.Single(f.Db.Set<IdentitySignalWork>());
        var work = new IdentityWorkStore(f.Db, f.Settings, f.Config, f.Time, assignment);
        var cycle = (await work.ClaimAsync(default))!;
        Assert.True(await work.CanSendSignalAsync(cycle, default));
        f.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await work.CanSendSignalAsync(cycle, default));
        await work.ExpireAsync(default);
        Assert.NotNull((await f.Db.Set<IdentityActivation>().SingleAsync()).Ended);
    }

    [Fact]
    public async Task ActivationRequiresCompletedAttemptAndValidGeneration()
    {
        await using var f = new ReconciliationFixture();
        await f.SeedStreamAsync();
        var now = f.Time.GetUtcNow();
        f.Config["OperatorIdentity:ActivationUntil"] = now.AddMinutes(10).ToString("O");
        var missing = await f.Store.EstablishAsync(f.Login with { AssignmentGeneration = 7 }, f.Status, now,
            TimeSpan.FromMinutes(30), default);
        Assert.Equal("denied", missing.Outcome);
        Assert.Equal("denied", (await SignInAsync(f, 0)).Outcome);
        Assert.Empty(f.Db.Set<IdentityActivation>());
        Assert.Empty(f.Db.Set<IdentityEnrollment>());
    }

    [Fact]
    public async Task StaleExpiredOrCancelledGrantsCannotLink()
    {
        await using var f = new ReconciliationFixture();
        var id = await RequestAsync(f);
        var assignment = new Assignment { Generation = 8 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => DecideAsync(f, assignment, id));
        assignment.Generation = 7;
        await DecideAsync(f, assignment, id);
        Assert.Equal("verification-pending", (await SignInAsync(f, 8)).Outcome);
        await DecideAsync(f, assignment, id, "identity-cancel-test");
        Assert.Equal("denied", (await SignInAsync(f)).Outcome);
        f.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("denied", (await SignInAsync(f, 8)).Outcome);
        Assert.Empty(f.Db.Set<IdentitySignalWork>());
    }
}
