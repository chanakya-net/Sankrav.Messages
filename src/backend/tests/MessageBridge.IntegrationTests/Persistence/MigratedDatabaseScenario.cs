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
                "20261223130517_ApplicationLimits", MigrationsSqlGenerationOptions.NoTransactions);
            await db.Database.ExecuteSqlRawAsync(script);
            return scenario;
        }
        catch
        {
            await scenario.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DbContext.DisposeAsync();
        await _fixture.DropDatabaseAsync(_databaseName);
    }
}
