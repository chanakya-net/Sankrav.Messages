using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class RuntimeTableAccessTests(IntegrationEnvironmentFixture fixture)
{
    private const string Previous = "20261223130517_ApplicationLimits";
    private static readonly string[] Roles = ["messaging_admin", "messaging_worker"];

    [Fact]
    public async Task MigrationJobGivesTheAppsAccessToExistingAndLaterTables()
    {
        var (connectionString, databaseName) = await fixture.CreateDatabaseAsync();
        await using var administrator = NpgsqlDataSource.Create(connectionString);
        try
        {
            // The hosted migration job signs in as the schema owner, not as an administrator.
            await ExecuteAsync(administrator, """
                CREATE ROLE messaging_admin;
                CREATE ROLE messaging_worker;
                CREATE ROLE messaging_migrator LOGIN PASSWORD 'synthetic';
                ALTER SCHEMA public OWNER TO messaging_migrator;
                """);
            var migrator = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Username = "messaging_migrator",
                Password = "synthetic",
                Pooling = false
            }.ConnectionString;
            await using var context = CreateContext(migrator);

            // Upgrade a database that already has tables and sequences without access.
            await context.Database.MigrateAsync(Previous);
            await context.Database.ExecuteSqlRawAsync("CREATE TABLE earlier_table (id bigserial PRIMARY KEY)");
            Assert.Contains("earlier_table", await TablesWithoutAccessAsync(administrator, "messaging_worker"));

            await using (var wrong = CreateContext(connectionString))
            {
                var problem = await Assert.ThrowsAsync<PostgresException>(() => wrong.Database.MigrateAsync());
                Assert.Contains("messaging_migrator", problem.MessageText, StringComparison.Ordinal);
            }

            await context.Database.MigrateAsync();
            await context.Database.ExecuteSqlRawAsync("CREATE TABLE later_table (id bigserial PRIMARY KEY)");
            foreach (var role in Roles)
            {
                Assert.Empty(await TablesWithoutAccessAsync(administrator, role));
                Assert.Empty(await ReadAsync(administrator, $"""
                    SELECT sequencename FROM pg_sequences, unnest(ARRAY['USAGE','SELECT']) AS action
                    WHERE schemaname = 'public' AND NOT has_sequence_privilege('{role}', format('public.%I', sequencename), action)
                    """));
                Assert.Equal(["SELECT"], await ReadAsync(administrator, $"""
                    SELECT action FROM unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES','TRIGGER']) AS action
                    WHERE has_table_privilege('{role}', 'public."__EFMigrationsHistory"', action)
                    """));
            }

            // A rollback keeps the running apps working and stops access for later tables only.
            await context.Database.MigrateAsync(Previous);
            await context.Database.ExecuteSqlRawAsync("CREATE TABLE after_rollback (id integer PRIMARY KEY)");
            foreach (var role in Roles)
            {
                Assert.Equal(["after_rollback"], (await TablesWithoutAccessAsync(administrator, role)).Distinct());
            }
        }
        finally
        {
            await administrator.DisposeAsync();
            await fixture.DropDatabaseAsync(databaseName);
            // Roles belong to the whole server and can go once nothing in the database refers to them.
            await using var server = NpgsqlDataSource.Create(
                new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString);
            await ExecuteAsync(server, "DROP ROLE IF EXISTS messaging_migrator, messaging_admin, messaging_worker");
        }
    }

    private static MessageBridgeDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(connectionString).Options);

    private static Task<List<string>> TablesWithoutAccessAsync(NpgsqlDataSource source, string role) =>
        ReadAsync(source, $"""
            SELECT tablename FROM pg_tables, unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE']) AS action
            WHERE schemaname = 'public' AND tablename <> '__EFMigrationsHistory'
              AND NOT has_table_privilege('{role}', format('public.%I', tablename), action)
            """);

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> ReadAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
