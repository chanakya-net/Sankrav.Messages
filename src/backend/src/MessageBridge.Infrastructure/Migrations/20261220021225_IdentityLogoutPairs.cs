using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220021225_IdentityLogoutPairs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropPrimaryKey(
            name: "PK_IdentitySessionTombstone",
            table: "IdentitySessionTombstone");

        migrationBuilder.AddColumn<string>(
            name: "SubjectKey",
            table: "IdentitySessionTombstone",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddPrimaryKey(
            name: "PK_IdentitySessionTombstone",
            table: "IdentitySessionTombstone",
            columns: new[] { "Scope", "Issuer", "Product", "Sid", "SubjectKey" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropPrimaryKey(
            name: "PK_IdentitySessionTombstone",
            table: "IdentitySessionTombstone");

        migrationBuilder.DropColumn(
            name: "SubjectKey",
            table: "IdentitySessionTombstone");

        migrationBuilder.AddPrimaryKey(
            name: "PK_IdentitySessionTombstone",
            table: "IdentitySessionTombstone",
            columns: new[] { "Scope", "Issuer", "Product", "Sid" });
    }
}
