using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220015434_IdentityRecoveryFences : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "AcknowledgedBaseline",
            table: "IdentityStream",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastSnapshotAt",
            table: "IdentityStream",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "StateRevision",
            table: "IdentityProductSubject",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.Sql("""
            UPDATE "IdentityProductSubject" SET "StateRevision" = "RevisionFloor"
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AcknowledgedBaseline",
            table: "IdentityStream");

        migrationBuilder.DropColumn(
            name: "LastSnapshotAt",
            table: "IdentityStream");

        migrationBuilder.DropColumn(
            name: "StateRevision",
            table: "IdentityProductSubject");
    }
}
