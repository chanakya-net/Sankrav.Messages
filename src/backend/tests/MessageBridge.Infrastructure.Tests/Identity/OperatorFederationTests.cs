using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Tests.Identity;

public sealed class OperatorFederationTests
{
    private const string Issuer = "https://issuer.test";
    private const string Product = "messages-sim";
    private const string Client = "messages-web";
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExplicitApprovalPreservesExistingAliasAndRequiresBothSignalReceipts()
    {
        await using var fixture = new Fixture();
        var existing = new OperatorAccount { Scope = fixture.Settings.Scope, Login = "named-user", PasswordHash = "legacy" };
        fixture.Db.Add(existing);
        fixture.Db.Add(new OperatorSession { Account = existing, Issued = Now, LastSeen = Now, Expires = Now.AddHours(1) });
        await fixture.Db.SaveChangesAsync();
        var login = Login();
        var pending = await fixture.Establish(login);
        Assert.Equal("pending", pending.Outcome);
        Assert.Equal(pending.RequestId, (await fixture.Establish(login)).RequestId);
        Assert.Empty(fixture.Db.Set<IdentitySignalWork>());
        var args = ApproveArgs(pending.RequestId!.Value, fixture.Settings.Scope);
        await fixture.Provisioning.RunAsync(args, TextWriter.Null, default);
        Assert.Equal(existing.Id, (await fixture.Db.Set<OperatorIdentityLink>().SingleAsync()).AccountId);
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
        Assert.Equal("unavailable", (await fixture.Establish(login)).Outcome);
        await fixture.SeedStreamAsync();
        Assert.Equal("provisioning", (await fixture.Establish(login)).Outcome);
        Assert.Equal("provisioning", (await fixture.Establish(login)).Outcome);
        Assert.Single(fixture.Db.Set<IdentitySignalWork>());
        var linked = await fixture.Db.Set<OperatorIdentityLink>().SingleAsync();
        linked.LinkedAt = Now;
        linked.State = "active";
        await fixture.Db.SaveChangesAsync();
        Assert.Equal("provisioning", (await fixture.Establish(login)).Outcome);
        linked = await fixture.Db.Set<OperatorIdentityLink>().SingleAsync();
        linked.ProtectedAt = Now;
        await fixture.Db.SaveChangesAsync();
        var admitted = await fixture.Establish(login);
        Assert.Equal("approved", admitted.Outcome);
        var session = await fixture.Store.ReadAsync(admitted.SessionId!.Value, Now, TimeSpan.FromMinutes(30), default);
        Assert.NotNull(session);
        Assert.Equal(existing.Id, session.Account.Id);
        Assert.Equal(login.Sid, session.ProviderSid);
    }

    [Fact]
    public async Task WrongScopeSharedAliasAndReusedApprovalAreRejectedAndDisableRevokesSessions()
    {
        await using var fixture = new Fixture();
        var pending = await fixture.Establish(Login());
        var args = ApproveArgs(pending.RequestId!.Value, fixture.Settings.Scope);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Provisioning.RunAsync(ApproveArgs(pending.RequestId.Value, "wrong"), TextWriter.Null, default));
        args[2] = "local-admin";
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Provisioning.RunAsync(args, TextWriter.Null, default));
        args[2] = "named-user";
        await fixture.Provisioning.RunAsync(args, TextWriter.Null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provisioning.RunAsync(args, TextWriter.Null, default));
        await fixture.SeedStreamAsync();
        await fixture.ConfirmLinkAsync();
        var session = (await fixture.Establish(Login())).SessionId!.Value;
        await fixture.Provisioning.RunAsync(["identity-disable", "named-user", fixture.Settings.Scope, "deployer", "Access withdrawn"],
            TextWriter.Null, default);
        Assert.Null(await fixture.Store.ReadAsync(session, Now, TimeSpan.FromMinutes(30), default));
        Assert.Equal("denied", (await fixture.Establish(Login())).Outcome);
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
    }

    [Fact]
    public async Task LocalLogoutRevokesMatchingSidAndQueuesOneDurableTermination()
    {
        await using var fixture = new Fixture();
        await fixture.PreprotectedAsync();
        var first = (await fixture.Establish(Login())).SessionId!.Value;
        var second = (await fixture.Establish(Login())).SessionId!.Value;
        Assert.True(await fixture.Store.LogoutAsync(first, Now, default));
        Assert.True(await fixture.Store.LogoutAsync(first, Now, default));
        Assert.Null(await fixture.Store.ReadAsync(second, Now, TimeSpan.FromMinutes(30), default));
        Assert.Single(fixture.Db.Set<IdentityTerminationWork>());
        Assert.Single(fixture.Db.Set<IdentitySessionTombstone>());
        Assert.Equal("unavailable", (await fixture.Establish(Login())).Outcome);
    }

    [Fact]
    public async Task InactiveStatusIsTerminalAndStaleProofCannotAdmit()
    {
        await using var fixture = new Fixture();
        await fixture.PreprotectedAsync();
        Assert.Equal("denied", (await fixture.Store.EstablishAsync(Login(), Status() with { EvaluatedAt = Now.AddMinutes(-6) },
            Now, TimeSpan.FromHours(1), default)).Outcome);
        var id = (await fixture.Establish(Login())).SessionId!.Value;
        Assert.True(await fixture.Store.ApplyStatusAsync(id, Status(), Now, default));
        Assert.False(await fixture.Store.ApplyStatusAsync(id, Status() with { Active = false }, Now, default));
        Assert.Null(await fixture.Store.ReadAsync(id, Now, TimeSpan.FromMinutes(30), default));
        Assert.False(await fixture.Store.ValidateForCommitAsync(id, Now, TimeSpan.FromMinutes(30), default));
    }

    [Fact]
    public async Task ConcurrentOlderActiveStatusDoesNotOverwriteNewerEvidenceAndClockSkewIsBounded()
    {
        await using var fixture = new Fixture();
        await fixture.PreprotectedAsync();
        var login = Login() with { AuthTime = Now.AddSeconds(45) };
        var result = await fixture.Store.EstablishAsync(login, Status() with { EvaluatedAt = Now.AddSeconds(45) },
            Now, TimeSpan.FromHours(1), default);
        Assert.Equal("approved", result.Outcome);
        var id = result.SessionId!.Value;
        Assert.True(await fixture.Store.ApplyStatusAsync(id, Status() with { EvaluatedAt = Now.AddSeconds(2), ContactVersion = 2 },
            Now.AddSeconds(2), default));
        Assert.True(await fixture.Store.ApplyStatusAsync(id, Status() with { EvaluatedAt = Now.AddSeconds(1), ContactVersion = 1 },
            Now.AddSeconds(3), default));
        var session = await fixture.Store.ReadAsync(id, Now.AddSeconds(3), TimeSpan.FromMinutes(30), default);
        Assert.Equal(2, session!.ContactVersion);
        Assert.Equal(Now.AddSeconds(2), session.StatusVerifiedAt);
        Assert.Equal("denied", (await fixture.Store.EstablishAsync(login with { AuthTime = Now.AddSeconds(61) },
            Status(), Now, TimeSpan.FromHours(1), default)).Outcome);
    }

    [Fact]
    public async Task ConsumedCompletionCannotIssueAnotherLocalSessionOrPendingRequest()
    {
        await using var fixture = new Fixture();
        var id = Guid.NewGuid();
        fixture.Db.Add(new IdentityAttempt
        {
            Id = id,
            Scope = fixture.Settings.Scope,
            HandleHash = "synthetic",
            Purpose = "login",
            Created = Now,
            Completed = Now,
            Expires = Now.AddMinutes(2)
        });
        await fixture.Db.SaveChangesAsync();
        Assert.Equal("pending", (await fixture.Establish(Login() with { AttemptId = id })).Outcome);
        Assert.Equal("denied", (await fixture.Establish(Login() with { AttemptId = id })).Outcome);
        Assert.Single(fixture.Db.Set<IdentityEnrollment>());
    }

    private static IdentityLogin Login() => new(Issuer, Product, Client, "subject-1", "sid-1", 1, Now, ["password", "mfa"]);
    private static IdentityStatus Status() => new(true, 1, 0, Now.AddHours(2), Now);
    private static string[] ApproveArgs(Guid id, string scope) =>
        ["identity-approve", id.ToString("D"), "named-user", scope, "deployer", "Independent review"];

    private sealed class TestModel(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<MessageProcessingRecord>().Ignore(x => x.ProviderMetadata);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public MessageBridgeDbContext Db { get; } = new(new DbContextOptionsBuilder<MessageBridgeDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .ReplaceService<IModelCustomizer, TestModel>().Options);
        public CatalogSettings Settings { get; } = new();
        private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OperatorIdentity:Issuer"] = Issuer,
            ["OperatorIdentity:Product"] = Product,
            ["OperatorIdentity:ClientId"] = Client
        }).Build();
        public IdentityOperatorStore Store => new(Db, Settings, _config);
        public IdentityProvisioning Provisioning => new(Db, Settings, new FixedClock());

        public Task<IdentityAdmission> Establish(IdentityLogin login) =>
            Store.EstablishAsync(login, Status(), Now, TimeSpan.FromHours(1), default);

        public async Task SeedStreamAsync()
        {
            Db.Add(new IdentityStream { Scope = Settings.Scope, Issuer = Issuer, Product = Product, Uncertain = false });
            await Db.SaveChangesAsync();
        }

        public async Task ConfirmLinkAsync()
        {
            var link = await Db.Set<OperatorIdentityLink>().SingleAsync();
            link.LinkedAt = Now;
            link.ProtectedAt = Now;
            link.State = "active";
            await Db.SaveChangesAsync();
        }

        public async Task PreprotectedAsync()
        {
            await SeedStreamAsync();
            var pending = await Establish(Login());
            await Provisioning.RunAsync(ApproveArgs(pending.RequestId!.Value, Settings.Scope), TextWriter.Null, default);
            await ConfirmLinkAsync();
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
