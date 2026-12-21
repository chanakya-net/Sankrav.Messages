using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using static MessageBridge.Infrastructure.Tests.Identity.IdentityScenario;

namespace MessageBridge.Infrastructure.Tests.Identity;

public sealed class InvitationAdmissionTests
{
    [Theory]
    [InlineData("no-proof")]
    [InlineData("wrong-challenge")]
    [InlineData("expired-evidence")]
    [InlineData("contact-mismatch")]
    [InlineData("missing")]
    [InlineData("ordinary")]
    [InlineData("wrong-version")]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("blocked")]
    [InlineData("denied")]
    [InlineData("already-linked")]
    [InlineData("issuer-disabled")]
    [InlineData("gap")]
    [InlineData("tombstone")]
    [InlineData("paused")]
    [InlineData("client")]
    [InlineData("mfa")]
    [InlineData("status")]
    [InlineData("scope")]
    [InlineData("contact")]
    public async Task InvalidIntentOrEvidenceNeverFallsBackToAdminEnrollment(string problem)
    {
        await using var fixture = new IdentityScenario();
        var login = await ArrangeAsync(fixture, problem);
        var status = problem == "status" ? Status() with { Active = false } : Status();
        var decision = await Store(fixture).JoinAsync(login, status, TimeSpan.FromHours(1), UnexpectedRefresh, default);
        Assert.True(decision.Outcome is "denied" or "unavailable");
        Assert.Null(decision.RequestId);
        Assert.Null(decision.SessionId);
        Assert.Single(fixture.Db.Set<OperatorAccount>());
        Assert.Single(fixture.Db.Set<OperatorIdentityLink>());
        Assert.Empty(fixture.Db.Set<IdentitySignalWork>());
        Assert.Empty(fixture.Db.Set<OperatorSession>());
        Assert.False(await fixture.Db.Set<IdentityEnrollment>().AnyAsync(r => r.State == "pending"));
        Assert.NotEqual("Accepted", (await fixture.Db.Set<OperatorInvitation>().SingleAsync()).State);
    }

    [Fact]
    public async Task OrdinaryCompletionCannotUseInvitationBoundAttempt()
    {
        await using var fixture = new IdentityScenario();
        var login = await ArrangeAsync(fixture, "valid");
        Assert.Equal("denied", (await fixture.Establish(login)).Outcome);
        Assert.False(await fixture.Db.Set<IdentityEnrollment>().AnyAsync(r => r.State == "pending"));
        Assert.Single(fixture.Db.Set<OperatorAccount>());
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("disable-restore")]
    [InlineData("expired")]
    [InlineData("lost-revalidation")]
    [InlineData("cancelled")]
    [InlineData("status-denied")]
    [InlineData("stream-gap")]
    public async Task OnlyBoundContinuationCanStartSessionAfterBothReceipts(string scenario)
    {
        await using var fixture = new IdentityScenario();
        var login = await ArrangeAsync(fixture, "valid");
        var pending = await fixture.Establish(login with { AttemptId = null, Invitation = null });
        var db = fixture.Db;
        var store = Store(fixture);
        var notified = false;
        void Activate()
        {
            notified = true;
            var link = db.Set<OperatorIdentityLink>().Single(l => l.Subject == login.Subject);
            Assert.Equal("provisioning", link.State);
            Assert.Equal("LinkEstablished", db.Set<IdentitySignalWork>().Single().Type);
            link.State = "active";
            link.LinkedAt = Now;
            link.ProtectedAt = Now;
            db.SaveChanges();
        }
        async Task<IdentityStatus?> Refresh(CancellationToken ct)
        {
            Assert.True(notified);
            Assert.Empty(db.Set<OperatorSession>());
            if (scenario == "disable-restore")
            {
                (await db.Set<OperatorAccount>().SingleAsync(a => a.Role == "TemplateManager", ct)).AccessVersion += 2;
            }
            if (scenario == "stream-gap")
            {
                (await db.Set<IdentityStream>().SingleAsync(ct)).Uncertain = true;
            }
            if (scenario == "cancelled")
            {
                (await db.Set<IdentityAttempt>().SingleAsync(ct)).Expires = Now;
            }
            await db.SaveChangesAsync(ct);
            return scenario switch
            {
                "lost-revalidation" => null,
                "expired" => Status() with { Expires = Now },
                "status-denied" => Status() with { Active = false },
                _ => Status()
            };
        }

        var decision = await store.JoinAsync(login, Status(), TimeSpan.FromHours(1), Refresh, default, Activate);
        Assert.Equal(scenario == "ok" ? "approved" : "provisioning", decision.Outcome);
        Assert.Equal(scenario == "ok" ? 1 : 0, await db.Set<OperatorSession>().CountAsync());
        Assert.Null(decision.RequestId);
        var accepted = await db.Set<OperatorInvitation>().SingleAsync();
        Assert.Equal("Accepted", accepted.State);
        Assert.Null(accepted.ProtectedMail);
        var member = await db.Set<OperatorAccount>().SingleAsync(a => a.Id == accepted.AccountId);
        Assert.Equal("TemplateManager", member.Role);
        Assert.Equal("superseded", (await db.Set<IdentityEnrollment>().SingleAsync(r => r.Id == pending.RequestId)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Approve(pending.RequestId!.Value));
        Assert.Equal("denied", (await store.JoinAsync(login, Status(), TimeSpan.FromHours(1), UnexpectedRefresh, default)).Outcome);
        Assert.Equal("denied", (await fixture.Establish(login)).Outcome);
    }

    [Fact]
    public async Task StaleAttemptsDoNotOpenRestoredManagerOrRequestAdminApproval()
    {
        await using var fixture = new IdentityScenario();
        var link = await fixture.PrepareAsync();
        var account = await fixture.Db.Set<OperatorAccount>().SingleAsync();
        account.Role = "TemplateManager";
        account.AccessVersion = 4;
        account.EligibleAfter = Now.AddSeconds(-1);
        var stale = Attempt(fixture, null, account.EligibleAfter.Value);
        var fresh = Attempt(fixture, null, Now);
        fixture.Db.AddRange(stale, fresh);
        await fixture.Db.SaveChangesAsync();
        Assert.Equal("denied", (await fixture.Establish(Login() with { AttemptId = stale.Id })).Outcome);
        var admitted = await fixture.Establish(Login() with { AttemptId = fresh.Id });
        Assert.Equal("approved", admitted.Outcome);
        Assert.Equal(4, (await fixture.Db.Set<OperatorSession>().SingleAsync()).AccessVersion);
        var id = admitted.SessionId!.Value;
        Assert.True(await fixture.Store.ValidateForCommitAsync(id, Now, TimeSpan.FromMinutes(10), default, "TemplateManager"));
        Assert.False(await fixture.Store.ValidateForCommitAsync(id, Now, TimeSpan.FromMinutes(10), default, "Admin"));
        var disabled = await fixture.Db.Set<OperatorIdentityLink>().SingleAsync(l => l.Id == link.Id);
        disabled.State = "disabled";
        (await fixture.Db.Set<OperatorAccount>().SingleAsync()).Generation++;
        var retry = Attempt(fixture, null, Now);
        fixture.Db.Add(retry);
        await fixture.Db.SaveChangesAsync();
        Assert.Equal("denied", (await fixture.Establish(Login() with { AttemptId = retry.Id })).Outcome);
        Assert.False(await fixture.Db.Set<IdentityEnrollment>().AnyAsync(r => r.State == "pending"));
    }

    private static async Task<IdentityLogin> ArrangeAsync(IdentityScenario fixture, string problem)
    {
        var issuer = await fixture.PrepareAsync();
        var db = fixture.Db;
        fixture.Config["OperatorAccess:RedemptionEnabled"] = (problem != "paused").ToString();
        var invitation = new OperatorInvitation
        {
            Scope = problem == "scope" ? "green" : fixture.Settings.Scope,
            Issuer = Issuer,
            Product = IdentityScenario.Product,
            ClientId = Client,
            Alias = "ravi",
            CreatorId = issuer.AccountId,
            CreatorVersion = (await db.Set<OperatorAccount>().SingleAsync()).AccessVersion,
            Created = Now.AddHours(-1),
            Expires = problem == "expired" ? Now : Now.AddHours(23),
            Version = problem == "wrong-version" ? 2 : 1,
            State = problem == "revoked" ? "Revoked" : "Open",
            ChallengeId = Guid.NewGuid()
        };
        var attempt = Attempt(fixture, problem == "ordinary" ? null : invitation.Id, Now.AddSeconds(-5));
        db.AddRange(invitation, attempt);
        var challenge = problem == "wrong-challenge" ? Guid.NewGuid() : invitation.ChallengeId!.Value;
        var intent = new InvitationIntent(invitation.Id, 1, challenge);
        var proof = new VerifiedOffer(intent, fixture.Settings.Scope, problem == "expired-evidence" ? Now : Now.AddMinutes(1),
            problem == "contact-mismatch" ? 1 : 0);
        var login = Login() with
        {
            Invitation = problem == "no-proof" ? null : proof,
            Subject = problem == "already-linked" ? Login().Subject : "new-user",
            AttemptId = problem == "missing" ? null : attempt.Id,
            Methods = problem == "mfa" ? ["password"] : ["mfa"],
            ClientId = problem == "client" ? "wrong" : Client
        };
        if (problem is "blocked" or "contact")
        {
            db.Add(new IdentityProductSubject
            {
                Scope = fixture.Settings.Scope,
                Issuer = Issuer,
                Product = IdentityScenario.Product,
                Subject = login.Subject,
                State = problem == "blocked" ? "inactive" : "active",
                ContactVersion = problem == "contact" ? 5 : 0
            });
        }
        if (problem == "tombstone")
        {
            await IdentityRevocations.RevokeSidAsync(db, new IdentityPartition(fixture.Settings.Scope, Issuer, IdentityScenario.Product),
                login.Sid, Now, default);
        }
        if (problem == "issuer-disabled")
        {
            (await db.Set<OperatorAccount>().SingleAsync()).Enabled = false;
        }
        if (problem == "gap")
        {
            (await db.Set<IdentityStream>().SingleAsync()).Uncertain = true;
        }
        await db.SaveChangesAsync();
        if (problem == "denied")
        {
            var pending = await fixture.Establish(login with { AttemptId = null, Invitation = null });
            await fixture.Command("identity-deny", pending.RequestId!.Value.ToString(), fixture.Settings.Scope, "dev", "Policy denial");
        }
        return login;
    }

    private static IdentityAttempt Attempt(IdentityScenario fixture, Guid? invitation, DateTimeOffset created) => new()
    {
        Scope = fixture.Settings.Scope,
        InvitationId = invitation,
        InvitationVersion = invitation.HasValue ? 1 : null,
        Purpose = "login",
        HandleHash = Guid.NewGuid().ToString("N"),
        Created = created,
        Expires = Now.AddMinutes(1),
        Claimed = Now,
        Completed = Now
    };

    private static IdentityOperatorStore Store(IdentityScenario fixture) =>
        new(fixture.Db, fixture.Settings, fixture.Config, new Clock());

    private static Task<IdentityStatus?> UnexpectedRefresh(CancellationToken _) => throw new InvalidOperationException();

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
