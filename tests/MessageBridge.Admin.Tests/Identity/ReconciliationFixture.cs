using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests.Identity;

internal sealed class ReconciliationFixture(bool reportApplication = false) : IAsyncDisposable
{
    internal const string Issuer = "https://identity.test";
    internal const string Product = "messages-test";
    internal const string Client = "messages-web";
    internal const string Subject = "fake-subject";
    internal const string Sid = "fake-sid";
    internal MessageBridgeDbContext Db { get; } = new(new DbContextOptionsBuilder<MessageBridgeDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ReplaceService<IModelCustomizer, TestModel>()
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    internal CatalogSettings Settings { get; } = new();
    internal Clock Time { get; } = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OperatorIdentity:Issuer"] = Issuer,
        ["OperatorIdentity:Product"] = Product,
        ["OperatorIdentity:ClientId"] = Client,
        ["OperatorIdentity:ReportApplication"] = reportApplication.ToString()
    }).Build();
    internal IdentityInbox Inbox => new(Db, Settings, _config, Time);
    internal IdentityWorkStore Work => new(Db, Settings, _config, Time);
    internal IdentityOperatorStore Store => new(Db, Settings, _config, Time);
    internal IdentityProvisioning Provisioning => new(Db, Settings, Time, _config);
    internal IdentityProvisioning WithVerifier(IIdentityBaselineVerifier verifier) => new(Db, Settings, Time, _config, verifier);
    internal IdentityLogin Login => new(Issuer, Product, Client, Subject, Sid, 1, Time.GetUtcNow(), ["mfa"]);
    internal IdentityStatus Status => new(true, 1, 1, Time.GetUtcNow().AddHours(1), Time.GetUtcNow());

    internal async Task SeedStreamAsync(bool uncertain = false)
    {
        Db.Add(new IdentityStream
        {
            Scope = Settings.Scope,
            Issuer = Issuer,
            Product = Product,
            Uncertain = uncertain
        });
        await Db.SaveChangesAsync();
    }

    internal async Task<OperatorSession> SeedSessionAsync(string sid = Sid, long revision = 1)
    {
        var account = await Db.Set<OperatorAccount>().SingleOrDefaultAsync(a => a.Scope == Settings.Scope);
        if (account == null)
        {
            account = new OperatorAccount { Role = "Admin", Scope = Settings.Scope, Login = "named-user" };
            Db.Add(account);
            Db.Add(new OperatorIdentityLink
            {
                Scope = Settings.Scope,
                Issuer = Issuer,
                Product = Product,
                Subject = Subject,
                AccountId = account.Id,
                State = "active",
                LinkedAt = Time.GetUtcNow(),
                ProtectedAt = Time.GetUtcNow()
            });
            await Db.SaveChangesAsync();
        }
        var link = await Db.Set<OperatorIdentityLink>().SingleAsync();
        var session = new OperatorSession
        {
            Account = account,
            AccessVersion = account.AccessVersion,
            IdentityLinkId = link.Id,
            LinkGeneration = 1,
            Issuer = Issuer,
            Product = Product,
            ClientId = Client,
            ProviderSubject = Subject,
            ProviderSid = sid,
            SecurityRevision = revision,
            ContactVersion = 1,
            AuthTime = Time.GetUtcNow(),
            StatusVerifiedAt = Time.GetUtcNow(),
            ProviderExpires = Time.GetUtcNow().AddHours(1),
            Issued = Time.GetUtcNow(),
            LastSeen = Time.GetUtcNow(),
            Expires = Time.GetUtcNow().AddHours(1)
        };
        Db.Add(session);
        await Db.SaveChangesAsync();
        return session;
    }

    internal Delivery Delivery(params LifecycleEvent[] events) =>
        new(Issuer, Product, Time.GetUtcNow().ToUnixTimeSeconds(), Time.GetUtcNow().AddMinutes(1).ToUnixTimeSeconds(), events);

    public ValueTask DisposeAsync() => Db.DisposeAsync();

    internal sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan duration) => _now = _now.Add(duration);
    }

    private sealed class TestModel(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<MessageProcessingRecord>().Ignore(x => x.ProviderMetadata);
        }
    }
}
