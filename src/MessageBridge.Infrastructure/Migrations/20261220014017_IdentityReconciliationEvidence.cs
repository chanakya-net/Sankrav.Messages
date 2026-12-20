using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220014017_IdentityReconciliationEvidence : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "GapReason",
            table: "IdentityStream",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Quarantined",
            table: "IdentityStream",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LogoutFloor",
            table: "IdentityProductSubject",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ProfileVersion",
            table: "IdentityProductSubject",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.CreateTable(
            name: "IdentityDeletionReview",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                CaseId = table.Column<string>(type: "text", nullable: false),
                Position = table.Column<long>(type: "bigint", nullable: false),
                Received = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                State = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityDeletionReview", x => new { x.Scope, x.Issuer, x.Product, x.CaseId, x.Subject });
            });

        migrationBuilder.CreateTable(
            name: "IdentitySnapshotPosition",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Position = table.Column<long>(type: "bigint", nullable: false),
                Reconciled = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentitySnapshotPosition", x => new { x.Scope, x.Issuer, x.Product, x.Position });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "IdentityDeletionReview");

        migrationBuilder.DropTable(
            name: "IdentitySnapshotPosition");

        migrationBuilder.DropColumn(
            name: "GapReason",
            table: "IdentityStream");

        migrationBuilder.DropColumn(
            name: "Quarantined",
            table: "IdentityStream");

        migrationBuilder.DropColumn(
            name: "LogoutFloor",
            table: "IdentityProductSubject");

        migrationBuilder.DropColumn(
            name: "ProfileVersion",
            table: "IdentityProductSubject");
    }
}
