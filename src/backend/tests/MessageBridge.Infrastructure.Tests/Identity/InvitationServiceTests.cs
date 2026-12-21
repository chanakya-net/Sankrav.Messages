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
    public async Task RegistrationAndStatusJobsRetainOnlyAMaskedAddressAndCheckScopeAndChallenge()
    {
        await using var f = new IdentityScenario();
        var (service, admin) = await SetUpAsync(f);
        var invite = await service.ChangeAsync(admin, Create, default);
        var mail = await service.ClaimMailAsync(default);
        Assert.Equal(invite.Id, mail!.Id);
        Assert.Equal("ravi@sankrav.test", mail.Email);
        Assert.Null(await service.ClaimMailAsync(default));
        var intent = new InvitationIntent(mail.Id, 1, Guid.NewGuid());
        await service.CompleteMailAsync(mail, intent.ChallengeId, "Queued", "r***i@sankrav.test", default);
        Assert.True(await service.CanStartAsync(intent, default));
        Assert.False(await service.CanStartAsync(intent with { ChallengeId = Guid.NewGuid() }, default));
        var foreign = new InvitationService(f.Db, new CatalogSettings { Environment = "green" }, f.Config, _clock);
        Assert.False(await foreign.CanStartAsync(intent, default));
        _clock.Now = _clock.Now.AddSeconds(3);
        var poll = await service.ClaimMailAsync(default);
        Assert.Null(poll!.Email);
        Assert.Equal(intent.ChallengeId, poll.ChallengeId);
        await service.CompleteMailAsync(poll, intent.ChallengeId, "Submitted", null, default);
        Assert.Null(await service.ClaimMailAsync(default));
        var row = await f.Db.Set<OperatorInvitation>().SingleAsync();
        Assert.Null(row.ProtectedMail);
        Assert.Equal("Submitted", row.Delivery);
        Assert.Equal("r***i@sankrav.test", row.MaskedEmail);
    }

    [Fact]
    public async Task IndependentPausesDoNotConvertOrConsumeInvitationsAndExpiryIsExclusive()
    {
        await using var f = new IdentityScenario();
        var (service, admin) = await SetUpAsync(f);
        var invite = await service.ChangeAsync(admin, Create, default);
        var work = await service.ClaimMailAsync(default);
        var intent = new InvitationIntent(invite.Id, 1, Guid.NewGuid());
        await service.CompleteMailAsync(work!, intent.ChallengeId, "Submitted", null, default);
        Assert.Equal(_clock.Now.AddHours(24), invite.Expires);
        var pending = await f.Establish(IdentityScenario.Login() with { Subject = "other" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Approve(pending.RequestId!.Value, "ravi"));
        f.Config["OperatorAccess:RedemptionEnabled"] = "false";
        Assert.Equal(503, (await Assert.ThrowsAsync<CatalogError>(() => service.CanStartAsync(intent, default))).Status);
        f.Config["OperatorAccess:RedemptionEnabled"] = "true";
        f.Config["OperatorAccess:IssuanceEnabled"] = "false";
        var paused = await Assert.ThrowsAsync<CatalogError>(() => service.ChangeAsync(admin, Create with { Alias = "sam" }, default));
        Assert.Equal(503, paused.Status);
        Assert.True(await service.CanStartAsync(intent, default));
        _clock.Now = invite.Expires!.Value;
        Assert.False(await service.CanStartAsync(intent, default));
        await service.ExpireAsync(_clock.Now, default);
        await f.Db.SaveChangesAsync();
        var closed = await f.Db.Set<OperatorInvitation>().SingleAsync();
        Assert.Equal("Expired", closed.State);
        Assert.Null(closed.ProtectedMail);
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
