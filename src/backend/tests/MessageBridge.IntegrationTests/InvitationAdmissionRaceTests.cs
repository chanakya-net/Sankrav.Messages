using MessageBridge.Admin;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Sankrav.Identity.Contracts;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class InvitationAdmissionRaceTests(IntegrationEnvironmentFixture fixture)
{
    private const string Issuer = "https://identity.synthetic.test";
    private const string Product = "messages-sim";
    private const string Client = "messages-sim-web-local";
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly CatalogSettings _settings = new();
    private readonly TimeProvider _clock = new FixedClock();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OperatorIdentity:Issuer"] = Issuer,
        ["OperatorIdentity:Product"] = Product,
        ["OperatorIdentity:ClientId"] = Client,
        ["OperatorIdentity:PublicOrigin"] = "https://messages.synthetic.test",
        ["OperatorAccess:IssuanceEnabled"] = "true",
        ["OperatorAccess:RedemptionEnabled"] = "true"
    }).Build();

    [Fact]
    public async Task ConcurrentCallbacksHaveOneWinnerAndOneProtectedSession() =>
        await WithInvitationAsync(async (issuer, first, second, intent) =>
        {
            var alpha = await CompleteAsync(first, intent, "ravi");
            var beta = await CompleteAsync(second, intent, "leela");
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IdentityAdmission[]> race;
            await using (var gate = await IdentityLock.BeginAsync(issuer, _settings.Scope, default))
            {
                race = Task.WhenAll(JoinAsync(first, alpha, committed.SetResult), JoinAsync(second, beta, committed.SetResult));
                await gate.CommitAsync();
            }
            await Task.WhenAny(committed.Task, race).WaitAsync(TimeSpan.FromSeconds(10));
            if (committed.Task.IsCompleted)
            {
                await ProcessReceiptsAsync(issuer);
            }
            var results = await race;
            var accepted = Assert.Single(results, r => r.Outcome == "approved");
            Assert.Single(results, r => r.Outcome == "denied");
            Assert.All(results, r => Assert.Null(r.RequestId));
            issuer.ChangeTracker.Clear();
            var invitation = await issuer.Set<OperatorInvitation>().SingleAsync();
            Assert.Equal("Accepted", invitation.State);
            Assert.Null(invitation.ProtectedMail);
            var session = await issuer.Set<OperatorSession>().SingleAsync(s => s.Id == accepted.SessionId);
            Assert.Equal(results[0] == accepted ? alpha.Subject : beta.Subject, session.ProviderSubject);
            var member = await issuer.Set<OperatorAccount>().SingleAsync(a => a.Role == "TemplateManager");
            Assert.Equal(member.Id, invitation.AccountId);
            Assert.Equal(member.Id, (await issuer.Set<OperatorIdentityLink>().SingleAsync(l => l.Id == session.IdentityLinkId)).AccountId);
            Assert.Equal(2, await issuer.Set<IdentitySignalWork>().CountAsync(w => w.State == "committed"));
            Assert.Empty(await issuer.Set<IdentityEnrollment>().ToListAsync());
            Assert.Equal("denied", (await JoinAsync(second, alpha)).Outcome);
            Assert.Equal("denied", (await JoinAsync(first, beta)).Outcome);
            Assert.Equal(1, await issuer.Set<AccessEvent>().CountAsync(e => e.State == "Accepted"));
            await AdminCommandAsync(issuer, "identity-disable");
            Assert.NotNull(await Store(second).ReadAsync(session.Id, Now, TimeSpan.FromMinutes(30), default));
        });

    [Fact]
    public async Task IssuerDisableAndReenablePermanentlyCancelValidatedButUnclaimedIntent() =>
        await WithInvitationAsync(async (issuer, first, second, intent) =>
        {
            var login = await CompleteAsync(first, intent, "ravi");
            await AdminCommandAsync(issuer, "identity-disable");
            await AdminCommandAsync(issuer, "identity-enable");
            var denied = await JoinAsync(second, login);
            Assert.Equal("denied", denied.Outcome);
            Assert.Null(denied.RequestId);
            var invitation = await second.Set<OperatorInvitation>().AsNoTracking().SingleAsync();
            Assert.Equal("Revoked", invitation.State);
            Assert.Null(invitation.ProtectedMail);
            Assert.Empty(await second.Set<IdentityEnrollment>().ToListAsync());
            Assert.Empty(await second.Set<IdentitySignalWork>().ToListAsync());
            Assert.Single(await second.Set<OperatorAccount>().ToListAsync());
        });

    [Fact]
    public async Task PendingAdminDecisionAndInvitationConsumptionAreMutuallyExclusive() =>
        await WithInvitationAsync(async (issuer, first, second, intent) =>
        {
            var login = await CompleteAsync(first, intent, "ravi");
            var ordinary = login with { AttemptId = null, Invitation = null };
            var pending = await Store(first).EstablishAsync(ordinary, Status(), Now, TimeSpan.FromHours(1), default);
            var cli = new IdentityProvisioning(second, _settings, _clock, _config);
            var args = new[] { "identity-approve", pending.RequestId!.Value.ToString("D"), "other", _settings.Scope, "ops", "Review" };
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IdentityAdmission> admission;
            Task<Exception?> approval;
            await using (var gate = await IdentityLock.BeginAsync(issuer, _settings.Scope, default))
            {
                admission = JoinAsync(first, login, committed.SetResult);
                approval = Record.ExceptionAsync(() => cli.RunAsync(args, TextWriter.Null, default));
                await gate.CommitAsync();
            }
            await Task.WhenAny(committed.Task, admission).WaitAsync(TimeSpan.FromSeconds(10));
            if (committed.Task.IsCompleted)
            {
                await ProcessReceiptsAsync(issuer);
            }
            var result = await admission;
            var error = await approval;
            await CheckDecisionAsync(issuer, login, result, error);
        });

    private static async Task CheckDecisionAsync(
        MessageBridgeDbContext issuer, IdentityLogin login, IdentityAdmission result, Exception? error)
    {
        issuer.ChangeTracker.Clear();
        var identity = await issuer.Set<OperatorIdentityLink>().SingleAsync(l => l.Subject == login.Subject);
        var role = (await issuer.Set<OperatorAccount>().SingleAsync(a => a.Id == identity.AccountId)).Role;
        Assert.Equal(2, await issuer.Set<OperatorAccount>().CountAsync());
        var request = await issuer.Set<IdentityEnrollment>().SingleAsync();
        var invite = await issuer.Set<OperatorInvitation>().SingleAsync();
        if (error == null)
        {
            Assert.Equal("Admin", role);
            Assert.Equal("approved", request.State);
            Assert.Equal("Open", invite.State);
            Assert.Equal("denied", result.Outcome);
            Assert.Null(result.SessionId);
        }
        else
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Equal("TemplateManager", role);
            Assert.Equal("superseded", request.State);
            Assert.Equal("Accepted", invite.State);
            Assert.Equal("approved", result.Outcome);
            Assert.NotNull(result.SessionId);
        }
    }

    [Fact]
    public async Task DisableCommittedAtFinalCheckRollsBackConcurrentTemplateEdit() =>
        await WithInvitationAsync(async (issuer, writer, reader, intent) =>
        {
            var login = await CompleteAsync(writer, intent, "ravi");
            var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var admission = JoinAsync(writer, login, committed.SetResult);
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ProcessReceiptsAsync(issuer);
            var decision = await admission;
            var session = await Store(writer).ReadAsync(decision.SessionId!.Value, Now, TimeSpan.FromMinutes(30), default);
            Assert.NotNull(session);
            var keys = new EphemeralDataProtectionProvider();
            var catalog = new TemplateCatalog(writer, _settings);
            var saved = await catalog.SaveAsync(new DraftEdit(CatalogFixtures.Receipt), session.Account.Login, keys);
            var edit = new DraftEdit(saved.Draft with { Name = "Uncommitted edit" }, saved.Version);
            await new GuardedEdit(writer, _settings, _clock, _config).AuthorizeAsync(session, saved.Id);
            var check = writer.CheckOperatorCommit!;
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            writer.CheckOperatorCommit = async ct =>
            {
                waiting.SetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                await check(ct);
            };
            var saving = catalog.SaveAsync(edit, session.Account.Login, keys, id: saved.Id);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                await DisableManagerAsync(issuer, session);
            }
            finally
            {
                resume.SetResult();
            }
            var denial = await Assert.ThrowsAsync<CatalogError>(() => saving);
            Assert.Equal(403, denial.Status);
            Assert.Null(await Store(reader).ReadAsync(session.Id, Now, TimeSpan.FromMinutes(30), default));
            var current = await reader.Set<Revision>().SingleAsync(r => r.Id == saved.Id);
            Assert.Equal(CatalogFixtures.Receipt.Name, current.Draft.Name);
            Assert.Equal(edit.Version, current.Version);
            Assert.False(await reader.Set<AuditEntry>().AnyAsync(a => a.RevisionId == saved.Id && a.Action == "Edited"));
        });

    private async Task DisableManagerAsync(MessageBridgeDbContext db, OperatorSession manager)
    {
        var admin = await db.Set<OperatorSession>().Include(s => s.Account).SingleAsync(s => s.Account.Role == "Admin");
        var command = new TeamCommand(Guid.NewGuid(), "disable", manager.Account.Id, manager.AccessVersion, null, "Staff change");
        var service = new InvitationService(db, _settings, _config, _clock, _keys);
        await service.ChangeAsync(admin, command, default);
    }

    [Fact]
    public async Task CompetingIssuesAndMutuallyExclusiveTransitionsHaveOneWinner() =>
        await WithInvitationAsync(async (issuer, first, second, intent) =>
        {
            var admin = await issuer.Set<OperatorSession>().AsNoTracking().Include(s => s.Account).SingleAsync();
            var a = new InvitationService(first, _settings, _config, _clock, _keys);
            var b = new InvitationService(second, _settings, _config, _clock, _keys);
            var create = new TeamCommand(Guid.NewGuid(), "create", null, 0, "shared", "Prepare templates")
            { Email = "recipient@sankrav.test" };
            var results = await Task.WhenAll(Record.ExceptionAsync(() => a.ChangeAsync(admin, create, default)),
                Record.ExceptionAsync(() => b.ChangeAsync(admin, create with { OperationId = Guid.NewGuid() }, default)));
            Assert.Single(results, e => e == null);
            Assert.Single(results, e => e is CatalogError { Status: 409 });
            var replace = new TeamCommand(Guid.NewGuid(), "replace", intent.Id, intent.Version, null, "Credentials misplaced")
            { Email = "recipient@sankrav.test" };
            var revoke = replace with { OperationId = Guid.NewGuid(), Action = "revoke" };
            results = await Task.WhenAll(Record.ExceptionAsync(() => a.ChangeAsync(admin, replace, default)),
                Record.ExceptionAsync(() => b.ChangeAsync(admin, revoke, default)));
            Assert.Single(results, e => e == null);
            Assert.Single(results, e => e is CatalogError { Status: 409 });
            var closed = await issuer.Set<OperatorInvitation>().AsNoTracking().SingleAsync(i => i.Id == intent.Id);
            Assert.Null(closed.ProtectedMail);
            Assert.True(closed.State is "Replaced" or "Revoked");
            Assert.Equal(1, await issuer.Set<OperatorInvitation>().CountAsync(i => i.Alias == "shared" && i.State == "Open"));
        });

    [Fact]
    public async Task AuditFailureRollsBackReplacementAndPreservesTheOriginalChallenge() =>
        await WithInvitationAsync(async (issuer, first, second, intent) =>
        {
            var admin = await issuer.Set<OperatorSession>().AsNoTracking().Include(s => s.Account).SingleAsync();
            var service = new InvitationService(first, _settings, _config, _clock, _keys);
            var replace = new TeamCommand(Guid.NewGuid(), "replace", intent.Id, intent.Version, null, "Credentials misplaced")
            { Email = "recipient@sankrav.test" };
            await issuer.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AccessEvent" ADD CONSTRAINT fail_test_write CHECK ("State" <> 'Open') NOT VALID
                """);
            await Assert.ThrowsAsync<DbUpdateException>(() => service.ChangeAsync(admin, replace, default));
            var original = await second.Set<OperatorInvitation>().AsNoTracking().SingleAsync();
            Assert.Equal(intent.Id, original.Id);
            Assert.Equal(intent.Version, original.Version);
            Assert.Equal("Open", original.State);
            Assert.Equal(intent.ChallengeId, original.ChallengeId);
            Assert.Single(await second.Set<AccessEvent>().AsNoTracking().ToListAsync());
        });

    private async Task WithInvitationAsync(
        Func<MessageBridgeDbContext, MessageBridgeDbContext, MessageBridgeDbContext, InvitationIntent, Task> exercise)
    {
        var (connection, name) = await fixture.CreateDatabaseAsync();
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(connection).Options;
        try
        {
            await using var issuer = new MessageBridgeDbContext(options);
            await using var first = new MessageBridgeDbContext(options);
            await using var second = new MessageBridgeDbContext(options);
            await issuer.Database.MigrateAsync();
            var admin = new OperatorAccount { Role = "Admin", Scope = _settings.Scope, Login = "anika" };
            issuer.Add(admin);
            issuer.Add(new IdentityStream { Scope = _settings.Scope, Issuer = Issuer, Product = Product, Uncertain = false });
            issuer.Add(new OperatorIdentityLink
            {
                Scope = _settings.Scope,
                Issuer = Issuer,
                Product = Product,
                Subject = "issuer",
                AccountId = admin.Id,
                State = "active",
                LinkedAt = Now,
                ProtectedAt = Now
            });
            await issuer.SaveChangesAsync();
            var auth = new IdentityLogin(Issuer, Product, Client, "issuer", "sid-admin", 1, Now, ["mfa"]);
            var decision = await Store(issuer).EstablishAsync(auth, Status(), Now, TimeSpan.FromHours(1), default);
            var session = await Store(issuer).ReadAsync(decision.SessionId!.Value, Now, TimeSpan.FromMinutes(30), default);
            var intent = await IssueAndVerifyAsync(issuer, first, second, session!);
            await exercise(issuer, first, second, intent);
        }
        finally
        {
            await fixture.DropDatabaseAsync(name);
        }
    }

    private async Task<InvitationIntent> IssueAndVerifyAsync(MessageBridgeDbContext issuer, MessageBridgeDbContext first,
        MessageBridgeDbContext second, OperatorSession session)
    {
        var service = new InvitationService(issuer, _settings, _config, _clock, _keys);
        var command = new TeamCommand(Guid.NewGuid(), "create", null, 0, "colleague", "Template authoring")
        { Email = "recipient@sankrav.test" };
        var invitation = await service.ChangeAsync(session!, command, default);
        var mail = await service.ClaimMailAsync(default);
        Assert.Equal(invitation.Id, mail!.Id);
        var intent = new InvitationIntent(invitation.Id, 1, Guid.NewGuid());
        await service.CompleteMailAsync(mail, intent.ChallengeId, "Queued", "r***i@sankrav.test", default);
        var firstService = new InvitationService(first, _settings, _config, _clock);
        var replica = new InvitationService(second, _settings, _config, _clock, _keys);
        Assert.True(await firstService.CanStartAsync(intent, default));
        Assert.True(await replica.CanStartAsync(intent, default));
        return intent;
    }

    private async Task<IdentityLogin> CompleteAsync(MessageBridgeDbContext db, InvitationIntent intent, string subject)
    {
        var attempt = new IdentityAttempt
        {
            Scope = _settings.Scope,
            Purpose = "login",
            HandleHash = Guid.NewGuid().ToString("N"),
            InvitationId = intent.Id,
            InvitationVersion = intent.Version,
            Created = Now.AddSeconds(-5),
            Claimed = Now.AddSeconds(-1),
            Completed = Now,
            Expires = Now.AddMinutes(2)
        };
        db.Add(attempt);
        await db.SaveChangesAsync();
        return new IdentityLogin(Issuer, Product, Client, subject, "sid-" + subject, 1, Now, ["mfa"], attempt.Id)
        {
            Invitation = new VerifiedOffer(intent, _settings.Scope, Now.AddSeconds(30), 0)
        };
    }

    private Task AdminCommandAsync(MessageBridgeDbContext db, string command) =>
        new IdentityProvisioning(db, _settings, _clock, _config).RunAsync(
            [command, "anika", _settings.Scope, "ops", "Access change"], TextWriter.Null, default);

    private async Task ProcessReceiptsAsync(MessageBridgeDbContext db)
    {
        var work = new IdentityWorkStore(db, _settings, _config, _clock);
        foreach (var expected in new[] { "LinkEstablished", "ProtectedBusinessHistoryEstablished" })
        {
            var cycle = await work.ClaimAsync(default);
            Assert.NotNull(cycle?.Signal);
            Assert.Equal(expected, cycle.Signal.Type);
            Assert.True(await work.CanSendSignalAsync(cycle, default));
            await work.FinishSignalAsync(cycle, new Receipt(cycle.Signal.Id.ToString("D"), true), false, default);
            await work.ReleaseAsync(cycle, default);
        }
    }

    private IdentityOperatorStore Store(MessageBridgeDbContext db) => new(db, _settings, _config, _clock);

    private Task<IdentityAdmission> JoinAsync(MessageBridgeDbContext db, IdentityLogin login, Action? committed = null) =>
        Store(db).JoinAsync(login, Status(), TimeSpan.FromHours(1), _ => Task.FromResult<IdentityStatus?>(Status()), default, committed);

    private static IdentityStatus Status() => new(true, 1, 0, Now.AddHours(1), Now);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

internal sealed class GuardedEdit(MessageBridgeDbContext db, CatalogSettings settings, TimeProvider clock, IConfiguration config)
{
    internal async Task AuthorizeAsync(OperatorSession session, Guid revision)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "PUT";
        context.Request.Path = $"/v1/template-revisions/{revision:D}";
        var policy = OperationPolicyCatalog.Resolve(context.Request.Method, context.Request.Path.Value!)!;
        var store = new IdentityOperatorStore(db, settings, config, clock);
        // Online status has already been verified. The commit guard uses only the federation clock and session lifetime.
        var federation = new OperatorFederation(null!, store, null!, clock, config);
        var proofs = new OperationProofs(db, settings, store, federation);
        await proofs.AuthorizeAsync(context, session, policy);
    }
}
