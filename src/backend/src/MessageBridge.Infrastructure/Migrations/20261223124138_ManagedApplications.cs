using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261223124138_ManagedApplications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "CredentialVersion",
            table: "whatsapp_dispatch",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AcceptAfter",
            table: "Product",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "CredentialVersion",
            table: "Product",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "Description",
            table: "Product",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DisplayName",
            table: "Product",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "PerDay",
            table: "Product",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "PerMonth",
            table: "Product",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "PerSecond",
            table: "Product",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "ApplicationKey",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                ApplicationId = table.Column<string>(type: "text", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                Master = table.Column<string>(type: "text", nullable: false),
                Wrapped = table.Column<byte[]>(type: "bytea", nullable: false),
                BrokerUser = table.Column<string>(type: "text", nullable: false),
                BrokerHash = table.Column<string>(type: "text", nullable: false),
                ReadHash = table.Column<string>(type: "text", nullable: false),
                ControlHash = table.Column<string>(type: "text", nullable: false),
                Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Revoked = table.Column<bool>(type: "boolean", nullable: false),
                Removed = table.Column<bool>(type: "boolean", nullable: false),
                Ready = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Issue = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationKey", x => new { x.Scope, x.ApplicationId, x.Version });
                table.ForeignKey(
                    name: "FK_ApplicationKey_Product_Scope_ApplicationId",
                    columns: x => new { x.Scope, x.ApplicationId },
                    principalTable: "Product",
                    principalColumns: new[] { "Scope", "ApplicationId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationKey_BrokerUser",
            table: "ApplicationKey",
            column: "BrokerUser",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationKey_ControlHash",
            table: "ApplicationKey",
            column: "ControlHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationKey_ReadHash",
            table: "ApplicationKey",
            column: "ReadHash",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ApplicationKey");

        migrationBuilder.DropColumn(
            name: "CredentialVersion",
            table: "whatsapp_dispatch");

        migrationBuilder.DropColumn(
            name: "AcceptAfter",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "CredentialVersion",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "Description",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "DisplayName",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "PerDay",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "PerMonth",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "PerSecond",
            table: "Product");
    }
}
