using MessageBridge.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using MessageBridge.IntegrationTests.Fixtures;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class IdentityFederationMigrationTests(IntegrationEnvironmentFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
    private const string Issuer = "https://identity.synthetic.test";
    private const string Product = "messages-test";

    [Fact]
    public async Task AdditiveMigrationPreservesLegacyIdsAndReapprovalRequiresASeparateNamedIdentity()
    {
        var (connectionString, databaseName) = await fixture.CreateDatabaseAsync();
        try
        {
            await VerifyUpgradeAsync(connectionString);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    [Fact]
    public async Task RoleCutoverHoldsUnknownMembershipAndInvalidatesBrowserEvidence()
    {
        var (db, name) = await fixture.CreateMigratedDatabaseAsync("20261220021422_IdentityLogoutRetentionIndex");
        try
        {
            await using var context = db;
            var account = Guid.NewGuid();
            var session = Guid.NewGuid();
            var scope = new CatalogSettings().Scope;
            await SeedLegacyAsync(db, scope, account, session);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "IdentityAttempt"("Id","Scope","Purpose","HandleHash","ProtectedPayload","Created","Expires")
                VALUES (gen_random_uuid(),{scope},'login','synthetic','protected',now(),now()+interval '1 hour');
                INSERT INTO "IdentityProof"("Id","Scope","SessionId","LinkGeneration","SecurityRevision","HandleHash",
                    "Operation","InputDigest","ResourceVersion","RequestId","Expires")
                VALUES (gen_random_uuid(),{scope},{session},1,1,'proof','POST','digest','version','operation',now()+interval '1 hour');
                """);
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            var held = await db.Set<OperatorAccount>().SingleAsync();
            Assert.Equal(account, held.Id);
            Assert.Null(held.Role);
            var invalid = await db.Set<OperatorSession>().SingleAsync();
            Assert.True(invalid.Revoked);
            Assert.Equal("role_cutover", invalid.RevocationReason);
            Assert.Equal(0, invalid.AccessVersion);
            Assert.NotNull((await db.Set<IdentityProof>().SingleAsync()).Consumed);
            var attempt = await db.Set<IdentityAttempt>().SingleAsync();
            Assert.Null(attempt.ProtectedPayload);
            Assert.True(attempt.Expires <= invalid.RevokedAt);
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                db.Database.MigrateAsync("20261220021422_IdentityLogoutRetentionIndex"));
        }
        finally
        {
            await fixture.DropDatabaseAsync(name);
        }
    }

    [Fact]
    public async Task ReviewedMappingScriptPreservesAdminAndNeverElevatesHeldOrRestrictedAccounts()
    {
        var (context, name) = await fixture.CreateMigratedDatabaseAsync("20261220021422_IdentityLogoutRetentionIndex");
        try
        {
            await using var db = context;
            var settings = new CatalogSettings();
            var scope = settings.Scope;
            await SeedReviewedOperatorsAsync(db, scope);
            await db.Database.MigrateAsync();
            var accounts = db.Set<OperatorAccount>().AsNoTracking();
            Assert.False(await accounts.AnyAsync(a => a.Role != null));
            var store = new IdentityOperatorStore(db, settings, Config());
            var login = Login("reviewed");
            Assert.Equal("denied", (await store.EstablishAsync(login, Status(), Now, TimeSpan.FromHours(1), default)).Outcome);
            var reviewed = await accounts.SingleAsync(a => a.Login == "reviewed");
            // Even stale approval evidence must not elevate an explicitly restricted member.
            await db.Set<OperatorAccount>().Where(a => a.Login == "manager")
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, "TemplateManager"));
            for (var pass = 0; pass < 2; pass++)
            {
                var inventory = await fixture.RunOperatorScriptAsync(name, "operator-inventory.sql",
                    $"scope={scope}", $"issuer={Issuer}", $"product={Product}");
                Assert.Contains($"{reviewed.Id}|reviewed|", inventory, StringComparison.Ordinal);
                Assert.EndsWith("\n0", inventory, StringComparison.Ordinal);
                Assert.DoesNotContain("synthetic-subject", inventory, StringComparison.Ordinal);
                foreach (var link in await db.Set<OperatorIdentityLink>().AsNoTracking().ToListAsync())
                {
                    var result = await fixture.RunOperatorScriptAsync(name, "operator-map-admin.sql",
                        $"scope={scope}", $"issuer={Issuer}", $"product={Product}", $"account={link.AccountId}", $"link={link.Id}");
                    Assert.Equal(pass == 0 && link.AccountId == reviewed.Id ? $"{reviewed.Id}|Admin|active" : "", result);
                }
                var admin = await accounts.SingleAsync(a => a.Role == "Admin");
                Assert.Equal(reviewed.Id, admin.Id);
                Assert.Equal(2, admin.AccessVersion);
                Assert.Equal("deployer", admin.Creator);
                Assert.Equal(1, await db.Set<AccessEvent>().CountAsync(e => e.State == "Mapped"));
            }
            Assert.Equal("TemplateManager", (await accounts.SingleAsync(a => a.Login == "manager")).Role);
            Assert.False(await accounts.AnyAsync(a => a.Login != "reviewed" && a.Login != "manager" && a.Role != null));
            var decision = await store.EstablishAsync(login, Status(), Now, TimeSpan.FromHours(1), default);
            var session = await store.ReadAsync(decision.SessionId!.Value, Now, TimeSpan.FromMinutes(30), default);
            Assert.Equal(reviewed.Id, session!.Account.Id);
            Assert.Equal("Admin", session.Account.Role);
        }
        finally
        {
            await fixture.DropDatabaseAsync(name);
        }
    }

    private static async Task SeedReviewedOperatorsAsync(MessageBridgeDbContext db, string scope)
    {
        db.Add(new IdentityStream { Scope = scope, Issuer = Issuer, Product = Product, Uncertain = false });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "OperatorAccount" ("Id","Scope","Login","Enabled","Failures")
            SELECT gen_random_uuid(),{scope},alias,alias <> 'disabled',0
            FROM unnest(ARRAY['reviewed','disabled','disconnected','ambiguous','unverified','pending','manager']) AS alias;
            INSERT INTO "OperatorIdentityLink" ("Id","Scope","Issuer","Product","Subject","AccountId","State","Generation",
                "LinkedAt","ProtectedAt")
            SELECT gen_random_uuid(),{scope},{Issuer},{Product},"Login","Id",
                CASE WHEN "Login" = 'disconnected' THEN 'disconnected' ELSE 'active' END,1,{Now},{Now}
            FROM "OperatorAccount";
            INSERT INTO "OperatorIdentityLink" ("Id","Scope","Issuer","Product","Subject","AccountId","State","Generation")
            SELECT gen_random_uuid(),{scope},{Issuer},{Product},'synthetic-subject',"Id",'disabled',1
            FROM "OperatorAccount" WHERE "Login" = 'ambiguous';
            INSERT INTO "IdentityEnrollment" ("Id","Scope","Issuer","Product","Subject","AccountId","State","Created","Decided","Expires")
            SELECT gen_random_uuid(),{scope},{Issuer},{Product},"Login","Id",
                CASE WHEN "Login" = 'pending' THEN 'pending' ELSE 'approved' END,{Now},{Now},{Now.AddMinutes(5)}
            FROM "OperatorAccount";
            INSERT INTO "AuditEntry" ("Id","Scope","Actor","Action","TraceReference","OperatorId","At")
            SELECT gen_random_uuid(),{scope},'deployer','Identity approval',"Id","AccountId",{Now}
            FROM "IdentityEnrollment" WHERE "Subject" <> 'unverified';
            """);
    }

    private static async Task VerifyUpgradeAsync(string connectionString)
    {
        await using var db = Context(connectionString);
        var settings = new CatalogSettings();
        await db.GetService<IMigrator>().MigrateAsync("20261219195656_ReportingAndClose");
        var accountId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        await SeedLegacyAsync(db, settings.Scope, accountId, sessionId);
        await db.Database.MigrateAsync();
        var legacy = await db.Set<OperatorAccount>().SingleAsync(a => a.Id == accountId);
        Assert.Equal("legacy-hash", legacy.PasswordHash);
        Assert.Equal(sessionId, (await db.Set<OperatorSession>().SingleAsync()).Id);
        var config = Config();
        var store = new IdentityOperatorStore(db, settings, config);
        var provision = new IdentityProvisioning(db, settings, new FixedClock());
        var pending = await store.EstablishAsync(Login("first"), Status(), Now, TimeSpan.FromHours(1), default);
        await provision.RunAsync(["identity-approve", pending.RequestId!.Value.ToString("D"), legacy.Login,
            settings.Scope, "deployer", "Independent approval"], TextWriter.Null, default);
        Assert.True((await db.Set<OperatorSession>().SingleAsync()).Revoked);
        await provision.RunAsync(["identity-disable", legacy.Login, settings.Scope, "deployer", "Access withdrawn"],
            TextWriter.Null, default);
        await provision.RunAsync(["identity-enable", legacy.Login, settings.Scope, "deployer", "Independent restoration"],
            TextWriter.Null, default);
        var prior = await db.Set<OperatorIdentityLink>().SingleAsync();
        var repeat = await store.EstablishAsync(Login("first"), Status(), Now, TimeSpan.FromHours(1), default);
        Assert.Equal("pending", repeat.Outcome);
        await provision.RunAsync(["identity-approve", repeat.RequestId!.Value.ToString("D"), legacy.Login,
            settings.Scope, "deployer", "Verified same identity"], TextWriter.Null, default);
        Assert.Equal(prior.Id, (await db.Set<OperatorIdentityLink>().SingleAsync()).Id);
        await provision.RunAsync(["identity-disable", legacy.Login, settings.Scope, "deployer", "Access withdrawn"],
            TextWriter.Null, default);
        await provision.RunAsync(["identity-enable", legacy.Login, settings.Scope, "deployer", "Independent restoration"],
            TextWriter.Null, default);
        var second = await store.EstablishAsync(Login("second"), Status(), Now, TimeSpan.FromHours(1), default);
        await provision.RunAsync(["identity-approve", second.RequestId!.Value.ToString("D"), legacy.Login,
            settings.Scope, "deployer", "Independent new identity"], TextWriter.Null, default);
        Assert.Equal(2, await db.Set<OperatorIdentityLink>().CountAsync(l => l.AccountId == accountId));
        Assert.Equal(accountId, (await db.Set<OperatorAccount>().SingleAsync()).Id);
    }

    [Fact]
    public async Task ConcurrentAdmissionOnPostgreSqlCreatesOnePendingReference()
    {
        var (connectionString, databaseName) = await fixture.CreateDatabaseAsync();
        try
        {
            await VerifyConcurrentAsync(connectionString);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static async Task VerifyConcurrentAsync(string connectionString)
    {
        await using var first = Context(connectionString);
        await first.Database.MigrateAsync();
        await using var second = Context(connectionString);
        var settings = new CatalogSettings();
        var config = Config();
        var a = new IdentityOperatorStore(first, settings, config);
        var b = new IdentityOperatorStore(second, settings, config);
        var login = Login("duplicate");
        var result = await Task.WhenAll(a.EstablishAsync(login, Status(), Now, TimeSpan.FromHours(1), default),
            b.EstablishAsync(login, Status(), Now, TimeSpan.FromHours(1), default));
        Assert.Equal(result[0].RequestId, result[1].RequestId);
        Assert.Single(first.Set<IdentityEnrollment>());
        Assert.Empty(first.Set<IdentitySignalWork>());
    }

    [Fact]
    public async Task PostgreSqlPairTombstoneDoesNotRevokeAnotherSubjectAndSidWideTombstoneCanCoexist()
    {
        var (db, databaseName) = await fixture.CreateMigratedDatabaseAsync();
        try
        {
            await using var context = db;
            await VerifyPairAsync(context);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static async Task VerifyPairAsync(MessageBridgeDbContext db)
    {
        var settings = new CatalogSettings();
        db.Add(new IdentityStream { Scope = settings.Scope, Issuer = Issuer, Product = Product, Uncertain = false });
        foreach (var subject in new[] { "first", "second" })
        {
            var account = new OperatorAccount { Role = "Admin", Scope = settings.Scope, Login = subject };
            db.Add(account);
            db.Add(new OperatorIdentityLink
            {
                Scope = settings.Scope,
                Issuer = Issuer,
                Product = Product,
                Subject = subject,
                AccountId = account.Id,
                State = "active",
                LinkedAt = Now,
                ProtectedAt = Now
            });
        }
        await db.SaveChangesAsync();
        var store = new IdentityOperatorStore(db, settings, Config());
        var first = await store.EstablishAsync(Login("first") with { Sid = "shared" }, Status(), Now, TimeSpan.FromHours(1), default);
        var second = await store.EstablishAsync(Login("second") with { Sid = "shared" }, Status(), Now, TimeSpan.FromHours(1), default);
        Assert.Equal("approved", first.Outcome);
        Assert.Equal("approved", second.Outcome);
        var partition = new IdentityPartition(settings.Scope, Issuer, Product);
        await using (var tx = await IdentityLock.BeginAsync(db, settings.Scope, default))
        {
            Assert.True(await IdentityRevocations.RevokePairAsync(db, partition, "shared", "first", Now, default));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        Assert.Null(await store.ReadAsync(first.SessionId!.Value, Now, TimeSpan.FromMinutes(30), default));
        Assert.NotNull(await store.ReadAsync(second.SessionId!.Value, Now, TimeSpan.FromMinutes(30), default));
        await using (var tx = await IdentityLock.BeginAsync(db, settings.Scope, default))
        {
            await IdentityRevocations.RevokeSidAsync(db, partition, "shared", Now, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        Assert.Equal(2, await db.Set<IdentitySessionTombstone>().CountAsync());
        Assert.Null(await store.ReadAsync(second.SessionId.Value, Now, TimeSpan.FromMinutes(30), default));
    }

    [Fact]
    public async Task ReleaseDeadlineUnderPostgresContentionAllowsRecoveryAfterExpiry()
    {
        var (connectionString, databaseName) = await fixture.CreateDatabaseAsync();
        try
        {
            await using var db = Context(connectionString);
            await db.Database.MigrateAsync();
            await using var holder = Context(connectionString);
            await using var services = new ServiceCollection().BuildServiceProvider();
            using var worker = new IdentityReconciliationWorker(
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdentityReconciliationWorker>.Instance);
            var settings = new CatalogSettings();
            var store = new IdentityWorkStore(db, settings, Config(), new FixedClock());
            var lease = await store.ClaimAsync(default);
            await using (var tx = await IdentityLock.BeginAsync(holder, settings.Scope, default))
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                Assert.False(await worker.TryReleaseAsync(store, lease!, deadline.Token));
                Assert.True(deadline.IsCancellationRequested);
            }
            Assert.Null(await store.ClaimAsync(default));
            var afterExpiry = new IdentityWorkStore(db, settings, Config(), new FixedClock(91));
            Assert.NotEqual(lease!.Lease, (await afterExpiry.ClaimAsync(default))!.Lease);
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static MessageBridgeDbContext Context(string connectionString) => new(new DbContextOptionsBuilder<MessageBridgeDbContext>()
        .UseNpgsql(connectionString).Options);

    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OperatorIdentity:Issuer"] = Issuer,
        ["OperatorIdentity:Product"] = Product,
        ["OperatorIdentity:ClientId"] = "messages-web"
    }).Build();

    private static IdentityLogin Login(string subject) => new(Issuer, Product, "messages-web", subject, "sid-" + subject, 1, Now, ["mfa"]);
    private static IdentityStatus Status() => new(true, 1, 0, Now.AddHours(1), Now);

    private static async Task SeedLegacyAsync(MessageBridgeDbContext db, string scope, Guid account, Guid session)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "OperatorAccount"("Id","Scope","Login","PasswordHash","Enabled","Failures")
            VALUES ({account},{scope},'named-user','legacy-hash',true,0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "OperatorSession"("Id","AccountId","Issued","LastSeen","Expires","Revoked")
            VALUES ({session},{account},{Now},{Now},{Now.AddHours(1)},false)
            """);
    }

    private sealed class FixedClock(int seconds = 0) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now.AddSeconds(seconds);
    }
}
