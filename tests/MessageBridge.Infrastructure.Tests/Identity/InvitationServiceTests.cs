using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;

namespace MessageBridge.Infrastructure.Tests.Identity;

public sealed class InvitationServiceTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = IdentityScenario.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly Clock _clock = new();
    private static TeamCommand Create => new(Guid.NewGuid(), "create", null, 0, "ravi", "Seasonal templates")
    { Email = "ravi@sankrav.test" };

    private async Task<(InvitationService Service, OperatorSession Session)> SetUpAsync(IdentityScenario f)
    {
        await f.PrepareAsync();
        var session = await f.Establish();
        f.Config["OperatorAccess:IssuanceEnabled"] = "true";
        f.Config["OperatorAccess:RedemptionEnabled"] = "true";
        f.Config["OperatorIdentity:PublicOrigin"] = "https://messages.test";
        return (new InvitationService(f.Db, f.Settings, f.Config, _clock, _keys),
            await f.Db.Set<OperatorSession>().Include(s => s.Account).SingleAsync(s => s.Id == session.SessionId));
    }

    [Fact]
    public async Task ThrottlingIsSharedByInvitationAndSourceAndClearsAtFifteenMinutes()
    {
        await using var f = new IdentityScenario();
        var (service, admin) = await SetUpAsync(f);
        var invite = await service.ChangeAsync(admin, Create, default);
        var replica = new InvitationService(f.Db, f.Settings, f.Config, _clock, _keys);
        var mail = await service.ClaimMailAsync(default);
        Assert.Equal(invite.Id, mail!.Id);
        var prefix = new Uri(mail.Link).Fragment[1..].Split(".mail")[0] + ".";
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(await service.VerifyAsync(prefix + "XXXXXXXXXXX0", "source-" + i, default));
        }
        var blocked = await Assert.ThrowsAsync<CatalogError>(() => replica.VerifyAsync(prefix + "mail", "other", default));
        Assert.Equal(429, blocked.Status);
        for (var i = 0; i < 30; i++)
        {
            Assert.Null(await replica.VerifyAsync("malformed", "shared", default));
        }
        Assert.Equal(429, (await Assert.ThrowsAsync<CatalogError>(() => service.VerifyAsync("another", "shared", default))).Status);
        _clock.Now = _clock.Now.AddMinutes(15);
        Assert.NotNull(await replica.VerifyAsync(prefix + "mail", "shared", default));
        await service.ExpireAsync(_clock.Now, default);
        await f.Db.SaveChangesAsync();
        Assert.Empty(await f.Db.Set<InvitationFailure>().ToArrayAsync());
        Assert.Null(await new InvitationService(f.Db, new CatalogSettings { Environment = "green" }, f.Config, _clock)
            .VerifyAsync(prefix + "mail", "other", default));
    }

    [Fact]
    public async Task IndependentPausesDoNotConvertOrConsumeInvitationsAndExpiryIsExclusive()
    {
        await using var f = new IdentityScenario();
        var (service, admin) = await SetUpAsync(f);
        var invite = await service.ChangeAsync(admin, Create, default);
        var credential = new Uri((await service.ClaimMailAsync(default))!.Link).Fragment[1..];
        Assert.Equal(_clock.Now.AddHours(24), invite.Expires);
        var pending = await f.Establish(IdentityScenario.Login() with { Subject = "other" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Approve(pending.RequestId!.Value, "ravi"));
        f.Config["OperatorAccess:RedemptionEnabled"] = "false";
        Assert.Equal(503, (await Assert.ThrowsAsync<CatalogError>(() => service.VerifyAsync(credential, "one", default))).Status);
        f.Config["OperatorAccess:RedemptionEnabled"] = "true";
        f.Config["OperatorAccess:IssuanceEnabled"] = "false";
        var paused = await Assert.ThrowsAsync<CatalogError>(() => service.ChangeAsync(admin, Create with { Alias = "sam" }, default));
        Assert.Equal(503, paused.Status);
        Assert.NotNull(await service.VerifyAsync(credential, "one", default));
        _clock.Now = invite.Expires!.Value;
        Assert.Null(await service.VerifyAsync(credential, "one", default));
        await service.ExpireAsync(_clock.Now, default);
        await f.Db.SaveChangesAsync();
        var closed = await f.Db.Set<OperatorInvitation>().SingleAsync();
        Assert.Equal("Expired", closed.State);
        Assert.Null(closed.Verifier);
    }

    [Fact]
    public async Task HeldAccountCanOnlyRequestReapprovalThroughIndependentRecovery()
    {
        await using var f = new IdentityScenario();
        await f.PrepareAsync();
        (await f.Db.Set<OperatorAccount>().SingleAsync()).Role = null;
        await f.Db.SaveChangesAsync();
        Assert.Equal("denied", (await f.Establish()).Outcome);
        await f.Disable();
        await f.Enable();
        var pending = await f.Establish();
        Assert.Equal("pending", pending.Outcome);
        Assert.Null((await f.Db.Set<OperatorAccount>().SingleAsync()).Role);
        await f.Approve(pending.RequestId!.Value);
        Assert.Equal("Admin", (await f.Db.Set<OperatorAccount>().SingleAsync()).Role);
    }
}
