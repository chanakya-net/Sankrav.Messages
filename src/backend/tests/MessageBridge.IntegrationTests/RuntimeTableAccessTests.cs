using MessageBridge.Infrastructure.Persistence;
using MessageBridge.IntegrationTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.IntegrationTests;

[Collection(IntegrationTestCollection.Name)]
public sealed class RuntimeTableAccessTests(IntegrationEnvironmentFixture fixture)
{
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
            await using (var context = new MessageBridgeDbContext(
                new DbContextOptionsBuilder<MessageBridgeDbContext>().UseNpgsql(migrator).Options))
            {
                await context.Database.MigrateAsync();
                await context.Database.ExecuteSqlRawAsync("CREATE TABLE later_table (id bigserial PRIMARY KEY)");
            }

            foreach (var role in new[] { "messaging_admin", "messaging_worker" })
            {
                Assert.Empty(await ReadAsync(administrator, $"""
                    SELECT tablename FROM pg_tables, unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE']) AS action
                    WHERE schemaname = 'public' AND tablename <> '__EFMigrationsHistory'
                      AND NOT has_table_privilege('{role}', format('public.%I', tablename), action)
                    """));
                Assert.Empty(await ReadAsync(administrator, $"""
                    SELECT sequencename FROM pg_sequences
                    WHERE schemaname = 'public' AND NOT has_sequence_privilege('{role}', format('public.%I', sequencename), 'USAGE')
                    """));
                Assert.Equal(["SELECT"], await ReadAsync(administrator, $"""
                    SELECT action FROM unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE']) AS action
                    WHERE has_table_privilege('{role}', 'public."__EFMigrationsHistory"', action)
                    """));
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
