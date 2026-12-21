using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class IdentityLogoutPairTests
{
    private const string Other = "other-subject";

    [Fact]
    public async Task PairedLogoutRevokesOnlyMatchingSubjectAndAcknowledgesExactDuplicates()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var first = await fixture.SeedSessionAsync();
        await AddLinkAsync(fixture, Other, "other-operator");
        var second = await EstablishAsync(fixture, Other);
        Assert.Equal("approved", second.Outcome);

        var logout = Logout(fixture, ReconciliationFixture.Subject, "paired-1");
        Assert.True(await fixture.Inbox.LogoutAsync(logout, default));
        Assert.True(await fixture.Inbox.LogoutAsync(logout, default));
        Assert.Null(await fixture.Store.ReadAsync(first.Id, fixture.Time.GetUtcNow(), TimeSpan.FromMinutes(30), default));
        Assert.NotNull(await fixture.Store.ReadAsync(second.SessionId!.Value, fixture.Time.GetUtcNow(), TimeSpan.FromMinutes(30), default));
        var tombstone = Assert.Single(await fixture.Db.Set<IdentitySessionTombstone>().ToListAsync());
        Assert.Equal(ReconciliationFixture.Subject, tombstone.SubjectKey);
        Assert.Single(fixture.Db.Set<IdentityLogoutInbox>());

        Assert.True(await fixture.Inbox.LogoutAsync(logout with { Jti = "paired-2" }, default));
        Assert.NotNull(await fixture.Store.ReadAsync(second.SessionId.Value, fixture.Time.GetUtcNow(), TimeSpan.FromMinutes(30), default));
        Assert.Single(fixture.Db.Set<IdentitySessionTombstone>());
    }

    [Fact]
    public async Task KnownActiveSidForDifferentSubjectRejectsMismatchedPairWithoutAnyEffects()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        var session = await fixture.SeedSessionAsync();
        var mismatch = Logout(fixture, Other, "mismatch");
        Assert.False(await fixture.Inbox.LogoutAsync(mismatch, default));
        Assert.Empty(fixture.Db.Set<IdentitySessionTombstone>());
        Assert.Empty(fixture.Db.Set<IdentityLogoutInbox>());
        Assert.NotNull(await fixture.Store.ReadAsync(session.Id, fixture.Time.GetUtcNow(), TimeSpan.FromMinutes(30), default));
    }

    [Fact]
    public async Task UnknownPairFencesItsInFlightCallbackWithoutBlockingAnotherSubjectWithTheSameSid()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        await AddLinkAsync(fixture, ReconciliationFixture.Subject, "first-operator");
        var logout = Logout(fixture, ReconciliationFixture.Subject, "unknown");
        Assert.True(await fixture.Inbox.LogoutAsync(logout, default));
        Assert.Empty(fixture.Db.Set<OperatorSession>());
        Assert.Equal("unavailable", (await EstablishAsync(fixture, ReconciliationFixture.Subject)).Outcome);

        await AddLinkAsync(fixture, Other, "other-operator");
        var admitted = await EstablishAsync(fixture, Other);
        Assert.Equal("approved", admitted.Outcome);
        Assert.True(await fixture.Inbox.LogoutAsync(logout, default));
        Assert.True(await fixture.Inbox.LogoutAsync(logout with { Jti = "unknown-retry" }, default));
        Assert.NotNull(await fixture.Store.ReadAsync(admitted.SessionId!.Value,
            fixture.Time.GetUtcNow(), TimeSpan.FromMinutes(30), default));
        Assert.Single(fixture.Db.Set<IdentitySessionTombstone>());
    }

    [Fact]
    public async Task SidOnlyLogoutIsStillSidWideWhenAnExactPairTombstoneExists()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedStreamAsync();
        await fixture.SeedSessionAsync();
        await AddLinkAsync(fixture, Other, "other-operator");
        var second = await EstablishAsync(fixture, Other);
        var paired = Logout(fixture, ReconciliationFixture.Subject, "paired");
        Assert.True(await fixture.Inbox.LogoutAsync(paired, default));
        Assert.True(await fixture.Inbox.LogoutAsync(paired with { Jti = "sid-only", Sub = null }, default));
        Assert.Null(await fixture.Store.ReadAsync(second.SessionId!.Value, fixture.Time.GetUtcNow(), TimeSpan.FromMinutes(30), default));
        Assert.Contains(await fixture.Db.Set<IdentitySessionTombstone>().ToListAsync(), t => t.SubjectKey.Length == 0);
        Assert.Equal(2, await fixture.Db.Set<IdentitySessionTombstone>().CountAsync());
    }

    private static Logout Logout(ReconciliationFixture fixture, string subject, string jti)
    {
        var issued = fixture.Time.GetUtcNow().ToUnixTimeSeconds();
        return new Logout(ReconciliationFixture.Issuer, ReconciliationFixture.Client, issued, issued + 60, jti,
            new Dictionary<string, JsonElement>
            {
                ["http://schemas.openid.net/event/backchannel-logout"] = JsonSerializer.SerializeToElement(new { })
            }, subject, ReconciliationFixture.Sid);
    }

    private static async Task AddLinkAsync(ReconciliationFixture fixture, string subject, string alias)
    {
        var account = new OperatorAccount { Role = "Admin", Scope = fixture.Settings.Scope, Login = alias };
        fixture.Db.Add(account);
        fixture.Db.Add(new OperatorIdentityLink
        {
            Scope = fixture.Settings.Scope,
            Issuer = ReconciliationFixture.Issuer,
            Product = ReconciliationFixture.Product,
            Subject = subject,
            AccountId = account.Id,
            State = "active",
            LinkedAt = fixture.Time.GetUtcNow(),
            ProtectedAt = fixture.Time.GetUtcNow()
        });
        await fixture.Db.SaveChangesAsync();
    }

    private static Task<IdentityAdmission> EstablishAsync(ReconciliationFixture fixture, string subject) =>
        fixture.Store.EstablishAsync(fixture.Login with { Subject = subject }, fixture.Status,
            fixture.Time.GetUtcNow(), TimeSpan.FromHours(1), default);
}
