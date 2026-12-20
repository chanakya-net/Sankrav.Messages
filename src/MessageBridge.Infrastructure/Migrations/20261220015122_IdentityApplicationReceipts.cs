using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220015122_IdentityApplicationReceipts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ApplicationAttempts",
            table: "IdentityEventInbox",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ApplicationDue",
            table: "IdentityEventInbox",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "ApplicationLease",
            table: "IdentityEventInbox",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ApplicationLeaseUntil",
            table: "IdentityEventInbox",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ApplicationState",
            table: "IdentityEventInbox",
            type: "text",
            nullable: false,
            defaultValue: "pending");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ReportedAt",
            table: "IdentityEventInbox",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdentityEventInbox_Scope_Issuer_Product_ApplicationState_Ap~",
            table: "IdentityEventInbox",
            columns: new[] { "Scope", "Issuer", "Product", "ApplicationState", "ApplicationDue" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_IdentityEventInbox_Scope_Issuer_Product_ApplicationState_Ap~",
            table: "IdentityEventInbox");

        migrationBuilder.DropColumn(
            name: "ApplicationAttempts",
            table: "IdentityEventInbox");

        migrationBuilder.DropColumn(
            name: "ApplicationDue",
            table: "IdentityEventInbox");

        migrationBuilder.DropColumn(
            name: "ApplicationLease",
            table: "IdentityEventInbox");

        migrationBuilder.DropColumn(
            name: "ApplicationLeaseUntil",
            table: "IdentityEventInbox");

        migrationBuilder.DropColumn(
            name: "ApplicationState",
            table: "IdentityEventInbox");

        migrationBuilder.DropColumn(
            name: "ReportedAt",
            table: "IdentityEventInbox");
    }
}
