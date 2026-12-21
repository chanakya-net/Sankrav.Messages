using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220161803_OperatorInvitationMail : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Delivery",
            table: "OperatorInvitation",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "MailAttempts",
            table: "OperatorInvitation",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "MailDue",
            table: "OperatorInvitation",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProtectedMail",
            table: "OperatorInvitation",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_OperatorInvitation_Scope_MailDue",
            table: "OperatorInvitation",
            columns: new[] { "Scope", "MailDue" },
            filter: "\"Delivery\" = 'Queued'");

        migrationBuilder.AddCheckConstraint(
            name: "CK_InvitationMail",
            table: "OperatorInvitation",
            sql: "(\"Delivery\" IS NULL OR \"Delivery\" IN ('Queued', 'Submitted', 'Failed', 'Cancelled'))\nAND ((\"Delivery\" IS NOT DISTINCT FROM 'Queued' AND \"State\" = 'Open'\n      AND \"ProtectedMail\" IS NOT NULL AND \"MailDue\" IS NOT NULL)\n  OR (\"Delivery\" IS DISTINCT FROM 'Queued' AND \"ProtectedMail\" IS NULL AND \"MailDue\" IS NULL))");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_OperatorInvitation_Scope_MailDue",
            table: "OperatorInvitation");

        migrationBuilder.DropCheckConstraint(
            name: "CK_InvitationMail",
            table: "OperatorInvitation");

        migrationBuilder.DropColumn(
            name: "Delivery",
            table: "OperatorInvitation");

        migrationBuilder.DropColumn(
            name: "MailAttempts",
            table: "OperatorInvitation");

        migrationBuilder.DropColumn(
            name: "MailDue",
            table: "OperatorInvitation");

        migrationBuilder.DropColumn(
            name: "ProtectedMail",
            table: "OperatorInvitation");
    }
}
