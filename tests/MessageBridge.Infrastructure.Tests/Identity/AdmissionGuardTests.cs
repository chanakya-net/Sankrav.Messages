using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Tests.Identity;

public sealed class AdmissionGuardTests
{
    private static IdentityScenario CreateSut() => new();

    [Theory]
    [InlineData("issuer")]
    [InlineData("product")]
    [InlineData("client")]
    [InlineData("subject-empty")]
    [InlineData("subject-space")]
    [InlineData("subject-long")]
    [InlineData("sid-empty")]
    [InlineData("sid-space")]
    [InlineData("sid-long")]
    [InlineData("revision")]
    [InlineData("auth-future")]
    [InlineData("mfa-missing")]
    public async Task AuthorizationEvidenceMustBeBoundToDeploymentAndValidBeforeCreatingEnrollment(string issue)
    {
        await using var fixture = CreateSut();
        var login = IdentityScenario.Login();
        login = issue switch
        {
            "issuer" => login with { Issuer = "https://foreign.test" },
            "product" => login with { Product = "foreign" },
            "client" => login with { ClientId = "foreign-client" },
            "subject-empty" => login with { Subject = "" },
            "subject-space" => login with { Subject = " " },
            "subject-long" => login with { Subject = new string('x', 129) },
            "sid-empty" => login with { Sid = "" },
            "sid-space" => login with { Sid = " " },
            "sid-long" => login with { Sid = new string('x', 129) },
            "revision" => login with { Revision = 2 },
            "auth-future" => login with { AuthTime = IdentityScenario.Now.AddSeconds(61) },
            _ => login with { Methods = ["password"] }
        };
        Assert.Equal("denied", (await fixture.Establish(login)).Outcome);
        Assert.Empty(fixture.Db.Set<IdentityEnrollment>());
        Assert.Empty(fixture.Db.Set<OperatorSession>());
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("revision-zero")]
    [InlineData("contact-negative")]
    [InlineData("expiry-boundary")]
    [InlineData("evaluation-future")]
    [InlineData("evaluation-stale")]
    public async Task InvalidOrExpiredStatusDoesNotCreateAnyEnrollment(string issue)
    {
        await using var fixture = CreateSut();
        var status = IdentityScenario.Status();
        status = issue switch
        {
            "inactive" => status with { Active = false },
            "revision-zero" => status with { Revision = 0 },
            "contact-negative" => status with { ContactVersion = -1 },
            "expiry-boundary" => status with { Expires = IdentityScenario.Now },
            "evaluation-future" => status with { EvaluatedAt = IdentityScenario.Now.AddSeconds(61) },
            _ => status with { EvaluatedAt = IdentityScenario.Now.AddSeconds(-300) }
        };
        Assert.Equal("denied", (await fixture.Establish(IdentityScenario.Login() with { Revision = status.Revision }, status)).Outcome);
        Assert.Empty(fixture.Db.Set<IdentityEnrollment>());
    }

    [Fact]
    public async Task ExpiredEnrollmentIsReplacedWithNewOpaqueReference()
    {
        await using var fixture = CreateSut();
        var first = await fixture.Establish();
        var later = IdentityScenario.Now.AddMinutes(10);
        var replacement = await fixture.Establish(IdentityScenario.Login() with { AuthTime = later },
            IdentityScenario.Status() with { EvaluatedAt = later }, later);
        Assert.Equal("pending", replacement.Outcome);
        Assert.NotEqual(first.RequestId, replacement.RequestId);
        Assert.Equal("expired", (await fixture.Db.Set<IdentityEnrollment>().SingleAsync(r => r.Id == first.RequestId)).State);
        Assert.Equal("pending", (await fixture.Db.Set<IdentityEnrollment>().SingleAsync(r => r.Id == replacement.RequestId)).State);
        Assert.Empty(fixture.Db.Set<OperatorAccount>());
    }

    [Theory]
    [InlineData("state")]
    [InlineData("revision")]
    [InlineData("logout")]
    [InlineData("contact")]
    [InlineData("tombstone")]
    public async Task RevocationAndContactFloorsCannotBeOverriddenByOldLogin(string floor)
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var subject = fixture.Subject();
        switch (floor)
        {
            case "state":
                subject.State = "inactive";
                break;
            case "revision":
                subject.RevisionFloor = 2;
                break;
            case "logout":
                subject.LogoutFloor = IdentityScenario.Now;
                break;
            case "contact":
                subject.ContactVersion = 1;
                break;
            default:
                await IdentityRevocations.RevokeSidAsync(fixture.Db,
                    new IdentityPartition(fixture.Settings.Scope, IdentityScenario.Issuer, IdentityScenario.Product),
                    IdentityScenario.Login().Sid, IdentityScenario.Now, default);
                break;
        }
        fixture.Db.Add(subject);
        await fixture.Db.SaveChangesAsync();
        Assert.Equal("unavailable", (await fixture.Establish()).Outcome);
        Assert.Empty(fixture.Db.Set<OperatorSession>());
    }

    [Fact]
    public async Task GapBlocksNewAdmissionAndCommitButDoesNotReviveQuarantinedSessions()
    {
        await using var fixture = CreateSut();
        await fixture.PrepareAsync();
        var session = (await fixture.Establish()).SessionId!.Value;
        Assert.True(await fixture.Store.ValidateForCommitAsync(session, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
        var stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        stream.Uncertain = true;
        await fixture.Db.SaveChangesAsync();
        Assert.True(await fixture.Store.GapAsync(default));
        Assert.False(await fixture.Store.ValidateForCommitAsync(session, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
        Assert.Equal("unavailable", (await fixture.Establish()).Outcome);
        stream = await fixture.Db.Set<IdentityStream>().SingleAsync();
        stream.Quarantined = true;
        await fixture.Db.SaveChangesAsync();
        Assert.Null(await fixture.Store.ReadAsync(session, IdentityScenario.Now, TimeSpan.FromMinutes(30), default));
    }

    [Fact]
    public async Task MissingDeploymentAndNonPositiveLifetimeFailClosed()
    {
        await using var fixture = CreateSut();
        Assert.Equal("denied", (await fixture.Store.EstablishAsync(IdentityScenario.Login(), IdentityScenario.Status(),
            IdentityScenario.Now, TimeSpan.Zero, default)).Outcome);
        fixture.Config["OperatorIdentity:Issuer"] = null;
        Assert.True(await fixture.Store.GapAsync(default));
        Assert.Equal("denied", (await fixture.Establish()).Outcome);
    }
}
