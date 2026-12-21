using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;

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
    internal static Task<MigratedDatabaseScenario> BeforeOperatorAccessAsync(IntegrationEnvironmentFixture fixture) =>
        CreateAsync(fixture, "20261220021422_IdentityLogoutRetentionIndex");

    public async ValueTask DisposeAsync()
    {
        await DbContext.DisposeAsync();
        await _fixture.DropDatabaseAsync(_databaseName);
    }
}
