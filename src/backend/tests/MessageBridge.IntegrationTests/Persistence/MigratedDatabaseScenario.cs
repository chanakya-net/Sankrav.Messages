using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MessageBridge.IntegrationTests.Persistence;

internal sealed class MigratedDatabaseScenario : IAsyncDisposable
{
    private readonly IntegrationEnvironmentFixture _fixture;
    private readonly string _databaseName;

    private MigratedDatabaseScenario(
        IntegrationEnvironmentFixture fixture,
        MessageBridgeDbContext dbContext,
        string databaseName)
    {
        _fixture = fixture;
        DbContext = dbContext;
        _databaseName = databaseName;
    }

    public MessageBridgeDbContext DbContext { get; }

    public static async Task<MigratedDatabaseScenario> CreateAsync(
        IntegrationEnvironmentFixture fixture, string? migration = null)
    {
        var (dbContext, databaseName) = await fixture.CreateMigratedDatabaseAsync(migration);
        return new MigratedDatabaseScenario(fixture, dbContext, databaseName);
    }

    // Older cutover tests seed through the worker before rewinding to the historical dispatch schema.
    // Keep the role-aware migration out of that rewind. Its revocations must never be dropped.
    internal static async Task<MigratedDatabaseScenario> BeforeOperatorAccessAsync(IntegrationEnvironmentFixture fixture)
    {
        var scenario = await CreateAsync(fixture, "20261220021422_IdentityLogoutRetentionIndex");
        // Add only the application schema needed by today's worker while seeding. EF rewinds these
        // migrations along with the historical dispatch schema, without downgrading operator access.
        try
        {
            var db = scenario.DbContext;
            var script = db.GetService<IMigrator>().GenerateScript("20261223081952_PublisherActivation",
                "20261224111747_PricedDispatch", MigrationsSqlGenerationOptions.NoTransactions);
            await db.Database.ExecuteSqlRawAsync(script);
            // Today's Revision model reads the search-name column when saving a template.
            // The historical cutover schema predates it, so provide it only while seeding.
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Revision\" ADD COLUMN \"Name\" text NOT NULL DEFAULT ''");
            return scenario;
        }
        catch
        {
            await scenario.DisposeAsync();
            throw;
        }
    }

    internal Task FinishLegacySeedAsync() => DbContext.Database.ExecuteSqlRawAsync(
        "ALTER TABLE \"Revision\" DROP COLUMN \"Name\"");

    public async ValueTask DisposeAsync()
    {
        await DbContext.DisposeAsync();
        await _fixture.DropDatabaseAsync(_databaseName);
    }
}
