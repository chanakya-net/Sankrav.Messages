using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <summary>
/// Gives the runtime roles access to every table, including those that later migrations create.
/// The migration job owns the tables, so no database administrator is needed.
/// Databases without the hosted roles, such as local ones, are left as they are.
/// </summary>
public partial class _20261224100000_RuntimeTableAccess : Migration
{
    // Another role's default privileges would not cover the tables that the migration job creates later.
    private const string HostedDatabase = """
        DO $$
        DECLARE item name;
        BEGIN
          IF (SELECT count(*) FROM pg_roles WHERE rolname IN ('messaging_admin', 'messaging_worker')) <> 2
             OR NOT EXISTS (SELECT FROM pg_namespace WHERE nspname = 'public' AND pg_get_userbyid(nspowner) = 'messaging_migrator') THEN
            RETURN;
          END IF;
          IF current_user <> 'messaging_migrator' THEN
            RAISE EXCEPTION 'Run this migration as messaging_migrator, which owns the tables.';
          END IF;

        """;

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(HostedDatabase + """
              ALTER DEFAULT PRIVILEGES IN SCHEMA public
                GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO messaging_admin, messaging_worker;
              ALTER DEFAULT PRIVILEGES IN SCHEMA public
                GRANT USAGE, SELECT ON SEQUENCES TO messaging_admin, messaging_worker;
              FOR item IN SELECT tablename FROM pg_tables
                WHERE schemaname = 'public' AND tableowner = current_user AND tablename <> '__EFMigrationsHistory' LOOP
                EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE public.%I TO messaging_admin, messaging_worker', item);
              END LOOP;
              FOR item IN SELECT sequencename FROM pg_sequences WHERE schemaname = 'public' AND sequenceowner = current_user LOOP
                EXECUTE format('GRANT USAGE, SELECT ON SEQUENCE public.%I TO messaging_admin, messaging_worker', item);
              END LOOP;
              IF to_regclass('public."__EFMigrationsHistory"') IS NOT NULL THEN
                REVOKE ALL ON TABLE public."__EFMigrationsHistory" FROM messaging_admin, messaging_worker;
                GRANT SELECT ON TABLE public."__EFMigrationsHistory" TO messaging_admin, messaging_worker;
              END IF;
            END $$;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Access to existing tables stays, because the running apps still need it.
        migrationBuilder.Sql(HostedDatabase + """
              ALTER DEFAULT PRIVILEGES IN SCHEMA public
                REVOKE SELECT, INSERT, UPDATE, DELETE ON TABLES FROM messaging_admin, messaging_worker;
            END $$;
            """);
    }
}
