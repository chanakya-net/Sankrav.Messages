using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Tests.Identity;

public sealed class SessionEvidenceTests
{
    private static IdentityScenario CreateSut() => new();

    [Fact]
    public async Task UnknownOrUnboundLocalSessionCannotRefreshOrTerminateProvider()
    {
        await using var fixture = CreateSut();
        var account = new OperatorAccount { Scope = fixture.Settings.Scope, Login = "legacy-user" };
        var session = new OperatorSession
        {
            Account = account,
            Issued = IdentityScenario.Now,
            LastSeen = IdentityScenario.Now,
            Expires = IdentityScenario.Now.AddHours(1)
        };
        fixture.Db.Add(session);
        await fixture.Db.SaveChangesAsync();
        Assert.False(await fixture.Store.ApplyStatusAsync(Guid.NewGuid(), IdentityScenario.Status(), IdentityScenario.Now, default));
        Assert.False(await fixture.Store.ApplyStatusAsync(session.Id, IdentityScenario.Status(), IdentityScenario.Now, default));
        Assert.False(await fixture.Store.LogoutAsync(Guid.NewGuid(), IdentityScenario.Now, default));
        Assert.False(await fixture.Store.LogoutAsync(session.Id, IdentityScenario.Now, default));
        Assert.Empty(fixture.Db.Set<IdentityTerminationWork>());
        Assert.Empty(fixture.Db.Set<IdentitySessionTombstone>());
    }

    [Fact]
    public async Task RevisionMismatchRevokesEverySessionWithSameProviderSidButNotForeignSid()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var first = (await fixture.Establish()).SessionId!.Value;
        var second = (await fixture.Establish()).SessionId!.Value;
        var unrelated = (await fixture.Establish(IdentityScenario.Login() with { Sid = "unrelated" })).SessionId!.Value;
        Assert.False(await fixture.Store.ApplyStatusAsync(first, IdentityScenario.Status() with { Revision = 2 },
            IdentityScenario.Now, default));
        Assert.Null(await fixture.Store.ReadAsync(second, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
        Assert.NotNull(await fixture.Store.ReadAsync(unrelated, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
        Assert.Single(fixture.Db.Set<IdentitySessionTombstone>());
        Assert.False(await fixture.Store.ApplyStatusAsync(first, IdentityScenario.Status(), IdentityScenario.Now, default));
    }

    [Fact]
    public async Task StaleRefreshDoesNotResurrectExpiredStatusOrRegressingContactEvidence()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var id = (await fixture.Establish()).SessionId!.Value;
        var later = IdentityScenario.Now.AddSeconds(4);
        Assert.True(await fixture.Store.ApplyStatusAsync(id, IdentityScenario.Status() with
        {
            ContactVersion = 2,
            EvaluatedAt = later
        }, later, default));
        var old = IdentityScenario.Status() with { ContactVersion = 1, EvaluatedAt = later.AddSeconds(-1) };
        Assert.True(await fixture.Store.ApplyStatusAsync(id, old, later.AddSeconds(1), default));
        Assert.False(await fixture.Store.ApplyStatusAsync(id, old, later.AddSeconds(300), default));
        Assert.False(await fixture.Store.ValidateForCommitAsync(id, later.AddSeconds(300), TimeSpan.FromMinutes(30), default));
        var stored = await fixture.Db.Set<OperatorSession>().SingleAsync();
        Assert.Equal(2, stored.ContactVersion);
        Assert.Equal(later, stored.StatusVerifiedAt);
    }

    [Fact]
    public async Task RefreshCannotOverrideNewContactFloorOrDisabledLink()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var id = (await fixture.Establish()).SessionId!.Value;
        var floor = fixture.Subject();
        floor.ContactVersion = 2;
        fixture.Db.Add(floor);
        await fixture.Db.SaveChangesAsync();
        Assert.False(await fixture.Store.ApplyStatusAsync(id, IdentityScenario.Status() with { ContactVersion = 1 },
            IdentityScenario.Now, default));
        Assert.True(await fixture.Store.ApplyStatusAsync(id, IdentityScenario.Status() with { ContactVersion = 2 },
            IdentityScenario.Now, default));
        var link = await fixture.Db.Set<OperatorIdentityLink>().SingleAsync();
        link.State = "disconnected";
        await fixture.Db.SaveChangesAsync();
        Assert.False(await fixture.Store.ApplyStatusAsync(id, IdentityScenario.Status() with { ContactVersion = 2 },
            IdentityScenario.Now, default));
        Assert.Null(await fixture.Store.ReadAsync(id, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
    }

    [Fact]
    public async Task ExpiredLocalAndProviderSessionsAreNotReadmittedByARead()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var id = (await fixture.Establish()).SessionId!.Value;
        Assert.Null(await fixture.Store.ReadAsync(id, IdentityScenario.Now.AddHours(1), TimeSpan.FromHours(2), default));
        Assert.Null(await fixture.Store.ReadAsync(id, IdentityScenario.Now.AddMinutes(30), TimeSpan.FromMinutes(30), default));
        var stored = await fixture.Db.Set<OperatorSession>().SingleAsync();
        stored.ProviderExpires = IdentityScenario.Now;
        await fixture.Db.SaveChangesAsync();
        Assert.Null(await fixture.Store.ReadAsync(id, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
    }
}
