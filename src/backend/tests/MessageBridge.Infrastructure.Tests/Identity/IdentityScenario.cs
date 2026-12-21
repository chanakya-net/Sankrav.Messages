using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Tests.Identity;

internal sealed class IdentityScenario : IAsyncDisposable, IIdentityBaselineVerifier
{
    internal const string Issuer = "https://issuer.test";
    internal const string Product = "messages-sim";
    internal const string Client = "messages-web";
    internal const string Alias = "named-user";
    internal static readonly DateTimeOffset Now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    internal MessageBridgeDbContext Db { get; } = CreateDb();

    internal CatalogSettings Settings { get; } = new();

    internal IConfiguration Config { get; } = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OperatorIdentity:Issuer"] = Issuer,
        ["OperatorIdentity:Product"] = Product,
        ["OperatorIdentity:ClientId"] = Client
    }).Build();

    internal IdentityOperatorStore Store => new(Db, Settings, Config);
    internal IdentityProvisioning Provisioning => new(Db, Settings, new FixedClock(), Config, this);
    public Task<bool> ExistsAsync(long position, CancellationToken ct) => Task.FromResult(position == 10);

    internal static IdentityLogin Login() => new(Issuer, Product, Client, "subject", "sid", 1, Now, ["password", "mfa"]);
    internal static IdentityStatus Status() => new(true, 1, 0, Now.AddHours(2), Now);

    internal Task<IdentityAdmission> Establish(IdentityLogin? login = null, IdentityStatus? status = null, DateTimeOffset? now = null) =>
        Store.EstablishAsync(login ?? Login(), status ?? Status(), now ?? Now, TimeSpan.FromHours(1), default);

    internal Task Command(params string[] args) => Provisioning.RunAsync(args, TextWriter.Null, default);

    internal Task Approve(Guid id, string alias = Alias) =>
        Command("identity-approve", id.ToString("D"), alias, Settings.Scope, "deployer", "Independent review");

    internal Task Disable() => Command("identity-disable", Alias, Settings.Scope, "deployer", "Independent review");

    internal Task Enable() => Command("identity-enable", Alias, Settings.Scope, "deployer", "Independent review");

    internal async Task<OperatorIdentityLink> PrepareAsync()
    {
        Db.Add(new IdentityStream { Scope = Settings.Scope, Issuer = Issuer, Product = Product, Uncertain = false });
        await Db.SaveChangesAsync();
        var pending = await Establish();
        await Approve(pending.RequestId!.Value);
        var link = await Db.Set<OperatorIdentityLink>().SingleAsync();
        link.State = "active";
        link.LinkedAt = Now;
        link.ProtectedAt = Now;
        await Db.SaveChangesAsync();
        return link;
    }

    internal IdentityProductSubject Subject() => new()
    {
        Scope = Settings.Scope,
        Issuer = Issuer,
        Product = Product,
        Subject = Login().Subject
    };

    private static MessageBridgeDbContext CreateDb() => new(new DbContextOptionsBuilder<MessageBridgeDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .ReplaceService<IModelCustomizer, TestModel>().Options);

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

    public ValueTask DisposeAsync() => Db.DisposeAsync();
}
